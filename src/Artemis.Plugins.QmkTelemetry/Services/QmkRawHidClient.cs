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
    private const uint TopLevelUsage = ((uint)UsagePage << 16) | (uint)Usage;
    private const byte CustomSetValueId = 0x07;
    private const byte CustomChannelId = 0x00;
    private const byte TelemetryValueId = 0x01;
    private const byte ProtocolVersion = 0x01;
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

            _outputReportLength = Math.Max(_device.GetMaxOutputReportLength(), RequiredReportLength);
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

    public bool TrySend(byte sequence, byte validMask, byte volumePercent, byte cpuPercent, byte ramPercent, ushort netDownKbps, ushort netUpKbps, uint unixTimestampSeconds)
    {
        if (!EnsureConnected())
            return false;

        if (_stream == null)
            return false;

        try
        {
            byte[] report = CreateReport(_outputReportLength, sequence, validMask, volumePercent, cpuPercent, ramPercent, netDownKbps, netUpKbps, unixTimestampSeconds);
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

    private static byte[] CreateReport(int outputReportLength, byte sequence, byte validMask, byte volumePercent, byte cpuPercent, byte ramPercent, ushort netDownKbps, ushort netUpKbps, uint unixTimestampSeconds)
    {
        int reportLength = Math.Max(outputReportLength, RequiredReportLength);
        byte[] report = new byte[reportLength];
        Span<byte> payload = report.AsSpan(1, PayloadSize);

        payload[0] = CustomSetValueId;      // 0x07
        payload[1] = CustomChannelId;       // 0x00
        payload[2] = TelemetryValueId;      // 0x01
        payload[3] = ProtocolVersion;       // ver
        payload[4] = sequence;              // seq
        payload[5] = validMask;             // valid
        payload[6] = volumePercent;         // vol
        payload[7] = cpuPercent;            // cpu
        payload[8] = ramPercent;            // ram
        BinaryPrimitives.WriteUInt16LittleEndian(payload.Slice(9, 2), netDownKbps);    // dl_lo dl_hi
        BinaryPrimitives.WriteUInt16LittleEndian(payload.Slice(11, 2), netUpKbps);    // ul_lo ul_hi
        BinaryPrimitives.WriteUInt32LittleEndian(payload.Slice(13, 4), unixTimestampSeconds); // ts
        // payload[17..31] remain 0x00 (reserved)

        return report;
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