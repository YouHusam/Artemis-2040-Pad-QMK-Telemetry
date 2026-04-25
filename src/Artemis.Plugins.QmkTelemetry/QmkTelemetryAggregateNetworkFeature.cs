using Artemis.Core;

namespace Artemis.Plugins.QmkTelemetry;

/// <summary>
/// When this feature is enabled, network throughput is aggregated across all adapters.
/// When disabled (default), only the primary adapter is used.
/// </summary>
[PluginFeature(Name = "Aggregate Network Throughput",
    Description = "When enabled, sums all active network adapters for throughput. When disabled (default), only the primary adapter is used.")]
public class QmkTelemetryAggregateNetworkFeature : PluginFeature
{
    public override void Enable() { }
    public override void Disable() { }
}
