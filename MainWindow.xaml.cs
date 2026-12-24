using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace TwinSync;

public partial class MainWindow : Window
{
    private readonly MMDeviceEnumerator enumerator = new();
    private readonly List<MMDevice> devices = new();
    private readonly Dictionary<string, OutputProfile> profiles = new();
    private readonly Dictionary<string, AudioRoute> routes = new();
    private readonly HashSet<string> pendingLearningDevices = new();
    private readonly ObservableCollection<OutputDeviceViewModel> outputDevices = new();
    private readonly DispatcherTimer meterTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer profileSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(750) };
    private readonly LearningEngine learner = new();
    private WasapiLoopbackCapture? capture;
    private Stopwatch? sessionClock;
    private bool sessionFaulted;
    private string ProfilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TwinSync", "profiles.json");

    public MainWindow()
    {
        InitializeComponent();
        OutputDevicesList.ItemsSource = outputDevices;
        LoadProfiles();
        meterTimer.Tick += (_, _) => UpdateQueueStatus();
        profileSaveTimer.Tick += (_, _) => { profileSaveTimer.Stop(); SaveProfiles(); RecordPendingAdjustments(); };
        LearningCheck.IsChecked = learner.Enabled;
        QueueCriterionCheck.IsChecked = learner.QueueCriterionEnabled;
        QueueInfluenceSlider.Value = learner.QueueInfluencePercent;
        UpdateQueueCriterionLabel();
        RefreshDevices();
        UpdateLearningStatus();
    }

    private void LoadProfiles()
    {
        try
        {
            if (File.Exists(ProfilePath))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, OutputProfile>>(File.ReadAllText(ProfilePath));
                if (loaded != null) foreach (var pair in loaded) profiles[pair.Key] = pair.Value;
            }
        }
        catch { profiles.Clear(); }
    }

    private void SaveProfiles()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ProfilePath)!);
            File.WriteAllText(ProfilePath, JsonSerializer.Serialize(profiles, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { StatusText.Text = "Profile save failed: " + ex.Message; }
    }

    private void ScheduleProfileSave()
    {
        profileSaveTimer.Stop();
        profileSaveTimer.Start();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshDevices();

    private void RefreshDevices()
    {
        StopRouting();
        foreach (var d in devices) d.Dispose();
        devices.Clear();
        outputDevices.Clear();
        devices.AddRange(enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active));
        SourceBox.ItemsSource = devices;
        SourceBox.DisplayMemberPath = "FriendlyName";
        if (devices.Count == 0)
        {
            StatusText.Text = "No active playback endpoints. Connect a device and refresh.";
            return;
        }

        MMDevice? defaultDevice = null;
        try
        {
            string id = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID;
            defaultDevice = devices.FirstOrDefault(d => d.ID == id);
        }
        catch { }
        SourceBox.SelectedItem = defaultDevice ?? devices[0];

        foreach (var device in devices)
        {
            if (!profiles.TryGetValue(device.ID, out var profile))
            {
                profile = new OutputProfile();
                profiles[device.ID] = profile;
            }
            var vm = new OutputDeviceViewModel(device, profile);
            vm.PropertyChanged += OutputDevice_PropertyChanged;
            outputDevices.Add(vm);
        }

        if (!profiles.Values.Any(p => p.SelectionConfigured))
        {
            foreach (var vm in outputDevices.Where(d => d.DeviceId != ((MMDevice)SourceBox.SelectedItem).ID).Take(2))
                vm.IsSelected = true;
        }
        UpdateCaptureSource();
        StatusText.Text = $"Found {devices.Count} active playback endpoints. Tick any devices to route audio.";
    }

    private void OutputDevice_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not OutputDeviceViewModel vm) return;
        if (e.PropertyName == nameof(OutputDeviceViewModel.IsSelected))
        {
            profiles[vm.DeviceId] = vm.ToProfile();
            ScheduleProfileSave();
            return;
        }
        if (e.PropertyName is nameof(OutputDeviceViewModel.Volume) or nameof(OutputDeviceViewModel.DelayMs)
            or nameof(OutputDeviceViewModel.BufferMs) or nameof(OutputDeviceViewModel.DriftCorrection))
        {
            profiles[vm.DeviceId] = vm.ToProfile();
            pendingLearningDevices.Add(vm.DeviceId);
            if (routes.TryGetValue(vm.DeviceId, out var route))
            {
                route.VolumePercent = vm.Volume;
                route.DelayMs = vm.DelayMs;
                route.BufferMs = vm.BufferMs;
                route.DriftCorrection = vm.DriftCorrection;
            }
            ScheduleProfileSave();
        }
    }

    private void UpdateCaptureSource()
    {
        string? sourceId = (SourceBox.SelectedItem as MMDevice)?.ID;
        foreach (var vm in outputDevices)
        {
            vm.SetCaptureSource(sourceId);
            if (vm.IsSource && vm.IsSelected) vm.IsSelected = false;
        }
    }

    private void Source_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) UpdateCaptureSource();
    }

    private void Bluetooth_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); }
        catch (Exception ex) { StatusText.Text = "Could not open Bluetooth settings: " + ex.Message; }
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (SourceBox.SelectedItem is not MMDevice source)
                throw new InvalidOperationException("Select a capture source.");
            var selected = outputDevices.Where(d => d.IsSelected && d.DeviceId != source.ID).ToList();
            if (selected.Count == 0)
                throw new InvalidOperationException("Tick at least one output. Capture source cannot also be an output.");

            capture = new WasapiLoopbackCapture(source);
            if (capture.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat || capture.WaveFormat.BitsPerSample != 32)
                throw new NotSupportedException("The selected loopback endpoint did not provide 32-bit float audio.");

            foreach (var vm in selected)
            {
                var route = new AudioRoute(vm.Device, capture.WaveFormat)
                {
                    VolumePercent = vm.Volume,
                    DelayMs = vm.DelayMs,
                    BufferMs = vm.BufferMs,
                    DriftCorrection = vm.DriftCorrection
                };
                route.Faulted += Route_Faulted;
                route.Start();
                routes.Add(vm.DeviceId, route);
                vm.SetRoutingState(true);
                vm.Observation.Reset();
            }
            capture.DataAvailable += Capture_DataAvailable;
            capture.RecordingStopped += Capture_RecordingStopped;
            capture.StartRecording();
            sessionClock = Stopwatch.StartNew();
            sessionFaulted = false;
            foreach (var vm in outputDevices) vm.SetRoutingState(true);
            SourceBox.IsEnabled = false;
            StartButton.IsEnabled = false;
            StopButton.IsEnabled = true;
            RefreshDevicesButton.IsEnabled = false;
            meterTimer.Start();
            StatusText.Text = $"Routing active to {routes.Count} output(s). Manual controls remain available.";
            HealthText.Text = "One shared capture stream · independent per-device queues and settings.";
        }
        catch (Exception ex)
        {
            StopRouting();
            StatusText.Text = "Could not start: " + ex.Message;
        }
    }

    private void Capture_DataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;
        foreach (var route in routes.Values) route.Write(e.Buffer, e.BytesRecorded);
    }

    private void Capture_RecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
            Dispatcher.BeginInvoke(new Action(() => StatusText.Text = "Capture stopped: " + e.Exception.Message));
    }

    private void Route_Faulted(string message)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            sessionFaulted = true;
            HealthText.Text = "Output fault: " + message + ". Other outputs remain active.";
        }));
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => StopRouting();

    private void StopRouting()
    {
        meterTimer.Stop();
        profileSaveTimer.Stop();
        SaveProfiles();
        RecordPendingAdjustments();
        if (sessionClock != null)
        {
            double seconds = sessionClock.Elapsed.TotalSeconds;
            foreach (var pair in routes)
            {
                var vm = outputDevices.FirstOrDefault(d => d.DeviceId == pair.Key);
                if (vm == null) continue;
                var q = vm.Observation;
                var settings = vm.ToProfile();
                learner.RecordSession(pair.Key, vm.Name, settings, seconds,
                    !sessionFaulted && IsQueueSessionStable(settings, q),
                    q.AverageMs, q.Count == 0 ? 0 : q.MinMs, q.MaxMs, q.Count);
            }
            learner.Save();
            sessionClock.Stop();
            sessionClock = null;
            UpdateLearningStatus();
        }
        if (capture != null)
        {
            capture.DataAvailable -= Capture_DataAvailable;
            capture.RecordingStopped -= Capture_RecordingStopped;
            try { capture.StopRecording(); } catch { }
            capture.Dispose();
            capture = null;
        }
        foreach (var vm in outputDevices) vm.SetRoutingState(false);
        foreach (var pair in routes.ToArray())
        {
            pair.Value.Faulted -= Route_Faulted;
            pair.Value.Dispose();
            outputDevices.FirstOrDefault(d => d.DeviceId == pair.Key)?.SetRoutingState(false);
        }
        routes.Clear();
        if (IsInitialized)
        {
            SourceBox.IsEnabled = true;
            StartButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            RefreshDevicesButton.IsEnabled = true;
        }
    }

    private void RecordPendingAdjustments()
    {
        if (!learner.Enabled || pendingLearningDevices.Count == 0) return;
        foreach (string id in pendingLearningDevices)
        {
            var vm = outputDevices.FirstOrDefault(d => d.DeviceId == id);
            if (vm != null) learner.RecordAdjustment(id, vm.Name, vm.ToProfile());
        }
        pendingLearningDevices.Clear();
        learner.Save();
        UpdateLearningStatus();
    }

    private void UpdateQueueStatus()
    {
        foreach (var pair in routes)
        {
            var vm = outputDevices.FirstOrDefault(d => d.DeviceId == pair.Key);
            if (vm == null) continue;
            int ms = pair.Value.QueuedMilliseconds;
            vm.Observation.Add(ms);
            vm.UpdateQueue(ms);
        }
    }

    private static bool IsQueueSessionStable(OutputProfile settings, QueueObservation queue)
    {
        if (queue.Count < 8) return false;
        int target = settings.DelayMs + settings.BufferMs;
        int tolerance = Math.Max(60, settings.BufferMs * 3 / 4);
        int allowedPeak = target + Math.Max(300, settings.BufferMs * 2);
        return Math.Abs(queue.AverageMs - target) <= tolerance &&
               queue.MaxMs <= allowedPeak &&
               queue.MaxMs - queue.MinMs <= Math.Max(450, settings.BufferMs * 3);
    }

    private void Test_Click(object sender, RoutedEventArgs e)
    {
        if (routes.Count == 0)
        {
            StatusText.Text = "Start routing first, then run the test tone.";
            return;
        }
        foreach (var route in routes.Values) route.PlayTestTone();
        StatusText.Text = $"Queued a short test tone on {routes.Count} selected output(s).";
    }

    private void ApplyLearned_Click(object sender, RoutedEventArgs e)
    {
        int applied = 0;
        foreach (var vm in outputDevices.Where(d => d.IsSelected))
        {
            var recommendation = learner.GetRecommendation(vm.DeviceId);
            if (recommendation == null) continue;
            vm.Volume = recommendation.Volume;
            vm.DelayMs = recommendation.DelayMs;
            vm.BufferMs = recommendation.BufferMs;
            vm.DriftCorrection = recommendation.DriftCorrection;
            applied++;
        }
        SaveProfiles();
        StatusText.Text = applied > 0 ? $"Applied learned manual profiles to {applied} selected device(s)." :
            "Not enough repeated stable sessions yet. Manual settings remain unchanged.";
    }

    private void Learning_Changed(object sender, RoutedEventArgs e)
    {
        learner.Enabled = LearningCheck.IsChecked == true;
        learner.Save();
        UpdateLearningStatus();
    }

    private void QueueCriterion_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        learner.QueueCriterionEnabled = QueueCriterionCheck.IsChecked == true;
        learner.Save();
        UpdateQueueCriterionLabel();
    }

    private void QueueInfluence_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        learner.QueueInfluencePercent = (int)QueueInfluenceSlider.Value;
        learner.Save();
        UpdateQueueCriterionLabel();
    }

    private void UpdateQueueCriterionLabel()
    {
        if (!IsInitialized) return;
        QueueInfluenceText.Text = $"{(int)QueueInfluenceSlider.Value}% influence";
        QueueCriterionDescription.Text = learner.QueueCriterionEnabled ?
            $"Queue health is included in learned-setting selection. Influence: {learner.QueueInfluencePercent}%." :
            "Queue is still measured and saved, but it does not affect learned-setting ranking.";
    }

    private void UpdateLearningStatus()
    {
        if (!IsInitialized) return;
        LearningText.Text = learner.Enabled ?
            $"Local learning ON · {learner.LearnedDeviceCount} device(s) with stable learned settings · {learner.AdjustmentCount} adjustments · {learner.SessionCount} sessions" :
            "Local learning is paused.";
    }

    protected override void OnClosed(EventArgs e)
    {
        StopRouting();
        foreach (var d in devices) d.Dispose();
        enumerator.Dispose();
        learner.Save();
        base.OnClosed(e);
    }
}

internal sealed class OutputProfile
{
    public int Volume { get; set; } = 100;
    public int DelayMs { get; set; }
    public int BufferMs { get; set; } = 100;
    public bool DriftCorrection { get; set; } = true;
    public bool Selected { get; set; }
    public bool SelectionConfigured { get; set; }
}