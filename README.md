# TwinSync 0.6.3

Windows 10/11 WPF application for routing one WASAPI playback loopback source to multiple independent playback devices.

## Current features
- Select a shared loopback Capture Source and see all active playback endpoints at once.
- Enable any number of output devices with checkboxes; wired and Bluetooth endpoints are treated equally.
- Each output has independent Volume, a five-band EQ (80 Hz, 250 Hz, 1 kHz, 4 kHz, 10 kHz), Volume Booster (100–300%), Delay, Buffer target, Drift Correction, and live Queue display in milliseconds.
- Capture Source has independent manual Gain and a requested WASAPI engine-buffer control. Gain is live; the engine-buffer setting is used on the next routing start.
- Per-output profiles are stored in `%AppData%\TwinSync\profiles.json`; per-source capture profiles are stored in `%AppData%\TwinSync\capture-sources.json`.
- Local Human-in-the-Loop learning records manual changes and stable sessions, including Queue averages, minimums, peaks, and Queue-target deviation for both outputs and capture sources.
- Learning only proposes settings. Recommendations require an explicit user action; manual controls are never removed or overwritten automatically.
- Queue health has a configurable Human-in-the-Loop scoring influence. Per-output live diagnostics show the effective queue target, rolling session average, minimum, peak, and whether the current queue is below reserve, in range, or carrying excess delay.
- Auto Queue samples the actual software queue on every WASAPI output callback and evaluates 1-second windows. It uses callback-level queue average/minimum/peak and genuine empty-queue frames; after one warm-up window and two stable windows it reduces runtime buffer by 3 ms, adds 10 ms when reserve is breached, and adds 15 ms on a genuine underrun. Manual buffer base and Delay are never changed.
- Each output waits for its Buffer + Delay pre-roll once at startup or after a real dropout, then consumes continuously below the target instead of inserting silence whenever the queue dips below the reserve. Cumulative post-startup audio gaps are displayed in milliseconds and prevent a session from being classified as stable.
- Each output applies its own EQ and gain in the float audio path. A soft peak limiter controls digital overs; aggressive boost can still introduce audible compression.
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
- Drift correction uses a filtered per-output PI clock servo. The live `Trim` value reports the applied correction in ppm. This compensates long-term clock-rate differences; it cannot remove a device's fixed Bluetooth/codec latency, which remains a manual Delay adjustment.
- No audio content is recorded. Learning data and device profiles stay local under the current Windows user profile.
- A Windows Actions build is a compile check only; real-time performance and multi-device synchronization still require testing on the user's Windows hardware.


## Continuous clock-drift correction — 0.6.3

Each output now has an independent, low-pass-filtered PI controller. It measures the difference between the live software queue and that output's target, then continuously adjusts the source-frame consumption ratio. The integral term learns persistent clock-rate mismatch; anti-windup bounds the correction to ±0.4%. The output telemetry reports the applied clock trim in ppm. This is asynchronous rate matching, not a shared hardware clock or acoustic latency measurement. Keep manual Delay for fixed endpoint/Bluetooth latency.

## License

TwinSync is licensed under the MIT License. See [LICENSE](LICENSE) for the full license text.
