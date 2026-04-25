using System.Buffers.Binary;
using HidSharp;
using HidSharp.Reports;
using Serilog;

namespace Artemis.Plugins.QmkTelemetry.Services;

internal sealed class QmkRawHidClient : IDisposable
{
    private const int VendorId = 0x6879;
    private const int ProductId = 0x0420;
    private const int UsagePage = 0xFF60;
    private const int Usage = 0x61;
    private const int PayloadSize = 32;
    private const int ValueDataLength = 14;
    private const uint TopLevelUsage = ((uint)UsagePage << 16) | (uint)Usage;
    private const byte VendorTelemetrySetCommandId = 0xFC;
    private const byte HostStatusPayloadId = 0x01;
    private const byte ProtocolVersion = 0x02;
    private const int RequiredReportLength = PayloadSize + 1;

    private readonly ILogger _logger;
    private HidDevice? _device;
    private HidStream? _stream;
    private bool _connected;
    private DateTimeOffset _lastDiscoveryFailureLogUtc;
    private int _outputReportLength = RequiredReportLength;

    public QmkRawHidClient(ILogger logger)
    {
        _logger = logger;
    }

    public bool IsConnected => _connected && _stream != null && _stream.CanWrite;

    public bool EnsureConnected()
    {
        if (IsConnected)
            return true;

        DisposeStream();

        try
        {
            _device = DeviceList.Local.GetHidDevices(VendorId, ProductId)
                .FirstOrDefault(device => device.GetMaxOutputReportLength() >= RequiredReportLength && MatchesUsage(device));

            if (_device == null)
            {
                LogDiscoveryFailure("QMK Raw HID device not found");
                return false;
            }

            if (!_device.TryOpen(out _stream))
            {
                LogDiscoveryFailure("QMK Raw HID device found but could not be opened");
                return false;
            }

            _outputReportLength = RequiredReportLength;
            int deviceOutputLength = _device.GetMaxOutputReportLength();
            if (deviceOutputLength > RequiredReportLength)
            {
                _logger.Debug(
                    "QMK Raw HID device reports max output length {DeviceOutputLength}; sending fixed protocol length {RequiredReportLength}",
                    deviceOutputLength,
                    RequiredReportLength);
            }
            if (_stream.CanTimeout)
            {
                _stream.WriteTimeout = 500;
                _stream.ReadTimeout = 500;
            }

            _connected = true;
            _logger.Information("Connected to QMK Raw HID endpoint {DevicePath}", _device.DevicePath);
            return true;
        }
        catch (Exception exception)
        {
            _connected = false;
            LogDiscoveryFailure("Exception while opening QMK Raw HID device", exception);
            return false;
        }
    }

    public bool TrySend(byte sequence, byte validMask, byte volumePercent, byte cpuPercent, byte ramPercent, uint netDownKbps, uint netUpKbps)
    {
        if (!EnsureConnected())
            return false;

        if (_stream == null)
            return false;

        try
        {
            byte[] report = CreateReport(_outputReportLength, sequence, validMask, volumePercent, cpuPercent, ramPercent, netDownKbps, netUpKbps);

            _stream.Write(report);
            return true;
        }
        catch (Exception exception)
        {
            _logger.Warning(exception, "Failed to send telemetry packet to QMK Raw HID device");
            MarkDisconnected();
            return false;
        }
    }

    private static bool MatchesUsage(HidDevice device)
    {
        try
        {
            ReportDescriptor descriptor = device.GetReportDescriptor();
            return descriptor.DeviceItems.Any(item => item.Usages.GetAllValues().Any(usageValue => usageValue == TopLevelUsage));
        }
        catch
        {
            return false;
        }
    }

    private static byte[] CreateReport(int outputReportLength, byte sequence, byte validMask, byte volumePercent, byte cpuPercent, byte ramPercent, uint netDownKbps, uint netUpKbps)
    {
        int reportLength = Math.Max(outputReportLength, RequiredReportLength);
        byte[] report = new byte[reportLength];
        Span<byte> payload = report.AsSpan(1, PayloadSize);

        // Vendor telemetry packet for HOST_STATUS value_data.
        payload[0] = VendorTelemetrySetCommandId;     // 0xFC command
        payload[1] = HostStatusPayloadId;             // 0x01 payload selector
        Span<byte> valueData = payload.Slice(2, ValueDataLength);

        valueData[0] = ProtocolVersion;               // protocol_version (u8)
        valueData[1] = sequence;                      // sequence (u8)
        valueData[2] = validMask;                     // valid_mask (u8)
        valueData[3] = volumePercent;                 // volume_percent (u8)
        valueData[4] = cpuPercent;                    // cpu_percent (u8)
        valueData[5] = ramPercent;                    // ram_percent (u8)

        SplitKbps(netDownKbps, out ushort downKbpsPart, out ushort downMbpsPart);
        SplitKbps(netUpKbps, out ushort upKbpsPart, out ushort upMbpsPart);

        BinaryPrimitives.WriteUInt16LittleEndian(valueData.Slice(6, 2), downKbpsPart);
        BinaryPrimitives.WriteUInt16LittleEndian(valueData.Slice(8, 2), downMbpsPart);
        BinaryPrimitives.WriteUInt16LittleEndian(valueData.Slice(10, 2), upKbpsPart);
        BinaryPrimitives.WriteUInt16LittleEndian(valueData.Slice(12, 2), upMbpsPart);
        // payload[16..31] remain 0x00 (reserved)

        return report;
    }

    private static void SplitKbps(uint totalKbps, out ushort kbpsPart, out ushort mbpsPart)
    {
        uint mbps = totalKbps / 1000;
        uint kbps = totalKbps % 1000;

        kbpsPart = (ushort)Math.Min(kbps, ushort.MaxValue);
        mbpsPart = (ushort)Math.Min(mbps, ushort.MaxValue);
    }

    private void MarkDisconnected()
    {
        if (_connected)
            _logger.Information("Disconnected from QMK Raw HID endpoint");

        _connected = false;
        DisposeStream();
    }

    private void DisposeStream()
    {
        _stream?.Dispose();
        _stream = null;
        _device = null;
    }

    private void LogDiscoveryFailure(string message, Exception? exception = null)
    {
        if (DateTimeOffset.UtcNow - _lastDiscoveryFailureLogUtc < TimeSpan.FromSeconds(10))
            return;

        _lastDiscoveryFailureLogUtc = DateTimeOffset.UtcNow;
        if (exception == null)
            _logger.Information(message);
        else
            _logger.Warning(exception, message);
    }

    public void Dispose()
    {
        DisposeStream();
        _connected = false;
    }
}