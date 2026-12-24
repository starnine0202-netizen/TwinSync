using System;
using System.Diagnostics;
using System.Threading;

namespace TwinSync.ExperimentalAudioEngine;

/// <summary>
/// A monotonic software timeline advanced only by captured audio frames.
/// It is not a measurement of a physical endpoint's acoustic presentation time.
/// </summary>
internal sealed class MasterAudioClock
{
    private readonly int sampleRate;
    private readonly long timestampFrequency;
    private long capturedFrames;
    private long startedAt;
    private int started;

    public MasterAudioClock(int sampleRate)
        : this(sampleRate, Stopwatch.Frequency)
    {
    }

    internal MasterAudioClock(int sampleRate, long timestampFrequency)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (timestampFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(timestampFrequency));
        this.sampleRate = sampleRate;
        this.timestampFrequency = timestampFrequency;
    }

    public int SampleRate => sampleRate;
    public long CapturedFrames => Interlocked.Read(ref capturedFrames);
    public bool IsStarted => Volatile.Read(ref started) != 0;

    public void Start(long timestamp)
    {
        Interlocked.Exchange(ref capturedFrames, 0);
        Interlocked.Exchange(ref startedAt, timestamp);
        Volatile.Write(ref started, 1);
    }

    /// <summary>Returns the first master-frame index represented by this capture packet.</summary>
    public long AppendCapturedFrames(int frameCount)
    {
        if (frameCount < 0) throw new ArgumentOutOfRangeException(nameof(frameCount));
        if (!IsStarted) throw new InvalidOperationException("The master clock has not been started.");
        return Interlocked.Add(ref capturedFrames, frameCount) - frameCount;
    }

    public long GetTimestampForFrame(long framePosition)
    {
        if (framePosition < 0) throw new ArgumentOutOfRangeException(nameof(framePosition));
        if (!IsStarted) throw new InvalidOperationException("The master clock has not been started.");
        long start = Interlocked.Read(ref startedAt);
        double ticks = (double)framePosition * timestampFrequency / sampleRate;
        return checked(start + (long)Math.Round(ticks));
    }

    public double GetElapsedMilliseconds(long framePosition)
    {
        long timestamp = GetTimestampForFrame(framePosition);
        return (timestamp - Interlocked.Read(ref startedAt)) * 1000.0 / timestampFrequency;
    }
}
