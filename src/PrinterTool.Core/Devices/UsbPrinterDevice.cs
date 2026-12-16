using System.Text.RegularExpressions;

namespace PrinterTool.Core.Devices;

public sealed record UsbPrinterDevice(
    string PnpDeviceId,
    string Name,
    IReadOnlyList<string> HardwareIds,
    IReadOnlyList<string> CompatibleIds,
    uint ConfigManagerErrorCode,
    bool Present,
    string PnpClass)
{
    /// <summary>Code 28 = chưa cài driver.</summary>
    public const uint ErrorNoDriver = 28;

    public bool IsUsbPrint => PnpDeviceId.StartsWith(@"USBPRINT\", StringComparison.OrdinalIgnoreCase);
    public bool NeedsDriver => ConfigManagerErrorCode == ErrorNoDriver;

    /// <summary>Hậu tố cổng trong instance id, ví dụ "...\7&amp;284CB497&amp;0&amp;USB009" → "USB009".</summary>
    public string? PortSuffixFromInstanceId
    {
        get
        {
            var m = Regex.Match(PnpDeviceId, @"&(USB\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
        }
    }

    public string StatusText => ConfigManagerErrorCode switch
    {
        0 => "Đã có driver",
        28 => "Chưa có driver",
        _ => $"Lỗi thiết bị (mã {ConfigManagerErrorCode})",
    };

    /// <summary>Chuỗi ID cha dạng USB\VID_xxxx&amp;PID_xxxx nếu tìm được trong HardwareIds/CompatibleIds.</summary>
    public string? VidPid
    {
        get
        {
            foreach (string id in HardwareIds.Concat(CompatibleIds).Append(PnpDeviceId))
            {
                var m = Regex.Match(id, @"VID_[0-9A-F]{4}&PID_[0-9A-F]{4}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (m.Success) return m.Value.ToUpperInvariant();
            }
            return null;
        }
    }

    public override string ToString() => $"{Name} [{PnpDeviceId}]";
}
