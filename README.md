# Artemis QMK Telemetry Plugin

Artemis plugin that pushes host telemetry to a QMK keyboard over Raw HID every 500 ms.

## What it sends

- CPU percent
- RAM percent
- Windows master output volume percent
- Network download throughput in KB/s
- Network upload throughput in KB/s
- Unix timestamp seconds

## Transport

- VID: `0x6879`
- PID: `0x0420`
- Usage Page: `0xFF60`
- Usage: `0x61`
- Packet payload: 32 bytes (+ report ID prefix byte `0x00` where required by HID stack)
- Command path: vendor command `0xFC` with payload selector `0x01`

### Payload layout (32 bytes)

- Byte 0: `0xFC` (vendor telemetry set command)
- Byte 1: `0x01` (host status payload ID)
- Byte 2: protocol version (`1`)
- Byte 3: sequence counter (`0..255`, wraps)
- Byte 4: valid bit mask (`bit0=vol`, `bit1=cpu`, `bit2=ram`, `bit3=dl`, `bit4=ul`)
- Byte 5: volume `%`
- Byte 6: cpu `%`
- Byte 7: ram `%`
- Bytes 8-9: download KB/s (`uint16`, little-endian)
- Bytes 10-11: upload KB/s (`uint16`, little-endian)
- Bytes 12-15: Unix time seconds (`uint32`, little-endian)
- Bytes 16-31: reserved (zeros)

### Runtime flags

- `QMK_TELEMETRY_DEBUG=1`: log per-packet fields (`seq`, `vol`, `cpu`, `ram`, `dl kbps`, `ul kbps`, `timestamp`).
- `QMK_TELEMETRY_LEGACY_MODE=1`: temporary fallback to legacy VIA-style `0x07` framing (default is new `0xFC` protocol).

## Build

```powershell
dotnet build .\Artemis.Plugins.QmkTelemetry.sln
```

The project includes the Artemis plugin build task so local builds can be copied into the Artemis plugin folder when that environment is available.