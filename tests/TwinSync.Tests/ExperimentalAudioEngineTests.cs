using TwinSync.ExperimentalAudioEngine;
using Xunit;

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
        controller.Update(new DriftEstimate(true, 100, 1, 1000, "measured"), 1, true);
        var result = controller.Update(new DriftEstimate(false, 0, 0, 0, "not enough data"), 0.5, true);
        Assert.False(result.Enabled);
        Assert.Equal(75, result.AppliedPpm, 6);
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