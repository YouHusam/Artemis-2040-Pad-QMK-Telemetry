namespace Artemis.Plugins.QmkTelemetry.Models;

internal sealed class TelemetrySnapshot
{
    public byte ValidMask { get; init; }
    public byte VolumePercent { get; init; }
    public byte CpuPercent { get; init; }
    public byte RamPercent { get; init; }
    public ushort NetDownKbps { get; init; }
    public ushort NetUpKbps { get; init; }
    public uint UnixTimestampSeconds { get; init; }
    public bool VolumeValid { get; init; }
    public bool CpuValid { get; init; }
    public bool RamValid { get; init; }
    public bool NetDownValid { get; init; }
    public bool NetUpValid { get; init; }
}