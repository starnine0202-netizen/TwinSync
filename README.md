# TwinSync 0.5

Windows desktop audio router for sending one WASAPI loopback playback endpoint to two independent output endpoints.

## Audio analysis and queue protection
- RMS-based input gap detection. The default silence threshold is -50 dBFS; a gap is counted after 250 ms below threshold. This is measurement only and does not delete source silence.
- Per-output queue monitoring: current depth, configured target, peak depth, amount of audio trimmed, and trim event count.
- Optional per-output stale-backlog trim. When a queue exceeds its configured delay + buffer target by 250 ms, the oldest excess queued frames are discarded back to the target. This is latency recovery, not silence editing.
- Optional adaptive fractional-rate correction per output using a bounded float32 queue and linear interpolation.
- Independent live volume, delay, buffer and queue-trim controls for each output.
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
- Loopback source must provide 32-bit IEEE float audio.
- Drift correction is adaptive queue-rate correction, not a shared hardware clock or Bluetooth codec synchronizer. It may improve long-term queue stability but cannot eliminate each headset's internal latency.
- Queue trim intentionally drops old queued audio after a backlog spike. Disable it for use cases where every sample must be preserved.
- Gap detection uses block RMS and may classify low-level background audio as silence; tune threshold/minimum duration in `AudioGapDetector` if needed.
- Test tone is injected into active routes; start routing first.
- Windows remains responsible for Bluetooth pairing.
- Source changes have not been compiled or tested on Windows hardware in this environment. Treat this as an engineering preview until the Windows build workflow passes and latency behavior is checked with the actual Bluetooth devices.
