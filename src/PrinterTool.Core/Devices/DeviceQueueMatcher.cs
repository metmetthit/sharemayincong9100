using Microsoft.Win32;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Printing;

namespace PrinterTool.Core.Devices;

/// <summary>Ghép thiết bị USB với hàng đợi (Win32_Printer) đã có.</summary>
public static class DeviceQueueMatcher
{
    /// <summary>Tên cổng (USB009) của thiết bị: ưu tiên registry Enum\&lt;id&gt;\Device Parameters\PortName, rồi hậu tố instance id.</summary>
    public static string? GetPortName(UsbPrinterDevice device)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Enum\" + device.PnpDeviceId + @"\Device Parameters");
            if (key?.GetValue("PortName") is string p && p.Length > 0) return p;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            Logger.Instance.Warn($"Không đọc registry cổng của '{device.PnpDeviceId}': {ex.Message}");
        }
        return device.PortSuffixFromInstanceId;
    }

    /// <summary>Tìm hàng đợi in của thiết bị: trùng cổng USB; nếu không biết cổng thì khớp tên chuẩn hoá.</summary>
    public static PrinterInfo? FindQueue(UsbPrinterDevice device, IEnumerable<PrinterInfo> printers)
    {
        string? port = GetPortName(device);
        var list = printers.ToList();
        if (port is not null)
        {
            var byPort = list.FirstOrDefault(p => string.Equals(p.PortName, port, StringComparison.OrdinalIgnoreCase));
            if (byPort is not null) return byPort;
        }
        // Dự phòng: cổng USB + tên driver nằm trong Hardware ID / tên thiết bị.
        string hay = Normalize(device.Name + string.Concat(device.HardwareIds));
        return list.FirstOrDefault(p => p.IsUsbPort && Normalize(p.DriverName).Length >= 4 && hay.Contains(Normalize(p.DriverName), StringComparison.Ordinal));
    }

    public static string Normalize(string s) =>
        new(s.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
}
