using System.ComponentModel;
using System.Runtime.InteropServices;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Native;

namespace PrinterTool.Core.Printing;

/// <summary>Đọc/ghi khổ giấy mặc định (DEVMODE) và danh sách khổ giấy qua winspool. Đồng bộ — gọi qua Task.Run.</summary>
public static class WinspoolPaper
{
    /// <summary>Danh sách khổ giấy driver hỗ trợ (DeviceCapabilities DC_PAPERS/DC_PAPERSIZE/DC_PAPERNAMES).</summary>
    public static IReadOnlyList<PaperSizeInfo> GetPaperSizes(string printerName)
    {
        int n = Winspool.DeviceCapabilities(printerName, null, Winspool.DC_PAPERS, null, IntPtr.Zero);
        if (n <= 0) return Array.Empty<PaperSizeInfo>();

        var ids = new byte[n * 2];
        var sizes = new byte[n * 8];
        var names = new byte[n * 64 * 2];
        int nIds = Winspool.DeviceCapabilities(printerName, null, Winspool.DC_PAPERS, ids, IntPtr.Zero);
        int nSizes = Winspool.DeviceCapabilities(printerName, null, Winspool.DC_PAPERSIZE, sizes, IntPtr.Zero);
        int nNames = Winspool.DeviceCapabilities(printerName, null, Winspool.DC_PAPERNAMES, names, IntPtr.Zero);
        if (nIds <= 0) return Array.Empty<PaperSizeInfo>();

        var list = new List<PaperSizeInfo>(nIds);
        for (int i = 0; i < nIds; i++)
        {
            short id = BitConverter.ToInt16(ids, i * 2);
            double w = 0, h = 0;
            if (i < nSizes)
            {
                w = BitConverter.ToInt32(sizes, i * 8) / 10.0;
                h = BitConverter.ToInt32(sizes, i * 8 + 4) / 10.0;
            }
            string name = "";
            if (i < nNames)
            {
                name = System.Text.Encoding.Unicode.GetString(names, i * 128, 128);
                int z = name.IndexOf('\0');
                if (z >= 0) name = name[..z];
            }
            list.Add(new PaperSizeInfo(id, name, w, h));
        }
        return list;
    }

    /// <summary>
    /// dmPaperSize trong DEVMODE MẶC ĐỊNH CHUNG (PRINTER_INFO_2). KHÔNG phải cái ứng dụng thật sự dùng
    /// (DEVMODE riêng của user ghi đè) — chỉ dùng để chẩn đoán. Xác minh khổ giấy phải dùng <see cref="ReadEffectivePaperSize"/>.
    /// </summary>
    public static short? GetDefaultPaperSize(string printerName)
    {
        using var h = Winspool.Open(printerName);
        byte[]? dm = ReadDefaultDevMode(h, printerName);
        if (dm is null) return null;
        return DevModeBuffer.GetPaperSize(dm);
    }

    /// <summary>
    /// dmPaperSize của DEVMODE HIỆU LỰC (DocumentProperties, hWnd=0, DM_OUT_BUFFER): đã gộp DEVMODE chung + DEVMODE riêng
    /// của user hiện tại — đúng thứ Word/Excel dùng (F1). Null nếu không đọc được.
    /// </summary>
    public static short? ReadEffectivePaperSize(string printerName)
    {
        using var h = Winspool.Open(printerName);
        byte[]? dm = ReadEffectiveDevMode(h, printerName);
        return dm is null ? null : DevModeBuffer.GetPaperSize(dm);
    }

    /// <summary>DEVMODE hiệu lực (kèm dmDriverExtra) qua DocumentProperties(hWnd=0, pDevModeInput=null, DM_OUT_BUFFER).</summary>
    internal static byte[]? ReadEffectiveDevMode(SafePrinterHandle h, string printerName)
    {
        int size = Winspool.DocumentPropertiesSize(IntPtr.Zero, h, printerName, IntPtr.Zero, IntPtr.Zero, 0);
        if (size <= 0) return null;
        var dm = new byte[size];
        int rc = Winspool.DocumentProperties(IntPtr.Zero, h, printerName, dm, null, Winspool.DM_OUT_BUFFER);
        return rc == 1 && DevModeBuffer.IsValid(dm) ? dm : null;
    }

    /// <summary>
    /// Đặt khổ giấy trong DEVMODE RIÊNG của user hiện tại (SetPrinter level 9): đọc DEVMODE hiệu lực → đổi paper →
    /// DocumentProperties(DM_IN|DM_OUT) hợp lệ hoá → SetPrinter(9, PRINTER_INFO_9{pDevMode}). Ném khi thất bại.
    /// </summary>
    public static void SetUserPaperSize(string printerName, short paperSize, string? formName)
    {
        using var h = Winspool.Open(printerName); // level 9 chỉ cần PRINTER_ACCESS_USE
        byte[] current = ReadEffectiveDevMode(h, printerName)
                         ?? throw new InvalidOperationException("Driver không cung cấp DEVMODE hiệu lực.");
        DevModeBuffer.SetPaperSize(current, paperSize, formName);

        var output = new byte[Math.Max(current.Length, 4096)];
        int need = Winspool.DocumentPropertiesSize(IntPtr.Zero, h, printerName, IntPtr.Zero, IntPtr.Zero, 0);
        if (need > output.Length) output = new byte[need];
        int rc = Winspool.DocumentProperties(IntPtr.Zero, h, printerName, output, current,
            Winspool.DM_IN_BUFFER | Winspool.DM_OUT_BUFFER);
        if (rc != 1) throw new Win32Exception(Marshal.GetLastWin32Error(), $"DocumentProperties(validate) trả về {rc}");
        if (!DevModeBuffer.IsValid(output) || DevModeBuffer.GetPaperSize(output) != paperSize)
            throw new InvalidOperationException(
                $"Driver từ chối khổ giấy {paperSize} (sau hợp lệ hoá = {(DevModeBuffer.IsValid(output) ? DevModeBuffer.GetPaperSize(output).ToString() : "DEVMODE rỗng")}).");

        var pinned = GCHandle.Alloc(output, GCHandleType.Pinned);
        IntPtr p9 = Marshal.AllocHGlobal(Marshal.SizeOf<PRINTER_INFO_9>());
        try
        {
            Marshal.StructureToPtr(new PRINTER_INFO_9 { pDevMode = pinned.AddrOfPinnedObject() }, p9, false);
            if (!Winspool.SetPrinter(h, 9, p9, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetPrinter level 9 (DEVMODE theo user) thất bại");
        }
        finally
        {
            Marshal.FreeHGlobal(p9);
            pinned.Free();
        }
    }

    /// <summary>
    /// Đặt khổ giấy mặc định CHUNG: GetPrinter(2) → DEVMODE → DocumentProperties(DM_IN|DM_OUT) hợp lệ hoá → SetPrinter(2).
    /// Không đụng DEVMODE riêng của user (xem <see cref="SetUserPaperSize"/>). Ném Win32Exception khi thất bại.
    /// </summary>
    public static void SetDefaultPaperSize(string printerName, short paperSize, string? formName)
    {
        using var h = Winspool.Open(printerName, Winspool.PRINTER_ALL_ACCESS);

        byte[]? current = ReadDefaultDevMode(h, printerName);
        if (current is null) throw new InvalidOperationException("Driver không cung cấp DEVMODE mặc định.");

        DevModeBuffer.SetPaperSize(current, paperSize, formName);

        // Cho driver hợp nhất/kiểm tra DEVMODE (giữ nguyên dmDriverExtra).
        int size = Winspool.DocumentPropertiesSize(IntPtr.Zero, h, printerName, IntPtr.Zero, IntPtr.Zero, 0);
        if (size <= 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "DocumentProperties(size) thất bại");
        var output = new byte[Math.Max(size, current.Length)];
        int rc = Winspool.DocumentProperties(IntPtr.Zero, h, printerName, output, current,
            Winspool.DM_IN_BUFFER | Winspool.DM_OUT_BUFFER);
        if (rc != 1) throw new Win32Exception(Marshal.GetLastWin32Error(), $"DocumentProperties trả về {rc}");

        var pinned = GCHandle.Alloc(output, GCHandleType.Pinned);
        IntPtr info = IntPtr.Zero;
        try
        {
            IntPtr devPtr = pinned.AddrOfPinnedObject();
            // Buffer GetPrinter phải còn sống: các con trỏ chuỗi trong PRINTER_INFO_2 trỏ vào chính nó.
            info = GetPrinterUnmanaged(h, 2);
            var pi = Marshal.PtrToStructure<PRINTER_INFO_2>(info);
            pi.pDevMode = devPtr;
            pi.pSecurityDescriptor = IntPtr.Zero; // không đụng tới ACL
            Marshal.StructureToPtr(pi, info, false);

            if (!Winspool.SetPrinter(h, 2, info, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetPrinter level 2 (DEVMODE chung) thất bại");
        }
        finally
        {
            if (info != IntPtr.Zero) Marshal.FreeHGlobal(info);
            pinned.Free();
        }
    }

    private static byte[]? ReadDefaultDevMode(SafePrinterHandle h, string printerName)
    {
        IntPtr info = GetPrinterUnmanaged(h, 2);
        try
        {
            var pi = Marshal.PtrToStructure<PRINTER_INFO_2>(info);
            if (pi.pDevMode != IntPtr.Zero)
            {
                ushort dmSize = (ushort)Marshal.ReadInt16(pi.pDevMode, DevModeBuffer.OffsetSize);
                ushort extra = (ushort)Marshal.ReadInt16(pi.pDevMode, DevModeBuffer.OffsetDriverExtra);
                int total = dmSize + extra;
                if (dmSize >= DevModeBuffer.MinimumSize && total > 0 && total < 1024 * 1024)
                {
                    var copy = new byte[total];
                    Marshal.Copy(pi.pDevMode, copy, 0, total);
                    return copy;
                }
            }
        }
        finally { Marshal.FreeHGlobal(info); }

        // Không có DEVMODE trong PRINTER_INFO_2 → xin DEVMODE mặc định từ driver.
        return ReadEffectiveDevMode(h, printerName);
    }

    /// <summary>GetPrinter(level) vào bộ nhớ unmanaged (người gọi FreeHGlobal).</summary>
    internal static IntPtr GetPrinterUnmanaged(SafePrinterHandle h, uint level)
    {
        Winspool.GetPrinter(h, level, IntPtr.Zero, 0, out uint needed);
        if (needed == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "GetPrinter(size) thất bại");
        IntPtr buf = Marshal.AllocHGlobal((int)needed);
        if (!Winspool.GetPrinter(h, level, buf, needed, out _))
        {
            int err = Marshal.GetLastWin32Error();
            Marshal.FreeHGlobal(buf);
            throw new Win32Exception(err, "GetPrinter thất bại");
        }
        return buf;
    }
}
