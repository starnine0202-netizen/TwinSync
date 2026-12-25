using System;

namespace TwinSync.ExperimentalAudioEngine;

/// <summary>
/// Estimates the capture frame clock against monotonic packet-delivery timestamps.
/// The timestamp is callback delivery time, not a physical ADC timestamp.
/// </summary>
internal sealed class CaptureClockMonitor
{
    private readonly int sampleRate;
    private readonly long timestampFrequency;
    private readonly double minimumWindowSeconds;
    private readonly double maximumPpm;
    private readonly double filterAlpha;
    private bool hasBaseline;
    private long baselineFrame;
    private long baselineTimestamp;
    private double filteredPpm;
    private bool initialized;

    public CaptureClockMonitor(
        int sampleRate,
        long timestampFrequency,
        double minimumWindowSeconds = 2.0,
        double maximumPpm = 2_000,
        double filterAlpha = 0.1)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (timestampFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(timestampFrequency));
        if (minimumWindowSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(minimumWindowSeconds));
        if (maximumPpm <= 0 || double.IsNaN(maximumPpm)) throw new ArgumentOutOfRangeException(nameof(maximumPpm));
        if (filterAlpha <= 0 || filterAlpha > 1 || double.IsNaN(filterAlpha)) throw new ArgumentOutOfRangeException(nameof(filterAlpha));

        this.sampleRate = sampleRate;
        this.timestampFrequency = timestampFrequency;
        this.minimumWindowSeconds = minimumWindowSeconds;
        this.maximumPpm = maximumPpm;
        this.filterAlpha = filterAlpha;
    }

    public DriftEstimate Observe(long firstFrame, long timestampTicks)
    {
        if (firstFrame < 0 || timestampTicks <= 0)
            return ResetWithStatus("invalid capture clock sample");

        if (!hasBaseline)
        {
            SetBaseline(firstFrame, timestampTicks);
            return new(false, 0, 0, 0, "establishing capture clock baseline");
        }

        long elapsedFrames = firstFrame - baselineFrame;
        long elapsedTicks = timestampTicks - baselineTimestamp;
        if (elapsedFrames <= 0 || elapsedTicks <= 0)
        {
            SetBaseline(firstFrame, timestampTicks);
            return new(false, 0, 0, 0, "capture frame or timestamp reset");
        }

        double elapsedSeconds = (double)elapsedTicks / timestampFrequency;
        if (elapsedSeconds < minimumWindowSeconds)
            return new(false, 0, 0, elapsedSeconds * 1000.0, "collecting capture measurements");

        double expectedFrames = elapsedSeconds * sampleRate;
        double rawPpm = (elapsedFrames / expectedFrames - 1.0) * 1_000_000.0;
        SetBaseline(firstFrame, timestampTicks);

        if (double.IsNaN(rawPpm) || double.IsInfinity(rawPpm) || Math.Abs(rawPpm) > maximumPpm)
            return new(false, 0, 0, elapsedSeconds * 1000.0, "capture measurement outside plausibility bounds");

        filteredPpm = initialized
            ? filteredPpm + filterAlpha * (rawPpm - filteredPpm)
            : rawPpm;
        initialized = true;

        double confidence = Math.Clamp(
            elapsedSeconds / Math.Max(4.0, minimumWindowSeconds * 4.0), 0.25, 1.0);
        return new(true, filteredPpm, confidence, elapsedSeconds * 1000.0, "capture clock measured");
    }

    public void Reset()
    {
        hasBaseline = false;
        baselineFrame = 0;
        baselineTimestamp = 0;
        filteredPpm = 0;
        initialized = false;
    }

    private void SetBaseline(long frame, long timestampTicks)
    {
        baselineFrame = frame;
        baselineTimestamp = timestampTicks;
        hasBaseline = true;
    }

    private DriftEstimate ResetWithStatus(string status)
    {
        Reset();
        return new(false, 0, 0, 0, status);
    }
}
