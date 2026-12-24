using System;

namespace TwinSync.ExperimentalAudioEngine;

internal readonly record struct DriftEstimate(
    bool IsValid,
    double DriftPpm,
    double Confidence,
    double WindowMilliseconds,
    string Status);

/// <summary>
/// Estimates an output frame-consumption clock rate against monotonic elapsed time.
/// Input frame counts must come from the output render-consumption path, not queue occupancy.
/// </summary>
internal sealed class ClockDriftEstimator
{
    private readonly int sampleRate;
    private readonly long timestampFrequency;
    private readonly double minimumWindowSeconds;
    private readonly double maximumPpm;
    private readonly double filterAlpha;
    private long accumulatedFrames;
    private long accumulatedTicks;
    private double filteredPpm;
    private bool initialized;

    public ClockDriftEstimator(
        int sampleRate,
        long timestampFrequency,
        double minimumWindowSeconds = 1.0,
        double maximumPpm = 5000,
        double filterAlpha = 0.2)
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

    public DriftEstimate Observe(long renderedFrames, long elapsedTicks)
    {
        if (renderedFrames < 0) return Invalid("invalid frame counter");
        if (elapsedTicks <= 0) return Invalid("invalid time interval");

        accumulatedFrames = checked(accumulatedFrames + renderedFrames);
        accumulatedTicks = checked(accumulatedTicks + elapsedTicks);
        double windowSeconds = (double)accumulatedTicks / timestampFrequency;
        if (windowSeconds < minimumWindowSeconds)
            return new(false, 0, 0, windowSeconds * 1000, "collecting measurements");

        double expectedFrames = windowSeconds * sampleRate;
        if (expectedFrames <= 0 || accumulatedFrames == 0)
        {
            ResetWindow();
            return Invalid("insufficient rendered frames");
        }

        double rawPpm = ((accumulatedFrames / expectedFrames) - 1.0) * 1_000_000.0;
        double windowMs = windowSeconds * 1000.0;
        ResetWindow();

        if (double.IsNaN(rawPpm) || double.IsInfinity(rawPpm) || Math.Abs(rawPpm) > maximumPpm)
            return Invalid("measurement outside plausibility bounds");

        filteredPpm = initialized
            ? filteredPpm + filterAlpha * (rawPpm - filteredPpm)
            : rawPpm;
        initialized = true;

        // Confidence reflects elapsed observation time and a valid, plausible measurement.
        double confidence = Math.Clamp(windowSeconds / Math.Max(2.0, minimumWindowSeconds * 4.0), 0.25, 1.0);
        return new(true, filteredPpm, confidence, windowMs, "measured");
    }

    public void Reset()
    {
        ResetWindow();
        filteredPpm = 0;
        initialized = false;
    }

    private void ResetWindow()
    {
        accumulatedFrames = 0;
        accumulatedTicks = 0;
    }

    private static DriftEstimate Invalid(string status) => new(false, 0, 0, 0, status);
}
