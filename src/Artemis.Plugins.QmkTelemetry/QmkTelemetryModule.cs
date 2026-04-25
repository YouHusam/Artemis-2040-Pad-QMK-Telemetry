using Artemis.Core;
using Artemis.Core.Modules;
using Artemis.Core.Services;
using Artemis.Plugins.QmkTelemetry.DataModels;
using Artemis.Plugins.QmkTelemetry.Models;
using Artemis.Plugins.QmkTelemetry.Services;
using Serilog;
using System.Linq;

namespace Artemis.Plugins.QmkTelemetry;

[PluginFeature(Name = "QMK Telemetry", Description = "Sends host telemetry to a QMK keyboard over Raw HID")]
public class QmkTelemetryModule : Module<QmkTelemetryDataModel>
{
    private static readonly TimeSpan SendInterval = TimeSpan.FromMilliseconds(500);
    private static readonly Guid ColorHosterPluginGuid = new("B4A9C3D1-E7F2-4A80-9E26-3D1B8C4F5E0A");
    private static readonly Guid OpenRgbPluginGuid = new("821cf18b-2bbe-4877-b68f-d6a2a8bddc28");

    private readonly ILogger _logger;
    private readonly IPluginManagementService _pluginManagementService;
    private readonly QmkRawHidClient _rawHidClient;
    private readonly TelemetryReader _telemetryReader;
    private readonly bool _debugPacketLogEnabled;
    private readonly bool _useAggregateThroughputEnvOverride;
    private CancellationTokenSource? _loopCancellationTokenSource;
    private Task? _loopTask;
    private byte _sequence;

    public QmkTelemetryModule(ILogger logger, IDataModelService dataModelService, IPluginManagementService pluginManagementService)
    {
        _logger = logger;
        _pluginManagementService = pluginManagementService;
        _telemetryReader = new TelemetryReader(dataModelService, logger);
        _rawHidClient = new QmkRawHidClient(logger);
        _debugPacketLogEnabled = ReadBooleanEnvironmentVariable("QMK_TELEMETRY_DEBUG");
        _useAggregateThroughputEnvOverride = ReadBooleanEnvironmentVariable("QMK_TELEMETRY_USE_AGGREGATE");

        if (_debugPacketLogEnabled)
            _logger.Information("QMK telemetry debug packet logging enabled via QMK_TELEMETRY_DEBUG");

        if (_useAggregateThroughputEnvOverride)
            _logger.Information("QMK telemetry aggregate throughput mode forced ON via QMK_TELEMETRY_USE_AGGREGATE");
    }

    public override List<IModuleActivationRequirement>? ActivationRequirements => null;

    public override void ModuleActivated(bool isOverride)
    {
        _logger.Information("QMK telemetry module activated");
    }

    public override void ModuleDeactivated(bool isOverride)
    {
        _logger.Information("QMK telemetry module deactivated");
    }

    public override void Enable()
    {
        _logger.Information("QMK telemetry plugin enabled");
        DataModel.LastError = null;
        _loopCancellationTokenSource = new CancellationTokenSource();
        _loopTask = Task.Run(() => RunLoopAsync(_loopCancellationTokenSource.Token));
    }

    public override void Disable()
    {
        _logger.Information("QMK telemetry plugin disabled");
        StopLoop();
        _rawHidClient.Dispose();
        DataModel.IsConnected = false;
    }

    public override void Update(double deltaTime)
    {
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        // Wait for ColorHoster and OpenRGB plugins to be enabled to prevent HID device conflicts.
        // These plugins need priority in claiming HID devices.
        await WaitForDependentPluginsAsync(cancellationToken).ConfigureAwait(false);

        using PeriodicTimer periodicTimer = new(SendInterval);

        await ExecuteSendCycleAsync().ConfigureAwait(false);

        try
        {
            while (await periodicTimer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                await ExecuteSendCycleAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private Task ExecuteSendCycleAsync()
    {
        TelemetrySnapshot snapshot;

        try
        {
            // Use aggregate mode if the dedicated feature is enabled, or the env var override is set
            bool aggregateFeatureEnabled = _pluginManagementService.GetAllPlugins()
                .SelectMany(p => p.Features)
                .Any(f => f.Instance is QmkTelemetryAggregateNetworkFeature && f.EnabledInStorage);
            bool useAggregateThroughput = aggregateFeatureEnabled || _useAggregateThroughputEnvOverride;
            snapshot = _telemetryReader.Read(useAggregateThroughput);
        }
        catch (Exception exception)
        {
            _logger.Warning(exception, "Failed to read telemetry snapshot");
            DataModel.LastError = exception.Message;
            return Task.CompletedTask;
        }

        try
        {
            bool sent = _rawHidClient.TrySend(_sequence,
                snapshot.ValidMask,
                snapshot.VolumePercent,
                snapshot.CpuPercent,
                snapshot.RamPercent,
                snapshot.NetDownKbps,
                snapshot.NetUpKbps);

            DataModel.CpuPercent = snapshot.CpuPercent;
            DataModel.RamPercent = snapshot.RamPercent;
            DataModel.VolumePercent = snapshot.VolumePercent;
            DataModel.NetDownKbps = snapshot.NetDownKbps;
            DataModel.NetUpKbps = snapshot.NetUpKbps;
            DataModel.Sequence = _sequence;
            DataModel.IsConnected = _rawHidClient.IsConnected;

            if (sent)
            {
                DataModel.LastSuccessfulSendUtc = DateTimeOffset.UtcNow;
                DataModel.LastError = null;

                if (_debugPacketLogEnabled)
                {
                    _logger.Information(
                        "QMK telemetry packet: seq={Seq} vol={Vol} cpu={Cpu} ram={Ram} dl kbps={DlKbps} ul kbps={UlKbps}",
                        _sequence,
                        snapshot.VolumePercent,
                        snapshot.CpuPercent,
                        snapshot.RamPercent,
                        snapshot.NetDownKbps,
                        snapshot.NetUpKbps);
                }

                _sequence++;
            }
            else
            {
                DataModel.LastError = "Send failed or device unavailable";
            }
        }
        catch (Exception exception)
        {
            _logger.Warning(exception, "Unhandled error during telemetry send loop");
            DataModel.IsConnected = false;
            DataModel.LastError = exception.Message;
        }

        return Task.CompletedTask;
    }

    private static bool ReadBooleanEnvironmentVariable(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            return false;

        return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
    }

    private void StopLoop()
    {
        CancellationTokenSource? cancellationTokenSource = _loopCancellationTokenSource;
        Task? loopTask = _loopTask;
        _loopCancellationTokenSource = null;
        _loopTask = null;

        if (cancellationTokenSource == null)
            return;

        try
        {
            cancellationTokenSource.Cancel();
            loopTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception exception)
        {
            _logger.Debug(exception, "Ignoring exception while stopping telemetry background loop");
        }
        finally
        {
            cancellationTokenSource.Dispose();
        }
    }

    private async Task WaitForDependentPluginsAsync(CancellationToken cancellationToken)
    {
        // Maximum time to wait for plugins to initialize
        const int maxWaitSeconds = 15;
        const int pollIntervalMs = 200;
        const int minDelayMs = 2000;

        var deadline = DateTime.UtcNow.AddSeconds(maxWaitSeconds);
        var colorHosterEnabled = false;
        var openRgbEnabled = false;

        // Poll for plugin states until both are enabled or timeout
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                List<Plugin> plugins = _pluginManagementService.GetAllPlugins();
                colorHosterEnabled = plugins.FirstOrDefault(p => p.Guid == ColorHosterPluginGuid)?.IsEnabled ?? false;
                openRgbEnabled = plugins.FirstOrDefault(p => p.Guid == OpenRgbPluginGuid)?.IsEnabled ?? false;

                if (colorHosterEnabled && openRgbEnabled)
                {
                    _logger.Information("ColorHoster and OpenRGB plugins are enabled, starting telemetry");
                    break;
                }

                if (colorHosterEnabled)
                    _logger.Debug("Waiting for OpenRGB plugin to enable");
                if (openRgbEnabled)
                    _logger.Debug("Waiting for ColorHoster plugin to enable");
            }
            catch (Exception exception)
            {
                _logger.Debug(exception, "Error checking plugin states");
            }

            try
            {
                await Task.Delay(pollIntervalMs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        // Always wait at least minDelayMs to ensure plugins have time to initialize their devices
        if (DateTime.UtcNow.AddMilliseconds(minDelayMs) > deadline)
        {
            _logger.Warning("Timeout waiting for dependent plugins; starting with fallback delay");
            try
            {
                await Task.Delay(minDelayMs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}