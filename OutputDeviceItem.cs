using System;
using System.ComponentModel;
using NAudio.CoreAudioApi;

namespace TwinSync;

internal sealed class OutputDeviceItem : INotifyPropertyChanged
{
    private bool isSelected;
    private bool isCaptureSource;
    private int volume;
    private int delayMs;
    private int bufferMs;
    private bool driftCorrection;
    private bool queueTrimEnabled;
    private int queueMilliseconds;

    public MMDevice Device { get; }
    public string DeviceId => Device.ID;
    public string DisplayName => Device.FriendlyName;
    public QueueObservation QueueStats { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (isCaptureSource) value = false;
            Set(ref isSelected, value);
        }
    }

    public bool IsCaptureSource
    {
        get => isCaptureSource;
        set
        {
            if (!Set(ref isCaptureSource, value)) return;
            OnPropertyChanged(nameof(CanBeOutput));
            if (value) IsSelected = false;
        }
    }

    public bool CanBeOutput => !IsCaptureSource;

    public int Volume
    {
        get => volume;
        set => Set(ref volume, Math.Clamp(value, 0, 100));
    }

    public int DelayMs
    {
        get => delayMs;
        set => Set(ref delayMs, Math.Clamp(value, 0, 1500));
    }

    public int BufferMs
    {
        get => bufferMs;
        set => Set(ref bufferMs, Math.Clamp(value, 20, 500));
    }

    public bool DriftCorrection
    {
        get => driftCorrection;
        set => Set(ref driftCorrection, value);
    }

    public bool QueueTrimEnabled
    {
        get => queueTrimEnabled;
        set => Set(ref queueTrimEnabled, value);
    }

    public int QueueMilliseconds
    {
        get => queueMilliseconds;
        private set
        {
            if (!Set(ref queueMilliseconds, value)) return;
            OnPropertyChanged(nameof(QueueStatus));
        }
    }

    public string QueueStatus => QueueStats.Count == 0
        ? $"Queue: {QueueMilliseconds} ms"
        : $"Queue: {QueueMilliseconds} ms · avg {QueueStats.AverageMs} · peak {QueueStats.MaxMs} ms";

    public OutputDeviceItem(MMDevice device, OutputProfile profile)
    {
        Device = device;
        volume = profile.Volume;
        delayMs = profile.DelayMs;
        bufferMs = profile.BufferMs;
        driftCorrection = profile.DriftCorrection;
        queueTrimEnabled = profile.QueueTrimEnabled;
    }

    public OutputProfile ToProfile() => new()
    {
        Volume = Volume,
        DelayMs = DelayMs,
        BufferMs = BufferMs,
        DriftCorrection = DriftCorrection,
        QueueTrimEnabled = QueueTrimEnabled
    };

    public void ApplyProfile(OutputProfile profile)
    {
        Volume = profile.Volume;
        DelayMs = profile.DelayMs;
        BufferMs = profile.BufferMs;
        DriftCorrection = profile.DriftCorrection;
        QueueTrimEnabled = profile.QueueTrimEnabled;
    }

    public void ResetQueue()
    {
        QueueStats.Reset();
        QueueMilliseconds = 0;
        OnPropertyChanged(nameof(QueueStatus));
    }

    public void RecordQueue(int milliseconds)
    {
        QueueMilliseconds = milliseconds;
        QueueStats.Add(milliseconds);
        OnPropertyChanged(nameof(QueueStatus));
    }

    private bool Set<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged(string? propertyName) =>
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