using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Collections;
using Artemis.Core.Modules;
using Artemis.Core.Services;
using Artemis.Plugins.QmkTelemetry.Models;
using Serilog;

namespace Artemis.Plugins.QmkTelemetry.Services;

internal sealed class TelemetryReader
{
    private const int MaxTraversalDepth = 5;
    private const int MaxEnumerableItems = 32;
    private static readonly string[] ExcludedAdapterNameTokens =
    [
        "virtual",
        "vethernet",
        "hyper-v",
        "vmware",
        "virtualbox",
        "docker",
        "wsl",
        "npcap",
        "loopback",
        "miniport",
        "tap",
        "tun",
        "wireguard",
        "zerotier",
        "tailscale",
        "hamachi"
    ];

    private static readonly string[] CpuPropertyCandidates =
    [
        "CpuPercent",
        "CpuPercentage",
        "CpuUsage",
        "CpuUsagePercent",
        "Usage",
        "Load",
        "TotalUsage",
        "TotalLoad"
    ];

    private static readonly string[] RamPropertyCandidates =
    [
        "RamPercent",
        "RamPercentage",
        "MemoryPercent",
        "MemoryPercentage",
        "Usage",
        "Load",
        "UsedPercent"
    ];

    private static readonly string[] VolumePropertyCandidates =
    [
        "Volume",
        "VolumePercent",
        "VolumePercentage",
        "MasterVolume",
        "MasterVolumePercent",
        "MasterVolumeLevel",
        "MasterVolumeLevelScalar",
        "Level",
        "Scalar",
        "Value",
        "Current",
        "CurrentValue"
    ];

    private static readonly string[] GenericNumericValueCandidates =
    [
        "Value",
        "Current",
        "CurrentValue",
        "Reading",
        "Level",
        "Percent",
        "Percentage"
    ];

    private static readonly string[] ContextLabelPropertyCandidates =
    [
        "Name",
        "DisplayName",
        "Label",
        "Identifier",
        "Description",
        "Unit",
        "SensorType"
    ];

    private readonly IDataModelService _dataModelService;
    private readonly ILogger _logger;
    private readonly PerformanceCounter? _cpuCounter;
    private DateTimeOffset _lastMissingVolumeLogUtc;
    private DateTimeOffset _lastVolumeReadFailureLogUtc;
    private long _prevBytesReceived;
    private long _prevBytesSent;
    private DateTimeOffset _prevNetSampleUtc;
    private bool? _lastNetAggregateMode;
    private string? _lastNetSampleAdapterKey;

    public TelemetryReader(IDataModelService dataModelService, ILogger logger)
    {
        _dataModelService = dataModelService;
        _logger = logger;

        try
        {
            _cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total");
            _ = _cpuCounter.NextValue();
        }
        catch (Exception exception)
        {
            _logger.Warning(exception, "Failed to initialize Windows CPU performance counter, CPU telemetry will use Artemis models only");
        }
    }

    private const byte ValidVol     = 1 << 0;
    private const byte ValidCpu     = 1 << 1;
    private const byte ValidRam     = 1 << 2;
    private const byte ValidNetDown = 1 << 3;
    private const byte ValidNetUp   = 1 << 4;

    public TelemetrySnapshot Read(bool useAggregateThroughput = false)
    {
        byte validMask = 0;
        byte volumePercent = 0;
        byte cpuPercent = 0;
        byte ramPercent = 0;
        uint netDownKbps = 0;
        uint netUpKbps = 0;

        if (TryReadVolumePercent(out byte volume))
        {
            volumePercent = volume;
            validMask |= ValidVol;
        }

        if (TryReadCpuPercent(out byte cpu))
        {
            cpuPercent = cpu;
            validMask |= ValidCpu;
        }

        if (TryReadRamPercent(out byte ram))
        {
            ramPercent = ram;
            validMask |= ValidRam;
        }

        if (TryReadNetworkThroughput(useAggregateThroughput, out uint dlKbps, out uint ulKbps))
        {
            netDownKbps = dlKbps;
            netUpKbps = ulKbps;
            validMask |= ValidNetDown;
            validMask |= ValidNetUp;
        }

        return new TelemetrySnapshot
        {
            ValidMask = validMask,
            VolumePercent = volumePercent,
            CpuPercent = cpuPercent,
            RamPercent = ramPercent,
            NetDownKbps = netDownKbps,
            NetUpKbps = netUpKbps,
            VolumeValid = (validMask & ValidVol) != 0,
            CpuValid = (validMask & ValidCpu) != 0,
            RamValid = (validMask & ValidRam) != 0,
            NetDownValid = (validMask & ValidNetDown) != 0,
            NetUpValid = (validMask & ValidNetUp) != 0
        };
    }

    private bool TryReadCpuPercent(out byte cpuPercent)
    {
        cpuPercent = 0;

        if (TryReadPercentFromDataModels(CpuPropertyCandidates, out cpuPercent, IsCpuDataModel))
            return true;

        if (_cpuCounter == null)
            return false;

        try
        {
            cpuPercent = ClampPercent(_cpuCounter.NextValue());
            return true;
        }
        catch (Exception exception)
        {
            _logger.Debug(exception, "Failed to read CPU usage from Windows performance counter");
            return false;
        }
    }

    private bool TryReadRamPercent(out byte ramPercent)
    {
        ramPercent = 0;

        if (TryReadPercentFromDataModels(RamPropertyCandidates, out ramPercent, IsRamDataModel))
            return true;

        try
        {
            if (!GlobalMemoryStatusEx(out MemoryStatusEx memoryStatus))
                return false;

            ramPercent = ClampPercent(memoryStatus.MemoryLoad);
            return true;
        }
        catch (Exception exception)
        {
            _logger.Debug(exception, "Failed to compute RAM usage fallback");
            return false;
        }
    }

    private bool TryReadVolumePercent(out byte volumePercent)
    {
        volumePercent = 0;

        if (TryReadCoreAudioMasterVolume(out volumePercent))
            return true;

        foreach (DataModel dataModel in _dataModelService.GetDataModels())
        {
            if (!IsVolumeDataModel(dataModel))
                continue;

            if (TryReadNamedValue(dataModel, VolumePropertyCandidates, out object? value)
                && TryConvertPercent(value, out volumePercent))
                return true;
        }

        if (DateTimeOffset.UtcNow - _lastMissingVolumeLogUtc > TimeSpan.FromMinutes(5))
        {
            _lastMissingVolumeLogUtc = DateTimeOffset.UtcNow;
            _logger.Information("No compatible Windows volume source is currently available");
        }

        return false;
    }

    private bool TryReadCoreAudioMasterVolume(out byte volumePercent)
    {
        volumePercent = 0;

        object? enumeratorObject = null;
        try
        {
            Type? enumeratorType = Type.GetTypeFromCLSID(MMDeviceEnumeratorClsid);
            if (enumeratorType == null)
                return false;

            enumeratorObject = Activator.CreateInstance(enumeratorType);
            if (enumeratorObject == null)
                return false;

            if (!TryGetComInterface(enumeratorObject, out IMMDeviceEnumerator? enumerator) || enumerator == null)
                return false;

            foreach (ERole role in new[] { ERole.eMultimedia, ERole.eConsole, ERole.eCommunications })
            {
                IMMDevice? device = null;
                IAudioEndpointVolume? endpoint = null;
                try
                {
                    int hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, role, out device);
                    if (hr != 0 || device == null)
                        continue;

                    Guid endpointIid = AudioEndpointVolumeIid;
                    hr = device.Activate(ref endpointIid, ClsCtxAll, IntPtr.Zero, out object? endpointObject);
                    if (hr != 0 || endpointObject == null)
                        continue;

                    if (!TryGetComInterface(endpointObject, out endpoint) || endpoint == null)
                    {
                        ReleaseComObject(endpointObject);
                        continue;
                    }

                    if (endpoint.GetMute(out bool muted) != 0)
                        continue;

                    if (muted)
                    {
                        volumePercent = 0;
                        return true;
                    }

                    if (endpoint.GetMasterVolumeLevelScalar(out float scalarVolume) == 0)
                    {
                        volumePercent = ClampPercent(scalarVolume * 100.0f);
                        return true;
                    }
                }
                finally
                {
                    ReleaseComObject(endpoint);
                    ReleaseComObject(device);
                }
            }

            return false;
        }
        catch (Exception exception)
        {
            if (DateTimeOffset.UtcNow - _lastVolumeReadFailureLogUtc > TimeSpan.FromSeconds(30))
            {
                _lastVolumeReadFailureLogUtc = DateTimeOffset.UtcNow;
                _logger.Debug(exception, "Failed to read Core Audio master volume");
            }

            return false;
        }
        finally
        {
            ReleaseComObject(enumeratorObject);
        }
    }

    private static bool TryGetComInterface<TInterface>(object source, out TInterface? result) where TInterface : class
    {
        result = null;
        IntPtr iUnknown = IntPtr.Zero;

        try
        {
            iUnknown = Marshal.GetIUnknownForObject(source);
            object typedObject = Marshal.GetTypedObjectForIUnknown(iUnknown, typeof(TInterface));
            result = typedObject as TInterface;
            return result != null;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (iUnknown != IntPtr.Zero)
                Marshal.Release(iUnknown);
        }
    }

    private static void ReleaseComObject(object? comObject)
    {
        if (comObject == null || !Marshal.IsComObject(comObject))
            return;

        try
        {
            Marshal.ReleaseComObject(comObject);
        }
        catch
        {
        }
    }

    private bool TryReadNetworkThroughput(bool useAggregateThroughput, out uint downKbps, out uint upKbps)
    {
        downKbps = 0;
        upKbps = 0;

        try
        {
            List<NetworkInterface> eligibleInterfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Where(ShouldIncludeNetworkInterface)
                .ToList();

            if (eligibleInterfaces.Count == 0)
            {
                ResetNetworkSampleBaseline();
                return false;
            }

            IReadOnlyList<NetworkInterface> sampledInterfaces;
            string sampleAdapterKey;

            if (useAggregateThroughput)
            {
                sampledInterfaces = eligibleInterfaces;
                sampleAdapterKey = "aggregate";
            }
            else
            {
                NetworkInterface primaryInterface = SelectPrimaryNetworkInterface(eligibleInterfaces);
                sampledInterfaces = [primaryInterface];
                sampleAdapterKey = primaryInterface.Id;
            }

            long totalReceived = 0;
            long totalSent = 0;
            foreach (NetworkInterface nic in sampledInterfaces)
            {
                IPv4InterfaceStatistics stats = nic.GetIPv4Statistics();
                totalReceived += stats.BytesReceived;
                totalSent += stats.BytesSent;
            }

            bool samplingContextChanged = _lastNetAggregateMode != useAggregateThroughput
                                          || !string.Equals(_lastNetSampleAdapterKey, sampleAdapterKey, StringComparison.Ordinal);

            _lastNetAggregateMode = useAggregateThroughput;
            _lastNetSampleAdapterKey = sampleAdapterKey;

            if (samplingContextChanged)
            {
                _prevBytesReceived = totalReceived;
                _prevBytesSent = totalSent;
                _prevNetSampleUtc = DateTimeOffset.UtcNow;
                return false;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;

            if (_prevNetSampleUtc == default)
            {
                _prevBytesReceived = totalReceived;
                _prevBytesSent = totalSent;
                _prevNetSampleUtc = now;
                return false;
            }

            double elapsedSeconds = (now - _prevNetSampleUtc).TotalSeconds;
            if (elapsedSeconds < 0.1)
                return false;

            double dlKbpsRaw = ((totalReceived - _prevBytesReceived) * 8.0) / elapsedSeconds / 1000.0;
            double ulKbpsRaw = ((totalSent - _prevBytesSent) * 8.0) / elapsedSeconds / 1000.0;

            _prevBytesReceived = totalReceived;
            _prevBytesSent = totalSent;
            _prevNetSampleUtc = now;

            downKbps = (uint)Math.Clamp((long)Math.Round(dlKbpsRaw), 0, uint.MaxValue);
            upKbps   = (uint)Math.Clamp((long)Math.Round(ulKbpsRaw), 0, uint.MaxValue);
            return true;
        }
        catch (Exception exception)
        {
            _logger.Debug(exception, "Failed to read network throughput");
            return false;
        }
    }

    private void ResetNetworkSampleBaseline()
    {
        _prevBytesReceived = 0;
        _prevBytesSent = 0;
        _prevNetSampleUtc = default;
        _lastNetAggregateMode = null;
        _lastNetSampleAdapterKey = null;
    }

    private static NetworkInterface SelectPrimaryNetworkInterface(IReadOnlyList<NetworkInterface> eligibleInterfaces)
    {
        return eligibleInterfaces
            .OrderByDescending(nic => nic.Speed)
            .ThenBy(nic => nic.Name, StringComparer.OrdinalIgnoreCase)
            .First();
    }

    private static bool ShouldIncludeNetworkInterface(NetworkInterface nic)
    {
        if (nic.OperationalStatus != OperationalStatus.Up)
            return false;

        if (!nic.Supports(NetworkInterfaceComponent.IPv4))
            return false;

        NetworkInterfaceType type = nic.NetworkInterfaceType;
        if (type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            return false;

        string adapterText = $"{nic.Name} {nic.Description}";
        if (ExcludedAdapterNameTokens.Any(token => adapterText.Contains(token, StringComparison.OrdinalIgnoreCase)))
            return false;

        IPInterfaceProperties properties = nic.GetIPProperties();
        bool hasGateway = properties.GatewayAddresses.Any(gateway => gateway.Address != null && !gateway.Address.Equals(System.Net.IPAddress.Any));
        if (!hasGateway)
            return false;

        return true;
    }

    private bool TryReadPercentFromDataModels(string[] propertyCandidates, out byte percent, Func<DataModel, bool> modelPredicate)
    {
        percent = 0;

        foreach (DataModel dataModel in _dataModelService.GetDataModels())
        {
            if (!modelPredicate(dataModel))
                continue;

            if (!TryReadNamedValue(dataModel, propertyCandidates, out object? value))
                continue;

            if (!TryConvertPercent(value, out percent))
                continue;

            return true;
        }

        return false;
    }

    private bool TryReadPercentRecursive(object source, string[] propertyCandidates, Func<string, bool> contextPredicate, out byte percent)
    {
        return TryReadPercentRecursive(source, null, propertyCandidates, contextPredicate, new HashSet<object>(ReferenceEqualityComparer.Instance), 0, out percent);
    }

    private bool TryReadPercentRecursive(object source, string? contextHint, string[] propertyCandidates, Func<string, bool> contextPredicate, HashSet<object> visited, int depth, out byte percent)
    {
        percent = 0;

        if (!ShouldTraverse(source, visited, depth))
            return false;

        string context = BuildContextText(source, contextHint);

        if (TryReadNamedValue(source, propertyCandidates, out object? value) && TryConvertPercent(value, out percent))
            return true;

        if (contextPredicate(context) && TryReadNamedValue(source, GenericNumericValueCandidates, out value) && TryConvertPercent(value, out percent))
            return true;

        foreach ((object child, string childContext) in EnumerateChildren(source))
        {
            if (TryReadPercentRecursive(child, childContext, propertyCandidates, contextPredicate, visited, depth + 1, out percent))
                return true;
        }

        return false;
    }

    private static bool TryReadNamedValue(object source, IEnumerable<string> propertyCandidates, out object? value)
    {
        foreach (PropertyInfo propertyInfo in GetReadableProperties(source.GetType()))
        {
            if (!propertyCandidates.Any(candidate => string.Equals(candidate, propertyInfo.Name, StringComparison.OrdinalIgnoreCase)))
                continue;

            value = SafeReadProperty(source, propertyInfo);
            return value != null;
        }

        value = null;
        return false;
    }

    private static IEnumerable<PropertyInfo> GetReadableProperties(Type type)
    {
        return type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(propertyInfo => propertyInfo.CanRead && propertyInfo.GetIndexParameters().Length == 0);
    }

    private static object? SafeReadProperty(object source, PropertyInfo propertyInfo)
    {
        try
        {
            return propertyInfo.GetValue(source);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryConvertPercent(object? value, out byte percent)
    {
        percent = 0;

        if (value == null)
            return false;

        try
        {
            percent = value switch
            {
                byte rawByte => rawByte > 100 ? (byte)100 : rawByte,
                sbyte rawSByte => ClampPercent(rawSByte),
                short rawShort => ClampPercent(rawShort),
                ushort rawUShort => ClampPercent(rawUShort),
                int rawInt => ClampPercent(rawInt),
                uint rawUInt => ClampPercent(rawUInt),
                long rawLong => ClampPercent(rawLong),
                ulong rawULong => ClampPercent(rawULong),
                float rawFloat => ClampPercent(rawFloat),
                double rawDouble => ClampPercent(rawDouble),
                decimal rawDecimal => ClampPercent((double)rawDecimal),
                _ => ClampPercent(Convert.ToDouble(value, CultureInfo.InvariantCulture))
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsCpuDataModel(DataModel dataModel)
    {
        string name = dataModel.DataModelDescription.Name ?? dataModel.GetType().Name;
        return name.Contains("cpu", StringComparison.OrdinalIgnoreCase) || dataModel.GetType().Name.Contains("cpu", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRamDataModel(DataModel dataModel)
    {
        string name = dataModel.DataModelDescription.Name ?? dataModel.GetType().Name;
        return name.Contains("ram", StringComparison.OrdinalIgnoreCase)
               || name.Contains("memory", StringComparison.OrdinalIgnoreCase)
               || dataModel.GetType().Name.Contains("ram", StringComparison.OrdinalIgnoreCase)
               || dataModel.GetType().Name.Contains("memory", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVolumeContext(string context)
    {
        return context.Contains("volume", StringComparison.OrdinalIgnoreCase)
               || context.Contains("audio", StringComparison.OrdinalIgnoreCase)
               || context.Contains("speaker", StringComparison.OrdinalIgnoreCase)
               || context.Contains("output", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVolumeDataModel(DataModel dataModel)
    {
        string name = dataModel.DataModelDescription.Name ?? dataModel.GetType().Name;
        return name.Contains("volume", StringComparison.OrdinalIgnoreCase)
               || name.Contains("audio", StringComparison.OrdinalIgnoreCase)
               || name.Contains("sound", StringComparison.OrdinalIgnoreCase)
               || dataModel.GetType().Name.Contains("volume", StringComparison.OrdinalIgnoreCase)
               || dataModel.GetType().Name.Contains("audio", StringComparison.OrdinalIgnoreCase)
               || dataModel.GetType().Name.Contains("sound", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldTraverse(object source, HashSet<object> visited, int depth)
    {
         Type sourceType = source.GetType();
         string? ns = sourceType.Namespace;
         bool isSystemType = ns != null && ns.StartsWith("System", StringComparison.Ordinal);

         return depth <= MaxTraversalDepth
               && source is not string
             && !IsSimpleValueType(sourceType)
             && (source is DataModel || !isSystemType)
               && visited.Add(source);
    }

    private static IEnumerable<(object Child, string Context)> EnumerateChildren(object source)
    {
        foreach (PropertyInfo propertyInfo in GetReadableProperties(source.GetType()))
        {
            object? value = SafeReadProperty(source, propertyInfo);
            if (value == null || value is string)
                continue;

            string propertyContext = BuildPropertyContext(source, propertyInfo, value);

            if (value is IEnumerable enumerable && value is not IDictionary)
            {
                int itemCount = 0;
                foreach (object? item in enumerable)
                {
                    if (itemCount++ >= MaxEnumerableItems)
                        break;

                    if (item == null || item is string)
                        continue;

                    if (IsSimpleValueType(item.GetType()))
                        continue;

                    yield return (item, propertyContext);
                }

                continue;
            }

            yield return (value, propertyContext);
        }
    }

    private static string BuildContextText(object source, string? contextHint)
    {
        List<string> parts = [source.GetType().Name];

        if (!string.IsNullOrWhiteSpace(contextHint))
            parts.Add(contextHint);

        if (source is DataModel dataModel)
            parts.Add(dataModel.DataModelDescription.Name ?? string.Empty);

        foreach (string candidate in ContextLabelPropertyCandidates)
        {
            if (!TryReadNamedValue(source, [candidate], out object? value) || value == null)
                continue;

            if (value is string text && !string.IsNullOrWhiteSpace(text))
                parts.Add(text);
        }

        return string.Join(' ', parts.Where(static part => !string.IsNullOrWhiteSpace(part)));
    }

    private static string BuildPropertyContext(object source, PropertyInfo propertyInfo, object value)
    {
        List<string> parts = [propertyInfo.Name, value.GetType().Name, BuildContextText(source, null)];
        return string.Join(' ', parts.Where(static part => !string.IsNullOrWhiteSpace(part)));
    }

    private static bool IsSimpleValueType(Type type)
    {
        Type actualType = Nullable.GetUnderlyingType(type) ?? type;
        return actualType.IsPrimitive
               || actualType.IsEnum
               || actualType == typeof(decimal)
               || actualType == typeof(DateTime)
               || actualType == typeof(DateTimeOffset)
               || actualType == typeof(TimeSpan)
               || actualType == typeof(Guid);
    }

    private static byte ClampPercent(double value)
    {
        return (byte)Math.Clamp((int)Math.Round(value, MidpointRounding.AwayFromZero), 0, 100);
    }

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GlobalMemoryStatusEx")]
    private static extern bool GlobalMemoryStatusExNative(ref MemoryStatusEx buffer);

    private const uint ClsCtxAll = 23;

    private enum EDataFlow
    {
        eRender = 0
    }

    private enum ERole
    {
        eConsole = 0,
        eMultimedia = 1,
        eCommunications = 2
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out object ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppDevice);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice ppDevice);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IntPtr client);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

        [PreserveSig]
        int OpenPropertyStore(uint stgmAccess, out IntPtr properties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);

        [PreserveSig]
        int GetState(out uint state);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig]
        int RegisterControlChangeNotify(IntPtr pNotify);

        [PreserveSig]
        int UnregisterControlChangeNotify(IntPtr pNotify);

        [PreserveSig]
        int GetChannelCount(out uint pnChannelCount);

        [PreserveSig]
        int SetMasterVolumeLevel(float fLevelDB, Guid pguidEventContext);

        [PreserveSig]
        int SetMasterVolumeLevelScalar(float fLevel, Guid pguidEventContext);

        [PreserveSig]
        int GetMasterVolumeLevel(out float pfLevelDB);

        [PreserveSig]
        int GetMasterVolumeLevelScalar(out float pfLevel);

        [PreserveSig]
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, Guid pguidEventContext);

        [PreserveSig]
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, Guid pguidEventContext);

        [PreserveSig]
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);

        [PreserveSig]
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);

        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, Guid pguidEventContext);

        [PreserveSig]
        int GetMute(out bool pbMute);

        [PreserveSig]
        int GetVolumeStepInfo(out uint pnStep, out uint pnStepCount);

        [PreserveSig]
        int VolumeStepUp(Guid pguidEventContext);

        [PreserveSig]
        int VolumeStepDown(Guid pguidEventContext);

        [PreserveSig]
        int QueryHardwareSupport(out uint pdwHardwareSupportMask);

        [PreserveSig]
        int GetVolumeRange(out float pflVolumeMindB, out float pflVolumeMaxdB, out float pflVolumeIncrementdB);
    }

    private static readonly Guid MMDeviceEnumeratorClsid = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid AudioEndpointVolumeIid = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    private static bool GlobalMemoryStatusEx(out MemoryStatusEx buffer)
    {
        buffer = new MemoryStatusEx(true);
        return GlobalMemoryStatusExNative(ref buffer);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public MemoryStatusEx(bool initialize)
        {
            Length = (uint)Marshal.SizeOf<MemoryStatusEx>();
            MemoryLoad = 0;
            TotalPhysical = 0;
            AvailablePhysical = 0;
            TotalPageFile = 0;
            AvailablePageFile = 0;
            TotalVirtual = 0;
            AvailableVirtual = 0;
            AvailableExtendedVirtual = 0;
        }

        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }
}