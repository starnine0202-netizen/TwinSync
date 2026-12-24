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
/// Conservative per-output queue controller. It adjusts only the runtime
/// buffer target; the saved manual buffer base and Delay stay untouched.
/// </summary>
internal sealed class QueueAutoTuner
{
    private const int SamplesPerWindow = 8; // 8 x 250 ms = 2 seconds
    private const int WarmupWindows = 2;
    private long inputFrames;
    private long requestedFrames;
    private long starvedFrames;
    private int samples;
    private int warmupRemaining = WarmupWindows;
    private int healthyWindows;
    private int cooldownWindows;
    private string status = "warming up";

    public void Reset()
    {
        inputFrames = 0;
        requestedFrames = 0;
        starvedFrames = 0;
        samples = 0;
        warmupRemaining = WarmupWindows;
        healthyWindows = 0;
        cooldownWindows = 0;
        status = "warming up";
    }

    public QueueAutoUpdate Observe(QueueWindowMetrics metrics, int currentBufferMs, int sampleRate)
    {
        inputFrames += metrics.InputFrames;
        requestedFrames += metrics.RequestedFrames;
        starvedFrames += metrics.StarvedFrames;
        samples++;

        if (samples < SamplesPerWindow)
            return new QueueAutoUpdate(false, currentBufferMs, status);

        long windowInput = inputFrames;
        long windowRequested = requestedFrames;
        long windowStarved = starvedFrames;
        bool hasPrimed = metrics.HasPrimed;

        inputFrames = 0;
        requestedFrames = 0;
        starvedFrames = 0;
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
            status = $"checking stability · {currentBufferMs} ms";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        double starvationRatio = (double)windowStarved / windowRequested;

        if (starvationRatio >= 0.002)
        {
            healthyWindows = 0;
            int next = Math.Clamp(currentBufferMs + 10, 20, 500);
            if (next != currentBufferMs)
            {
                cooldownWindows = 1;
                status = $"raised buffer · {starvationRatio:P2} starved frames";
                return new QueueAutoUpdate(true, next, status);
            }

            status = "at 500 ms limit · check endpoint stability";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        if (starvationRatio <= 0.0001)
        {
            healthyWindows++;
            if (healthyWindows >= 3 && currentBufferMs > 20)
            {
                int next = Math.Max(20, currentBufferMs - 5);
                healthyWindows = 0;
                cooldownWindows = 1;
                status = "lowered buffer after stable windows";
                return new QueueAutoUpdate(true, next, status);
            }

            status = $"stable · {starvationRatio:P3} starved frames";
            return new QueueAutoUpdate(false, currentBufferMs, status);
        }

        healthyWindows = 0;
        status = $"holding · {starvationRatio:P2} starved frames";
        return new QueueAutoUpdate(false, currentBufferMs, status);
    }
}
