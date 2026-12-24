# TwinSync

Windows desktop audio router prototype for sending one playback endpoint to two independent audio outputs.

## Current baseline

The initial repository baseline is **TwinSync 0.2 source**. It uses NAudio 2.2.1 and WASAPI loopback capture. No VB-CABLE is required when a separate playback endpoint is available as the capture source.

## Requirements

- Windows 10/11
- .NET 8 SDK
- Two connected playback devices

## Build

Run `build.ps1` in PowerShell, or use `dotnet restore` followed by `dotnet build -c Release`.

## Known limitations

- The capture source must be different from both output devices.
- Bluetooth endpoints have independent buffering and clock drift; this prototype does not guarantee acoustic synchronization.
- The source has not yet been compiled or hardware-tested in this repository environment.

See [README_FA.md](README_FA.md) for Persian instructions and the `TwinSync-0.2` source files for implementation details.

## Roadmap

TwinSync 0.4 is planned to add live independent volume, configurable per-output buffers and delay, adaptive drift correction, device reconnect handling, and saved device profiles. These are planned features, not implemented in 0.2.