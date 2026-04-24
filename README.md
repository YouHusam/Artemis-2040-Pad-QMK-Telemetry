# Artemis QMK Telemetry Plugin

Artemis plugin that pushes host telemetry to a QMK keyboard over Raw HID every 500 ms.

## What it sends

- CPU percent
- RAM percent
- Windows master output volume percent
- Temperature in signed deci-C when a compatible Artemis hardware-monitor data model is available
- Unix timestamp seconds

## Transport

- VID: `0x6879`
- PID: `0x0420`
- Usage Page: `0xFF60`
- Usage: `0x61`
- Packet payload: 32 bytes

## Build

```powershell
dotnet build .\Artemis.Plugins.QmkTelemetry.sln
```

The project includes the Artemis plugin build task so local builds can be copied into the Artemis plugin folder when that environment is available.