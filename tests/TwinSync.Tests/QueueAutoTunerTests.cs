using TwinSync;
using Xunit;

namespace TwinSync.Tests;

public sealed class QueueAutoTunerTests
{
    private const int SampleRate = 48_000;
    private const int CurrentBufferMs = 100;

    private static QueueWindowMetrics Metrics(long starvedFrames, int minQueueMs = 100, int averageQueueMs = 100, bool preRollWait = false, long overflowFrames = 0)
    {
        const int queueSamples = 20;
        long minFrames = (long)minQueueMs * SampleRate / 1000;
        long averageFrames = (long)averageQueueMs * SampleRate / 1000;

        return new QueueWindowMetrics(
            InputFrames: SampleRate / 4,
            RequestedFrames: SampleRate / 4,
            StarvedFrames: starvedFrames / 4,
            HasPrimed: true,
            QueueFramesTotal: averageFrames * queueSamples / 4,
            QueueSamples: queueSamples / 4,
            QueueMinFrames: minFrames,
            QueueMaxFrames: averageFrames,
            EmptyQueueFrames: preRollWait ? 0 : starvedFrames / 4,
            PreRollWaitFrames: preRollWait ? starvedFrames / 4 : 0,
            InputOverflowFrames: overflowFrames / 4);
    }

    private static QueueAutoUpdate ObserveWindow(
        QueueAutoTuner tuner,
        int currentBufferMs,
        long starvedFrames,
        int minQueueMs = 100,
        int averageQueueMs = 100,
        bool preRollWait = false,
        long overflowFrames = 0)
    {
        QueueAutoUpdate update = default;
        for (int i = 0; i < 4; i++)
        {
            update = tuner.Observe(
                Metrics(starvedFrames, minQueueMs, averageQueueMs, preRollWait, overflowFrames),
                currentBufferMs,
                delayMs: 0,
                sampleRate: SampleRate);
        }

        return update;
    }

    [Fact]
    public void SevereUnderrun_IncreasesBufferAccordingToGapDuration()
    {
        var tuner = new QueueAutoTuner();

        ObserveWindow(tuner, CurrentBufferMs, starvedFrames: 0);
        var update = ObserveWindow(
            tuner,
            CurrentBufferMs,
            starvedFrames: 4_800, // 100 ms at 48 kHz
            minQueueMs: 0,
            averageQueueMs: 40);

        Assert.True(update.Changed);
        Assert.Equal(175, update.BufferMs); // min(ceil(100 * 1.25), 75)
        Assert.Contains("empty queue 100.0 ms", update.Status);
    }

    [Fact]
    public void ShortUnderrun_UsesConservativeMinimumIncrease()
    {
        var tuner = new QueueAutoTuner();

        ObserveWindow(tuner, CurrentBufferMs, starvedFrames: 0);
        var update = ObserveWindow(
            tuner,
            CurrentBufferMs,
            starvedFrames: 240, // 5 ms at 48 kHz
            minQueueMs: 0,
            averageQueueMs: 95);

        Assert.True(update.Changed);
        Assert.Equal(115, update.BufferMs);
    }

    [Fact]
    public void SevereUnderrun_NeverPushesBufferAboveFiveHundredMilliseconds()
    {
        var tuner = new QueueAutoTuner();

        ObserveWindow(tuner, currentBufferMs: 480, starvedFrames: 0);
        var update = ObserveWindow(
            tuner,
            currentBufferMs: 480,
            starvedFrames: 48_000,
            minQueueMs: 0,
            averageQueueMs: 50);

        Assert.True(update.Changed);
        Assert.Equal(500, update.BufferMs);
    }

    [Fact]
    public void PreRollWait_IsReportedSeparatelyAndUsesSmallerBufferStep()
    {
        var tuner = new QueueAutoTuner();

        ObserveWindow(tuner, CurrentBufferMs, starvedFrames: 0);
        var update = ObserveWindow(
            tuner,
            CurrentBufferMs,
            starvedFrames: 240,
            minQueueMs: 0,
            averageQueueMs: 95,
            preRollWait: true);

        Assert.True(update.Changed);
        Assert.Equal(105, update.BufferMs);
        Assert.Contains("pre-roll wait 5.0 ms", update.Status);
        Assert.DoesNotContain("empty queue", update.Status);
    }

    [Fact]
    public void InputOverflow_IsNotMisclassifiedAsOutputUnderrun()
    {
        var tuner = new QueueAutoTuner();

        ObserveWindow(tuner, CurrentBufferMs, starvedFrames: 0);
        var update = ObserveWindow(
            tuner,
            CurrentBufferMs,
            starvedFrames: 0,
            minQueueMs: 95,
            averageQueueMs: 100,
            overflowFrames: 480);

        Assert.False(update.Changed);
        Assert.Equal(CurrentBufferMs, update.BufferMs);
        Assert.Contains("input overflow 120 frames", update.Status);
    }

    [Fact]
    public void HealthyQueue_DoesNotIncreaseBuffer()
    {
        var tuner = new QueueAutoTuner();

        ObserveWindow(tuner, CurrentBufferMs, starvedFrames: 0);
        var update = ObserveWindow(
            tuner,
            CurrentBufferMs,
            starvedFrames: 0,
            minQueueMs: 95,
            averageQueueMs: 100);

        Assert.False(update.Changed);
        Assert.Equal(CurrentBufferMs, update.BufferMs);
    }
}
