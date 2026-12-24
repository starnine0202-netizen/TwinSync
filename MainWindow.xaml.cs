using System;
using System.Collections.Generic;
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
    private readonly DispatcherTimer meterTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer profileSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(750) };
    private readonly LearningEngine learner = new();
    private Stopwatch? sessionClock;
    private bool sessionFaulted;
    private bool pendingLearningAdjustment;
    private readonly QueueObservation queueA = new();
    private readonly QueueObservation queueB = new();
    private WasapiLoopbackCapture? capture;
    private AudioRoute? routeA, routeB;
    private bool loadingControls;
    private string ProfilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TwinSync", "profiles.json");

    public MainWindow()
    {
        InitializeComponent();
        LoadProfiles();
        meterTimer.Tick += (_, _) => UpdateQueueStatus();
        profileSaveTimer.Tick += (_, _) =>
        {
            profileSaveTimer.Stop();
            SaveProfiles();
            pendingLearningAdjustment = false;
            RecordPendingLearningAdjustments();
        };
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
        QueueCriterionDescription.Text = learner.QueueCriterionEnabled
            ? $"Queue health is included in learned-setting selection. Influence: {learner.QueueInfluencePercent}%."
            : "Queue is still measured and saved, but it does not affect learned-setting ranking.";
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshDevices();

    private void RefreshDevices()
    {
        StopRouting();
        foreach (var d in devices) d.Dispose();
        devices.Clear();
        devices.AddRange(enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active));
        SourceBox.ItemsSource = devices;
        OutputABox.ItemsSource = devices;
        OutputBBox.ItemsSource = devices;
        SourceBox.DisplayMemberPath = "FriendlyName";
        OutputABox.DisplayMemberPath = "FriendlyName";
        OutputBBox.DisplayMemberPath = "FriendlyName";
        if (devices.Count == 0) { StatusText.Text = "No active playback endpoints. Connect a device and refresh."; return; }

        MMDevice? defaultDevice = null;
        try
        {
            string id = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID;
            defaultDevice = devices.FirstOrDefault(d => d.ID == id);
        }
        catch { }
        SourceBox.SelectedItem = defaultDevice ?? devices[0];
        var choices = devices.Where(d => d.ID != ((MMDevice)SourceBox.SelectedItem).ID).ToList();
        OutputABox.SelectedItem = choices.ElementAtOrDefault(0);
        OutputBBox.SelectedItem = choices.ElementAtOrDefault(1);
        StatusText.Text = "Found " + devices.Count + " active playback endpoint(s).";
        ApplyProfileToControls(OutputABox.SelectedItem as MMDevice, true);
        ApplyProfileToControls(OutputBBox.SelectedItem as MMDevice, false);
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
            if (SourceBox.SelectedItem is not MMDevice source || OutputABox.SelectedItem is not MMDevice a || OutputBBox.SelectedItem is not MMDevice b)
                throw new InvalidOperationException("Select a source and two outputs.");
            if (source.ID == a.ID || source.ID == b.ID) throw new InvalidOperationException("Capture source must differ from both outputs.");
            if (a.ID == b.ID) throw new InvalidOperationException("Output A and Output B must be different.");

            capture = new WasapiLoopbackCapture(source);
            if (capture.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat || capture.WaveFormat.BitsPerSample != 32)
                throw new NotSupportedException("The selected loopback endpoint did not provide 32-bit float audio.");

            routeA = new AudioRoute(a, capture.WaveFormat);
            routeB = new AudioRoute(b, capture.WaveFormat);
            ApplyControlsToRoute(true);
            ApplyControlsToRoute(false);
            routeA.Faulted += Route_Faulted;
            routeB.Faulted += Route_Faulted;
            capture.DataAvailable += Capture_DataAvailable;
            capture.RecordingStopped += Capture_RecordingStopped;
            routeA.Start();
            routeB.Start();
            capture.StartRecording();
            queueA.Reset();
            queueB.Reset();
            sessionClock = Stopwatch.StartNew();
            sessionFaulted = false;
            StartButton.IsEnabled = false;
            StopButton.IsEnabled = true;
            meterTimer.Start();
            StatusText.Text = "Routing active. Volume, delay and buffer changes apply live.";
            HealthText.Text = "Both output streams started.";
        }
        catch (Exception ex) { StopRouting(); StatusText.Text = "Could not start: " + ex.Message; }
    }

    private void Capture_DataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;
        routeA?.Write(e.Buffer, e.BytesRecorded);
        routeB?.Write(e.Buffer, e.BytesRecorded);
    }

    private void Capture_RecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null) Dispatcher.BeginInvoke(new Action(() => StatusText.Text = "Capture stopped: " + e.Exception.Message));
    }

    private void Route_Faulted(string message)
    {
        Dispatcher.BeginInvoke(new Action(() => { sessionFaulted = true; HealthText.Text = "Output fault: " + message + ". The other output is not deliberately stopped."; }));
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => StopRouting();

    private void StopRouting()
    {
        meterTimer.Stop();
        profileSaveTimer.Stop();
        if (pendingLearningAdjustment) { pendingLearningAdjustment = false; RecordPendingLearningAdjustments(); }
        SaveProfiles();
        if (sessionClock != null)
        {
            double seconds = sessionClock.Elapsed.TotalSeconds;
            if (routeA != null)
            {
                var stats = queueA;
                learner.RecordSession(routeA.DeviceId, routeA.DeviceName, GetProfile(true), seconds,
                    IsQueueSessionStable(GetProfile(true), stats) && !sessionFaulted,
                    stats.AverageMs, stats.MinMs, stats.MaxMs, stats.Count);
            }
            if (routeB != null)
            {
                var stats = queueB;
                learner.RecordSession(routeB.DeviceId, routeB.DeviceName, GetProfile(false), seconds,
                    IsQueueSessionStable(GetProfile(false), stats) && !sessionFaulted,
                    stats.AverageMs, stats.MinMs, stats.MaxMs, stats.Count);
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
        if (routeA != null) { routeA.Faulted -= Route_Faulted; routeA.Dispose(); routeA = null; }
        if (routeB != null) { routeB.Faulted -= Route_Faulted; routeB.Dispose(); routeB = null; }
        if (IsInitialized) { StartButton.IsEnabled = true; StopButton.IsEnabled = false; }
    }

    private void ApplyControlsToRoute(bool first)
    {
        var route = first ? routeA : routeB;
        if (route == null) return;
        route.VolumePercent = (int)(first ? VolumeASlider.Value : VolumeBSlider.Value);
        route.DelayMs = (int)(first ? DelayASlider.Value : DelayBSlider.Value);
        route.BufferMs = (int)(first ? BufferASlider.Value : BufferBSlider.Value);
        route.DriftCorrection = (first ? DriftACheck.IsChecked : DriftBCheck.IsChecked) == true;
    }

    private void ApplyProfileToControls(MMDevice? device, bool first)
    {
        if (device == null) return;
        profiles.TryGetValue(device.ID, out var p);
        p ??= new OutputProfile();
        loadingControls = true;
        if (first) { VolumeASlider.Value = p.Volume; DelayASlider.Value = p.DelayMs; BufferASlider.Value = p.BufferMs; DriftACheck.IsChecked = p.DriftCorrection; }
        else { VolumeBSlider.Value = p.Volume; DelayBSlider.Value = p.DelayMs; BufferBSlider.Value = p.BufferMs; DriftBCheck.IsChecked = p.DriftCorrection; }
        loadingControls = false;
        ApplyControlsToRoute(first);
        UpdateLabels();
    }

    private void SaveProfile(bool first)
    {
        if (loadingControls) return;
        var device = (first ? OutputABox.SelectedItem : OutputBBox.SelectedItem) as MMDevice;
        if (device == null) return;
        profiles[device.ID] = new OutputProfile
        {
            Volume = (int)(first ? VolumeASlider.Value : VolumeBSlider.Value),
            DelayMs = (int)(first ? DelayASlider.Value : DelayBSlider.Value),
            BufferMs = (int)(first ? BufferASlider.Value : BufferBSlider.Value),
            DriftCorrection = (first ? DriftACheck.IsChecked : DriftBCheck.IsChecked) == true
        };
        pendingLearningAdjustment = true;
        profileSaveTimer.Stop();
        profileSaveTimer.Start();
    }

    private OutputProfile GetProfile(bool first) => new()
    {
        Volume = (int)(first ? VolumeASlider.Value : VolumeBSlider.Value),
        DelayMs = (int)(first ? DelayASlider.Value : DelayBSlider.Value),
        BufferMs = (int)(first ? BufferASlider.Value : BufferBSlider.Value),
        DriftCorrection = (first ? DriftACheck.IsChecked : DriftBCheck.IsChecked) == true
    };

    private void RecordPendingLearningAdjustments()
    {
        if (OutputABox.SelectedItem is MMDevice a) learner.RecordAdjustment(a.ID, a.FriendlyName, GetProfile(true));
        if (OutputBBox.SelectedItem is MMDevice b) learner.RecordAdjustment(b.ID, b.FriendlyName, GetProfile(false));
        learner.Save();
        UpdateLearningStatus();
    }

    private void ApplyLearned_Click(object sender, RoutedEventArgs e)
    {
        bool applied = false;
        if (OutputABox.SelectedItem is MMDevice a && learner.GetRecommendation(a.ID) is OutputProfile pa)
        { profiles[a.ID] = pa; ApplyProfileToControls(a, true); applied = true; }
        if (OutputBBox.SelectedItem is MMDevice b && learner.GetRecommendation(b.ID) is OutputProfile pb)
        { profiles[b.ID] = pb; ApplyProfileToControls(b, false); applied = true; }
        SaveProfiles();
        StatusText.Text = applied ? "Applied learned settings for devices with repeated stable sessions." : "Not enough stable history yet. Keep using TwinSync and adjust settings as needed.";
    }

    private void UpdateLearningStatus()
    {
        if (!IsInitialized) return;
        LearningText.Text = learner.Enabled
            ? $"Local learning ON · {learner.LearnedDeviceCount} device(s) with stable learned settings · {learner.AdjustmentCount} adjustments · {learner.SessionCount} sessions"
            : "Local learning is paused.";
    }

    private void UpdateLabels()
    {
        VolumeAText.Text = ((int)VolumeASlider.Value) + "%";
        VolumeBText.Text = ((int)VolumeBSlider.Value) + "%";
        DelayAText.Text = ((int)DelayASlider.Value) + " ms";
        DelayBText.Text = ((int)DelayBSlider.Value) + " ms";
        BufferAText.Text = ((int)BufferASlider.Value) + " ms";
        BufferBText.Text = ((int)BufferBSlider.Value) + " ms";
    }

    private void UpdateQueueStatus()
    {
        if (routeA != null)
        {
            int queueMs = routeA.QueuedMilliseconds;
            queueA.Add(queueMs);
            QueueAText.Text = "Queue: " + queueMs + " ms";
        }
        else QueueAText.Text = "Queue: --";

        if (routeB != null)
        {
            int queueMs = routeB.QueuedMilliseconds;
            queueB.Add(queueMs);
            QueueBText.Text = "Queue: " + queueMs + " ms";
        }
        else QueueBText.Text = "Queue: --";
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

    // XAML applies initial Slider values before all named controls are available.
    // Ignore those construction-time events; normal user changes are handled after the window loads.
    private void VolumeA_Changed(object s, RoutedPropertyChangedEventArgs<double> e) { if (!IsLoaded || loadingControls) return; UpdateLabels(); ApplyControlsToRoute(true); SaveProfile(true); }
    private void VolumeB_Changed(object s, RoutedPropertyChangedEventArgs<double> e) { if (!IsLoaded || loadingControls) return; UpdateLabels(); ApplyControlsToRoute(false); SaveProfile(false); }
    private void DelayA_Changed(object s, RoutedPropertyChangedEventArgs<double> e) { if (!IsLoaded || loadingControls) return; UpdateLabels(); ApplyControlsToRoute(true); SaveProfile(true); }
    private void DelayB_Changed(object s, RoutedPropertyChangedEventArgs<double> e) { if (!IsLoaded || loadingControls) return; UpdateLabels(); ApplyControlsToRoute(false); SaveProfile(false); }
    private void BufferA_Changed(object s, RoutedPropertyChangedEventArgs<double> e) { if (!IsLoaded || loadingControls) return; UpdateLabels(); ApplyControlsToRoute(true); SaveProfile(true); }
    private void BufferB_Changed(object s, RoutedPropertyChangedEventArgs<double> e) { if (!IsLoaded || loadingControls) return; UpdateLabels(); ApplyControlsToRoute(false); SaveProfile(false); }
    private void DriftA_Changed(object s, RoutedEventArgs e) { if (!IsLoaded || loadingControls) return; ApplyControlsToRoute(true); SaveProfile(true); }
    private void DriftB_Changed(object s, RoutedEventArgs e) { if (!IsLoaded || loadingControls) return; ApplyControlsToRoute(false); SaveProfile(false); }
    private void OutputA_SelectionChanged(object s, SelectionChangedEventArgs e) { if (IsInitialized) ApplyProfileToControls(OutputABox.SelectedItem as MMDevice, true); }
    private void OutputB_SelectionChanged(object s, SelectionChangedEventArgs e) { if (IsInitialized) ApplyProfileToControls(OutputBBox.SelectedItem as MMDevice, false); }

    private void Test_Click(object sender, RoutedEventArgs e)
    {
        if (routeA == null || routeB == null) { StatusText.Text = "Start routing first, then run the test tone."; return; }
        routeA.PlayTestTone();
        routeB.PlayTestTone();
        StatusText.Text = "Queued a short 660 Hz test tone on both outputs.";
    }

    protected override void OnClosed(EventArgs e)
    {
        StopRouting();
        foreach (var d in devices) d.Dispose();
        enumerator.Dispose();
        profileSaveTimer.Stop();
        SaveProfiles();
        learner.Save();
        base.OnClosed(e);
    }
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

internal sealed class OutputProfile
{
    public int Volume { get; set; } = 100;
    public int DelayMs { get; set; } = 0;
    public int BufferMs { get; set; } = 100;
    public bool DriftCorrection { get; set; } = true;
}
