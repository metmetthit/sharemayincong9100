using System.ComponentModel;
using System.Runtime.InteropServices;
using PrinterTool.Core.Native;

namespace PrinterTool.Core.Printing;

/// <summary>
/// Một job in RAW đẩy thẳng vào hàng đợi máy in qua winspool (OpenPrinter/StartDocPrinter/WritePrinter).
/// Dùng lại được cho RawPrintServer (phase 2).
/// </summary>
public sealed class RawPrintJob : IDisposable
{
    private SafePrinterHandle? _handle;
    private bool _docStarted;
    private bool _pageStarted;
    private bool _ended;

    public uint JobId { get; private set; }
    public string PrinterName { get; }
    public long BytesWritten { get; private set; }

    private RawPrintJob(string printerName) => PrinterName = printerName;

    /// <summary>Mở máy in và bắt đầu job RAW. Ném Win32Exception khi lỗi.</summary>
    public static RawPrintJob Start(string printerName, string documentName)
    {
        var job = new RawPrintJob(printerName);
        try
        {
            job._handle = Winspool.Open(printerName);
            IntPtr pName = Marshal.StringToCoTaskMemUni(documentName);
            IntPtr pType = Marshal.StringToCoTaskMemUni("RAW");
            uint id;
            try
            {
                var di = new DOC_INFO_1 { pDocName = pName, pOutputFile = IntPtr.Zero, pDatatype = pType };
                id = Winspool.StartDocPrinter(job._handle, 1, ref di);
            }
            finally { Marshal.FreeCoTaskMem(pName); Marshal.FreeCoTaskMem(pType); }
            if (id == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "StartDocPrinter thất bại");
            job.JobId = id;
            job._docStarted = true;
            if (!Winspool.StartPagePrinter(job._handle))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "StartPagePrinter thất bại");
            job._pageStarted = true;
            return job;
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    /// <summary>Ghi toàn bộ dữ liệu, lặp nếu WritePrinter ghi thiếu.</summary>
    public void Write(byte[] buffer, int offset, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (offset + count > buffer.Length) throw new ArgumentException("offset + count vượt quá buffer.");
        Write(buffer.AsSpan(offset, count));
    }

    /// <summary>Ghi toàn bộ dữ liệu, lặp nếu WritePrinter ghi thiếu (ghi thiếu là hợp lệ theo winspool).</summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        if (_handle is null || _ended) throw new ObjectDisposedException(nameof(RawPrintJob));
        while (!data.IsEmpty)
        {
            if (!Winspool.WritePrinter(_handle, in MemoryMarshal.GetReference(data), (uint)data.Length, out uint written))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "WritePrinter thất bại");
            if (written == 0)
                throw new IOException("WritePrinter không ghi được byte nào.");
            data = data[(int)written..];
            BytesWritten += written;
        }
    }

    /// <summary>Kết thúc job (EndPage + EndDoc) rồi đóng handle. Gọi nhiều lần an toàn.</summary>
    public void End()
    {
        if (_ended) return;
        _ended = true;
        Win32Exception? error = null;
        if (_handle is not null && !_handle.IsInvalid)
        {
            if (_pageStarted && !Winspool.EndPagePrinter(_handle))
                error = new Win32Exception(Marshal.GetLastWin32Error(), "EndPagePrinter thất bại");
            if (_docStarted && !Winspool.EndDocPrinter(_handle))
                error ??= new Win32Exception(Marshal.GetLastWin32Error(), "EndDocPrinter thất bại");
        }
        _pageStarted = _docStarted = false;
        _handle?.Dispose();
        _handle = null;
        if (error is not null) throw error;
    }

    /// <summary>Huỷ job (dùng khi lỗi giữa chừng không muốn in dở).</summary>
    public void Abort()
    {
        if (_ended) return;
        _ended = true;
        if (_handle is not null && !_handle.IsInvalid && _docStarted) Winspool.AbortPrinter(_handle);
        _handle?.Dispose();
        _handle = null;
    }

    public void Dispose()
    {
        if (_ended) { _handle?.Dispose(); _handle = null; return; }
        try { End(); }
        catch (Win32Exception ex)
        {
            Infrastructure.Logger.Instance.Error($"Kết thúc job in '{PrinterName}' lỗi", ex);
        }
    }
}
