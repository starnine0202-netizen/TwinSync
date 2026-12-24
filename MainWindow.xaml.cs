using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace TwinSync;

public partial class MainWindow : Window
{
    private readonly MMDeviceEnumerator enumerator = new();
    private List<MMDevice> renderDevices = new();
    private WasapiLoopbackCapture? capture;
    private OutputRoute? routeA;
    private OutputRoute? routeB;
    private bool running;

    public MainWindow()
    {
        InitializeComponent();
        DelayASlider.ValueChanged += (_, _) => DelayAText.Text = $"{DelayASlider.Value:0} ms";
        DelayBSlider.ValueChanged += (_, _) => DelayBText.Text = $"{DelayBSlider.Value:0} ms";
        RefreshDevices();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshDevices();

    private void RefreshDevices()
    {
        if (running) StopRouting();
        foreach (var d in renderDevices) d.Dispose();
        renderDevices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
        SourceBox.ItemsSource = renderDevices;
        OutputABox.ItemsSource = renderDevices;
        OutputBBox.ItemsSource = renderDevices;
        SourceBox.DisplayMemberPath = "FriendlyName";
        OutputABox.DisplayMemberPath = "FriendlyName";
        OutputBBox.DisplayMemberPath = "FriendlyName";

        if (renderDevices.Count == 0)
        {
            StatusText.Text = "No active playback devices found. Connect your headphones and refresh.";
            return;
        }

        var defaultId = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID;
        var defaultDevice = renderDevices.FirstOrDefault(d => d.ID == defaultId);
        SourceBox.SelectedItem = defaultDevice ?? renderDevices[0];
        var remaining = renderDevices.Where(d => d.ID != ((MMDevice)SourceBox.SelectedItem).ID).ToList();
        OutputABox.SelectedItem = remaining.ElementAtOrDefault(0);
        OutputBBox.SelectedItem = remaining.ElementAtOrDefault(1);
        StatusText.Text = $"Found {renderDevices.Count} active playback device(s). Select three distinct devices.";
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (SourceBox.SelectedItem is not MMDevice source || OutputABox.SelectedItem is not MMDevice a || OutputBBox.SelectedItem is not MMDevice b)
                throw new InvalidOperationException("Select one capture source and two output devices.");
            if (source.ID == a.ID || source.ID == b.ID)
                throw new InvalidOperationException("Capture source must be different from both output devices.");
            if (a.ID == b.ID)
                throw new InvalidOperationException("Output A and Output B must be different devices.");

            StartRouting(source, a, b);
            running = true;
            StartButton.IsEnabled = false;
            StopButton.IsEnabled = true;
            RefreshButton.IsEnabled = false;
            StatusText.Text = $"Routing started.\nSource: {source.FriendlyName}\nA: {a.FriendlyName}\nB: {b.FriendlyName}";
        }
        catch (Exception ex)
        {
            StopRouting();
            StatusText.Text = "Could not start: " + ex.Message;
        }
    }

    private void StartRouting(MMDevice source, MMDevice a, MMDevice b)
    {
        capture = new WasapiLoopbackCapture(source);
        var format = capture.WaveFormat;
        routeA = new OutputRoute(a, format, (int)DelayASlider.Value);
        routeB = new OutputRoute(b, format, (int)DelayBSlider.Value);
        capture.DataAvailable += (_, e) =>
        {
            if (e.BytesRecorded <= 0) return;
            routeA?.Write(e.Buffer, e.BytesRecorded);
            routeB?.Write(e.Buffer, e.BytesRecorded);
        };
        capture.RecordingStopped += (_, e) =>
        {
            if (e.Exception != null)
                Dispatcher.Invoke(() => StatusText.Text = "Capture stopped: " + e.Exception.Message);
        };
        routeA.Start();
        routeB.Start();
        capture.StartRecording();
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => StopRouting();

    private void StopRouting()
    {
        try { capture?.StopRecording(); } catch { }
        capture?.Dispose();
        capture = null;
        routeA?.Dispose(); routeA = null;
        routeB?.Dispose(); routeB = null;
        running = false;
        if (IsInitialized)
        {
            StartButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            RefreshButton.IsEnabled = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        StopRouting();
        foreach (var d in renderDevices) d.Dispose();
        enumerator.Dispose();
        base.OnClosed(e);
    }
}

internal sealed class OutputRoute : IDisposable
{
    private readonly BufferedWaveProvider buffer;
    private readonly WasapiOut output;

    public OutputRoute(MMDevice device, WaveFormat sourceFormat, int delayMs)
    {
        buffer = new BufferedWaveProvider(sourceFormat)
        {
            BufferDuration = TimeSpan.FromSeconds(8),
            DiscardOnBufferOverflow = true,
            ReadFully = true
        };
        int silenceBytes = (int)(sourceFormat.AverageBytesPerSecond * Math.Max(0, delayMs) / 1000.0);
        if (silenceBytes > 0) buffer.AddSamples(new byte[silenceBytes], 0, silenceBytes);
        output = new WasapiOut(device, AudioClientShareMode.Shared, true, 80);
        output.Init(buffer);
    }

    public void Start() => output.Play();
    public void Write(byte[] data, int count) { try { buffer.AddSamples(data, 0, count); } catch { } }
    public void Dispose() { try { output.Stop(); } catch { } output.Dispose(); }
}