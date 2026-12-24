using System;

namespace TwinSync.ExperimentalAudioEngine;

internal readonly record struct EndpointClockSample(
    bool IsValid,
    long PositionBytes,
    long PositionFrames,
    long TimestampTicks,
    DriftEstimate Drift,
    string Status);

/// <summary>
/// Monitors the WASAPI output position returned by IWavePosition.GetPosition.
/// Position is expressed in the output device's own wave format; this is endpoint
/// clock telemetry, not a measurement of acoustic presentation at the speaker.
/// </summary>
internal sealed class EndpointClockMonitor
{
    private readonly int sampleRate;
    private readonly int blockAlign;
    private readonly ClockDriftEstimator estimator;
    private bool hasPrevious;
    private long previousFrames;
    private long previousTimestamp;

    public EndpointClockMonitor(
        int sampleRate,
        int blockAlign,
        long timestampFrequency,
        double minimumWindowSeconds = 1.0,
        double maximumPpm = 5_000,
        double filterAlpha = 0.2)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (blockAlign <= 0) throw new ArgumentOutOfRangeException(nameof(blockAlign));
        if (timestampFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(timestampFrequency));

        this.sampleRate = sampleRate;
        this.blockAlign = blockAlign;
        estimator = new ClockDriftEstimator(
            sampleRate, timestampFrequency, minimumWindowSeconds, maximumPpm, filterAlpha);
    }

    public EndpointClockSample Observe(long positionBytes, long timestampTicks)
    {
        if (positionBytes < 0 || timestampTicks <= 0)
            return ResetWithStatus(positionBytes, timestampTicks, "invalid endpoint clock sample");

        long positionFrames = positionBytes / blockAlign;
        if (!hasPrevious)
        {
            SetBaseline(positionFrames, timestampTicks);
            return InvalidSample(positionBytes, positionFrames, timestampTicks, "establishing endpoint clock baseline");
        }

        long elapsedTicks = timestampTicks - previousTimestamp;
        long elapsedFrames = positionFrames - previousFrames;
        if (elapsedTicks <= 0 || elapsedFrames < 0)
        {
            estimator.Reset();
            SetBaseline(positionFrames, timestampTicks);
            return InvalidSample(positionBytes, positionFrames, timestampTicks, "endpoint position or timestamp reset");
        }

        previousFrames = positionFrames;
        previousTimestamp = timestampTicks;

        DriftEstimate drift = estimator.Observe(elapsedFrames, elapsedTicks);
        string status = drift.IsValid ? "endpoint clock measured" : drift.Status;
        return new EndpointClockSample(
            drift.IsValid, positionBytes, positionFrames, timestampTicks, drift, status);
    }

    public void Reset()
    {
        hasPrevious = false;
        previousFrames = 0;
        previousTimestamp = 0;
        estimator.Reset();
    }

    private EndpointClockSample ResetWithStatus(long bytes, long ticks, string status)
    {
        Reset();
        return InvalidSample(bytes, 0, ticks, status);
    }

    private void SetBaseline(long frames, long timestampTicks)
    {
        previousFrames = frames;
        previousTimestamp = timestampTicks;
        hasPrevious = true;
    }

    private static EndpointClockSample InvalidSample(long bytes, long frames, long ticks, string status) =>
        new(false, bytes, frames, ticks, new DriftEstimate(false, 0, 0, 0, status), status);
}
