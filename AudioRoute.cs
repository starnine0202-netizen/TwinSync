using System;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace TwinSync;

internal sealed class AudioRoute : IDisposable
{
    private readonly FloatQueueProvider provider;
    private readonly WasapiOut output;
    private bool disposed;

    public string DeviceId { get; }
    public string DeviceName { get; }
    public event Action<string>? Faulted;

    public AudioRoute(MMDevice device, WaveFormat sourceFormat)
    {
        if (sourceFormat.Encoding != WaveFormatEncoding.IeeeFloat || sourceFormat.BitsPerSample != 32)
            throw new NotSupportedException("TwinSync currently requires 32-bit IEEE float loopback audio.");

        DeviceId = device.ID;
        DeviceName = device.FriendlyName;
        provider = new FloatQueueProvider(sourceFormat, 4);
        output = new WasapiOut(device, AudioClientShareMode.Shared, true, 60);
        output.PlaybackStopped += Output_PlaybackStopped;
        output.Init(provider);
    }

    private void Output_PlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null) Faulted?.Invoke(DeviceName + ": " + e.Exception.Message);
    }

    public int VolumePercent { get => provider.VolumePercent; set => provider.VolumePercent = Math.Clamp(value, 0, 100); }
    public int DelayMs { get => provider.DelayMs; set => provider.DelayMs = Math.Clamp(value, 0, 1500); }
    public int BufferMs { get => provider.BufferMs; set => provider.BufferMs = Math.Clamp(value, 20, 500); }
    public bool DriftCorrection { get => provider.DriftCorrection; set => provider.DriftCorrection = value; }
    public bool QueueTrimEnabled { get => provider.QueueTrimEnabled; set => provider.QueueTrimEnabled = value; }
    public int QueuedMilliseconds => provider.QueuedMilliseconds;
    public int QueueTargetMilliseconds => provider.QueueTargetMilliseconds;
    public int PeakQueueMilliseconds => provider.PeakQueueMilliseconds;
    public int QueueTrimmedMilliseconds => provider.QueueTrimmedMilliseconds;
    public int QueueTrimEvents => provider.QueueTrimEvents;
    public void Start() => output.Play();
    public void Write(byte[] data, int count) { if (!disposed) provider.Write(data, 0, count); }
    public void PlayTestTone() => provider.WriteTestTone(660, 0.35f, 200);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { output.Stop(); } catch { }
        output.PlaybackStopped -= Output_PlaybackStopped;
        output.Dispose();
    }
}

internal sealed class FloatQueueProvider : IWaveProvider
{
    private readonly object gate = new();
    private readonly WaveFormat format;
    private readonly int channels;
    private readonly int sampleRate;
    private readonly float[] ring;
    private readonly int capacityFrames;
    private int readFrame, writeFrame, queuedFrames;
    private double fractionalRead;
    private long totalTrimmedFrames;
    private long peakQueuedFrames;
    private int trimEvents;
    private int volumePercent = 100, delayMs, bufferMs = 100, driftCorrection = 1, queueTrimEnabled = 1;

    public WaveFormat WaveFormat => format;
    public int VolumePercent { get => Volatile.Read(ref volumePercent); set => Volatile.Write(ref volumePercent, value); }
    public int DelayMs { get => Volatile.Read(ref delayMs); set => Volatile.Write(ref delayMs, value); }
    public int BufferMs { get => Volatile.Read(ref bufferMs); set => Volatile.Write(ref bufferMs, value); }
    public bool DriftCorrection { get => Volatile.Read(ref driftCorrection) != 0; set => Volatile.Write(ref driftCorrection, value ? 1 : 0); }
    public bool QueueTrimEnabled { get => Volatile.Read(ref queueTrimEnabled) != 0; set => Volatile.Write(ref queueTrimEnabled, value ? 1 : 0); }

    public int QueuedMilliseconds { get { lock (gate) return FramesToMilliseconds(queuedFrames); } }
    public int QueueTargetMilliseconds => DelayMs + BufferMs;
    public int PeakQueueMilliseconds { get { lock (gate) return FramesToMilliseconds(peakQueuedFrames); } }
    public int QueueTrimmedMilliseconds { get { lock (gate) return FramesToMilliseconds(totalTrimmedFrames); } }
    public int QueueTrimEvents { get { lock (gate) return trimEvents; } }

    public FloatQueueProvider(WaveFormat waveFormat, int capacitySeconds)
    {
        format = waveFormat;
        channels = waveFormat.Channels;
        sampleRate = waveFormat.SampleRate;
        capacityFrames = sampleRate * capacitySeconds;
        ring = new float[capacityFrames * channels];
    }

    public void Write(byte[] data, int offset, int count)
    {
        int frames = count / format.BlockAlign;
        lock (gate)
        {
            for (int f = 0; f < frames; f++)
            {
                if (queuedFrames >= capacityFrames) DropFrames(1);
                int target = writeFrame * channels;
                int source = offset + f * format.BlockAlign;
                for (int c = 0; c < channels; c++)
                    ring[target + c] = BitConverter.ToSingle(data, source + c * 4);
                writeFrame = (writeFrame + 1) % capacityFrames;
                queuedFrames++;
            }

            ObserveQueuePeak();
            TrimBacklogIfNeeded();
        }
    }

    public void WriteTestTone(double frequency, float amplitude, int durationMs)
    {
        int frames = sampleRate * durationMs / 1000;
        lock (gate)
        {
            for (int f = 0; f < frames; f++)
            {
                if (queuedFrames >= capacityFrames) DropFrames(1);
                float sample = (float)(Math.Sin(2.0 * Math.PI * frequency * f / sampleRate) * amplitude);
                int target = writeFrame * channels;
                for (int c = 0; c < channels; c++) ring[target + c] = sample;
                writeFrame = (writeFrame + 1) % capacityFrames;
                queuedFrames++;
            }
            ObserveQueuePeak();
            // The short diagnostic tone is intentionally not backlog-trimmed.
        }
    }

    public int Read(byte[] destination, int offset, int count)
    {
        Array.Clear(destination, offset, count);
        int framesRequested = count / format.BlockAlign;
        float gain = VolumePercent / 100f;

        lock (gate)
        {
            int targetFrames = GetTargetFrames();
            double ratio = 1.0;
            if (DriftCorrection)
            {
                int error = queuedFrames - targetFrames;
                ratio += Math.Clamp((double)error / sampleRate * 0.02, -0.004, 0.004);
            }

            for (int f = 0; f < framesRequested; f++)
            {
                if (queuedFrames <= targetFrames || queuedFrames == 0) continue;
                int nextFrame = queuedFrames > 1 ? (readFrame + 1) % capacityFrames : readFrame;
                int firstIndex = readFrame * channels;
                int secondIndex = nextFrame * channels;
                int byteIndex = offset + f * format.BlockAlign;

                for (int c = 0; c < channels; c++)
                {
                    float a = ring[firstIndex + c];
                    float b = ring[secondIndex + c];
                    float sample = (float)(a + (b - a) * fractionalRead) * gain;
                    BitConverter.TryWriteBytes(destination.AsSpan(byteIndex + c * 4, 4), sample);
                }

                fractionalRead += ratio;
                int consume = (int)fractionalRead;
                fractionalRead -= consume;
                if (consume > 0) DropFrames(Math.Min(consume, Math.Max(0, queuedFrames - targetFrames)));
            }
        }
        return count;
    }

    private int GetTargetFrames() =>
        Math.Clamp(QueueTargetMilliseconds * sampleRate / 1000, 0, capacityFrames - 4);

    private int FramesToMilliseconds(long frames) =>
        (int)Math.Min(int.MaxValue, frames * 1000L / sampleRate);

    private void ObserveQueuePeak() =>
        peakQueuedFrames = Math.Max(peakQueuedFrames, queuedFrames);

    private void TrimBacklogIfNeeded()
    {
        if (!QueueTrimEnabled) return;

        int targetFrames = GetTargetFrames();
        int trimAllowanceFrames = sampleRate / 4; // Keep up to 250 ms of burst headroom.
        int highWaterFrames = Math.Min(capacityFrames - 4, targetFrames + trimAllowanceFrames);
        if (queuedFrames <= highWaterFrames) return;

        // Discard the oldest excess audio and return to the configured delay + buffer target.
        // Normal speech pauses are never trimmed; only stale queued frames are eligible.
        int framesToTrim = Math.Max(0, queuedFrames - targetFrames);
        if (framesToTrim == 0) return;

        DropFrames(framesToTrim);
        totalTrimmedFrames += framesToTrim;
        trimEvents++;
    }

    private void DropFrames(int frames)
    {
        if (frames <= 0) return;
        readFrame = (readFrame + frames) % capacityFrames;
        queuedFrames -= frames;
        if (queuedFrames < 0) queuedFrames = 0;
    }
}
