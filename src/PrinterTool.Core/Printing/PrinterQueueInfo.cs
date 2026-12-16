using System.ComponentModel;
using System.Runtime.InteropServices;
using PrinterTool.Core.Native;

namespace PrinterTool.Core.Printing;

/// <summary>Đọc nhanh cổng/driver của một hàng đợi qua winspool (GetPrinter level 2) — nhanh hơn WMI Win32_Printer.</summary>
public static class PrinterQueueInfo
{
    public sealed record Basics(string PortName, string DriverName);

    /// <summary>PortName có thể là danh sách "USB009,USB010": lấy cổng đầu. Pure.</summary>
    public static string FirstPort(string? portNames) =>
        (portNames ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";

    /// <summary>Null nếu hàng đợi không tồn tại / không mở được.</summary>
    public static Basics? Read(string printerName)
    {
        SafePrinterHandle h;
        try { h = Winspool.Open(printerName); }
        catch (Win32Exception) { return null; }
        using (h)
        {
            IntPtr info = WinspoolPaper.GetPrinterUnmanaged(h, 2);
            try
            {
                var pi = Marshal.PtrToStructure<PRINTER_INFO_2>(info);
                return new Basics(FirstPort(Marshal.PtrToStringUni(pi.pPortName)), Marshal.PtrToStringUni(pi.pDriverName) ?? "");
            }
            finally { Marshal.FreeHGlobal(info); }
        }
    }

    public static bool Exists(string printerName) => Read(printerName) is not null;
}
