using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TwinSync.ExperimentalAudioEngine;

namespace TwinSync;

public partial class MainWindow
{
    private readonly DispatcherTimer diagnosticsTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private StreamWriter? diagnosticsWriter;
    private string? diagnosticsPath;

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);

        var scroll = Content as ScrollViewer;
        var root = scroll?.Content as Grid;
        var controls = root?.Children.OfType<StackPanel>()
            .FirstOrDefault(panel => Grid.GetRow(panel) == 4);
        if (controls != null)
        {
            var button = new Button
            {
                Content = "Open diagnostics logs",
                ToolTip = "Open the folder containing automatically saved TwinSync diagnostic sessions."
            };
            button.Click += (_, _) => OpenDiagnosticsFolder();
            controls.Children.Add(button);
        }

        diagnosticsTimer.Tick += (_, _) => WriteDiagnosticsSample();
        diagnosticsTimer.Start();
        Closed += (_, _) => CloseDiagnosticsLog("application_closed");
    }

    private string DiagnosticsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TwinSync", "Logs");

    private void OpenDiagnosticsFolder()
    {
        try
        {
            Directory.CreateDirectory(DiagnosticsDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = DiagnosticsDirectory,
                UseShellExecute = true
            });
            StatusText.Text = "Diagnostics folder opened: " + DiagnosticsDirectory;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Could not open diagnostics folder: " + ex.Message;
        }
    }

    private void WriteDiagnosticsSample()
    {
        try
        {
            bool active = sessionClock != null && routes.Count > 0;
            if (active && diagnosticsWriter == null)
                OpenDiagnosticsLog();
            if (!active && diagnosticsWriter != null)
                CloseDiagnosticsLog("routing_stopped");
            if (diagnosticsWriter == null) return;

            var source = SourceBox.SelectedItem as NAudio.CoreAudioApi.MMDevice;
            var wave = capture?.WaveFormat;
            var masterFramePositions = routes.Snapshot().Select(pair =>
            {
                var route = pair.Value;
                return new MasterFramePosition(
                    pair.Key,
                    route.LatestMasterFrameConsumed,
                    route.LatestMasterFrameConsumedTimestampTicks);
            }).ToArray();
            var masterFrameComparison = MasterFrameSkewCalculator.Compare(
                masterFramePositions,
                sampleRate: Math.Max(1, wave?.SampleRate ?? 1),
                timestampFrequency: Stopwatch.Frequency,
                comparisonTimestampTicks: Stopwatch.GetTimestamp(),
                maximumSampleAgeMilliseconds: 500);
            var outputs = routes.Snapshot().Select(pair =>
            {
                var route = pair.Value;
                var vm = outputDevices.FirstOrDefault(item => item.DeviceId == pair.Key);
                var endpointClock = route.LatestEndpointClockSample;
                var captureClockDrift = route.CaptureClockDrift;
                var endpointClockDrift = route.EndpointClockDrift;
                return new
                {
                    deviceId = pair.Key,
                    deviceName = route.DeviceName,
                    queueMs = route.QueuedMilliseconds,
                    targetQueueMs = route.TargetQueueMilliseconds,
                    delayMs = route.DelayMs,
                    effectiveBufferMs = route.EffectiveBufferMs,
                    manualBufferMs = vm?.BufferMs,
                    driftCorrectionEnabled = route.DriftCorrection,
                    trimPpm = route.DriftCorrectionPpm,
                    appliedClockCorrectionPpm = route.AppliedClockCorrectionPpm,
                    captureClock = new
                    {
                        status = captureClockDrift.Status,
                        isValid = captureClockDrift.IsValid,
                        driftPpm = captureClockDrift.DriftPpm,
                        confidence = captureClockDrift.Confidence,
                        windowMilliseconds = captureClockDrift.WindowMilliseconds
                    },
                    endpointClockEstimate = new
                    {
                        status = endpointClockDrift.Status,
                        isValid = endpointClockDrift.IsValid,
                        driftPpm = endpointClockDrift.DriftPpm,
                        confidence = endpointClockDrift.Confidence,
                        windowMilliseconds = endpointClockDrift.WindowMilliseconds
                    },
                    autoQueueEnabled = route.AutoQueueEnabled,
                    underrunMs = route.UnderrunMilliseconds,
                    emptyQueueUnderrunMs = wave?.SampleRate > 0
                        ? route.EmptyQueueUnderrunFrames * 1000.0 / wave.SampleRate : 0,
                    preRollWaitMs = wave?.SampleRate > 0
                        ? route.PreRollWaitFrames * 1000.0 / wave.SampleRate : 0,
                    volumePercent = route.VolumePercent,
                    viewModelQueueMs = vm?.QueueMilliseconds,
                    queueAverageMs = vm?.Observation.AverageMs,
                    queueMinimumMs = vm != null && vm.Observation.Count > 0 ? vm.Observation.MinMs : (int?)null,
                    queuePeakMs = vm?.Observation.MaxMs,
                    queueSampleCount = vm?.Observation.Count,
                    autoQueueStatus = vm?.AutoQueueStatusText,
                    queueTelemetry = vm?.QueueTelemetryText,
                    capturePacketsReceived = route.CapturePacketsReceived,
                    latestMasterFrameEnd = route.LatestMasterFrameEnd,
                    latestCaptureTimestampTicks = route.LatestCaptureTimestampTicks,
                    inputFramesReceived = route.InputFramesReceived,
                    inputFramesEnqueued = route.InputFramesEnqueued,
                    queueOverflowFrames = route.OverflowFrames,
                    wasapiOutputFramesRequested = route.OutputFramesRequested,
                    sourceFramesDequeued = route.SourceFramesConsumed,
                    latestMasterFrameConsumed = route.LatestMasterFrameConsumed,
                    latestMasterFrameConsumedTimestampTicks = route.LatestMasterFrameConsumedTimestampTicks,
                    endpointClock = new
                    {
                        status = endpointClock?.Status ?? "sampling pending",
                        isValid = endpointClock?.IsValid ?? false,
                        positionBytes = endpointClock?.PositionBytes,
                        positionFrames = endpointClock?.PositionFrames,
                        positionSampleRate = route.PositionSampleRate,
                        positionBlockAlign = route.PositionBlockAlign,
                        positionTimestampTicks = endpointClock?.TimestampTicks,
                        driftPpm = endpointClock?.Drift.DriftPpm,
                        confidence = endpointClock?.Drift.Confidence,
                        windowMilliseconds = endpointClock?.Drift.WindowMilliseconds
                    },
                    eqDb = vm == null ? null : new
                    {
                        bass = vm.EqBassDb,
                        lowMid = vm.EqLowMidDb,
                        mid = vm.EqMidDb,
                        presence = vm.EqPresenceDb,
                        treble = vm.EqTrebleDb
                    },
                    volumeBoostPercent = vm?.VolumeBoostPercent
                };
            }).ToArray();

            var record = new
            {
                type = "sample",
                timestampUtc = DateTimeOffset.UtcNow,
                elapsedMs = sessionClock?.ElapsedMilliseconds,
                appVersion = typeof(MainWindow).Assembly.GetName().Version?.ToString(),
                os = Environment.OSVersion.VersionString,
                processorCount = Environment.ProcessorCount,
                captureSourceId = activeCaptureSourceId,
                captureSourceName = activeCaptureSourceName,
                captureGainPercent = Volatile.Read(ref captureGainPercent),
                captureBufferMs = activeCaptureBufferMs,
                sampleRate = wave?.SampleRate,
                captureTimeline = masterAudioClock == null ? null : new
                {
                    masterSampleRate = masterAudioClock.SampleRate,
                    capturedFrames = masterAudioClock.CapturedFrames,
                    capturePacketCount = Interlocked.Read(ref capturePacketCount),
                    latestPacketFirstFrame = Interlocked.Read(ref latestCapturePacketFirstFrame),
                    latestPacketTimestampTicks = Interlocked.Read(ref latestCapturePacketTimestampTicks),
                    nominalTimelineElapsedMs = masterAudioClock.GetElapsedMilliseconds(masterAudioClock.CapturedFrames)
                },
                channels = wave?.Channels,
                bitsPerSample = wave?.BitsPerSample,
                captureEncoding = wave?.Encoding.ToString(),
                sessionFaulted,
                humanInTheLoop = new
                {
                    enabled = learner.Enabled,
                    queueCriterionEnabled = learner.QueueCriterionEnabled,
                    queueInfluencePercent = learner.QueueInfluencePercent
                },
                availableOutputDevices = outputDevices.Select(vm => new
                {
                    vm.DeviceId,
                    vm.Name,
                    vm.IsSelected,
                    vm.IsSource,
                    vm.EndpointStatus
                }).ToArray(),
                status = StatusText.Text,
                health = HealthText.Text,
                masterFrameComparison = new
                {
                    status = masterFrameComparison.Status,
                    isComparable = masterFrameComparison.IsComparable,
                    outputCount = masterFrameComparison.OutputCount,
                    minimumMasterFrame = masterFrameComparison.MinimumMasterFrame,
                    maximumMasterFrame = masterFrameComparison.MaximumMasterFrame,
                    spreadFrames = masterFrameComparison.IsComparable ? (long?)masterFrameComparison.SpreadFrames : null,
                    spreadMilliseconds = masterFrameComparison.IsComparable ? (double?)masterFrameComparison.SpreadMilliseconds : null,
                    timestampSpreadMilliseconds = masterFrameComparison.TimestampSpreadMilliseconds,
                    sampleAgeMilliseconds = masterFrameComparison.SampleAgeMilliseconds,
                    maxAllowedTimestampSpreadMilliseconds = 50.0,
                    maxAllowedSampleAgeMilliseconds = 500.0,
                    interpretation = "render/source-consumption position only; includes configured per-output queue delay and is not acoustic speaker skew"
                },
                outputs
            };
            diagnosticsWriter.WriteLine(JsonSerializer.Serialize(record));
        }
        catch (Exception ex)
        {
            try
            {
                diagnosticsWriter?.WriteLine(JsonSerializer.Serialize(new
                {
                    type = "diagnostics_error",
                    timestampUtc = DateTimeOffset.UtcNow,
                    message = ex.ToString()
                }));
            }
            catch { }
        }
    }

    private void OpenDiagnosticsLog()
    {
        Directory.CreateDirectory(DiagnosticsDirectory);
        diagnosticsPath = Path.Combine(DiagnosticsDirectory,
            "TwinSync-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".jsonl");
        diagnosticsWriter = new StreamWriter(new FileStream(diagnosticsPath,
            FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            AutoFlush = true
        };
        diagnosticsWriter.WriteLine(JsonSerializer.Serialize(new
        {
            type = "session_start",
            timestampUtc = DateTimeOffset.UtcNow,
            appVersion = typeof(MainWindow).Assembly.GetName().Version?.ToString(),
            machine = Environment.MachineName,
            os = Environment.OSVersion.VersionString,
            processorCount = Environment.ProcessorCount,
            captureSourceId = activeCaptureSourceId,
            captureSourceName = activeCaptureSourceName,
            captureBufferMs = activeCaptureBufferMs
        }));
    }

    private void CloseDiagnosticsLog(string reason)
    {
        if (diagnosticsWriter == null) return;
        try
        {
            diagnosticsWriter.WriteLine(JsonSerializer.Serialize(new
            {
                type = "session_end",
                timestampUtc = DateTimeOffset.UtcNow,
                reason,
                path = diagnosticsPath
            }));
            diagnosticsWriter.Dispose();
        }
        catch { }
        diagnosticsWriter = null;
    }
}
