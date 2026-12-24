# TwinSync 0.5.1

Windows 10/11 WPF application for routing one WASAPI playback loopback source to multiple independent playback devices.

## Current features
- Select a shared loopback Capture Source and see all active playback endpoints at once.
- Enable any number of output devices with checkboxes; wired and Bluetooth endpoints are treated equally.
- Each output has independent manual Volume, Delay, Buffer target, Drift Correction, and live Queue display in milliseconds.
- Capture Source has independent manual Gain and a requested WASAPI engine-buffer control. Gain is live; the engine-buffer setting is used on the next routing start.
- Per-output profiles are stored in `%AppData%\TwinSync\profiles.json`; per-source capture profiles are stored in `%AppData%\TwinSync\capture-sources.json`.
- Local Human-in-the-Loop learning records manual changes and stable sessions, including Queue averages, minimums, peaks, and Queue-target deviation for both outputs and capture sources.
- Learning only proposes settings. Recommendations require an explicit user action; manual controls are never removed or overwritten automatically.
- Queue health has a configurable Human-in-the-Loop scoring influence. Per-output live diagnostics show the effective queue target, rolling session average, minimum, peak, and whether the current queue is below reserve, in range, or carrying excess delay.
- Auto Queue evaluates 2-second windows of measured queue average/minimum/peak and genuine empty-queue frames. It lowers the runtime buffer by 5 ms only after repeated stable windows, raises it by 10 ms when reserve is breached, and never changes the saved manual buffer base or Delay.
- One shared capture stream feeds independent bounded float queues. Test tone, device refresh, output-fault reporting, and Bluetooth Settings shortcut are included.

## Build
Windows 10/11 and .NET 8 SDK:
```powershell
dotnet restore
dotnet build -c Release
```

## Important limitations
- The Capture Source must be a different playback endpoint from every selected output to prevent feedback.
- Loopback is requested as 32-bit IEEE float; unsupported device formats fail with a clear error.
- The Capture engine buffer is a requested WASAPI capture-buffer length, not a measured end-to-end latency. Lower requests can increase CPU usage or dropouts.
- Queue milliseconds measure TwinSync's software queue, not Bluetooth codec or headset hardware latency.
- Drift correction is adaptive per-output queue-rate correction, not hardware clock synchronization. It cannot eliminate every device's intrinsic Bluetooth latency.
- No audio content is recorded. Learning data and device profiles stay local under the current Windows user profile.
- A Windows Actions build is a compile check only; real-time performance and multi-device synchronization still require testing on the user's Windows hardware.
