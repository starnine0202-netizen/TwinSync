# TwinSync 0.4

Windows desktop prototype for routing one WASAPI loopback playback endpoint to two independent output endpoints.

## Features
- Independent live volume for Output A and Output B.
- Live per-output delay target (0–1500 ms) and buffer target (20–500 ms).
- Optional adaptive fractional-rate correction per output using a bounded float32 queue and linear interpolation.
- Per-device profiles stored in `%AppData%\TwinSync\profiles.json`.
- Bluetooth Settings shortcut, endpoint refresh, independent output-fault reporting, and a two-output test tone.

## Build
Windows 10/11 and .NET 8 SDK:
```powershell
dotnet restore
dotnet build -c Release
```

## Limitations
- Capture source must be a third playback endpoint, different from both outputs. Example: built-in speakers to two Bluetooth headphones.
- Loopback source must report 32-bit IEEE float audio; unsupported formats fail with a clear message.
- Drift correction is adaptive queue-rate correction, not a shared hardware clock or Bluetooth codec synchronizer. It may improve long-term queue stability but cannot eliminate each headset's internal latency.
- Test tone is injected into active routes; start routing first.
- Windows remains responsible for Bluetooth pairing.
- This source has not been compiled or tested on Windows hardware in this environment. Treat it as an engineering preview, not a verified release.
