using System;
using NAudio.Wave;

namespace TwinSync;

internal readonly record struct AudioGapSnapshot(
    bool IsSilent,
    bool GapDetected,
    int CurrentGapMs,
    int LastGapMs,
    long DetectedGapCount,
    double RmsDbFs);

/// <summary>
/// Measures source silence using window RMS. A gap is counted once it lasts
/// at least MinimumGapMs; short natural pauses remain visible as quiet periods,
/// but are not counted as detected gaps.
/// </summary>
internal sealed class AudioGapDetector
{
    private readonly object gate = new();
    private readonly WaveFormat format;
    private long silentFrames;
    private bool isSilent;
    private bool gapCounted;
    private int lastGapMs;
    private long detectedGapCount;
    private double lastRmsDbFs = -120;

    public double ThresholdDbFs { get; set; } = -50;
    public int MinimumGapMs { get; set; } = 250;

    public AudioGapDetector(WaveFormat waveFormat)
    {
        if (waveFormat.Encoding != WaveFormatEncoding.IeeeFloat || waveFormat.BitsPerSample != 32)
            throw new NotSupportedException("Gap detection requires 32-bit IEEE float audio.");
        format = waveFormat;
    }

    public AudioGapSnapshot Analyze(byte[] data, int offset, int count)
    {
        int frames = count / format.BlockAlign;
        if (frames <= 0) return Snapshot;

        double sumSquares = 0;
        int sampleCount = frames * format.Channels;
        for (int frame = 0; frame < frames; frame++)
        {
            int frameOffset = offset + frame * format.BlockAlign;
            for (int channel = 0; channel < format.Channels; channel++)
            {
                float sample = BitConverter.ToSingle(data, frameOffset + channel * 4);
                sumSquares += sample * sample;
            }
        }

        double rms = Math.Sqrt(sumSquares / Math.Max(1, sampleCount));
        double dbFs = rms <= 1e-9 ? -120 : 20 * Math.Log10(rms);

        lock (gate)
        {
            lastRmsDbFs = dbFs;
            bool belowThreshold = dbFs <= ThresholdDbFs;

            if (belowThreshold)
            {
                if (!isSilent)
                {
                    isSilent = true;
                    silentFrames = 0;
                    gapCounted = false;
                }

                silentFrames += frames;
                int currentMs = FramesToMilliseconds(silentFrames);
                if (!gapCounted && currentMs >= MinimumGapMs)
                {
                    detectedGapCount++;
                    gapCounted = true;
                }
            }
            else if (isSilent)
            {
                int completedMs = FramesToMilliseconds(silentFrames);
                if (gapCounted) lastGapMs = completedMs;
                silentFrames = 0;
                isSilent = false;
                gapCounted = false;
            }

            return CreateSnapshot();
        }
    }

    public AudioGapSnapshot Snapshot
    {
        get { lock (gate) return CreateSnapshot(); }
    }

    private AudioGapSnapshot CreateSnapshot()
    {
        int currentMs = isSilent ? FramesToMilliseconds(silentFrames) : 0;
        return new AudioGapSnapshot(
            isSilent,
            gapCounted,
            currentMs,
            lastGapMs,
            detectedGapCount,
            lastRmsDbFs);
    }

    private int FramesToMilliseconds(long frames) =>
        (int)Math.Min(int.MaxValue, frames * 1000L / format.SampleRate);
}
