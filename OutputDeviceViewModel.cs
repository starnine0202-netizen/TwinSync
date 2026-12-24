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
    private int delayMs;
    private int bufferMs;
    private bool driftCorrection;
    private int queueMilliseconds = -1;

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

    public event PropertyChangedEventHandler? PropertyChanged;

    public OutputDeviceViewModel(MMDevice device, OutputProfile profile)
    {
        Device = device;
        volume = Math.Clamp(profile.Volume, 0, 100);
        delayMs = Math.Clamp(profile.DelayMs, 0, 1500);
        bufferMs = Math.Clamp(profile.BufferMs, 20, 500);
        driftCorrection = profile.DriftCorrection;
        isSelected = profile.Selected;
    }

    public void SetRoutingState(bool routing) => IsRouting = routing;

    public void SetCaptureSource(string? sourceId) => IsSource = string.Equals(DeviceId, sourceId, StringComparison.OrdinalIgnoreCase);

    public void UpdateQueue(int milliseconds) => QueueMilliseconds = milliseconds;

    public OutputProfile ToProfile()
    {
        return new OutputProfile
        {
            Volume = Volume,
            DelayMs = DelayMs,
            BufferMs = BufferMs,
            DriftCorrection = DriftCorrection,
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