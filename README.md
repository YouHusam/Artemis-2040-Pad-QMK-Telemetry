# Artemis QMK Telemetry Plugin

Artemis plugin that pushes host telemetry to a QMK keyboard over Raw HID every 500 ms.

## What it sends

- CPU percent
- RAM percent
- Windows master output volume percent
- Network download throughput in kbps
- Network upload throughput in kbps

## Transport

- VID: `0x6879`
- PID: `0x0420`
- Usage Page: `0xFF60`
- Usage: `0x61`
- Packet payload: 32 bytes (+ report ID prefix byte `0x00` where required by HID stack)
- Command path: vendor command `0xFC` with payload selector `0x01` (HOST_STATUS)

### Payload layout (32 bytes)

- Byte 0: `0xFC` (vendor telemetry set command)
- Byte 1: `0x01` (host status payload ID)
- Byte 2: protocol version (`2`)
- Byte 3: sequence counter (`0..255`, wraps)
- Byte 4: valid bit mask (`bit0=vol`, `bit1=cpu`, `bit2=ram`, `bit3=dl`, `bit4=ul`)
- Byte 5: volume `%`
- Byte 6: cpu `%`
- Byte 7: ram `%`
- Bytes 8-9: download kbps fractional part (`uint16`, little-endian, `0..999`)
- Bytes 10-11: download mbps integer part (`uint16`, little-endian)
- Bytes 12-13: upload kbps fractional part (`uint16`, little-endian, `0..999`)
- Bytes 14-15: upload mbps integer part (`uint16`, little-endian)
- Bytes 16-31: reserved (zeros)

`value_data` length is 14 bytes: bytes 2-15 in the packet payload.

### Runtime flags

- `QMK_TELEMETRY_DEBUG=1`: log per-packet fields (`seq`, `vol`, `cpu`, `ram`, `dl kbps`, `ul kbps`).
- `QMK_TELEMETRY_USE_AGGREGATE=1`: force aggregate network throughput mode on (fallback if host UI does not expose the checkbox setting).

### Module settings

- `Use Aggregate Throughput` (default: off, shown as inline checkbox in Artemis plugin settings when host exposes plugin settings):
	- Off: sample only the primary eligible network interface (recommended for internet-link speed display).
	- On: sum throughput across all eligible active interfaces.

If your Artemis build does not render plugin inline settings for this plugin, use runtime flag `QMK_TELEMETRY_USE_AGGREGATE=1` as fallback.

## Build

```powershell
dotnet build .\Artemis.Plugins.QmkTelemetry.sln
```

The project includes the Artemis plugin build task so local builds can be copied into the Artemis plugin folder when that environment is available.