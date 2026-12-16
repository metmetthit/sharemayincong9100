using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PrinterTool.Core.Native;

/// <summary>Handle máy in, tự gọi ClosePrinter.</summary>
public sealed class SafePrinterHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafePrinterHandle() : base(ownsHandle: true) { }
    public SafePrinterHandle(IntPtr existing) : base(ownsHandle: true) => SetHandle(existing);

    protected override bool ReleaseHandle() => Winspool.ClosePrinter(handle);
}

/// <summary>DOC_INFO_1W. Con trỏ chuỗi để IntPtr (người gọi cấp phát bằng Marshal.StringToCoTaskMemUni) để chắc chắn tên tài liệu được truyền đúng.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct DOC_INFO_1
{
    public IntPtr pDocName;
    public IntPtr pOutputFile;
    public IntPtr pDatatype;
}

[StructLayout(LayoutKind.Sequential)]
public struct PRINTER_DEFAULTS
{
    public IntPtr pDatatype;      // LPWSTR
    public IntPtr pDevMode;       // LPDEVMODEW
    public uint DesiredAccess;
}

/// <summary>PRINTER_INFO_2W. Mọi con trỏ chuỗi để IntPtr (trỏ vào cùng buffer GetPrinter trả về).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct PRINTER_INFO_2
{
    public IntPtr pServerName;
    public IntPtr pPrinterName;
    public IntPtr pShareName;
    public IntPtr pPortName;
    public IntPtr pDriverName;
    public IntPtr pComment;
    public IntPtr pLocation;
    public IntPtr pDevMode;
    public IntPtr pSepFile;
    public IntPtr pPrintProcessor;
    public IntPtr pDatatype;
    public IntPtr pParameters;
    public IntPtr pSecurityDescriptor;
    public uint Attributes;
    public uint Priority;
    public uint DefaultPriority;
    public uint StartTime;
    public uint UntilTime;
    public uint Status;
    public uint cJobs;
    public uint AveragePrintTime;
}

/// <summary>PRINTER_INFO_9 (DEVMODE theo từng user).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct PRINTER_INFO_9
{
    public IntPtr pDevMode;
}

public static class Winspool
{
    public const uint PRINTER_ACCESS_ADMINISTER = 0x00000004;
    public const uint PRINTER_ACCESS_USE = 0x00000008;
    public const uint PRINTER_ALL_ACCESS = 0x000F000C;

    public const uint DM_IN_BUFFER = 8;
    public const uint DM_OUT_BUFFER = 2;

    public const ushort DC_PAPERS = 2;
    public const ushort DC_DUPLEX = 7;
    public const ushort DC_COPIES = 18;
    public const ushort DC_COLORDEVICE = 32;
    public const ushort DC_PAPERSIZE = 3;
    public const ushort DC_PAPERNAMES = 16;

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool OpenPrinterNative(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool OpenPrinterNative(string pPrinterName, out IntPtr phPrinter, ref PRINTER_DEFAULTS pDefault);

    [DllImport("winspool.drv", SetLastError = true)]
    internal static extern bool ClosePrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", EntryPoint = "StartDocPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern uint StartDocPrinter(SafePrinterHandle hPrinter, uint level, ref DOC_INFO_1 pDocInfo);

    [DllImport("winspool.drv", SetLastError = true)]
    public static extern bool EndDocPrinter(SafePrinterHandle hPrinter);

    [DllImport("winspool.drv", SetLastError = true)]
    public static extern bool StartPagePrinter(SafePrinterHandle hPrinter);

    [DllImport("winspool.drv", SetLastError = true)]
    public static extern bool EndPagePrinter(SafePrinterHandle hPrinter);

    [DllImport("winspool.drv", SetLastError = true)]
    public static extern bool WritePrinter(SafePrinterHandle hPrinter, in byte pBuf, uint cbBuf, out uint pcWritten);

    [DllImport("winspool.drv", SetLastError = true)]
    public static extern bool AbortPrinter(SafePrinterHandle hPrinter);

    [DllImport("winspool.drv", EntryPoint = "GetPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool GetPrinter(SafePrinterHandle hPrinter, uint level, IntPtr pPrinter, uint cbBuf, out uint pcbNeeded);

    [DllImport("winspool.drv", EntryPoint = "SetPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool SetPrinter(SafePrinterHandle hPrinter, uint level, IntPtr pPrinter, uint command);

    /// <summary>Trả về kích thước buffer (mode 0) hoặc IDOK(1)/IDCANCEL(2) hoặc &lt;0 khi lỗi.</summary>
    [DllImport("winspool.drv", EntryPoint = "DocumentPropertiesW", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern int DocumentProperties(IntPtr hWnd, SafePrinterHandle hPrinter, string pDeviceName,
        byte[]? pDevModeOutput, byte[]? pDevModeInput, uint fMode);

    [DllImport("winspool.drv", EntryPoint = "DocumentPropertiesW", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern int DocumentPropertiesSize(IntPtr hWnd, SafePrinterHandle hPrinter, string pDeviceName,
        IntPtr pDevModeOutput, IntPtr pDevModeInput, uint fMode);

    /// <summary>Trả số phần tử (hoặc -1). Với DC_PAPERSIZE: mỗi phần tử là POINT (2 int, đơn vị 0,1 mm).</summary>
    [DllImport("winspool.drv", EntryPoint = "DeviceCapabilitiesW", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern int DeviceCapabilities(string pDevice, string? pPort, ushort fwCapability, byte[]? pOutput, IntPtr pDevMode);

    public static SafePrinterHandle Open(string printerName, uint access = PRINTER_ACCESS_USE)
    {
        bool ok;
        IntPtr h;
        if (access == PRINTER_ACCESS_USE)
        {
            ok = OpenPrinterNative(printerName, out h, IntPtr.Zero);
        }
        else
        {
            var def = new PRINTER_DEFAULTS { pDatatype = IntPtr.Zero, pDevMode = IntPtr.Zero, DesiredAccess = access };
            ok = OpenPrinterNative(printerName, out h, ref def);
        }
        if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error(), $"OpenPrinter('{printerName}') thất bại");
        return new SafePrinterHandle(h);
    }
}
