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
    public void CaptureClockMonitor_UsesMasterFramesAndMonotonicPacketTime()
    {
        const long frequency = 10_000_000;
        var monitor = new CaptureClockMonitor(48_000, frequency, minimumWindowSeconds: 2.0);

        var baseline = monitor.Observe(0, 1);
        Assert.False(baseline.IsValid);
        Assert.Equal("establishing capture clock baseline", baseline.Status);

        var measured = monitor.Observe(96_096, frequency * 2 + 1);
        Assert.True(measured.IsValid);
        Assert.Equal(1_000, measured.DriftPpm, 6);
        Assert.Equal("capture clock measured", measured.Status);
    }

    [Fact]
    public void CaptureClockMonitor_ResetsBaselineWhenFrameTimelineMovesBackwards()
    {
        const long frequency = 10_000_000;
        var monitor = new CaptureClockMonitor(48_000, frequency, minimumWindowSeconds: 2.0);

        monitor.Observe(96_000, frequency * 2);
        var reset = monitor.Observe(0, frequency * 3);

        Assert.False(reset.IsValid);
        Assert.Equal("capture frame or timestamp reset", reset.Status);

        var baseline = monitor.Observe(48_000, frequency * 4);
        Assert.False(baseline.IsValid);
        Assert.Equal("collecting capture measurements", baseline.Status);
    }

    [Fact]
    public void CaptureClockMonitor_RejectsImplausiblePacketClock()
    {
        const long frequency = 10_000_000;
        var monitor = new CaptureClockMonitor(48_000, frequency, minimumWindowSeconds: 2.0, maximumPpm: 500);

        monitor.Observe(0, 1);
        var result = monitor.Observe(96_096, frequency * 2 + 1);

        Assert.False(result.IsValid);
        Assert.Equal("capture measurement outside plausibility bounds", result.Status);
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
    public void FloatQueueProvider_TracksLastMasterFrameConsumedByRenderCallback()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        var provider = new FloatQueueProvider(format, capacitySeconds: 1)
        {
            DelayMs = 0,
            BufferMs = 20,
            DriftCorrection = false
        };

        const int firstMasterFrame = 12_000;
        const int inputFrames = 2_048;
        const int requestedFrames = 1_024;
        var input = new byte[inputFrames * format.BlockAlign];
        var output = new byte[requestedFrames * format.BlockAlign];

        provider.Write(input, 0, input.Length, firstMasterFrame);
        provider.Read(output, 0, output.Length);

        Assert.Equal(firstMasterFrame + requestedFrames - 1, provider.LatestMasterFrameConsumed);
        Assert.True(provider.LatestMasterFrameConsumedTimestampTicks > 0);
    }

    [Fact]
    public void FloatQueueProvider_MasterFrameTagsRemainCorrectAfterOverflow()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        var provider = new FloatQueueProvider(format, capacitySeconds: 1)
        {
            DelayMs = 0,
            BufferMs = 20,
            DriftCorrection = false
        };

        const int firstFrames = 40_000;
        const int secondFrames = 20_000;
        const int requestedFrames = 1_024;
        provider.Write(new byte[firstFrames * format.BlockAlign], 0,
            firstFrames * format.BlockAlign, firstMasterFrame: 0);
        provider.Write(new byte[secondFrames * format.BlockAlign], 0,
            secondFrames * format.BlockAlign, firstMasterFrame: firstFrames);

        var output = new byte[requestedFrames * format.BlockAlign];
        provider.Read(output, 0, output.Length);

        // 12,000 oldest frames overflowed, so the first retained frame is 12,000.
        Assert.Equal(12_000 + requestedFrames - 1, provider.LatestMasterFrameConsumed);
        Assert.Equal(12_000, provider.OverflowFrames);
    }

    [Fact]
    public void FloatQueueProvider_DoesNotAssignMasterFramesToSyntheticTone()
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
        var provider = new FloatQueueProvider(format, capacitySeconds: 1)
        {
            DelayMs = 0,
            BufferMs = 20,
            DriftCorrection = false
        };

        provider.WriteTestTone(660, 0.2f, 100);
        var output = new byte[1_024 * format.BlockAlign];
        provider.Read(output, 0, output.Length);

        Assert.Equal(-1, provider.LatestMasterFrameConsumed);
        Assert.True(provider.LatestMasterFrameConsumedTimestampTicks > 0);
    }

    [Fact]
    public void MasterFrameSkewCalculator_ComparesCloseRenderSnapshots()
    {
        var positions = new[]
        {
            new MasterFramePosition("output-a", 10_000, 1_000_000),
            new MasterFramePosition("output-b", 10_048, 1_001_000)
        };

        var result = MasterFrameSkewCalculator.Compare(
            positions, sampleRate: 48_000, timestampFrequency: 10_000_000);

        Assert.True(result.IsComparable);
        Assert.Equal(48, result.SpreadFrames);
        Assert.Equal(1.0, result.SpreadMilliseconds, 6);
        Assert.Equal(0.1, result.TimestampSpreadMilliseconds, 6);
    }

    [Fact]
    public void MasterFrameSkewCalculator_RejectsSnapshotsTooFarApartInTime()
    {
        var positions = new[]
        {
            new MasterFramePosition("output-a", 10_000, 1_000_000),
            new MasterFramePosition("output-b", 10_048, 2_000_000)
        };

        var result = MasterFrameSkewCalculator.Compare(
            positions, sampleRate: 48_000, timestampFrequency: 10_000_000);

        Assert.False(result.IsComparable);
        Assert.Equal("render snapshots are too far apart in time", result.Status);
        Assert.Equal(100.0, result.TimestampSpreadMilliseconds, 6);
    }

    [Fact]
    public void MasterFrameSkewCalculator_RejectsStaleSnapshots()
    {
        var positions = new[]
        {
            new MasterFramePosition("output-a", 10_000, 1_000_000),
            new MasterFramePosition("output-b", 10_048, 1_001_000)
        };

        var result = MasterFrameSkewCalculator.Compare(
            positions,
            sampleRate: 48_000,
            timestampFrequency: 10_000_000,
            comparisonTimestampTicks: 30_000_000,
            maximumSampleAgeMilliseconds: 250);

        Assert.False(result.IsComparable);
        Assert.Equal("render snapshots are stale", result.Status);
        Assert.True(result.SampleAgeMilliseconds > 250);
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