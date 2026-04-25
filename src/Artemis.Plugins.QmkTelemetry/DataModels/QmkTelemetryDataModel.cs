using Artemis.Core.Modules;

namespace Artemis.Plugins.QmkTelemetry.DataModels;

public class QmkTelemetryDataModel : DataModel
{
    [DataModelProperty(Name = "CPU", Description = "Last CPU usage percentage seen by the plugin", MinValue = 0, MaxValue = 100, Affix = "%")]
    public int CpuPercent { get; set; }

    [DataModelProperty(Name = "RAM", Description = "Last RAM usage percentage seen by the plugin", MinValue = 0, MaxValue = 100, Affix = "%")]
    public int RamPercent { get; set; }

    [DataModelProperty(Name = "Volume", Description = "Last Windows master volume percentage sent to the keyboard", MinValue = 0, MaxValue = 100, Affix = "%")]
    public int VolumePercent { get; set; }

    [DataModelProperty(Name = "Net Down", Description = "Last network download throughput in kbps", Affix = " kbps")]
    public uint NetDownKbps { get; set; }

    [DataModelProperty(Name = "Net Up", Description = "Last network upload throughput in kbps", Affix = " kbps")]
    public uint NetUpKbps { get; set; }

    [DataModelProperty(Name = "Connected", Description = "Whether the Raw HID endpoint is currently connected")]
    public bool IsConnected { get; set; }

    [DataModelProperty(Name = "Sequence", Description = "Last sent packet sequence number")]
    public int Sequence { get; set; }

    [DataModelProperty(Name = "Last Send", Description = "The UTC time of the last successful packet send")]
    public DateTimeOffset? LastSuccessfulSendUtc { get; set; }

    [DataModelProperty(Name = "Last Error", Description = "Last transport or discovery error observed by the plugin")]
    public string? LastError { get; set; }
}