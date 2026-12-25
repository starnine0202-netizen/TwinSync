using System;
using NAudio.Wave;
using Xunit;

namespace TwinSync.Tests;

public sealed class AudioEngineTests
{
    private static readonly WaveFormat Format = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);

    [Fact]
    public void GapDetector_DoesNotCountSilenceShorterThanMinimum()
    {
        var detector = new AudioGapDetector(Format);

        detector.Analyze(CreateFloatAudio(0f, 4_800), 0, 4_800 * Format.BlockAlign); // 100 ms
        var snapshot = detector.Analyze(CreateFloatAudio(0f, 4_800), 0, 4_800 * Format.BlockAlign);

        Assert.True(snapshot.IsSilent);
        Assert.False(snapshot.GapDetected);
        Assert.Equal(200, snapshot.CurrentGapMs);
        Assert.Equal(0, snapshot.DetectedGapCount);
    }

    [Fact]
    public void GapDetector_CountsGapWhenMinimumDurationIsReached()
    {
        var detector = new AudioGapDetector(Format);

        var snapshot = detector.Analyze(CreateFloatAudio(0f, 12_000), 0, 12_000 * Format.BlockAlign); // 250 ms

        Assert.True(snapshot.IsSilent);
        Assert.True(snapshot.GapDetected);
        Assert.Equal(250, snapshot.CurrentGapMs);
        Assert.Equal(1, snapshot.DetectedGapCount);
        Assert.Equal(-120, snapshot.RmsDbFs);
    }

    [Fact]
    public void GapDetector_StoresCompletedGapDurationWhenSignalReturns()
    {
        var detector = new AudioGapDetector(Format);
        detector.Analyze(CreateFloatAudio(0f, 19_200), 0, 19_200 * Format.BlockAlign); // 400 ms

        var snapshot = detector.Analyze(CreateFloatAudio(0.1f, 960), 0, 960 * Format.BlockAlign); // signal resumes

        Assert.False(snapshot.IsSilent);
        Assert.Equal(400, snapshot.LastGapMs);
        Assert.Equal(1, snapshot.DetectedGapCount);
        Assert.InRange(snapshot.RmsDbFs, -20.1, -19.9);
    }

    [Fact]
    public void GapDetector_UsesConfiguredDbFsThreshold()
    {
        var detector = new AudioGapDetector(Format) { ThresholdDbFs = -50 };

        var aboveThreshold = detector.Analyze(CreateFloatAudio(0.01f, 4_800), 0, 4_800 * Format.BlockAlign);
        Assert.False(aboveThreshold.IsSilent); // about -40 dBFS

        var belowThreshold = detector.Analyze(CreateFloatAudio(0.001f, 4_800), 0, 4_800 * Format.BlockAlign);
        Assert.True(belowThreshold.IsSilent); // about -60 dBFS
    }

    [Fact]
    public void QueueTrim_DropsOldestBacklogToConfiguredDelayAndBufferTarget()
    {
        var provider = new FloatQueueProvider(Format, capacitySeconds: 4)
        {
            DelayMs = 0,
            BufferMs = 100,
            QueueTrimEnabled = true
        };

        byte[] audio = CreateFloatAudio(0.05f, 24_000); // 500 ms
        provider.Write(audio, 0, audio.Length);

        Assert.Equal(100, provider.QueuedMilliseconds);
        Assert.Equal(100, provider.QueueTargetMilliseconds);
        Assert.Equal(500, provider.PeakQueueMilliseconds);
        Assert.Equal(400, provider.QueueTrimmedMilliseconds);
        Assert.Equal(1, provider.QueueTrimEvents);
    }

    [Fact]
    public void QueueTrim_DoesNotRunBelowHighWaterMark()
    {
        var provider = new FloatQueueProvider(Format, capacitySeconds: 4)
        {
            BufferMs = 100,
            QueueTrimEnabled = true
        };

        byte[] audio = CreateFloatAudio(0.05f, 16_800); // 350 ms = target 100 + 250 ms allowance
        provider.Write(audio, 0, audio.Length);

        Assert.Equal(350, provider.QueuedMilliseconds);
        Assert.Equal(0, provider.QueueTrimmedMilliseconds);
        Assert.Equal(0, provider.QueueTrimEvents);
    }

    [Fact]
    public void QueueTrim_CanBeDisabledWithoutLosingQueuedSamples()
    {
        var provider = new FloatQueueProvider(Format, capacitySeconds: 4)
        {
            BufferMs = 100,
            QueueTrimEnabled = false
        };

        byte[] audio = CreateFloatAudio(0.05f, 24_000); // 500 ms
        provider.Write(audio, 0, audio.Length);

        Assert.Equal(500, provider.QueuedMilliseconds);
        Assert.Equal(0, provider.QueueTrimmedMilliseconds);
        Assert.Equal(0, provider.QueueTrimEvents);
    }

    private static byte[] CreateFloatAudio(float sample, int frames)
    {
        var bytes = new byte[frames * Format.BlockAlign];
        for (int i = 0; i < frames * Format.Channels; i++)
            BitConverter.TryWriteBytes(bytes.AsSpan(i * sizeof(float), sizeof(float)), sample);
        return bytes;
    }
}
