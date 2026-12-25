using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using TwinSync.ExperimentalAudioEngine;

namespace TwinSync;

internal sealed class AudioRoute : IDisposable
{
    private readonly FloatQueueProvider provider;
    private readonly WasapiOut output;
    private readonly WaveFormat positionWaveFormat;
    private readonly QueueAutoTuner autoQueueTuner = new();
    private readonly EndpointClockMonitor endpointClockMonitor;
    private readonly CaptureClockMonitor captureClockMonitor;
    private readonly DriftCorrectionController clockCorrectionController = new(500, 50);
    private readonly object captureClockGate = new();
    private DriftEstimate latestCaptureClockDrift = new(false, 0, 0, 0, "waiting for capture clock");
    private long latestCaptureClockDriftTicks;
    private DriftEstimate latestEndpointClockDrift = new(false, 0, 0, 0, "waiting for endpoint clock");
    private long latestEndpointClockDriftTicks;
    private long lastCorrectionUpdateTicks;
    private readonly object endpointClockGate = new();
    // Prevent capture fan-out from entering a route while it is being disposed.
    private readonly object lifetimeGate = new();
    private readonly Timer endpointClockTimer;
    private readonly bool ownsEndpointDevice;
    private readonly MMDevice? deviceForDispose;
    private EndpointClockSample? latestEndpointClockSample;
    private long latestMasterFrameEnd = -1;
    private long latestCaptureTimestampTicks;
    private long capturePacketsReceived;
    private bool autoQueueEnabled;
    private int disposed;
    private int faulted;

    public string DeviceId { get; }
    public string DeviceName { get; }
    public event Action<AudioRoute, string>? Faulted;
    public bool IsFaulted => Volatile.Read(ref faulted) != 0;

    public AudioRoute(MMDevice device, WaveFormat sourceFormat, bool ownsDevice = false)
    {
        ownsEndpointDevice = ownsDevice;
        deviceForDispose = ownsDevice ? device : null;
        if (sourceFormat.Encoding != WaveFormatEncoding.IeeeFloat || sourceFormat.BitsPerSample != 32)
            throw new NotSupportedException("TwinSync 0.4 currently requires 32-bit IEEE float loopback audio.");

        DeviceId = device.ID;
        DeviceName = device.FriendlyName;
        provider = new FloatQueueProvider(sourceFormat, 4);
        output = new WasapiOut(device, AudioClientShareMode.Shared, true, 60);
        output.PlaybackStopped += Output_PlaybackStopped;
        output.Init(provider);

        // NAudio 2.2.1 maps IAudioClock position into bytes using OutputWaveFormat.
        // In shared mode this is the provider stream format, which may be converted
        // by the Windows audio engine to the endpoint mix format.
        positionWaveFormat = output.OutputWaveFormat ?? sourceFormat;
        endpointClockMonitor = new EndpointClockMonitor(
            positionWaveFormat.SampleRate,
            positionWaveFormat.BlockAlign,
            Stopwatch.Frequency);
        captureClockMonitor = new CaptureClockMonitor(
            sourceFormat.SampleRate, Stopwatch.Frequency,
            minimumWindowSeconds: 2.0, maximumPpm: 2_000, filterAlpha: 0.1);
        endpointClockTimer = new Timer(
            EndpointClockTimer_Tick, null, Timeout.Infinite, Timeout.Infinite);
    }

    private void Output_PlaybackStopped(object? sender, StoppedEventArgs e)
    {
        // Dispose marks the route before Stop(); any other stop is unexpected,
        // even when the backend does not attach an exception to the notification.
        if (Volatile.Read(ref disposed) != 0 || Interlocked.Exchange(ref faulted, 1) != 0)
            return;

        string reason = e.Exception?.Message ?? "WASAPI playback stopped unexpectedly";
        Faulted?.Invoke(this, DeviceName + ": " + reason);
    }

    public int VolumePercent { get => provider.VolumePercent; set => provider.VolumePercent = Math.Clamp(value, 0, 100); }
    public int DelayMs { get => provider.DelayMs; set => provider.DelayMs = Math.Clamp(value, 0, 1500); }
    public int BufferMs { get => provider.BufferMs; set => provider.BufferMs = Math.Clamp(value, 20, 500); }
    public int EffectiveBufferMs => provider.BufferMs;
    public int TargetQueueMilliseconds => DelayMs + EffectiveBufferMs;
    public bool AutoQueueEnabled => autoQueueEnabled;
    public bool DriftCorrection { get => provider.DriftCorrection; set => provider.DriftCorrection = value; }
    public int QueuedMilliseconds => provider.QueuedMilliseconds;
    public int UnderrunMilliseconds => provider.UnderrunMilliseconds;
    public long EmptyQueueUnderrunFrames => provider.EmptyQueueUnderrunFrames;
    public long PreRollWaitFrames => provider.PreRollWaitFrames;
    public int DriftCorrectionPpm => provider.DriftCorrectionPpm;
    public long InputFramesReceived => provider.InputFramesReceived;
    public long InputFramesEnqueued => provider.InputFramesEnqueued;
    public long OverflowFrames => provider.OverflowFrames;
    public long OutputFramesRequested => provider.OutputFramesRequested;
    public long SourceFramesConsumed => provider.SourceFramesConsumed;
    public long LatestMasterFrameConsumed => provider.LatestMasterFrameConsumed;
    public long LatestMasterFrameConsumedTimestampTicks => provider.LatestMasterFrameConsumedTimestampTicks;
    public long CapturePacketsReceived => Interlocked.Read(ref capturePacketsReceived);
    public long LatestMasterFrameEnd => Interlocked.Read(ref latestMasterFrameEnd);
    public long LatestCaptureTimestampTicks => Interlocked.Read(ref latestCaptureTimestampTicks);
    public int PositionSampleRate => positionWaveFormat.SampleRate;
    public int PositionBlockAlign => positionWaveFormat.BlockAlign;

    /// <summary>Latest background sample of the WASAPI endpoint clock.</summary>
    public EndpointClockSample? LatestEndpointClockSample =>
        Volatile.Read(ref latestEndpointClockSample);

    public DriftEstimate CaptureClockDrift
    {
        get { lock (captureClockGate) return latestCaptureClockDrift; }
    }

    public DriftEstimate EndpointClockDrift => latestEndpointClockDrift;
    public int AppliedClockCorrectionPpm => provider.ClockCorrectionPpm;

    private void EndpointClockTimer_Tick(object? state)
    {
        lock (endpointClockGate)
        {
            if (Volatile.Read(ref disposed) != 0) return;

            try
            {
                // NAudio 2.2.1 GetPosition() uses IAudioClock and internally adjusts
                // its position to the current QPC. Its byte count is mapped to
                // OutputWaveFormat (the provider format in shared mode). Timestamp
                // immediately after the call to keep monotonic time closely aligned.
                long positionBytes = output.GetPosition();
                long timestampTicks = Stopwatch.GetTimestamp();
                var sample = endpointClockMonitor.Observe(positionBytes, timestampTicks);
                Volatile.Write(ref latestEndpointClockSample, sample);
                if (sample.IsValid)
                {
                    latestEndpointClockDrift = sample.Drift;
                    latestEndpointClockDriftTicks = timestampTicks;
                }
                UpdateClockCorrection(timestampTicks);
            }
            catch (Exception ex)
            {
                endpointClockMonitor.Reset();
                long timestampTicks = Stopwatch.GetTimestamp();
                latestEndpointClockDrift = new DriftEstimate(
                    false, 0, 0, 0, "endpoint clock unavailable");
                latestEndpointClockDriftTicks = timestampTicks;
                Volatile.Write(ref latestEndpointClockSample, new EndpointClockSample(
                    false, 0, 0, timestampTicks,
                    latestEndpointClockDrift,
                    "endpoint clock unavailable: " + ex.GetType().Name));
                UpdateClockCorrection(timestampTicks);
            }
        }
    }

    private void UpdateClockCorrection(long timestampTicks)
    {
        double elapsedSeconds = lastCorrectionUpdateTicks <= 0
            ? 0.5
            : Math.Clamp((double)(timestampTicks - lastCorrectionUpdateTicks) / Stopwatch.Frequency, 0.05, 2.0);
        lastCorrectionUpdateTicks = timestampTicks;

        DriftEstimate captureEstimate;
        long captureTicks;
        lock (captureClockGate)
        {
            captureEstimate = latestCaptureClockDrift;
            captureTicks = latestCaptureClockDriftTicks;
        }

        bool captureFresh = captureEstimate.IsValid && captureTicks > 0 &&
            timestampTicks - captureTicks <= Stopwatch.Frequency * 5L;
        bool endpointFresh = latestEndpointClockDrift.IsValid && latestEndpointClockDriftTicks > 0 &&
            timestampTicks - latestEndpointClockDriftTicks <= Stopwatch.Frequency * 3L;

        DriftEstimate correctionEstimate = captureFresh && endpointFresh
            ? new DriftEstimate(true,
                captureEstimate.DriftPpm - latestEndpointClockDrift.DriftPpm,
                Math.Min(captureEstimate.Confidence, latestEndpointClockDrift.Confidence),
                Math.Min(captureEstimate.WindowMilliseconds, latestEndpointClockDrift.WindowMilliseconds),
                "capture minus endpoint clock")
            : new DriftEstimate(false, 0, 0, 0, "waiting for fresh capture and endpoint clocks");

        var correction = clockCorrectionController.Update(
            correctionEstimate, elapsedSeconds, provider.DriftCorrection);
        provider.SetClockCorrectionPpm((int)Math.Round(correction.AppliedPpm));
    }

    public int RequestSoftSync() => provider.RequestSoftSync();

    public void SetAudioEnhancement(int boostPercent, int bassDb, int lowMidDb, int midDb, int presenceDb, int trebleDb) =>
        provider.SetAudioEnhancement(boostPercent, bassDb, lowMidDb, midDb, presenceDb, trebleDb);
    public void Start()
    {
        lock (lifetimeGate)
        {
            if (Volatile.Read(ref disposed) != 0 || IsFaulted)
                throw new ObjectDisposedException(nameof(AudioRoute));

            output.Play();
            // Keep COM/WASAPI clock queries off the WPF dispatcher and audio render callback.
            endpointClockTimer.Change(0, 500);
        }
    }

    public void SetAutoQueueEnabled(bool enabled, int manualBufferMs)
    {
        autoQueueEnabled = enabled;
        provider.BufferMs = Math.Clamp(manualBufferMs, 20, 500);
        autoQueueTuner.Reset();
        provider.ResetWindowMetrics();
    }

    public void SetManualBuffer(int bufferMs)
    {
        provider.BufferMs = Math.Clamp(bufferMs, 20, 500);
        autoQueueTuner.Reset();
        provider.ResetWindowMetrics();
    }

    public QueueAutoUpdate UpdateAutoQueue()
    {
        if (!autoQueueEnabled)
            return new QueueAutoUpdate(false, provider.BufferMs, "manual control");
        var metrics = provider.TakeWindowMetrics();
        var update = autoQueueTuner.Observe(
            metrics, provider.BufferMs, DelayMs, provider.SampleRate);
        if (update.Changed)
            provider.BufferMs = update.BufferMs;
        return update;
    }

    public void Write(byte[] data, int count)
    {
        lock (lifetimeGate)
        {
            if (Volatile.Read(ref disposed) == 0 && !IsFaulted)
                provider.Write(data, 0, count);
        }
    }

    public void Write(byte[] data, int count, long firstMasterFrame, long captureTimestampTicks)
    {
        lock (lifetimeGate)
        {
            if (Volatile.Read(ref disposed) != 0 || IsFaulted) return;
            provider.Write(data, 0, count, firstMasterFrame);

            int frames = count / provider.WaveFormat.BlockAlign;
            if (frames <= 0 || firstMasterFrame < 0) return;
            Interlocked.Exchange(ref latestMasterFrameEnd, firstMasterFrame + frames);
            Interlocked.Exchange(ref latestCaptureTimestampTicks, captureTimestampTicks);
            lock (captureClockGate)
            {
                // Invalid/reset/collecting samples must invalidate the previous estimate
                // immediately; otherwise a stale correction could survive a clock reset.
                latestCaptureClockDrift = captureClockMonitor.Observe(firstMasterFrame, captureTimestampTicks);
                latestCaptureClockDriftTicks = captureTimestampTicks;
            }
            Interlocked.Increment(ref capturePacketsReceived);
        }
    }

    public void PlayTestTone()
    {
        lock (lifetimeGate)
        {
            if (Volatile.Read(ref disposed) == 0 && !IsFaulted)
                provider.WriteTestTone(660, 0.35f, 500);
        }
    }

    public void Dispose()
    {
        lock (lifetimeGate)
        {
            lock (endpointClockGate)
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0) return;
                endpointClockTimer.Change(Timeout.Infinite, Timeout.Infinite);
                endpointClockTimer.Dispose();
                try { output.Stop(); } catch { }
                output.PlaybackStopped -= Output_PlaybackStopped;
                output.Dispose();
                if (ownsEndpointDevice)
                    deviceForDispose?.Dispose();
            }
        }
    }
}

internal sealed class FloatQueueProvider : IWaveProvider
{
    private readonly object gate = new();
    // Clock correction is estimated from independent capture and WASAPI clocks.
    // Queue occupancy is deliberately not interpreted as clock-rate error.
    private const double MaxDriftCorrection = 0.0005;
    private const double SoftSyncGain = 0.08;
    private const double MaxSoftSyncCorrection = 0.0025;
    private const double SoftSyncDeadbandSeconds = 0.010;
    private const double SoftSyncWindowSeconds = 5.0;
    private const double SoftSyncRampTimeSeconds = 0.35;
    private readonly WaveFormat format;
    private readonly int channels;
    private readonly int sampleRate;
    private readonly float[] ring;
    // One source-master-frame tag per ring frame. -1 marks synthetic/untagged audio.
    private readonly long[] masterFrameRing;
    private readonly int capacityFrames;
    private int readFrame, writeFrame, queuedFrames;
    private double fractionalRead;
    private int clockCorrectionPpm;
    private int driftCorrectionPpm;
    private double softSyncCorrection;
    private double softSyncTargetCorrection;
    private double softSyncRemainingSeconds;
    private bool hasPrimed;
    private bool isPrimed;
    private long totalStarvedFrames;
    private long totalEmptyQueueFrames;
    private long totalPreRollWaitFrames;
    private long totalInputFramesReceived;
    private long totalInputFramesEnqueued;
    private long totalOverflowFrames;
    private long totalOutputFramesRequested;
    private long totalSourceFramesConsumed;
    private long latestMasterFrameConsumed = -1;
    private long latestMasterFrameConsumedTimestampTicks;
    private long windowInputFrames, windowRequestedFrames, windowStarvedFrames;
    private long windowEmptyQueueFrames, windowPreRollWaitFrames, windowInputOverflowFrames;
    private long windowQueueFramesTotal, windowQueueSamples;
    private long windowQueueMinFrames = long.MaxValue, windowQueueMaxFrames;
    private int volumePercent = 100, delayMs, bufferMs = 100, driftCorrection = 1;
    private int boostPercent = 100, bassDb, lowMidDb, midDb, presenceDb, trebleDb;
    private readonly AudioEqualizer equalizer;

    public WaveFormat WaveFormat => format;
    public int VolumePercent { get => Volatile.Read(ref volumePercent); set => Volatile.Write(ref volumePercent, value); }
    public int DelayMs { get => Volatile.Read(ref delayMs); set => Volatile.Write(ref delayMs, value); }
    public int BufferMs { get => Volatile.Read(ref bufferMs); set => Volatile.Write(ref bufferMs, value); }
    public bool DriftCorrection { get => Volatile.Read(ref driftCorrection) != 0; set => Volatile.Write(ref driftCorrection, value ? 1 : 0); }
    public int QueuedMilliseconds { get { lock (gate) return queuedFrames * 1000 / sampleRate; } }
    public int UnderrunMilliseconds
    {
        get
        {
            long frames = Interlocked.Read(ref totalStarvedFrames);
            long milliseconds = (long)(frames * (1000.0 / sampleRate));
            return (int)Math.Min(int.MaxValue, milliseconds);
        }
    }
    public int SampleRate => sampleRate;
    public long EmptyQueueUnderrunFrames => Interlocked.Read(ref totalEmptyQueueFrames);
    public long PreRollWaitFrames => Interlocked.Read(ref totalPreRollWaitFrames);
    public int DriftCorrectionPpm => Volatile.Read(ref driftCorrectionPpm);
    public int ClockCorrectionPpm => Volatile.Read(ref clockCorrectionPpm);
    public void SetClockCorrectionPpm(int ppm) => Volatile.Write(ref clockCorrectionPpm, Math.Clamp(ppm, -500, 500));
    public long InputFramesReceived => Interlocked.Read(ref totalInputFramesReceived);
    public long InputFramesEnqueued => Interlocked.Read(ref totalInputFramesEnqueued);
    public long OverflowFrames => Interlocked.Read(ref totalOverflowFrames);
    public long OutputFramesRequested => Interlocked.Read(ref totalOutputFramesRequested);
    public long SourceFramesConsumed => Interlocked.Read(ref totalSourceFramesConsumed);
    public long LatestMasterFrameConsumed => Interlocked.Read(ref latestMasterFrameConsumed);
    public long LatestMasterFrameConsumedTimestampTicks => Interlocked.Read(ref latestMasterFrameConsumedTimestampTicks);

    public void SetAudioEnhancement(int boost, int bass, int lowMid, int mid, int presence, int treble)
    {
        Volatile.Write(ref boostPercent, Math.Clamp(boost, 100, 300));
        Volatile.Write(ref bassDb, Math.Clamp(bass, -12, 12));
        Volatile.Write(ref lowMidDb, Math.Clamp(lowMid, -12, 12));
        Volatile.Write(ref midDb, Math.Clamp(mid, -12, 12));
        Volatile.Write(ref presenceDb, Math.Clamp(presence, -12, 12));
        Volatile.Write(ref trebleDb, Math.Clamp(treble, -12, 12));
    }

    public QueueWindowMetrics TakeWindowMetrics()
    {
        lock (gate)
        {
            var result = new QueueWindowMetrics(
                windowInputFrames, windowRequestedFrames, windowStarvedFrames, hasPrimed,
                windowQueueFramesTotal, windowQueueSamples,
                windowQueueMinFrames == long.MaxValue ? 0 : windowQueueMinFrames,
                windowQueueMaxFrames,
                windowEmptyQueueFrames, windowPreRollWaitFrames, windowInputOverflowFrames);
            ResetWindowMetricsUnsafe();
            return result;
        }
    }

    public void ResetWindowMetrics()
    {
        lock (gate)
            ResetWindowMetricsUnsafe();
    }

    // Schedule a gentle queue re-centering pulse. This changes the read rate
    // briefly; it never stops or reinitializes the WASAPI output stream.
    public int RequestSoftSync()
    {
        lock (gate)
        {
            if (!DriftCorrection || !isPrimed || queuedFrames <= 0)
                return 0;

            int targetFrames = Math.Clamp(
                (DelayMs + BufferMs) * sampleRate / 1000, 0, capacityFrames - 4);
            double queueErrorSeconds = (double)(queuedFrames - targetFrames) / sampleRate;
            if (Math.Abs(queueErrorSeconds) < SoftSyncDeadbandSeconds)
            {
                softSyncTargetCorrection = 0;
                softSyncRemainingSeconds = 0;
                return 0;
            }

            softSyncTargetCorrection = Math.Clamp(
                queueErrorSeconds * SoftSyncGain,
                -MaxSoftSyncCorrection,
                MaxSoftSyncCorrection);
            softSyncRemainingSeconds = SoftSyncWindowSeconds;
            return (int)Math.Round(softSyncTargetCorrection * 1_000_000.0);
        }
    }

    private void ResetWindowMetricsUnsafe()
    {
        windowInputFrames = 0;
        windowRequestedFrames = 0;
        windowStarvedFrames = 0;
        windowEmptyQueueFrames = 0;
        windowPreRollWaitFrames = 0;
        windowInputOverflowFrames = 0;
        windowQueueFramesTotal = 0;
        windowQueueSamples = 0;
        windowQueueMinFrames = long.MaxValue;
        windowQueueMaxFrames = 0;
    }

    public FloatQueueProvider(WaveFormat waveFormat, int capacitySeconds)
    {
        format = waveFormat;
        channels = waveFormat.Channels;
        sampleRate = waveFormat.SampleRate;
        capacityFrames = sampleRate * capacitySeconds;
        ring = new float[capacityFrames * channels];
        masterFrameRing = new long[capacityFrames];
        Array.Fill(masterFrameRing, -1L);
        equalizer = new AudioEqualizer(sampleRate, channels);
    }

    public void Write(byte[] data, int offset, int count) =>
        Write(data, offset, count, firstMasterFrame: -1);

    public void Write(byte[] data, int offset, int count, long firstMasterFrame)
    {
        int incomingFrames = count / format.BlockAlign;
        if (incomingFrames <= 0) return;
        Interlocked.Add(ref totalInputFramesReceived, incomingFrames);

        // If a single packet exceeds capacity, retain only its newest frames.
        int skippedFrames = 0;
        if (incomingFrames > capacityFrames)
        {
            skippedFrames = incomingFrames - capacityFrames;
            offset += skippedFrames * format.BlockAlign;
            incomingFrames = capacityFrames;
            if (firstMasterFrame >= 0)
                firstMasterFrame += skippedFrames;
        }

        if (skippedFrames > 0)
        {
            Interlocked.Add(ref totalOverflowFrames, skippedFrames);
            lock (gate) windowInputOverflowFrames += skippedFrames;
        }

        lock (gate)
        {
            int overflow = Math.Max(0, queuedFrames + incomingFrames - capacityFrames);
            if (overflow > 0)
            {
                DropFrames(overflow);
                Interlocked.Add(ref totalOverflowFrames, overflow);
                windowInputOverflowFrames += overflow;
            }

            int firstFrames = Math.Min(incomingFrames, capacityFrames - writeFrame);
            int firstBytes = firstFrames * format.BlockAlign;
            int firstFloatIndex = writeFrame * channels;

            // The capture data and ring are both IEEE float; bulk copies avoid
            // per-sample conversion and keep the capture callback short.
            Buffer.BlockCopy(data, offset, ring, firstFloatIndex * sizeof(float), firstBytes);

            int remainingFrames = incomingFrames - firstFrames;
            if (remainingFrames > 0)
            {
                int remainingBytes = remainingFrames * format.BlockAlign;
                Buffer.BlockCopy(data, offset + firstBytes, ring, 0, remainingBytes);
            }

            // Tag both contiguous ring segments with their original capture-frame
            // positions. This is metadata only and does not alter sample values.
            for (int i = 0; i < firstFrames; i++)
                masterFrameRing[writeFrame + i] = firstMasterFrame >= 0 ? firstMasterFrame + i : -1;

            for (int i = 0; i < remainingFrames; i++)
                masterFrameRing[i] = firstMasterFrame >= 0 ? firstMasterFrame + firstFrames + i : -1;

            writeFrame = (writeFrame + incomingFrames) % capacityFrames;
            queuedFrames += incomingFrames;
            windowInputFrames += incomingFrames;
            Interlocked.Add(ref totalInputFramesEnqueued, incomingFrames);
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
                masterFrameRing[writeFrame] = -1;
                writeFrame = (writeFrame + 1) % capacityFrames;
                queuedFrames++;
            }
            windowInputFrames += frames;
            Interlocked.Add(ref totalInputFramesReceived, frames);
            Interlocked.Add(ref totalInputFramesEnqueued, frames);
        }
    }

    public int Read(byte[] destination, int offset, int count)
    {
        int framesRequested = count / format.BlockAlign;
        float gain = VolumePercent / 100f * Volatile.Read(ref boostPercent) / 100f;
        equalizer.SetLevels(
            Volatile.Read(ref bassDb), Volatile.Read(ref lowMidDb),
            Volatile.Read(ref midDb), Volatile.Read(ref presenceDb),
            Volatile.Read(ref trebleDb));

        // Use a float view of WASAPI's destination buffer instead of a
        // BitConverter call for every channel/sample.
        Span<float> outputSamples = MemoryMarshal.Cast<byte, float>(destination.AsSpan(offset, count));
        outputSamples.Clear();

        long starvedThisRead = 0;
        long emptyQueueThisRead = 0;
        long preRollWaitThisRead = 0;
        long sourceFramesConsumedThisRead = 0;
        long lastMasterFrameConsumedThisRead = long.MinValue;
        Interlocked.Add(ref totalOutputFramesRequested, framesRequested);
        lock (gate)
        {
            windowRequestedFrames += framesRequested;

            // Sample the real queue once per WASAPI output callback, not just
            // from the UI timer. This gives Auto Queue a much denser signal.
            windowQueueFramesTotal += queuedFrames;
            windowQueueSamples++;
            windowQueueMinFrames = Math.Min(windowQueueMinFrames, queuedFrames);
            windowQueueMaxFrames = Math.Max(windowQueueMaxFrames, queuedFrames);

            int targetFrames = Math.Clamp((DelayMs + BufferMs) * sampleRate / 1000, 0, capacityFrames - 4);
            double ratio = GetDriftCorrectionRatioUnsafe(targetFrames, framesRequested);

            for (int f = 0; f < framesRequested; f++)
            {
                // Buffer + Delay are a startup/recovery pre-roll, not a threshold
                // at which playback should pause on every WASAPI callback.
                if (!isPrimed)
                {
                    if (queuedFrames < targetFrames)
                    {
                        if (hasPrimed)
                        {
                            windowStarvedFrames++;
                            windowPreRollWaitFrames++;
                            preRollWaitThisRead++;
                            starvedThisRead++;
                        }
                        continue;
                    }

                    isPrimed = true;
                    hasPrimed = true;
                }

                // Once primed, keep consuming continuously even below target.
                // Only a genuinely empty queue produces silence and counts as a gap.
                if (queuedFrames <= 0)
                {
                    isPrimed = false;
                    Volatile.Write(ref driftCorrectionPpm, 0);
                    if (hasPrimed)
                    {
                        windowStarvedFrames++;
                        windowEmptyQueueFrames++;
                        emptyQueueThisRead++;
                        starvedThisRead++;
                    }
                    continue;
                }

                int nextFrame = queuedFrames > 1 ? (readFrame + 1) % capacityFrames : readFrame;
                int firstIndex = readFrame * channels;
                int secondIndex = nextFrame * channels;
                int outputIndex = f * channels;

                for (int c = 0; c < channels; c++)
                {
                    float a = ring[firstIndex + c];
                    float b = ring[secondIndex + c];
                    float sample = (float)(a + (b - a) * fractionalRead) * gain;
                    sample = equalizer.ProcessSample(sample, c);
                    outputSamples[outputIndex + c] = AudioEqualizer.ApplyPeakLimiter(sample);
                }

                fractionalRead += ratio;
                int consume = (int)fractionalRead;
                fractionalRead -= consume;
                if (consume > 0)
                {
                    int actuallyConsumed = Math.Min(consume, queuedFrames);
                    if (actuallyConsumed > 0)
                    {
                        int lastConsumedRingIndex = (readFrame + actuallyConsumed - 1) % capacityFrames;
                        lastMasterFrameConsumedThisRead = masterFrameRing[lastConsumedRingIndex];
                    }

                    DropFrames(actuallyConsumed);
                    sourceFramesConsumedThisRead += actuallyConsumed;
                    if (queuedFrames == 0)
                    {
                        isPrimed = false;
                            Volatile.Write(ref driftCorrectionPpm, 0);
                    }
                }
            }

            // Publish callback counters once per WASAPI read, not once per audio frame.
            if (sourceFramesConsumedThisRead > 0)
                Interlocked.Add(ref totalSourceFramesConsumed, sourceFramesConsumedThisRead);
            if (lastMasterFrameConsumedThisRead != long.MinValue)
            {
                Interlocked.Exchange(ref latestMasterFrameConsumed, lastMasterFrameConsumedThisRead);
                Interlocked.Exchange(ref latestMasterFrameConsumedTimestampTicks, Stopwatch.GetTimestamp());
            }
            if (starvedThisRead > 0)
                Interlocked.Add(ref totalStarvedFrames, starvedThisRead);
            if (emptyQueueThisRead > 0)
                Interlocked.Add(ref totalEmptyQueueFrames, emptyQueueThisRead);
            if (preRollWaitThisRead > 0)
                Interlocked.Add(ref totalPreRollWaitFrames, preRollWaitThisRead);
        }
        return count;
    }

    // Called only while holding gate. Clock-rate correction comes from the
    // independently measured capture and WASAPI clocks, never from queue depth.
    private double GetDriftCorrectionRatioUnsafe(int targetFrames, int framesRequested)
    {
        if (!isPrimed || queuedFrames <= 0)
        {
            softSyncCorrection = 0;
            softSyncTargetCorrection = 0;
            softSyncRemainingSeconds = 0;
            Volatile.Write(ref driftCorrectionPpm, 0);
            return 1.0;
        }

        double elapsedSeconds = Math.Clamp((double)framesRequested / sampleRate, 0.001, 0.1);
        if (!DriftCorrection)
        {
            Volatile.Write(ref clockCorrectionPpm, 0);
            softSyncCorrection = 0;
            softSyncTargetCorrection = 0;
            softSyncRemainingSeconds = 0;
        }

        double desiredSoftSync = softSyncRemainingSeconds > 0 ? softSyncTargetCorrection : 0;
        double softSyncRamp = 1.0 - Math.Exp(-elapsedSeconds / SoftSyncRampTimeSeconds);
        softSyncCorrection += softSyncRamp * (desiredSoftSync - softSyncCorrection);
        if (softSyncRemainingSeconds > 0)
        {
            softSyncRemainingSeconds = Math.Max(0, softSyncRemainingSeconds - elapsedSeconds);
            if (softSyncRemainingSeconds <= 0)
                softSyncTargetCorrection = 0;
        }

        double clockCorrection = DriftCorrection
            ? Volatile.Read(ref clockCorrectionPpm) / 1_000_000.0
            : 0.0;
        double correction = Math.Clamp(
            clockCorrection + softSyncCorrection,
            -MaxDriftCorrection,
            MaxDriftCorrection);

        Volatile.Write(ref driftCorrectionPpm, (int)Math.Round(correction * 1_000_000.0));
        return 1.0 + correction;
    }

    private void DropFrames(int frames)
    {
        if (frames <= 0) return;
        readFrame = (readFrame + frames) % capacityFrames;
        queuedFrames -= frames;
        if (queuedFrames < 0) queuedFrames = 0;
    }
}
