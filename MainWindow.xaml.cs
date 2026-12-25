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
    private WasapiLoopbackCapture? capture;
    private AudioRoute? routeA, routeB;
    private AudioGapDetector? gapDetector;
    private bool loadingControls;
    private string ProfilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TwinSync", "profiles.json");

    public MainWindow()
    {
        InitializeComponent();
        LoadProfiles();
        meterTimer.Tick += (_, _) => UpdateQueueStatus();
        RefreshDevices();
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
            gapDetector = new AudioGapDetector(capture.WaveFormat);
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
            StartButton.IsEnabled = false;
            StopButton.IsEnabled = true;
            meterTimer.Start();
            StatusText.Text = "Routing active. Gap detection and queue protection are live.";
            GapStatusText.Text = "Analyzing input: RMS threshold -50 dBFS · minimum gap 250 ms.";
            HealthText.Text = "Both output streams started.";
        }
        catch (Exception ex) { StopRouting(); StatusText.Text = "Could not start: " + ex.Message; }
    }

    private void Capture_DataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;
        gapDetector?.Analyze(e.Buffer, 0, e.BytesRecorded);
        routeA?.Write(e.Buffer, e.BytesRecorded);
        routeB?.Write(e.Buffer, e.BytesRecorded);
    }

    private void Capture_RecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null) Dispatcher.BeginInvoke(new Action(() => StatusText.Text = "Capture stopped: " + e.Exception.Message));
    }

    private void Route_Faulted(string message)
    {
        Dispatcher.BeginInvoke(new Action(() => HealthText.Text = "Output fault: " + message + ". The other output is not deliberately stopped."));
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => StopRouting();

    private void StopRouting()
    {
        meterTimer.Stop();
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
        gapDetector = null;
        if (IsInitialized) { StartButton.IsEnabled = true; StopButton.IsEnabled = false; UpdateQueueStatus(); }
    }

    private void ApplyControlsToRoute(bool first)
    {
        var route = first ? routeA : routeB;
        if (route == null) return;
        route.VolumePercent = (int)(first ? VolumeASlider.Value : VolumeBSlider.Value);
        route.DelayMs = (int)(first ? DelayASlider.Value : DelayBSlider.Value);
        route.BufferMs = (int)(first ? BufferASlider.Value : BufferBSlider.Value);
        route.DriftCorrection = (first ? DriftACheck.IsChecked : DriftBCheck.IsChecked) == true;
        route.QueueTrimEnabled = (first ? QueueTrimACheck.IsChecked : QueueTrimBCheck.IsChecked) == true;
    }

    private void ApplyProfileToControls(MMDevice? device, bool first)
    {
        if (device == null) return;
        profiles.TryGetValue(device.ID, out var p);
        p ??= new OutputProfile();
        loadingControls = true;
        if (first)
        {
            VolumeASlider.Value = p.Volume; DelayASlider.Value = p.DelayMs; BufferASlider.Value = p.BufferMs;
            DriftACheck.IsChecked = p.DriftCorrection; QueueTrimACheck.IsChecked = p.QueueTrimEnabled;
        }
        else
        {
            VolumeBSlider.Value = p.Volume; DelayBSlider.Value = p.DelayMs; BufferBSlider.Value = p.BufferMs;
            DriftBCheck.IsChecked = p.DriftCorrection; QueueTrimBCheck.IsChecked = p.QueueTrimEnabled;
        }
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
            DriftCorrection = (first ? DriftACheck.IsChecked : DriftBCheck.IsChecked) == true,
            QueueTrimEnabled = (first ? QueueTrimACheck.IsChecked : QueueTrimBCheck.IsChecked) == true
        };
        SaveProfiles();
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
        QueueAText.Text = routeA == null ? "Queue: --" :
            $"Queue: {routeA.QueuedMilliseconds} ms / target {routeA.QueueTargetMilliseconds} ms · peak {routeA.PeakQueueMilliseconds} ms · trimmed {routeA.QueueTrimmedMilliseconds} ms ({routeA.QueueTrimEvents} events)";
        QueueBText.Text = routeB == null ? "Queue: --" :
            $"Queue: {routeB.QueuedMilliseconds} ms / target {routeB.QueueTargetMilliseconds} ms · peak {routeB.PeakQueueMilliseconds} ms · trimmed {routeB.QueueTrimmedMilliseconds} ms ({routeB.QueueTrimEvents} events)";

        if (gapDetector == null)
        {
            GapStatusText.Text = "Input gap detector: waiting · -50 dBFS threshold · 250 ms minimum";
            return;
        }

        AudioGapSnapshot gap = gapDetector.Snapshot;
        string state = gap.IsSilent
            ? (gap.GapDetected ? $"GAP detected ({gap.CurrentGapMs} ms)" : $"quiet input ({gap.CurrentGapMs} ms)")
            : "signal present";
        GapStatusText.Text = $"Input: {state} · last gap {gap.LastGapMs} ms · total gaps {gap.DetectedGapCount} · RMS {gap.RmsDbFs:F1} dBFS";
    }

    // Ignore construction-time Slider events; normal changes apply live after the window loads.
    private void VolumeA_Changed(object s, RoutedPropertyChangedEventArgs<double> e) { if (!IsLoaded || loadingControls) return; UpdateLabels(); ApplyControlsToRoute(true); SaveProfile(true); }
    private void VolumeB_Changed(object s, RoutedPropertyChangedEventArgs<double> e) { if (!IsLoaded || loadingControls) return; UpdateLabels(); ApplyControlsToRoute(false); SaveProfile(false); }
    private void DelayA_Changed(object s, RoutedPropertyChangedEventArgs<double> e) { if (!IsLoaded || loadingControls) return; UpdateLabels(); ApplyControlsToRoute(true); SaveProfile(true); }
    private void DelayB_Changed(object s, RoutedPropertyChangedEventArgs<double> e) { if (!IsLoaded || loadingControls) return; UpdateLabels(); ApplyControlsToRoute(false); SaveProfile(false); }
    private void BufferA_Changed(object s, RoutedPropertyChangedEventArgs<double> e) { if (!IsLoaded || loadingControls) return; UpdateLabels(); ApplyControlsToRoute(true); SaveProfile(true); }
    private void BufferB_Changed(object s, RoutedPropertyChangedEventArgs<double> e) { if (!IsLoaded || loadingControls) return; UpdateLabels(); ApplyControlsToRoute(false); SaveProfile(false); }
    private void DriftA_Changed(object s, RoutedEventArgs e) { if (!IsLoaded || loadingControls) return; ApplyControlsToRoute(true); SaveProfile(true); }
    private void DriftB_Changed(object s, RoutedEventArgs e) { if (!IsLoaded || loadingControls) return; ApplyControlsToRoute(false); SaveProfile(false); }
    private void QueueTrimA_Changed(object s, RoutedEventArgs e) { if (!IsLoaded || loadingControls) return; ApplyControlsToRoute(true); SaveProfile(true); }
    private void QueueTrimB_Changed(object s, RoutedEventArgs e) { if (!IsLoaded || loadingControls) return; ApplyControlsToRoute(false); SaveProfile(false); }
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
        SaveProfiles();
        base.OnClosed(e);
    }
}

internal sealed class OutputProfile
{
    public int Volume { get; set; } = 100;
    public int DelayMs { get; set; } = 0;
    public int BufferMs { get; set; } = 100;
    public bool DriftCorrection { get; set; } = true;
    public bool QueueTrimEnabled { get; set; } = true;
}
