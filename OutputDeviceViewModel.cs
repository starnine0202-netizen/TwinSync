using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using NAudio.CoreAudioApi;

namespace TwinSync;

internal sealed class OutputDeviceViewModel : INotifyPropertyChanged
{
    private bool isSelected;
    private bool isSource;
    private bool isRouting;
    private int volume;
    private int volumeBoostPercent = 100;
    private int eqBassDb, eqLowMidDb, eqMidDb, eqPresenceDb, eqTrebleDb;
    private int delayMs;
    private int bufferMs;
    private bool driftCorrection;
    private bool autoQueueEnabled;
    private int effectiveBufferMs;
    private string autoQueueStatusText = "MANUAL · automatic queue is off";
    private string queueTelemetryText = "Queue diagnostics appear when routing starts.";
    private int queueMilliseconds = -1;
    private int underrunMilliseconds;

    public MMDevice Device { get; }
    public string DeviceId => Device.ID;
    public string Name => Device.FriendlyName;
    public QueueObservation Observation { get; } = new();

    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (Set(ref isSelected, value))
                OnPropertyChanged(nameof(EndpointStatus));
        }
    }

    public bool IsSource
    {
        get => isSource;
        private set
        {
            if (Set(ref isSource, value))
            {
                OnPropertyChanged(nameof(CanToggleSelection));
                OnPropertyChanged(nameof(EndpointStatus));
            }
        }
    }

    public bool IsRouting
    {
        get => isRouting;
        private set
        {
            if (Set(ref isRouting, value))
                OnPropertyChanged(nameof(CanToggleSelection));
        }
    }

    public bool CanToggleSelection => !IsRouting && !IsSource;
    public string EndpointStatus => IsSource ? "CAPTURE SOURCE · cannot route to itself" : IsSelected ? "OUTPUT ENABLED" : "Available output";

    public int Volume
    {
        get => volume;
        set => Set(ref volume, Math.Clamp(value, 0, 100));
    }

    public int VolumeBoostPercent
    {
        get => volumeBoostPercent;
        set => Set(ref volumeBoostPercent, Math.Clamp(value, 100, 300));
    }

    public int EqBassDb { get => eqBassDb; set => Set(ref eqBassDb, Math.Clamp(value, -12, 12)); }
    public int EqLowMidDb { get => eqLowMidDb; set => Set(ref eqLowMidDb, Math.Clamp(value, -12, 12)); }
    public int EqMidDb { get => eqMidDb; set => Set(ref eqMidDb, Math.Clamp(value, -12, 12)); }
    public int EqPresenceDb { get => eqPresenceDb; set => Set(ref eqPresenceDb, Math.Clamp(value, -12, 12)); }
    public int EqTrebleDb { get => eqTrebleDb; set => Set(ref eqTrebleDb, Math.Clamp(value, -12, 12)); }

    public int DelayMs
    {
        get => delayMs;
        set => Set(ref delayMs, Math.Clamp(value, 0, 1500));
    }

    public int BufferMs
    {
        get => bufferMs;
        set
        {
            if (Set(ref bufferMs, Math.Clamp(value, 20, 500)) && !AutoQueueEnabled)
                UpdateAutoQueue(bufferMs, "manual mode");
        }
    }

    public bool AutoQueueEnabled
    {
        get => autoQueueEnabled;
        set
        {
            if (Set(ref autoQueueEnabled, value))
                UpdateAutoQueue(effectiveBufferMs, value ? "warming up" : "manual buffer restored");
        }
    }

    public int EffectiveBufferMs
    {
        get => effectiveBufferMs;
        private set => Set(ref effectiveBufferMs, Math.Clamp(value, 20, 500));
    }

    public string AutoQueueStatusText
    {
        get => autoQueueStatusText;
        private set => Set(ref autoQueueStatusText, value);
    }

    public bool DriftCorrection
    {
        get => driftCorrection;
        set => Set(ref driftCorrection, value);
    }

    public int QueueMilliseconds
    {
        get => queueMilliseconds;
        private set
        {
            if (Set(ref queueMilliseconds, value))
                OnPropertyChanged(nameof(QueueText));
        }
    }

    public string QueueText => QueueMilliseconds < 0 ? "Queue: --" : $"Queue: {QueueMilliseconds} ms";
    public int UnderrunMilliseconds
    {
        get => underrunMilliseconds;
        private set
        {
            if (Set(ref underrunMilliseconds, value))
                OnPropertyChanged(nameof(QueueTelemetryText));
        }
    }

    public string QueueTelemetryText
    {
        get => queueTelemetryText;
        private set => Set(ref queueTelemetryText, value);
    }

    public void UpdateQueueTelemetry(int targetQueueMs, int effectiveBufferMs, QueueObservation observation, int underrunMs, int clockTrimPpm, bool driftCorrectionEnabled)
    {
        UnderrunMilliseconds = Math.Max(0, underrunMs);
        if (observation.Count == 0 || QueueMilliseconds < 0)
        {
            string clockStatus = driftCorrectionEnabled ? $"Trim {clockTrimPpm:+#;-#;0} ppm" : "Trim OFF";
            QueueTelemetryText = $"Target: -- · Avg: -- · Min: -- · Peak: -- · Audio gaps: {UnderrunMilliseconds} ms · {clockStatus}";
            return;
        }

        int tolerance = Math.Max(60, effectiveBufferMs * 3 / 4);
        string health = QueueMilliseconds < targetQueueMs - tolerance
            ? "LOW · below reserve"
            : QueueMilliseconds > targetQueueMs + Math.Max(100, effectiveBufferMs)
                ? "HIGH · excess queue"
                : "IN RANGE";

        string trimStatus = driftCorrectionEnabled ? $"Trim {clockTrimPpm:+#;-#;0} ppm" : "Trim OFF";
        QueueTelemetryText =
            $"Target {targetQueueMs} ms · Avg {observation.AverageMs} · Min {observation.MinMs} · Peak {observation.MaxMs} ms · {health} · Audio gaps {UnderrunMilliseconds} ms · {trimStatus}";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public OutputDeviceViewModel(MMDevice device, OutputProfile profile)
    {
        Device = device;
        volume = Math.Clamp(profile.Volume, 0, 100);
        volumeBoostPercent = Math.Clamp(profile.VolumeBoostPercent, 100, 300);
        eqBassDb = Math.Clamp(profile.EqBassDb, -12, 12);
        eqLowMidDb = Math.Clamp(profile.EqLowMidDb, -12, 12);
        eqMidDb = Math.Clamp(profile.EqMidDb, -12, 12);
        eqPresenceDb = Math.Clamp(profile.EqPresenceDb, -12, 12);
        eqTrebleDb = Math.Clamp(profile.EqTrebleDb, -12, 12);
        delayMs = Math.Clamp(profile.DelayMs, 0, 1500);
        bufferMs = Math.Clamp(profile.BufferMs, 20, 500);
        driftCorrection = profile.DriftCorrection;
        autoQueueEnabled = profile.AutoQueueEnabled;
        effectiveBufferMs = Math.Clamp(profile.BufferMs, 20, 500);
        isSelected = profile.Selected;
        AutoQueueStatusText = autoQueueEnabled
            ? $"AUTO · starting at {effectiveBufferMs} ms"
            : $"MANUAL · {bufferMs} ms";
    }

    public void SetRoutingState(bool routing) => IsRouting = routing;

    public void SetCaptureSource(string? sourceId) => IsSource = string.Equals(DeviceId, sourceId, StringComparison.OrdinalIgnoreCase);

    public void UpdateQueue(int milliseconds) => QueueMilliseconds = milliseconds;

    public void UpdateAutoQueue(int effectiveBuffer, string status)
    {
        EffectiveBufferMs = effectiveBuffer;
        AutoQueueStatusText = AutoQueueEnabled
            ? $"AUTO · {EffectiveBufferMs} ms · {status}"
            : $"MANUAL · {BufferMs} ms";
    }

    public OutputProfile ToProfile()
    {
        return new OutputProfile
        {
            Volume = Volume,
            VolumeBoostPercent = VolumeBoostPercent,
            EqBassDb = EqBassDb,
            EqLowMidDb = EqLowMidDb,
            EqMidDb = EqMidDb,
            EqPresenceDb = EqPresenceDb,
            EqTrebleDb = EqTrebleDb,
            DelayMs = DelayMs,
            BufferMs = BufferMs,
            DriftCorrection = DriftCorrection,
            AutoQueueEnabled = AutoQueueEnabled,
            Selected = IsSelected,
            SelectionConfigured = true
        };
    }

    public void NotifySelectionChanged() => OnPropertyChanged(nameof(EndpointStatus));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

internal sealed class QueueObservation
{
    private long total;

    public int Count { get; private set; }
    public int MinMs { get; private set; } = int.MaxValue;
    public int MaxMs { get; private set; }
    public int AverageMs => Count == 0 ? 0 : (int)(total / Count);

    public void Add(int milliseconds)
    {
        total += milliseconds;
        Count++;
        MinMs = Math.Min(MinMs, milliseconds);
        MaxMs = Math.Max(MaxMs, milliseconds);
    }

    public void Reset()
    {
        total = 0;
        Count = 0;
        MinMs = int.MaxValue;
        MaxMs = 0;
    }
}