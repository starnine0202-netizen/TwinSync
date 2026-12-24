using System;
using System.Collections.Generic;

namespace TwinSync.ExperimentalAudioEngine;

internal readonly record struct MasterFramePosition(
    string DeviceId,
    long MasterFrame,
    long TimestampTicks);

internal readonly record struct MasterFrameSkew(
    bool IsComparable,
    int OutputCount,
    long MinimumMasterFrame,
    long MaximumMasterFrame,
    long SpreadFrames,
    double SpreadMilliseconds,
    double TimestampSpreadMilliseconds,
    double SampleAgeMilliseconds,
    string Status);

/// <summary>
/// Compares per-output source-master-frame read positions only when their
/// render callback timestamps are sufficiently close to be a fair snapshot.
/// This is digital pipeline telemetry, not speaker presentation timing.
/// </summary>
internal static class MasterFrameSkewCalculator
{
    public static MasterFrameSkew Compare(
        IReadOnlyCollection<MasterFramePosition> positions,
        int sampleRate,
        long timestampFrequency,
        double maximumTimestampSpreadMilliseconds = 50,
        long comparisonTimestampTicks = 0,
        double maximumSampleAgeMilliseconds = 250)
    {
        if (sampleRate <= 0)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (timestampFrequency <= 0)
            throw new ArgumentOutOfRangeException(nameof(timestampFrequency));
        if (maximumTimestampSpreadMilliseconds <= 0 ||
            double.IsNaN(maximumTimestampSpreadMilliseconds) ||
            double.IsInfinity(maximumTimestampSpreadMilliseconds))
            throw new ArgumentOutOfRangeException(nameof(maximumTimestampSpreadMilliseconds));
        if (maximumSampleAgeMilliseconds <= 0 ||
            double.IsNaN(maximumSampleAgeMilliseconds) ||
            double.IsInfinity(maximumSampleAgeMilliseconds))
            throw new ArgumentOutOfRangeException(nameof(maximumSampleAgeMilliseconds));

        long minFrame = long.MaxValue;
        long maxFrame = long.MinValue;
        long minTimestamp = long.MaxValue;
        long maxTimestamp = long.MinValue;
        int count = 0;

        foreach (var position in positions)
        {
            if (position.MasterFrame < 0 || position.TimestampTicks <= 0)
                continue;

            minFrame = Math.Min(minFrame, position.MasterFrame);
            maxFrame = Math.Max(maxFrame, position.MasterFrame);
            minTimestamp = Math.Min(minTimestamp, position.TimestampTicks);
            maxTimestamp = Math.Max(maxTimestamp, position.TimestampTicks);
            count++;
        }

        if (count < 2)
            return new(false, count, 0, 0, 0, 0, 0, 0, "at least two valid output positions are required");

        long spreadFrames = maxFrame - minFrame;
        long timestampSpreadTicks = maxTimestamp - minTimestamp;
        double timestampSpreadMs = timestampSpreadTicks * 1000.0 / timestampFrequency;
        double spreadMs = spreadFrames * 1000.0 / sampleRate;
        long comparisonTicks = comparisonTimestampTicks > 0 ? comparisonTimestampTicks : maxTimestamp;
        double sampleAgeMs = Math.Max(0, comparisonTicks - minTimestamp) * 1000.0 / timestampFrequency;
        bool timeAligned = timestampSpreadMs <= maximumTimestampSpreadMilliseconds;
        bool fresh = sampleAgeMs <= maximumSampleAgeMilliseconds;
        bool comparable = timeAligned && fresh;
        string status = !timeAligned
            ? "render snapshots are too far apart in time"
            : !fresh
                ? "render snapshots are stale"
                : "comparable render snapshots";

        return new(
            comparable,
            count,
            minFrame,
            maxFrame,
            spreadFrames,
            spreadMs,
            timestampSpreadMs,
            sampleAgeMs,
            status);
    }
}
