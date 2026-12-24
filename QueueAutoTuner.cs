using System;

namespace TwinSync;

internal readonly record struct QueueWindowMetrics(
    long InputFrames,
    long RequestedFrames,
    long StarvedFrames,
    bool HasPrimed);

internal readonly record struct QueueAutoUpdate(
    bool Changed,
    int BufferMs,
    string Status);

/// <summary>
/// Per-output queue controller. It minimizes the effective software queue
/// in small steps while preserving the user's manual buffer base and delay.
/// </summary>
internal sealed class QueueAutoTuner
{
    private const int SamplesPerWindow = 8; // 8 x 250 ms = 2 seconds
    private const int WarmupWindows = 2;
    private long inputFrames;
    private long requestedFrames;
    private long emptyFrames;
    private long queueTotalMs;
    private int queueMinMs = int.MaxValue;
    private int queueMaxMs;
    private int samples;
    private int warmupRemaining = WarmupWindows;
    private int healthyWindows;
    private int cooldownWindows;
    private string status = "warming up";

    public void Reset()
    {
        inputFrames = 0;
        requestedFrames = 0;
        emptyFrames = 0;
        queueTotalMs = 0;
        queueMinMs = int.MaxValue;
        queueMaxMs = 0;
        samples = 0;
        warmupRemaining = WarmupWindows;
        healthyWindows = 0;
        cooldownWindows = 0;
        status = "warming up";
    }

    public QueueAutoUpdate Observe(
        QueueWindowMetrics metrics,
        int observedQueueMs,
        int currentBufferMs,
        int delayMs,
        int sampleRate)
    {
        inputFrames += metrics.InputFrames;
        requestedFrames += metrics.RequestedFrames;
        emptyFrames += metrics.StarvedFrames;
        queueTotalMs += Math.Max(0, observedQueueMs);
        queueMinMs = Math.Min(queueMinMs, Math.Max(0, observedQueueMs));
        queueMaxMs = Math.Max(queueMaxMs, Math.Max(0, observedQueueMs));
        samples++;

        if (samples < SamplesPerWindow)
            return new QueueAutoUpdate(false, currentBufferMs, status);

        long windowInput = inputFrames;
        long windowRequested = requestedFrames;
        long windowEmpty = emptyFrames;
        bool hasPrimed = metrics.HasPrimed;
        int averageQueue = (int)Math.Round((double)queueTotalMs / samples);
        int minimumQueue = queueMinMs == int.MaxValue ? 0 : queueMinMs;
        int peakQueue = queueMaxMs;

        inputFrames = 0;
        requestedFrames = 0;
        emptyFrames = 0;
        queueTotalMs = 0;
        queueMinMs = int.MaxValue;
        queueMaxMs = 0;
        samples = 0;

        if (warmupRemaining > 0)
        {
            warmupRemaining--;
            status = $"warming up · {warmupRemaining} window(s) left";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        if (windowInput < Math.Max(1, sampleRate / 2))
        {
            healthyWindows = 0;
            status = "waiting for source audio";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        if (!hasPrimed || windowRequested <= 0)
        {
            healthyWindows = 0;
            status = "waiting for queue to prime";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        if (cooldownWindows > 0)
        {
            cooldownWindows--;
            status = $"checking stability · Q {averageQueue} ms · buffer {currentBufferMs} ms";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        double emptyRatio = (double)windowEmpty / windowRequested;
        int targetQueue = delayMs + currentBufferMs;
        int reserveTolerance = Math.Max(10, currentBufferMs / 3);
        int queueSpread = peakQueue - minimumQueue;

        // A truly empty queue or a measured drop below the configured reserve
        // is a safety signal: add headroom before considering reductions.
        if (emptyRatio >= 0.0001 || minimumQueue < targetQueue - reserveTolerance)
        {
            healthyWindows = 0;
            int next = Math.Clamp(currentBufferMs + 10, 20, 500);
            if (next != currentBufferMs)
            {
                cooldownWindows = 1;
                status = $"increased · Q avg/min {averageQueue}/{minimumQueue} ms · empty {emptyRatio:P3}";
                return new QueueAutoUpdate(true, next, status);
            }

            status = $"500 ms ceiling · Q {averageQueue} ms · check endpoint";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        // A queue that is persistently above target is not a reason to lower
        // the safety reserve; hold and let drift correction settle first.
        int highQueueTolerance = Math.Max(50, currentBufferMs / 2);
        if (averageQueue > targetQueue + highQueueTolerance)
        {
            healthyWindows = 0;
            status = $"queue above target · avg {averageQueue} / target {targetQueue} ms";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        int stableSpreadLimit = Math.Max(50, currentBufferMs);
        bool stableWindow =
            emptyRatio <= 0.00001 &&
            minimumQueue >= targetQueue - reserveTolerance &&
            queueSpread <= stableSpreadLimit &&
            averageQueue <= targetQueue + highQueueTolerance;

        if (stableWindow)
        {
            healthyWindows++;
            if (healthyWindows >= 3 && currentBufferMs > 20)
            {
                int next = Math.Max(20, currentBufferMs - 5);
                healthyWindows = 0;
                cooldownWindows = 1;
                status = $"reduced · Q avg/min/peak {averageQueue}/{minimumQueue}/{peakQueue} ms";
                return new QueueAutoUpdate(true, next, status);
            }

            status = $"stable {healthyWindows}/3 · Q avg/min/peak {averageQueue}/{minimumQueue}/{peakQueue} ms";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        healthyWindows = 0;
        status = $"holding · Q avg/min/peak {averageQueue}/{minimumQueue}/{peakQueue} ms · spread {queueSpread} ms";
        return new QueueAutoUpdate(false, currentBufferMs, status);
    }
}
