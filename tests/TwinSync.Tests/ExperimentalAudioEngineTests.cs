using TwinSync.ExperimentalAudioEngine;
using Xunit;
using NAudio.Wave;

namespace TwinSync.Tests;

public sealed class ExperimentalAudioEngineTests
{
    [Fact]
    public void MasterClock_MapsFramesToMonotonicTime()
    {
        var clock = new MasterAudioClock(48_000, 10_000_000);
        clock.Start(5_000_000);
        Assert.Equal(0, clock.AppendCapturedFrames(480));
        Assert.Equal(480, clock.CapturedFrames);
        Assert.Equal(5_100_000, clock.GetTimestampForFrame(480));
        Assert.Equal(10.0, clock.GetElapsedMilliseconds(480), 6);
    }

    [Fact]
    public void MasterClock_RejectsAppendBeforeStart()
    {
        var clock = new MasterAudioClock(48_000, 10_000_000);
        Assert.Throws<InvalidOperationException>(() => clock.AppendCapturedFrames(128));
    }

    [Fact]
    public void DriftEstimator_ReportsPositivePpmFromRenderedFrameRate()
    {
        var estimator = new ClockDriftEstimator(48_000, 10_000_000, minimumWindowSeconds: 1.0);
        var estimate = estimator.Observe(48_048, 10_000_000);
        Assert.True(estimate.IsValid);
        Assert.Equal(1_000, estimate.DriftPpm, 6);
    }

    [Fact]
    public void DriftEstimator_DoesNotReportBeforeEnoughData()
    {
        var estimator = new ClockDriftEstimator(48_000, 10_000_000, minimumWindowSeconds: 1.0);
        var estimate = estimator.Observe(4_800, 1_000_000);
        Assert.False(estimate.IsValid);
        Assert.Equal("collecting measurements", estimate.Status);
    }

    [Fact]
    public void DriftEstimator_RejectsImplausibleMeasurement()
    {
        var estimator = new ClockDriftEstimator(48_000, 10_000_000, minimumWindowSeconds: 1.0, maximumPpm: 2_000);
        var estimate = estimator.Observe(48_240, 10_000_000);
        Assert.False(estimate.IsValid);
        Assert.Equal("measurement outside plausibility bounds", estimate.Status);
    }

    [Fact]
    public void CorrectionController_IsBoundedAndSlewLimited()
    {
        var controller = new DriftCorrectionController(maxCorrectionPpm: 300, maxSlewPpmPerSecond: 50);
        var estimate = new DriftEstimate(true, 900, 1, 1_000, "measured");
        var first = controller.Update(estimate, 0.1, enabled: true);
        Assert.Equal(5, first.AppliedPpm, 6);
        Assert.Equal(300, first.RequestedPpm, 6);

        var second = controller.Update(estimate, 1.0, enabled: true);
        Assert.Equal(55, second.AppliedPpm, 6);
    }

    [Fact]
    public void CorrectionController_RampsTowardZeroWhenDataIsInsufficient()
    {
        var controller = new DriftCorrectionController(maxCorrectionPpm: 300, maxSlewPpmPerSecond: 50);
        controller.Update(new DriftEstimate(true, 100, 1, 1000, "measured"), 2, true);
        var result = controller.Update(new DriftEstimate(false, 0, 0, 0, "not enough data"), 0.5, true);
        Assert.False(result.Enabled);
        Assert.Equal(75, result.AppliedPpm, 6);
    }

    [Fact]
    public void EndpointClockMonitor_UsesEndpointFramesAndMonotonicTime()
    {
        const int sampleRate = 48_000;
        const int blockAlign = 8;
        const long frequency = 10_000_000;
        var monitor = new EndpointClockMonitor(sampleRate, blockAlign, frequency, minimumWindowSeconds: 1.0);

        var baseline = monitor.Observe(0, 1);
        Assert.False(baseline.IsValid);
        Assert.Equal("establishing endpoint clock baseline", baseline.Status);

        var measured = monitor.Observe(48_048L * blockAlign, frequency + 1);
        Assert.True(measured.IsValid);
        Assert.Equal(48_048, measured.PositionFrames);
        Assert.Equal(1_000, measured.Drift.DriftPpm, 6);
        Assert.Equal("endpoint clock measured", measured.Status);
    }

    [Fact]
    public void EndpointClockMonitor_ResetsWhenEndpointPositionMovesBackwards()
    {
        const int blockAlign = 4;
        const long frequency = 10_000_000;
        var monitor = new EndpointClockMonitor(48_000, blockAlign, frequency);

        monitor.Observe(48_000L * blockAlign, 1);
        var reset = monitor.Observe(0, frequency + 1);

        Assert.False(reset.IsValid);
        Assert.Equal("endpoint position or timestamp reset", reset.Status);

        var measuredAfterReset = monitor.Observe(48_000L * blockAlign, frequency * 2 + 1);
        Assert.True(measuredAfterReset.IsValid);
        Assert.Equal(0, measuredAfterReset.Drift.DriftPpm, 6);
    }

    [Fact]
    public void EndpointClockMonitor_RejectsInvalidPosition()
    {
        var monitor = new EndpointClockMonitor(48_000, 8, 10_000_000);
        var result = monitor.Observe(-1, 1);

        Assert.False(result.IsValid);
        Assert.Equal("invalid endpoint clock sample", result.Status);
    }

    [Fact]
    public void FloatQueueProvider_CountsInputRequestedAndConsumedFrames()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        var provider = new FloatQueueProvider(format, capacitySeconds: 1)
        {
            DelayMs = 0,
            BufferMs = 20,
            DriftCorrection = false
        };

        const int inputFrames = 2_048;
        const int requestedFrames = 1_024;
        var input = new byte[inputFrames * format.BlockAlign];
        var output = new byte[requestedFrames * format.BlockAlign];
        provider.Write(input, 0, input.Length);
        provider.Read(output, 0, output.Length);

        Assert.Equal(inputFrames, provider.InputFramesReceived);
        Assert.Equal(inputFrames, provider.InputFramesEnqueued);
        Assert.Equal(requestedFrames, provider.OutputFramesRequested);
        Assert.Equal(requestedFrames, provider.SourceFramesConsumed);
        Assert.Equal(0, provider.OverflowFrames);
    }

    [Fact]
    public void FloatQueueProvider_CountsOverflowSeparately()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        var provider = new FloatQueueProvider(format, capacitySeconds: 1);

        const int firstFrames = 40_000;
        const int secondFrames = 20_000;
        provider.Write(new byte[firstFrames * format.BlockAlign], 0, firstFrames * format.BlockAlign);
        provider.Write(new byte[secondFrames * format.BlockAlign], 0, secondFrames * format.BlockAlign);

        Assert.Equal(firstFrames + secondFrames, provider.InputFramesReceived);
        Assert.Equal(firstFrames + secondFrames, provider.InputFramesEnqueued);
        Assert.Equal(12_000, provider.OverflowFrames);
    }

    [Fact]
    public void ResamplingRatio_ChangesGraduallyAndStaysBounded()
    {
        var ratio = new SmoothResamplingRatio(maxRatioChangePerSecond: 0.001);
        ratio.SetTargetFromCorrectionPpm(500);
        Assert.Equal(1.0, ratio.CurrentRatio, 9);
        Assert.Equal(1.0001, ratio.Advance(0.1), 9);
        Assert.Equal(1.0005, ratio.Advance(10), 9);

        ratio.SetTargetFromCorrectionPpm(10_000);
        Assert.Equal(1.005, ratio.TargetRatio, 9);
    }

    [Fact]
    public void ResamplingRatio_RejectsNegativeTime()
    {
        var ratio = new SmoothResamplingRatio();
        Assert.Throws<ArgumentOutOfRangeException>(() => ratio.Advance(-0.1));
    }
}