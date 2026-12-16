using System.Runtime.InteropServices;

namespace PrinterTool.Core.WebPrint;

/// <summary>
/// Đo kích thước lệnh in trong spooler (JOB_INFO_2.Size, byte) ngay sau EndDoc — chỉ để chẩn đoán tốc độ.
/// Làm một lần, không chờ, mọi lỗi → -1 (lệnh đã in xong và biến mất khỏi hàng đợi, hoặc không có quyền).
/// </summary>
internal static class SpoolProbe
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME { public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds; }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOB_INFO_2
    {
        public uint JobId;
        public IntPtr pPrinterName, pMachineName, pUserName, pDocument, pNotifyName, pDatatype, pPrintProcessor, pParameters, pDriverName, pDevMode, pStatus, pSecurityDescriptor;
        public uint Status, Priority, Position, StartTime, UntilTime, TotalPages, Size;
        public SYSTEMTIME Submitted;
        public uint Time, PagesPrinted;
    }

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool OpenPrinter(string name, out IntPtr h, IntPtr defaults);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr h);

    [DllImport("winspool.drv", EntryPoint = "EnumJobsW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumJobs(IntPtr h, uint first, uint count, uint level, IntPtr buf, uint cb, out uint needed, out uint returned);

    /// <summary>Kích thước lệnh in mới nhất có tên tài liệu <paramref name="docName"/>; -1 nếu không tìm thấy.</summary>
    public static long TryGetJobSize(string printerName, string docName)
    {
        IntPtr h = IntPtr.Zero, buf = IntPtr.Zero;
        try
        {
            if (!OpenPrinter(printerName, out h, IntPtr.Zero)) return -1;
            EnumJobs(h, 0, 100, 2, IntPtr.Zero, 0, out uint need, out _);
            if (need == 0) return -1;
            buf = Marshal.AllocHGlobal((int)need);
            if (!EnumJobs(h, 0, 100, 2, buf, need, out _, out uint n)) return -1;
            long best = -1; uint bestId = 0;
            int sz = Marshal.SizeOf<JOB_INFO_2>();
            for (int i = 0; i < n; i++)
            {
                var ji = Marshal.PtrToStructure<JOB_INFO_2>(buf + i * sz);
                string? doc = ji.pDocument == IntPtr.Zero ? null : Marshal.PtrToStringUni(ji.pDocument);
                if (doc == docName && ji.JobId >= bestId) { bestId = ji.JobId; best = ji.Size; }
            }
            return best;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ArgumentException or OutOfMemoryException or SEHException)
        {
            return -1;
        }
        finally
        {
            if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            if (h != IntPtr.Zero) ClosePrinter(h);
        }
    }
}
