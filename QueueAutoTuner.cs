using System;

namespace TwinSync;

internal readonly record struct QueueWindowMetrics(
    long InputFrames,
    long RequestedFrames,
    long StarvedFrames,
    bool HasPrimed,
    long QueueFramesTotal,
    long QueueSamples,
    long QueueMinFrames,
    long QueueMaxFrames,
    long EmptyQueueFrames = 0,
    long PreRollWaitFrames = 0,
    long InputOverflowFrames = 0);

internal readonly record struct QueueAutoUpdate(
    bool Changed,
    int BufferMs,
    string Status);

/// <summary>
/// Per-output queue controller. Uses measurements collected on each WASAPI
/// output callback and makes a decision every second.
/// </summary>
internal sealed class QueueAutoTuner
{
    private const int SamplesPerWindow = 4; // 4 x 250 ms monitor ticks = 1 second
    private const int WarmupWindows = 1;
    private const int StableWindowsRequired = 2;

    private long inputFrames;
    private long requestedFrames;
    private long emptyFrames;
    private long preRollWaitFrames;
    private long inputOverflowFrames;
    private long queueFramesTotal;
    private long queueSamples;
    private long queueMinFrames = long.MaxValue;
    private long queueMaxFrames;
    private int monitorSamples;
    private int warmupRemaining = WarmupWindows;
    private int healthyWindows;
    private int cooldownWindows;
    private string status = "warming up";

    public void Reset()
    {
        inputFrames = 0;
        requestedFrames = 0;
        emptyFrames = 0;
        preRollWaitFrames = 0;
        inputOverflowFrames = 0;
        queueFramesTotal = 0;
        queueSamples = 0;
        queueMinFrames = long.MaxValue;
        queueMaxFrames = 0;
        monitorSamples = 0;
        warmupRemaining = WarmupWindows;
        healthyWindows = 0;
        cooldownWindows = 0;
        status = "warming up";
    }

    public QueueAutoUpdate Observe(
        QueueWindowMetrics metrics,
        int currentBufferMs,
        int delayMs,
        int sampleRate)
    {
        inputFrames += metrics.InputFrames;
        requestedFrames += metrics.RequestedFrames;
        emptyFrames += metrics.EmptyQueueFrames;
        preRollWaitFrames += metrics.PreRollWaitFrames;
        inputOverflowFrames += metrics.InputOverflowFrames;
        queueFramesTotal += metrics.QueueFramesTotal;
        queueSamples += metrics.QueueSamples;

        if (metrics.QueueSamples > 0)
        {
            queueMinFrames = Math.Min(queueMinFrames, metrics.QueueMinFrames);
            queueMaxFrames = Math.Max(queueMaxFrames, metrics.QueueMaxFrames);
        }

        monitorSamples++;
        if (monitorSamples < SamplesPerWindow)
            return new QueueAutoUpdate(false, currentBufferMs, status);

        long windowInput = inputFrames;
        long windowRequested = requestedFrames;
        long windowEmpty = emptyFrames;
        long windowPreRollWait = preRollWaitFrames;
        long windowOverflow = inputOverflowFrames;
        long windowSilence = windowEmpty + windowPreRollWait;
        long measuredSamples = queueSamples;
        long measuredTotal = queueFramesTotal;
        long measuredMin = queueMinFrames;
        long measuredMax = queueMaxFrames;
        bool hasPrimed = metrics.HasPrimed;

        inputFrames = 0;
        requestedFrames = 0;
        emptyFrames = 0;
        preRollWaitFrames = 0;
        inputOverflowFrames = 0;
        queueFramesTotal = 0;
        queueSamples = 0;
        queueMinFrames = long.MaxValue;
        queueMaxFrames = 0;
        monitorSamples = 0;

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

        if (measuredSamples < 4)
        {
            healthyWindows = 0;
            status = "waiting for precise queue measurements";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        int averageQueue = (int)Math.Round((double)measuredTotal / measuredSamples * 1000.0 / sampleRate);
        int minimumQueue = (int)Math.Round((double)measuredMin * 1000.0 / sampleRate);
        int peakQueue = (int)Math.Round((double)measuredMax * 1000.0 / sampleRate);

        if (warmupRemaining > 0)
        {
            warmupRemaining--;
            status = $"warming up · {warmupRemaining} window(s) left";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        if (cooldownWindows > 0)
        {
            cooldownWindows--;
            healthyWindows = 0;
            status = $"checking recovery · Q {averageQueue} ms · buffer {currentBufferMs} ms";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        double emptyRatio = (double)windowSilence / windowRequested;
        int targetQueue = delayMs + currentBufferMs;
        int reserveTolerance = Math.Max(10, currentBufferMs / 3);
        int queueSpread = peakQueue - minimumQueue;

        // A genuine empty queue is the strongest signal. Scale the response
        // to the measured silence duration instead of adding a fixed 15 ms.
        // This makes recovery faster after a substantial underrun while keeping
        // small transient dips conservative.
        if (windowSilence > 0 || minimumQueue < targetQueue - reserveTolerance)
        {
            healthyWindows = 0;
            int step;
            if (windowEmpty > 0)
            {
                double gapMilliseconds = windowEmpty * 1000.0 / sampleRate;
                step = Math.Clamp((int)Math.Ceiling(gapMilliseconds * 1.25), 15, 75);
            }
            else if (windowPreRollWait > 0)
            {
                double waitMilliseconds = windowPreRollWait * 1000.0 / sampleRate;
                step = Math.Clamp((int)Math.Ceiling(waitMilliseconds * 0.75), 5, 25);
            }
            else
            {
                step = 10;
            }

            int next = Math.Clamp(currentBufferMs + step, 20, 500);
            if (next != currentBufferMs)
            {
                cooldownWindows = 1;
                string recovery = windowEmpty > 0
                    ? $"empty queue {windowEmpty * 1000.0 / sampleRate:F1} ms"
                    : windowPreRollWait > 0
                        ? $"pre-roll wait {windowPreRollWait * 1000.0 / sampleRate:F1} ms"
                        : "queue reserve low";
                string overflow = windowOverflow > 0 ? $" · input overflow {windowOverflow} frames" : "";
                status = $"increased +{next - currentBufferMs} ms · {recovery}{overflow} · Q avg/min {averageQueue}/{minimumQueue} ms";
                return new QueueAutoUpdate(true, next, status);
            }

            string ceilingReason = windowEmpty > 0
                ? $"empty queue {windowEmpty * 1000.0 / sampleRate:F1} ms"
                : windowPreRollWait > 0
                    ? $"pre-roll wait {windowPreRollWait * 1000.0 / sampleRate:F1} ms"
                    : "queue reserve low";
            status = $"500 ms ceiling · {ceilingReason} · check source/endpoint";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        int highQueueTolerance = Math.Max(50, currentBufferMs / 2);
        if (averageQueue > targetQueue + highQueueTolerance)
        {
            healthyWindows = 0;
            status = $"queue above target · avg {averageQueue} / target {targetQueue} ms";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        if (windowOverflow > 0)
        {
            healthyWindows = 0;
            status = $"input overflow {windowOverflow} frames · checking queue pressure";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        // Allow normal WASAPI period jitter while rejecting unstable queues.
        int stableSpreadLimit = Math.Max(90, currentBufferMs * 2);
        bool stableWindow =
            emptyRatio <= 0.00001 &&
            minimumQueue >= targetQueue - reserveTolerance &&
            queueSpread <= stableSpreadLimit &&
            averageQueue <= targetQueue + highQueueTolerance;

        if (stableWindow)
        {
            healthyWindows++;
            if (healthyWindows >= StableWindowsRequired && currentBufferMs > 20)
            {
                int next = Math.Max(20, currentBufferMs - 3);
                healthyWindows = 0;
                status = $"reduced -3 ms · Q avg/min/peak {averageQueue}/{minimumQueue}/{peakQueue} ms";
                return new QueueAutoUpdate(true, next, status);
            }

            status = $"stable {healthyWindows}/{StableWindowsRequired} · Q avg/min/peak {averageQueue}/{minimumQueue}/{peakQueue} ms";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        healthyWindows = 0;
        status = $"holding · Q avg/min/peak {averageQueue}/{minimumQueue}/{peakQueue} ms · spread {queueSpread} ms";
        return new QueueAutoUpdate(false, currentBufferMs, status);
    }
}
