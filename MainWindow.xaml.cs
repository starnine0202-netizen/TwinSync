using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using TwinSync.ExperimentalAudioEngine;
using NAudio.Wave;

namespace TwinSync;

public partial class MainWindow : Window
{
    private readonly MMDeviceEnumerator enumerator = new();
    private readonly List<MMDevice> devices = new();
    private readonly Dictionary<string, OutputProfile> profiles = new();
    private readonly Dictionary<string, CaptureSourceProfile> captureProfiles = new();
    private readonly RouteRegistry<AudioRoute> routes = new();
    private readonly HashSet<string> pendingLearningDevices = new();
    private readonly ObservableCollection<OutputDeviceViewModel> outputDevices = new();
    private readonly DispatcherTimer meterTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer autoSyncTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer profileSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(750) };
    private readonly DispatcherTimer reconnectTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly LearningEngine learner = new();
    private ConfigurableLoopbackCapture? capture;
    private Stopwatch? sessionClock;
    private MasterAudioClock? masterAudioClock;
    private long capturePacketCount;
    private long latestCapturePacketFirstFrame = -1;
    private long latestCapturePacketTimestampTicks;
    private bool sessionFaulted;
    private bool captureFaultHandling;
    private bool applyingCaptureSettings;
    private bool pendingCaptureAdjustment;
    private bool autoResyncEnabled = true;
    private int captureGainPercent = 100;
    private string? activeCaptureSourceId;
    private string activeCaptureSourceName = "";
    private int activeCaptureBufferMs = 100;
    private string ProfilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TwinSync", "profiles.json");
    private string CaptureProfilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TwinSync", "capture-sources.json");

    public MainWindow()
    {
        InitializeComponent();
        OutputDevicesList.ItemsSource = outputDevices;
        LoadProfiles();
        LoadCaptureProfiles();
        meterTimer.Tick += (_, _) => UpdateQueueStatus();
        autoSyncTimer.Tick += AutoSync_Tick;
        reconnectTimer.Tick += ReconnectTimer_Tick;
        profileSaveTimer.Tick += (_, _) =>
        {
            profileSaveTimer.Stop();
            SaveProfiles();
            SaveCaptureProfiles();
            RecordPendingAdjustments();
            RecordPendingCaptureAdjustment();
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


    private void LoadCaptureProfiles()
    {
        try
        {
            if (!File.Exists(CaptureProfilePath)) return;
            var loaded = JsonSerializer.Deserialize<Dictionary<string, CaptureSourceProfile>>(File.ReadAllText(CaptureProfilePath));
            if (loaded != null)
                foreach (var pair in loaded) captureProfiles[pair.Key] = pair.Value;
        }
        catch { captureProfiles.Clear(); }
    }

    private void SaveCaptureProfiles()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CaptureProfilePath)!);
            File.WriteAllText(CaptureProfilePath, JsonSerializer.Serialize(captureProfiles, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { StatusText.Text = "Capture profile save failed: " + ex.Message; }
    }

    private CaptureSourceProfile GetCaptureProfile(string deviceId)
    {
        if (!captureProfiles.TryGetValue(deviceId, out var profile))
        {
            profile = new CaptureSourceProfile();
            captureProfiles[deviceId] = profile;
        }
        profile.GainPercent = Math.Clamp(profile.GainPercent, 0, 150);
        profile.BufferMs = Math.Clamp(profile.BufferMs, 40, 250);
        return profile;
    }

    private void ApplyCaptureProfileToControls()
    {
        if (SourceBox.SelectedItem is not MMDevice source)
        {
            CaptureSourceStatusText.Text = "Select a playback endpoint for loopback capture.";
            return;
        }

        var profile = GetCaptureProfile(source.ID);
        applyingCaptureSettings = true;
        try
        {
            CaptureGainSlider.Value = profile.GainPercent;
            CaptureBufferSlider.Value = profile.BufferMs;
            Volatile.Write(ref captureGainPercent, profile.GainPercent);
            CaptureGainValueText.Text = $"{profile.GainPercent}%";
            CaptureBufferValueText.Text = $"{profile.BufferMs} ms";
        }
        finally
        {
            applyingCaptureSettings = false;
        }
        UpdateCaptureSourceStatus();
    }

    private void CaptureGain_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        CaptureSettings_Changed();

    private void CaptureBuffer_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        CaptureSettings_Changed();

    private void CaptureSettings_Changed()
    {
        if (!IsLoaded || applyingCaptureSettings || SourceBox.SelectedItem is not MMDevice source) return;

        var profile = GetCaptureProfile(source.ID);
        profile.GainPercent = (int)Math.Round(CaptureGainSlider.Value);
        profile.BufferMs = (int)Math.Round(CaptureBufferSlider.Value);
        Volatile.Write(ref captureGainPercent, profile.GainPercent);
        CaptureGainValueText.Text = $"{profile.GainPercent}%";
        CaptureBufferValueText.Text = $"{profile.BufferMs} ms";
        pendingCaptureAdjustment = true;
        UpdateCaptureSourceStatus();
        ScheduleProfileSave();
    }

    private void UpdateCaptureSourceStatus()
    {
        if (SourceBox.SelectedItem is not MMDevice source)
        {
            CaptureSourceStatusText.Text = "No capture source selected.";
            return;
        }

        int gain = (int)Math.Round(CaptureGainSlider.Value);
        int buffer = (int)Math.Round(CaptureBufferSlider.Value);
        CaptureSourceStatusText.Text = capture == null
            ? $"READY · {source.FriendlyName} · requested engine buffer {buffer} ms"
            : $"CAPTURING · {activeCaptureSourceName} · requested engine buffer {activeCaptureBufferMs} ms";
        CaptureLearningText.Text = learner.Enabled
            ? $"Capture source profile is saved locally · {learner.LearnedCaptureSourceCount} source(s) with stable learned settings · current gain {gain}%"
            : "Capture-source learning is paused. Manual settings are still saved.";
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
        ApplyCaptureProfileToControls();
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
        if (e.PropertyName == nameof(OutputDeviceViewModel.AutoQueueEnabled))
        {
            profiles[vm.DeviceId] = vm.ToProfile();
            if (routes.TryGetValue(vm.DeviceId, out var activeRoute))
            {
                activeRoute.SetAutoQueueEnabled(vm.AutoQueueEnabled, vm.BufferMs);
                vm.UpdateAutoQueue(activeRoute.EffectiveBufferMs,
                    vm.AutoQueueEnabled ? "warming up" : "manual buffer restored");
            }
            pendingLearningDevices.Add(vm.DeviceId);
            ScheduleProfileSave();
            return;
        }
        if (e.PropertyName is nameof(OutputDeviceViewModel.Volume) or nameof(OutputDeviceViewModel.VolumeBoostPercent)
            or nameof(OutputDeviceViewModel.EqBassDb) or nameof(OutputDeviceViewModel.EqLowMidDb)
            or nameof(OutputDeviceViewModel.EqMidDb) or nameof(OutputDeviceViewModel.EqPresenceDb)
            or nameof(OutputDeviceViewModel.EqTrebleDb) or nameof(OutputDeviceViewModel.DelayMs)
            or nameof(OutputDeviceViewModel.BufferMs) or nameof(OutputDeviceViewModel.DriftCorrection))
        {
            profiles[vm.DeviceId] = vm.ToProfile();
            pendingLearningDevices.Add(vm.DeviceId);
            if (routes.TryGetValue(vm.DeviceId, out var route))
            {
                route.VolumePercent = vm.Volume;
                route.SetAudioEnhancement(vm.VolumeBoostPercent, vm.EqBassDb, vm.EqLowMidDb,
                    vm.EqMidDb, vm.EqPresenceDb, vm.EqTrebleDb);
                route.DelayMs = vm.DelayMs;
                if (e.PropertyName == nameof(OutputDeviceViewModel.BufferMs))
                    route.SetManualBuffer(vm.BufferMs);
                route.DriftCorrection = vm.DriftCorrection;
                vm.UpdateAutoQueue(route.EffectiveBufferMs,
                    route.AutoQueueEnabled ? "manual base changed · recalibrating" : "manual mode");
            }
            if (e.PropertyName == nameof(OutputDeviceViewModel.DriftCorrection))
                UpdateAutoSyncToggleUi();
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
        if (IsInitialized) ApplyCaptureProfileToControls();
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
        // One toggle button: while active, the same button safely stops the session.
        if (sessionClock != null || capture != null || routes.Count > 0)
        {
            StopRouting();
            return;
        }

        try
        {
            if (SourceBox.SelectedItem is not MMDevice source)
                throw new InvalidOperationException("Select a capture source.");
            var selected = outputDevices.Where(d => d.IsSelected && d.DeviceId != source.ID).ToList();
            if (selected.Count == 0)
                throw new InvalidOperationException("Tick at least one output. Capture source cannot also be an output.");

            var sourceProfile = GetCaptureProfile(source.ID);
            activeCaptureSourceId = source.ID;
            activeCaptureSourceName = source.FriendlyName;
            activeCaptureBufferMs = sourceProfile.BufferMs;
            Volatile.Write(ref captureGainPercent, sourceProfile.GainPercent);
            capture = new ConfigurableLoopbackCapture(source, sourceProfile.BufferMs);
            if (capture.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat || capture.WaveFormat.BitsPerSample != 32)
                throw new NotSupportedException("The selected loopback endpoint did not provide 32-bit float audio.");

            var startupFailures = new List<string>();
            foreach (var vm in selected)
            {
                AudioRoute? route = null;
                try
                {
                    route = new AudioRoute(vm.Device, capture.WaveFormat)
                    {
                        VolumePercent = vm.Volume,
                        DelayMs = vm.DelayMs,
                        BufferMs = vm.BufferMs,
                        DriftCorrection = vm.DriftCorrection
                    };
                    route.SetAudioEnhancement(vm.VolumeBoostPercent, vm.EqBassDb, vm.EqLowMidDb,
                        vm.EqMidDb, vm.EqPresenceDb, vm.EqTrebleDb);
                    route.Faulted += Route_Faulted;
                    route.SetAutoQueueEnabled(vm.AutoQueueEnabled, vm.BufferMs);
                    vm.UpdateAutoQueue(route.EffectiveBufferMs,
                        vm.AutoQueueEnabled ? "warming up" : "manual mode");

                    if (!routes.TryAdd(vm.DeviceId, route))
                        throw new InvalidOperationException($"An audio route already exists for {vm.Name}.");

                    route.Start();
                    vm.SetRoutingState(true);
                    vm.Observation.Reset();
                    route = null; // The registry owns this successfully started route.
                }
                catch (Exception ex)
                {
                    if (route != null)
                    {
                        routes.TryRemove(vm.DeviceId, route, out _);
                        route.Faulted -= Route_Faulted;
                        route.Dispose();
                    }
                    vm.SetRoutingState(false);
                    startupFailures.Add($"{vm.Name}: {ex.Message}");
                }
            }

            if (routes.Count == 0)
                throw new InvalidOperationException("None of the selected output devices could be started. " +
                    string.Join(" | ", startupFailures));
            masterAudioClock = new MasterAudioClock(capture.WaveFormat.SampleRate);
            masterAudioClock.Start(Stopwatch.GetTimestamp());
            Interlocked.Exchange(ref capturePacketCount, 0);
            Interlocked.Exchange(ref latestCapturePacketFirstFrame, -1);
            Interlocked.Exchange(ref latestCapturePacketTimestampTicks, 0);

            capture.DataAvailable += Capture_DataAvailable;
            capture.RecordingStopped += Capture_RecordingStopped;
            capture.StartRecording();
            sessionClock = Stopwatch.StartNew();
            sessionFaulted = startupFailures.Count > 0;
            SourceBox.IsEnabled = false;
            CaptureBufferSlider.IsEnabled = false;
            ApplyLearnedCaptureButton.IsEnabled = false;
            UpdateCaptureSourceStatus();
            StartButton.IsEnabled = true;
            StartButton.Content = "Stop Audio Routing";
            AutoSyncToggleButton.IsEnabled = true;
            UpdateAutoSyncToggleUi();
            RefreshDevicesButton.IsEnabled = false;
            meterTimer.Start();
            reconnectTimer.Start();
            StatusText.Text = startupFailures.Count == 0
                ? $"Routing active to {routes.Count} output(s). Manual controls remain available."
                : $"Routing active to {routes.Count} output(s). {startupFailures.Count} output(s) failed to start and will be retried automatically.";
            HealthText.Text = startupFailures.Count == 0
                ? "One shared capture stream · independent per-device queues and settings."
                : "Healthy outputs are active · failed selected outputs will be retried every 2 seconds.";
        }
        catch (Exception ex)
        {
            StopRouting();
            StatusText.Text = "Could not start: " + ex.Message;
        }
    }

    private void AutoSync_Tick(object? sender, EventArgs e)
    {
        if (!autoResyncEnabled || sessionClock == null || routes.Count == 0) return;

        int eligible = 0;
        int adjusted = 0;
        foreach (var route in routes.Snapshot().Select(pair => pair.Value))
        {
            if (!route.DriftCorrection) continue;
            eligible++;
            if (route.RequestSoftSync() != 0)
                adjusted++;
        }

        AutoSyncStatusText.Text = eligible == 0
            ? "Automatic soft sync is waiting: enable clock-drift correction on at least one output."
            : adjusted > 0
                ? $"Soft sync gently adjusting {adjusted}/{eligible} output queue(s) · no stream restart."
                : $"Soft sync check complete · {eligible} output(s) are within the queue deadband or still priming.";
    }

    private void AutoSyncToggle_Click(object sender, RoutedEventArgs e)
    {
        // Toggle only periodic in-place correction. Audio capture, WASAPI render
        // clients, Bluetooth connections, and output queues remain untouched.
        autoResyncEnabled = !autoResyncEnabled;
        UpdateAutoSyncToggleUi();
    }

    private void UpdateAutoSyncToggleUi()
    {
        bool routingActive = sessionClock != null && routes.Count > 0;
        int eligibleOutputs = routingActive
            ? routes.Snapshot().Count(pair => pair.Value.DriftCorrection)
            : 0;

        if (autoResyncEnabled && routingActive && eligibleOutputs > 0)
        {
            AutoSyncTimerStartIfNeeded();
            AutoSyncToggleButton.Content = "Auto Re-Sync: ON · 5 sec";
            AutoSyncStatusText.Text =
                $"Automatic in-place re-sync active · checking every 5 seconds · {eligibleOutputs} output(s) eligible · no stream restart.";
        }
        else
        {
            autoSyncTimer.Stop();
            AutoSyncToggleButton.Content = !autoResyncEnabled
                ? "Auto Re-Sync: OFF"
                : routingActive
                    ? "Auto Re-Sync: ON · no eligible outputs"
                    : "Auto Re-Sync: ON · when routing";
            AutoSyncStatusText.Text = !autoResyncEnabled
                ? "Automatic re-sync paused · audio routing continues without interruption."
                : routingActive
                    ? "Automatic re-sync is enabled, but waiting for clock-drift correction to be enabled on an output."
                    : "Automatic re-sync is enabled and will start when audio routing begins.";
        }
    }

    private void AutoSyncTimerStartIfNeeded()
    {
        if (!autoSyncTimer.IsEnabled)
            autoSyncTimer.Start();
    }

    private void Capture_DataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;

        var clock = Volatile.Read(ref masterAudioClock);
        int blockAlign = capture?.WaveFormat.BlockAlign ?? 0;
        int capturedFrames = blockAlign > 0 ? e.BytesRecorded / blockAlign : 0;
        long firstMasterFrame = -1;
        long packetTimestampTicks = Stopwatch.GetTimestamp();
        if (clock != null && capturedFrames > 0)
        {
            firstMasterFrame = clock.AppendCapturedFrames(capturedFrames);
            Interlocked.Increment(ref capturePacketCount);
            Interlocked.Exchange(ref latestCapturePacketFirstFrame, firstMasterFrame);
            Interlocked.Exchange(ref latestCapturePacketTimestampTicks, packetTimestampTicks);
        }

        // Apply capture gain once to the shared packet before fan-out.
        int gainPercent = Volatile.Read(ref captureGainPercent);
        if (gainPercent != 100)
        {
            float gain = gainPercent / 100f;
            Span<float> samples = MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded));
            for (int i = 0; i < samples.Length; i++)
                samples[i] *= gain;
        }

        foreach (var pair in routes.Snapshot())
            pair.Value.Write(e.Buffer, e.BytesRecorded, firstMasterFrame, packetTimestampTicks);
    }

    private void Capture_RecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception == null) return;

        // Capture is shared by every output. Once it fails there is no valid
        // source stream to fan out, so end the session instead of leaving the
        // render routes to drain their queues and appear active without audio.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (captureFaultHandling || sessionClock == null ||
                !ReferenceEquals(sender, capture))
                return;

            captureFaultHandling = true;
            sessionFaulted = true;
            StatusText.Text = "Capture failed; stopping audio routing: " + e.Exception.Message;
            HealthText.Text = "Capture source unavailable · all output routes are being stopped safely.";
            StopRouting();
            captureFaultHandling = false;
        }));
    }

    private void Route_Faulted(AudioRoute failedRoute, string message)
    {
        // The WASAPI callback may run on a render thread. Mutate the registry and
        // dispose the client only on the WPF dispatcher, never during capture fan-out.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (sessionClock == null ||
                !routes.TryRemove(failedRoute.DeviceId, failedRoute, out var removed) || removed == null)
                return;

            sessionFaulted = true;
            removed.Faulted -= Route_Faulted;
            removed.Dispose();
            outputDevices.FirstOrDefault(d => d.DeviceId == removed.DeviceId)?.SetRoutingState(false);

            if (routes.Count == 0)
            {
                StatusText.Text = "All selected outputs are disconnected. Waiting for automatic reconnection. " + message;
                HealthText.Text = "No active output routes · shared capture remains alive while reconnect is attempted.";
            }
            else
            {
                StatusText.Text = $"Output disconnected: {removed.DeviceName}. Automatic reconnect is checking every 2 seconds.";
                HealthText.Text = "One output route was isolated · " + message + $" · {routes.Count} output(s) still active.";
            }
            if (capture != null)
                CaptureSourceStatusText.Text = "CAPTURING · one failed output isolated; other routes remain active.";
        }));
    }

    private void ReconnectTimer_Tick(object? sender, EventArgs e)
    {
        if (sessionClock == null || capture == null)
        {
            reconnectTimer.Stop();
            return;
        }

        int recovered = 0;
        foreach (var vm in outputDevices.Where(d => d.IsSelected && !d.IsSource).ToArray())
        {
            if (routes.TryGetValue(vm.DeviceId, out _))
                continue;

            MMDevice? freshDevice = null;
            AudioRoute? route = null;
            try
            {
                // The view-model's original MMDevice may refer to a removed endpoint.
                // Resolve a fresh Core Audio wrapper by the saved endpoint ID.
                freshDevice = enumerator.GetDevice(vm.DeviceId);
                if (freshDevice.State != DeviceState.Active)
                {
                    freshDevice.Dispose();
                    continue;
                }

                route = new AudioRoute(freshDevice, capture.WaveFormat, ownsDevice: true)
                {
                    VolumePercent = vm.Volume,
                    DelayMs = vm.DelayMs,
                    BufferMs = vm.BufferMs,
                    DriftCorrection = vm.DriftCorrection
                };
                freshDevice = null; // AudioRoute now owns this endpoint wrapper.

                route.SetAudioEnhancement(vm.VolumeBoostPercent, vm.EqBassDb, vm.EqLowMidDb,
                    vm.EqMidDb, vm.EqPresenceDb, vm.EqTrebleDb);
                route.Faulted += Route_Faulted;
                route.SetAutoQueueEnabled(vm.AutoQueueEnabled, vm.BufferMs);

                if (!routes.TryAdd(vm.DeviceId, route))
                {
                    route.Faulted -= Route_Faulted;
                    route.Dispose();
                    continue;
                }

                try
                {
                    route.Start();
                }
                catch
                {
                    routes.TryRemove(vm.DeviceId, route, out _);
                    route.Faulted -= Route_Faulted;
                    route.Dispose();
                    throw;
                }

                vm.Observation.Reset();
                vm.SetRoutingState(true);
                vm.UpdateAutoQueue(route.EffectiveBufferMs,
                    vm.AutoQueueEnabled ? "reconnected · warming up" : "reconnected · manual mode");
                recovered++;
                route = null; // Registry owns the active route now.
            }
            catch
            {
                if (route != null)
                {
                    routes.TryRemove(vm.DeviceId, route, out _);
                    route.Faulted -= Route_Faulted;
                    route.Dispose();
                }
                freshDevice?.Dispose();
                // Bluetooth endpoints can take a moment to initialize after reconnect.
                // Retry on the next tick without disturbing healthy outputs.
            }
        }

        if (recovered > 0)
        {
            StatusText.Text = recovered == 1
                ? "A disconnected output has reconnected. Its queue is warming up."
                : $"{recovered} disconnected outputs have reconnected. Their queues are warming up.";
            HealthText.Text = $"Automatic recovery restored {recovered} output route(s) · {routes.Count} active output(s).";
        }
        else if (routes.Count == 0)
        {
            StatusText.Text = "Waiting for a selected output device to become active again…";
        }
    }

    private void StopRouting()
    {
        reconnectTimer.Stop();
        var routeSnapshot = routes.Snapshot();
        autoSyncTimer.Stop();
        meterTimer.Stop();
        profileSaveTimer.Stop();
        SaveProfiles();
        SaveCaptureProfiles();
        RecordPendingAdjustments();
        RecordPendingCaptureAdjustment();
        if (sessionClock != null)
        {
            double seconds = sessionClock.Elapsed.TotalSeconds;
            var routeObservations = new List<QueueObservation>();
            bool allRoutesStable = !sessionFaulted;
            foreach (var pair in routeSnapshot)
            {
                var vm = outputDevices.FirstOrDefault(d => d.DeviceId == pair.Key);
                if (vm == null) continue;
                var q = vm.Observation;
                routeObservations.Add(q);
                var settings = vm.ToProfile();
                int effectiveBufferMs = pair.Value.EffectiveBufferMs;
                bool routeStable = IsQueueSessionStable(settings, q, effectiveBufferMs, pair.Value.UnderrunMilliseconds);
                allRoutesStable &= routeStable;
                learner.RecordSession(pair.Key, vm.Name, settings, seconds,
                    !sessionFaulted && routeStable,
                    q.AverageMs, q.Count == 0 ? 0 : q.MinMs, q.MaxMs, q.Count, effectiveBufferMs);
            }

            if (!string.IsNullOrWhiteSpace(activeCaptureSourceId) && routeObservations.Count > 0)
            {
                int queueAverage = (int)Math.Round(routeObservations.Average(q => q.AverageMs));
                int queueMin = routeObservations.Where(q => q.Count > 0).Select(q => q.MinMs).DefaultIfEmpty(0).Min();
                int queuePeak = routeObservations.Select(q => q.MaxMs).DefaultIfEmpty(0).Max();
                int queueSamples = (int)Math.Round(routeObservations.Average(q => q.Count));
                int targetQueue = routeSnapshot.Length > 0
                    ? (int)Math.Round(routeSnapshot.Average(pair => pair.Value.DelayMs + pair.Value.BufferMs))
                    : 0;
                learner.RecordCaptureSession(activeCaptureSourceId, activeCaptureSourceName,
                    Volatile.Read(ref captureGainPercent), activeCaptureBufferMs, seconds,
                    allRoutesStable && routeObservations.All(q => q.Count >= 8),
                    targetQueue, queueAverage, queueMin, queuePeak, queueSamples);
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
        foreach (var pair in routeSnapshot)
        {
            pair.Value.Faulted -= Route_Faulted;
            pair.Value.Dispose();
            outputDevices.FirstOrDefault(d => d.DeviceId == pair.Key)?.SetRoutingState(false);
        }
        routes.Clear();
        masterAudioClock = null;
        Interlocked.Exchange(ref capturePacketCount, 0);
        Interlocked.Exchange(ref latestCapturePacketFirstFrame, -1);
        Interlocked.Exchange(ref latestCapturePacketTimestampTicks, 0);
        activeCaptureSourceId = null;
        activeCaptureSourceName = "";
        if (IsInitialized)
        {
            SourceBox.IsEnabled = true;
            CaptureBufferSlider.IsEnabled = true;
            ApplyLearnedCaptureButton.IsEnabled = true;
            StartButton.IsEnabled = true;
            StartButton.Content = "Start Audio Routing";
            UpdateAutoSyncToggleUi();
            RefreshDevicesButton.IsEnabled = true;
            UpdateCaptureSourceStatus();
        }
    }

    private void RecordPendingCaptureAdjustment()
    {
        if (!pendingCaptureAdjustment) return;
        pendingCaptureAdjustment = false;
        if (!learner.Enabled || SourceBox.SelectedItem is not MMDevice source) return;

        var profile = GetCaptureProfile(source.ID);
        learner.RecordCaptureAdjustment(source.ID, source.FriendlyName, profile.GainPercent, profile.BufferMs);
        learner.Save();
        UpdateCaptureSourceStatus();
        UpdateLearningStatus();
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
        foreach (var pair in routes.Snapshot())
        {
            var vm = outputDevices.FirstOrDefault(d => d.DeviceId == pair.Key);
            if (vm == null) continue;
            int ms = pair.Value.QueuedMilliseconds;
            vm.Observation.Add(ms);
            vm.UpdateQueue(ms);

            if (pair.Value.AutoQueueEnabled)
            {
                int previousBufferMs = pair.Value.EffectiveBufferMs;
                QueueAutoUpdate autoUpdate = pair.Value.UpdateAutoQueue();
                if (autoUpdate.Changed && learner.Enabled)
                    learner.RecordAutoQueueDecision(pair.Key, pair.Value.DeviceName,
                        previousBufferMs, autoUpdate.BufferMs, autoUpdate.Status,
                        pair.Value.DelayMs);
                vm.UpdateAutoQueue(pair.Value.EffectiveBufferMs, autoUpdate.Status);
            }
            else
            {
                vm.UpdateAutoQueue(vm.BufferMs, "manual mode");
            }

            vm.UpdateQueueTelemetry(
                pair.Value.TargetQueueMilliseconds,
                pair.Value.EffectiveBufferMs,
                vm.Observation,
                pair.Value.UnderrunMilliseconds,
                pair.Value.DriftCorrectionPpm,
                pair.Value.DriftCorrection);
        }
    }

    private static bool IsQueueSessionStable(OutputProfile settings, QueueObservation queue, int effectiveBufferMs, int underrunMilliseconds)
    {
        if (queue.Count < 8 || underrunMilliseconds > 0) return false;
        int target = settings.DelayMs + effectiveBufferMs;
        int tolerance = Math.Max(60, effectiveBufferMs * 3 / 4);
        int allowedPeak = target + Math.Max(300, effectiveBufferMs * 2);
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
        var activeRoutes = routes.Snapshot();
        foreach (var pair in activeRoutes) pair.Value.PlayTestTone();
        StatusText.Text = $"Queued a short test tone on {activeRoutes.Length} selected output(s).";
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
            vm.AutoQueueEnabled = recommendation.AutoQueueEnabled;
            applied++;
        }
        SaveProfiles();
        StatusText.Text = applied > 0 ? $"Applied learned manual profiles to {applied} selected device(s)." :
            "Not enough repeated stable sessions yet. Manual settings remain unchanged.";
    }

    private void ApplyLearnedCapture_Click(object sender, RoutedEventArgs e)
    {
        if (capture != null)
        {
            StatusText.Text = "Stop routing before applying a learned capture-buffer profile.";
            return;
        }
        if (SourceBox.SelectedItem is not MMDevice source)
        {
            StatusText.Text = "Select a capture source first.";
            return;
        }
        var recommendation = learner.GetCaptureRecommendation(source.ID);
        if (recommendation == null)
        {
            StatusText.Text = "Not enough repeated stable sessions for this capture source yet. Manual settings are unchanged.";
            return;
        }

        CaptureGainSlider.Value = recommendation.GainPercent;
        CaptureBufferSlider.Value = recommendation.BufferMs;
        CaptureSettings_Changed();
        SaveCaptureProfiles();
        StatusText.Text = $"Applied learned capture settings for {source.FriendlyName}. You can still adjust them manually.";
    }

    private void Learning_Changed(object sender, RoutedEventArgs e)
    {
        learner.Enabled = LearningCheck.IsChecked == true;
        learner.Save();
        UpdateLearningStatus();
        UpdateCaptureSourceStatus();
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
            $"Local learning ON · {learner.LearnedDeviceCount} output(s) and {learner.LearnedCaptureSourceCount} capture source(s) with stable learned settings · {learner.AdjustmentCount} output adjustments · {learner.SessionCount} output sessions" :
            "Local learning is paused.";
        UpdateCaptureSourceStatus();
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
    public int VolumeBoostPercent { get; set; } = 100;
    public int EqBassDb { get; set; }
    public int EqLowMidDb { get; set; }
    public int EqMidDb { get; set; }
    public int EqPresenceDb { get; set; }
    public int EqTrebleDb { get; set; }
    public int DelayMs { get; set; }
    public int BufferMs { get; set; } = 100;
    public bool DriftCorrection { get; set; } = true;
    // New output profiles enable adaptive gap protection by default.
    // Existing saved profiles keep the user's explicit on/off choice.
    public bool AutoQueueEnabled { get; set; } = true;
    public bool Selected { get; set; }
    public bool SelectionConfigured { get; set; }
}