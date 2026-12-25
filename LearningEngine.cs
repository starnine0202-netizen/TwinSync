using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace TwinSync;

internal sealed class LearningEngine
{
    private const int MaxEvents = 2000;
    private readonly string path = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "TwinSync", "learning.json");

    private LearningStore store = new();

    public bool Enabled
    {
        get => store.Enabled;
        set => store.Enabled = value;
    }

    public bool QueueCriterionEnabled
    {
        get => store.QueueCriterionEnabled;
        set => store.QueueCriterionEnabled = value;
    }

    public int QueueInfluencePercent
    {
        get => store.QueueInfluencePercent;
        set => store.QueueInfluencePercent = Math.Clamp(value, 0, 100);
    }

    public int AdjustmentCount => store.Devices.Values.Sum(x => x.Adjustments);
    public int SessionCount => store.Devices.Values.Sum(x => x.Sessions);
    public int LearnedDeviceCount => store.Devices.Values.Count(x =>
        x.Configurations.Any(c => c.StableSessions >= 2 && c.StableSeconds >= 90));
    public int LearnedCaptureSourceCount => store.CaptureSources.Values.Count(x =>
        x.Configurations.Any(c => c.StableSessions >= 2 && c.StableSeconds >= 90));

    public LearningEngine()
    {
        try
        {
            if (File.Exists(path))
                store = JsonSerializer.Deserialize<LearningStore>(File.ReadAllText(path)) ?? new LearningStore();
        }
        catch
        {
            store = new LearningStore();
        }
    }

    public void RecordAdjustment(string id, string name, OutputProfile settings)
    {
        if (!Enabled) return;

        var device = GetDevice(id, name);
        device.Adjustments++;
        device.LastSeenUtc = DateTime.UtcNow;
        AddEvent(new LearningEvent
        {
            Type = "settings-adjusted",
            DeviceId = id,
            DeviceName = name,
            Utc = DateTime.UtcNow,
            Volume = settings.Volume,
            VolumeBoostPercent = settings.VolumeBoostPercent,
            EqBassDb = settings.EqBassDb,
            EqLowMidDb = settings.EqLowMidDb,
            EqMidDb = settings.EqMidDb,
            EqPresenceDb = settings.EqPresenceDb,
            EqTrebleDb = settings.EqTrebleDb,
            DelayMs = settings.DelayMs,
            BufferMs = settings.BufferMs,
            DriftCorrection = settings.DriftCorrection,
            AutoQueueEnabled = settings.AutoQueueEnabled
        });
    }

    public void RecordAutoQueueDecision(string id, string name, int previousBufferMs,
        int newBufferMs, string reason, int delayMs)
    {
        if (!Enabled || previousBufferMs == newBufferMs) return;

        var device = GetDevice(id, name);
        device.LastSeenUtc = DateTime.UtcNow;
        AddEvent(new LearningEvent
        {
            Type = "auto-queue-adjustment",
            DeviceId = id,
            DeviceName = name,
            Utc = DateTime.UtcNow,
            DelayMs = Math.Clamp(delayMs, 0, 1500),
            PreviousEffectiveBufferMs = Math.Clamp(previousBufferMs, 20, 500),
            EffectiveBufferMs = Math.Clamp(newBufferMs, 20, 500),
            DecisionReason = reason
        });
    }

    public void RecordSession(string id, string name, OutputProfile settings, double seconds, bool stable, int queueAverageMs, int queueMinMs, int queuePeakMs, int queueSamples, int effectiveBufferMs, double captureDriftPpm = 0, double endpointDriftPpm = 0, int appliedCorrectionPpm = 0, double clockConfidence = 0, double masterFrameSkewMs = 0, bool clockTelemetryValid = false, bool masterFrameSkewValid = false)
    {
        if (!Enabled || seconds < 10) return;

        var device = GetDevice(id, name);
        device.Sessions++;
        device.LastSeenUtc = DateTime.UtcNow;

        var candidate = device.Configurations.FirstOrDefault(x => Matches(x, settings));
        if (candidate == null)
        {
            candidate = new LearnedConfiguration
            {
                Volume = settings.Volume,
                VolumeBoostPercent = settings.VolumeBoostPercent,
                EqBassDb = settings.EqBassDb,
                EqLowMidDb = settings.EqLowMidDb,
                EqMidDb = settings.EqMidDb,
                EqPresenceDb = settings.EqPresenceDb,
                EqTrebleDb = settings.EqTrebleDb,
                DelayMs = settings.DelayMs,
                BufferMs = settings.BufferMs,
                DriftCorrection = settings.DriftCorrection,
                AutoQueueEnabled = settings.AutoQueueEnabled
            };
            device.Configurations.Add(candidate);
        }

        candidate.Sessions++;
        candidate.TotalSeconds += seconds;
        if (stable)
        {
            candidate.StableSessions++;
            candidate.StableSeconds += seconds;
        }
        candidate.LastUsedUtc = DateTime.UtcNow;
        double confidenceWeight = clockTelemetryValid ? Math.Clamp(clockConfidence, 0, 1) : 0;
        if (confidenceWeight > 0)
        {
            candidate.TotalAbsCaptureDriftPpm += Math.Abs(captureDriftPpm) * confidenceWeight;
            candidate.TotalAbsEndpointDriftPpm += Math.Abs(endpointDriftPpm) * confidenceWeight;
            candidate.TotalAbsAppliedCorrectionPpm += Math.Abs(appliedCorrectionPpm) * confidenceWeight;
            if (masterFrameSkewValid)\n            {\n                candidate.TotalMasterFrameSkewMs += Math.Max(0, masterFrameSkewMs) * confidenceWeight;\n                candidate.MasterFrameSkewConfidenceWeight += confidenceWeight;\n            }
            candidate.ClockConfidenceWeight += confidenceWeight;
            candidate.ClockSamples++;
        }
        if (queueSamples > 0)
        {
            candidate.TotalEffectiveBufferMilliseconds += (long)effectiveBufferMs * queueSamples;
            candidate.EffectiveBufferSamples += queueSamples;
            candidate.TotalQueueMilliseconds += (long)queueAverageMs * queueSamples;
            candidate.QueueSamples += queueSamples;
            candidate.PeakQueueMs = Math.Max(candidate.PeakQueueMs, queuePeakMs);
            candidate.MinQueueMs = candidate.QueueSamples == queueSamples
                ? queueMinMs
                : Math.Min(candidate.MinQueueMs, queueMinMs);
        }

        AddEvent(new LearningEvent
        {
            Type = stable ? "stable-session" : "session",
            DeviceId = id,
            DeviceName = name,
            Utc = DateTime.UtcNow,
            DurationSeconds = Math.Round(seconds),
            Volume = settings.Volume,
            VolumeBoostPercent = settings.VolumeBoostPercent,
            EqBassDb = settings.EqBassDb,
            EqLowMidDb = settings.EqLowMidDb,
            EqMidDb = settings.EqMidDb,
            EqPresenceDb = settings.EqPresenceDb,
            EqTrebleDb = settings.EqTrebleDb,
            DelayMs = settings.DelayMs,
            BufferMs = settings.BufferMs,
            DriftCorrection = settings.DriftCorrection,
            AutoQueueEnabled = settings.AutoQueueEnabled,
            EffectiveBufferMs = effectiveBufferMs,
            QueueAverageMs = queueAverageMs,
            QueueMinMs = queueMinMs,
            QueuePeakMs = queuePeakMs,
            QueueSamples = queueSamples,
            CaptureDriftPpm = clockTelemetryValid ? captureDriftPpm : 0,
            EndpointDriftPpm = clockTelemetryValid ? endpointDriftPpm : 0,
            AppliedCorrectionPpm = clockTelemetryValid ? appliedCorrectionPpm : 0,
            ClockConfidence = clockTelemetryValid ? clockConfidence : 0,
            MasterFrameSkewMs = masterFrameSkewValid ? masterFrameSkewMs : 0
        });
    }


    public void RecordCaptureAdjustment(string id, string name, int gainPercent, int bufferMs)
    {
        if (!Enabled) return;
        var device = GetCaptureDevice(id, name);
        device.Adjustments++;
        device.LastSeenUtc = DateTime.UtcNow;
        AddEvent(new LearningEvent
        {
            Type = "capture-settings-adjusted",
            DeviceId = id,
            DeviceName = name,
            Utc = DateTime.UtcNow,
            CaptureGainPercent = Math.Clamp(gainPercent, 0, 150),
            CaptureBufferMs = Math.Clamp(bufferMs, 40, 250)
        });
    }

    public void RecordCaptureSession(string id, string name, int gainPercent, int bufferMs,
        double seconds, bool stable, int targetQueueMs, int queueAverageMs, int queueMinMs,
        int queuePeakMs, int queueSamples)
    {
        if (!Enabled || seconds < 10) return;

        var device = GetCaptureDevice(id, name);
        device.Sessions++;
        device.LastSeenUtc = DateTime.UtcNow;

        var candidate = device.Configurations.FirstOrDefault(x =>
            x.GainPercent == gainPercent && x.BufferMs == bufferMs);
        if (candidate == null)
        {
            candidate = new CaptureLearnedConfiguration
            {
                GainPercent = Math.Clamp(gainPercent, 0, 150),
                BufferMs = Math.Clamp(bufferMs, 40, 250)
            };
            device.Configurations.Add(candidate);
        }

        candidate.Sessions++;
        candidate.TotalSeconds += seconds;
        if (stable)
        {
            candidate.StableSessions++;
            candidate.StableSeconds += seconds;
        }
        candidate.LastUsedUtc = DateTime.UtcNow;

        if (queueSamples > 0)
        {
            candidate.TotalQueueMilliseconds += (long)queueAverageMs * queueSamples;
            candidate.TotalTargetQueueMilliseconds += (long)targetQueueMs * queueSamples;
            candidate.QueueSamples += queueSamples;
            candidate.PeakQueueMs = Math.Max(candidate.PeakQueueMs, queuePeakMs);
            candidate.MinQueueMs = candidate.QueueSamples == queueSamples
                ? queueMinMs
                : Math.Min(candidate.MinQueueMs, queueMinMs);
        }

        AddEvent(new LearningEvent
        {
            Type = stable ? "capture-stable-session" : "capture-session",
            DeviceId = id,
            DeviceName = name,
            Utc = DateTime.UtcNow,
            DurationSeconds = Math.Round(seconds),
            CaptureGainPercent = gainPercent,
            CaptureBufferMs = bufferMs,
            TargetQueueMs = targetQueueMs,
            QueueAverageMs = queueAverageMs,
            QueueMinMs = queueMinMs,
            QueuePeakMs = queuePeakMs,
            QueueSamples = queueSamples
        });
    }

    public OutputProfile? GetRecommendation(string id)
    {
        if (!Enabled || !store.Devices.TryGetValue(id, out var device)) return null;

        var best = device.Configurations
            .Where(x => x.StableSessions >= 2 && x.StableSeconds >= 90)
            .OrderByDescending(x =>
            {
                double queuePenalty = 0;
                if (x.ClockConfidenceWeight > 0)
                {
                    double captureDrift = x.TotalAbsCaptureDriftPpm / x.ClockConfidenceWeight;
                    double endpointDrift = x.TotalAbsEndpointDriftPpm / x.ClockConfidenceWeight;
                    double correction = x.TotalAbsAppliedCorrectionPpm / x.ClockConfidenceWeight;
                    double skewMs = x.MasterFrameSkewConfidenceWeight > 0\n                        ? x.TotalMasterFrameSkewMs / x.MasterFrameSkewConfidenceWeight\n                        : 0;
                    // Clock telemetry is a ranking signal only; it never changes live correction.
                    queuePenalty += Math.Min(25, captureDrift * 0.015)
                        + Math.Min(25, endpointDrift * 0.015)
                        + Math.Min(15, correction * 0.01)
                        + (x.MasterFrameSkewConfidenceWeight > 0 ? Math.Min(35, skewMs * 0.5) : 0);
                }
                if (QueueCriterionEnabled && QueueInfluencePercent > 0 && x.QueueSamples > 0)
                {
                    double averageQueue = (double)x.TotalQueueMilliseconds / x.QueueSamples;
                    double learnedBuffer = x.AutoQueueEnabled && x.EffectiveBufferSamples > 0
                        ? (double)x.TotalEffectiveBufferMilliseconds / x.EffectiveBufferSamples
                        : x.BufferMs;
                    double targetQueue = x.DelayMs + learnedBuffer;
                    double averageError = Math.Abs(averageQueue - targetQueue);
                    double queueSpread = Math.Max(0, x.PeakQueueMs - x.MinQueueMs);
                    double peakExcess = Math.Max(0, x.PeakQueueMs - targetQueue);
                    queuePenalty += (averageError * 0.8 + queueSpread * 0.15 + peakExcess * 0.25)
                        * QueueInfluencePercent / 100.0;
                }
                return x.StableSeconds + x.StableSessions * 45 - queuePenalty;
            })
            .FirstOrDefault();

        if (best == null) return null;
        return new OutputProfile
        {
            Volume = best.Volume,
            VolumeBoostPercent = best.VolumeBoostPercent,
            EqBassDb = best.EqBassDb,
            EqLowMidDb = best.EqLowMidDb,
            EqMidDb = best.EqMidDb,
            EqPresenceDb = best.EqPresenceDb,
            EqTrebleDb = best.EqTrebleDb,
            DelayMs = best.DelayMs,
            // Auto Queue's stable-session effective value is the learned result,
            // not merely the original manual profile value. Require multiple samples
            // so a short or interrupted run cannot overwrite the manual baseline.
            BufferMs = best.AutoQueueEnabled && best.EffectiveBufferSamples >= 8
                ? Math.Clamp((int)Math.Round((double)best.TotalEffectiveBufferMilliseconds / best.EffectiveBufferSamples), 20, 500)
                : best.BufferMs,
            DriftCorrection = best.DriftCorrection,
            AutoQueueEnabled = best.AutoQueueEnabled
        };
    }


    public CaptureSourceProfile? GetCaptureRecommendation(string id)
    {
        if (!Enabled || !store.CaptureSources.TryGetValue(id, out var device)) return null;

        var best = device.Configurations
            .Where(x => x.StableSessions >= 2 && x.StableSeconds >= 90)
            .OrderByDescending(x =>
            {
                double queuePenalty = 0;
                if (QueueCriterionEnabled && QueueInfluencePercent > 0 && x.QueueSamples > 0)
                {
                    double averageQueue = (double)x.TotalQueueMilliseconds / x.QueueSamples;
                    double targetQueue = (double)x.TotalTargetQueueMilliseconds / x.QueueSamples;
                    double averageError = Math.Abs(averageQueue - targetQueue);
                    double queueSpread = Math.Max(0, x.PeakQueueMs - x.MinQueueMs);
                    double peakExcess = Math.Max(0, x.PeakQueueMs - targetQueue);
                    queuePenalty = (averageError * 0.8 + queueSpread * 0.15 + peakExcess * 0.25)
                        * QueueInfluencePercent / 100.0;
                }
                return x.StableSeconds + x.StableSessions * 45 - queuePenalty;
            })
            .FirstOrDefault();

        return best == null ? null : new CaptureSourceProfile
        {
            GainPercent = best.GainPercent,
            BufferMs = best.BufferMs
        };
    }

    public void Save()
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(path, JsonSerializer.Serialize(store, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Learning is optional. A storage failure must never interrupt audio routing.
        }
    }

    private LearnedDevice GetDevice(string id, string name)
    {
        if (!store.Devices.TryGetValue(id, out var device))
        {
            device = new LearnedDevice();
            store.Devices[id] = device;
        }
        device.DeviceName = name;
        return device;
    }

    private void AddEvent(LearningEvent entry)
    {
        store.Events.Add(entry);
        if (store.Events.Count > MaxEvents)
            store.Events.RemoveRange(0, store.Events.Count - MaxEvents);
    }

    private CaptureLearnedDevice GetCaptureDevice(string id, string name)
    {
        if (!store.CaptureSources.TryGetValue(id, out var device))
        {
            device = new CaptureLearnedDevice();
            store.CaptureSources[id] = device;
        }
        device.DeviceName = name;
        return device;
    }

    private static bool Matches(LearnedConfiguration c, OutputProfile p) =>
        c.Volume == p.Volume &&
        c.VolumeBoostPercent == p.VolumeBoostPercent &&
        c.EqBassDb == p.EqBassDb &&
        c.EqLowMidDb == p.EqLowMidDb &&
        c.EqMidDb == p.EqMidDb &&
        c.EqPresenceDb == p.EqPresenceDb &&
        c.EqTrebleDb == p.EqTrebleDb &&
        c.DelayMs == p.DelayMs &&
        c.BufferMs == p.BufferMs &&
        c.DriftCorrection == p.DriftCorrection &&
        c.AutoQueueEnabled == p.AutoQueueEnabled;

    private sealed class LearningStore
    {
        public LearningStore() { }
        public bool Enabled { get; set; } = true;
        public bool QueueCriterionEnabled { get; set; } = true;
        public int QueueInfluencePercent { get; set; } = 70;
        public Dictionary<string, LearnedDevice> Devices { get; set; } = new();
        public Dictionary<string, CaptureLearnedDevice> CaptureSources { get; set; } = new();
        public List<LearningEvent> Events { get; set; } = new();
    }

    private sealed class LearnedDevice
    {
        public LearnedDevice() { }
        public string DeviceName { get; set; } = "";
        public int Adjustments { get; set; }
        public int Sessions { get; set; }
        public DateTime LastSeenUtc { get; set; }
        public List<LearnedConfiguration> Configurations { get; set; } = new();
    }

    private sealed class CaptureLearnedDevice
    {
        public CaptureLearnedDevice() { }
        public string DeviceName { get; set; } = "";
        public int Adjustments { get; set; }
        public int Sessions { get; set; }
        public DateTime LastSeenUtc { get; set; }
        public List<CaptureLearnedConfiguration> Configurations { get; set; } = new();
    }

    private sealed class CaptureLearnedConfiguration
    {
        public CaptureLearnedConfiguration() { }
        public int GainPercent { get; set; } = 100;
        public int BufferMs { get; set; } = 100;
        public int Sessions { get; set; }
        public int StableSessions { get; set; }
        public double TotalSeconds { get; set; }
        public double StableSeconds { get; set; }
        public DateTime LastUsedUtc { get; set; }
        public long TotalQueueMilliseconds { get; set; }
        public long TotalTargetQueueMilliseconds { get; set; }
        public int QueueSamples { get; set; }
        public int MinQueueMs { get; set; }
        public int PeakQueueMs { get; set; }
    }

    private sealed class LearnedConfiguration
    {
        public LearnedConfiguration() { }
        public int Volume { get; set; }
        public int VolumeBoostPercent { get; set; } = 100;
        public int EqBassDb { get; set; }
        public int EqLowMidDb { get; set; }
        public int EqMidDb { get; set; }
        public int EqPresenceDb { get; set; }
        public int EqTrebleDb { get; set; }
        public int DelayMs { get; set; }
        public int BufferMs { get; set; }
        public bool DriftCorrection { get; set; }
        public bool AutoQueueEnabled { get; set; }
        public long TotalEffectiveBufferMilliseconds { get; set; }
        public double TotalAbsCaptureDriftPpm { get; set; }
        public double TotalAbsEndpointDriftPpm { get; set; }
        public double TotalAbsAppliedCorrectionPpm { get; set; }
        public double TotalMasterFrameSkewMs { get; set; }
        public int ClockSamples { get; set; }
        public double ClockConfidenceWeight { get; set; }\n        public double MasterFrameSkewConfidenceWeight { get; set; }
        public int EffectiveBufferSamples { get; set; }
        public int Sessions { get; set; }
        public int StableSessions { get; set; }
        public double TotalSeconds { get; set; }
        public double StableSeconds { get; set; }
        public DateTime LastUsedUtc { get; set; }
        public long TotalQueueMilliseconds { get; set; }
        public int QueueSamples { get; set; }
        public int MinQueueMs { get; set; }
        public int PeakQueueMs { get; set; }
    }

    private sealed class LearningEvent
    {
        public LearningEvent() { }
        public string Type { get; set; } = "";
        public string DeviceId { get; set; } = "";
        public string DeviceName { get; set; } = "";
        public DateTime Utc { get; set; }
        public double DurationSeconds { get; set; }
        public int Volume { get; set; }
        public int VolumeBoostPercent { get; set; } = 100;
        public int EqBassDb { get; set; }
        public int EqLowMidDb { get; set; }
        public int EqMidDb { get; set; }
        public int EqPresenceDb { get; set; }
        public int EqTrebleDb { get; set; }
        public int DelayMs { get; set; }
        public int BufferMs { get; set; }
        public bool DriftCorrection { get; set; }
        public bool AutoQueueEnabled { get; set; }
        public int EffectiveBufferMs { get; set; } = 100;
        public int PreviousEffectiveBufferMs { get; set; }
        public string DecisionReason { get; set; } = "";
        public int QueueAverageMs { get; set; }
        public int QueueMinMs { get; set; }
        public int QueuePeakMs { get; set; }
        public int QueueSamples { get; set; }
        public double CaptureDriftPpm { get; set; }
        public double EndpointDriftPpm { get; set; }
        public int AppliedCorrectionPpm { get; set; }
        public double ClockConfidence { get; set; }
        public double MasterFrameSkewMs { get; set; }\n        public bool MasterFrameSkewValid { get; set; }
        public int CaptureGainPercent { get; set; } = 100;
        public int CaptureBufferMs { get; set; } = 100;
        public int TargetQueueMs { get; set; }
    }
}