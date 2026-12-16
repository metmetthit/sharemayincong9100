using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Native;
using PrinterTool.Core.Printing;

namespace PrinterTool.Core.WebPrint;

/// <summary>Hàng đợi in không tồn tại (đã xoá/đổi tên).</summary>
public sealed class PrinterNotFoundException : Exception
{
    public PrinterNotFoundException(string printerName) : base($"Không tìm thấy máy in '{printerName}'.") { }
}

/// <summary>Tuỳ chọn một lệnh in GDI trực tiếp.</summary>
internal sealed record GdiJobOptions(int Copies, bool Mono, int Duplex, int MediaWidthHundredthsMm, int MediaHeightHundredthsMm, string? OutputFile);

/// <summary>Kích thước (điểm ảnh thiết bị) của trang hiện tại: vùng in được, cả tờ giấy, lề, độ phân giải.</summary>
internal readonly record struct PageGeometry(int PrintW, int PrintH, int PhysW, int PhysH, int OffX, int OffY, int DpiX, int DpiY);

/// <summary>
/// Khả năng của một máy in, hỏi driver LƯỜI (từng mục khi cần, 0,1–0,4 s mỗi lần với driver ảo/host-based) và nhớ lại một thời gian:
/// các lệnh in liên tiếp không phải hỏi lại. Tách riêng vì thuần dữ liệu + dễ thay bằng bản giả trong test.
/// </summary>
public sealed class DeviceCapsEntry
{
    private readonly Lazy<bool> _color, _duplex;
    private readonly Lazy<int> _maxCopies;
    private readonly Lazy<IReadOnlyList<PaperSizeInfo>> _papers;

    public DeviceCapsEntry(Func<bool> color, Func<bool> duplex, Func<int> maxCopies, Func<IReadOnlyList<PaperSizeInfo>> papers)
    {
        _color = new Lazy<bool>(color);
        _duplex = new Lazy<bool>(duplex);
        _maxCopies = new Lazy<int>(maxCopies);
        _papers = new Lazy<IReadOnlyList<PaperSizeInfo>>(papers);
    }

    public bool Color => _color.Value;
    public bool Duplex => _duplex.Value;
    public int MaxCopies => Math.Max(1, _maxCopies.Value);
    public IReadOnlyList<PaperSizeInfo> Papers => _papers.Value;

    /// <summary>Đọc thật qua winspool DeviceCapabilities (mỗi mục chỉ khi được hỏi tới).</summary>
    public static DeviceCapsEntry ForPrinter(string name) => new(
        // 0 = đơn sắc; 1 = màu; -1 (lỗi hỏi driver) → coi là màu để KHÔNG vô cớ ép ảnh sang xám.
        color: () => Winspool.DeviceCapabilities(name, null, Winspool.DC_COLORDEVICE, null, IntPtr.Zero) != 0,
        duplex: () => Winspool.DeviceCapabilities(name, null, Winspool.DC_DUPLEX, null, IntPtr.Zero) == 1,
        maxCopies: () => Winspool.DeviceCapabilities(name, null, Winspool.DC_COPIES, null, IntPtr.Zero),
        papers: () =>
        {
            try { return WinspoolPaper.GetPaperSizes(name); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return Array.Empty<PaperSizeInfo>(); }
        });
}

/// <summary>Chọn khổ giấy của driver theo kích thước yêu cầu (phần thuần để test).</summary>
public static class PaperMatcher
{
    /// <summary>Khổ giấy có kích thước (±1 mm, không phân biệt hướng) trùng khổ yêu cầu (1/100 mm); gần nhất thắng; null nếu không có.</summary>
    public static PaperSizeInfo? Find(IReadOnlyList<PaperSizeInfo> papers, int widthHundredthsMm, int heightHundredthsMm)
    {
        int lo = Math.Min(widthHundredthsMm, heightHundredthsMm), hi = Math.Max(widthHundredthsMm, heightHundredthsMm);
        PaperSizeInfo? best = null;
        double bestScore = double.MaxValue;
        foreach (var p in papers)
        {
            double w = p.WidthMm * 100, h = p.HeightMm * 100;
            double plo = Math.Min(w, h), phi = Math.Max(w, h);
            double dl = Math.Abs(plo - lo), dh = Math.Abs(phi - hi);
            if (dl <= 100 && dh <= 100 && dl + dh < bestScore) { best = p; bestScore = dl + dh; }
        }
        return best;
    }
}

/// <summary>
/// Một lệnh in GDI TRỰC TIẾP (CreateDC → StartDoc → [StartPage → StretchDIBits → EndPage]* → EndDoc), không qua System.Drawing.Printing.
/// Lý do: PrintDocument/PrinterSettings hỏi driver hàng chục lần (mỗi lần 0,1–0,45 s: IsValid, MaximumCopies, SupportsColor, PaperSize ×2/trang,
/// HardMargin, GetHdevmode…) và GDI+ DrawImage lấy mẫu lại lên 600 dpi — đo thật: 2,5 s → 0,8 s cho 1 trang tới "Microsoft Print to PDF".
/// DEVMODE hiệu lực (đã gộp DEVMODE riêng của user — F1) đọc MỘT lần, chỉnh trực tiếp các trường cần (hướng, màu, số bản, hai mặt, khổ giấy)
/// như PrintDocument vẫn làm, rồi CreateDC. Tất cả gọi trên MỘT luồng.
/// </summary>
internal sealed class DirectGdiJob : IDisposable
{
    // Khả năng máy in nhớ 5 phút (không đổi trong thực tế).
    private static readonly TtlCache<string, DeviceCapsEntry> CapsCache = new(TimeSpan.FromMinutes(5));

    private readonly PrintTimings _t;
    private readonly string _printer;
    private readonly string? _outputFile;
    private readonly byte[] _devMode;
    private IntPtr _dc;
    private bool _landscape;
    private bool _docStarted, _ended;

    public bool Gray { get; }
    public bool HardwareCopies { get; }
    /// <summary>Hình học trang DỌC (DC mới tạo). Trang ngang ≈ hoán đổi; số thật lấy ở <see cref="BeginPage"/>.</summary>
    public PageGeometry Portrait { get; }
    /// <summary>Hình học của trang đang in (sau <see cref="BeginPage"/>).</summary>
    public PageGeometry Page { get; private set; }

    private DirectGdiJob(string printer, string? outputFile, byte[] dm, IntPtr dc, bool gray, bool hardwareCopies, PageGeometry portrait, PrintTimings t)
    {
        _printer = printer; _outputFile = outputFile; _devMode = dm; _dc = dc; Gray = gray; HardwareCopies = hardwareCopies; Portrait = portrait; Page = portrait; _t = t;
    }

    /// <summary>Mở máy in, đọc/chỉnh DEVMODE, tạo DC. Ném <see cref="PrinterNotFoundException"/> nếu hàng đợi không tồn tại.</summary>
    public static DirectGdiJob Open(string printerName, GdiJobOptions o, PrintTimings t, TtlCache<string, DeviceCapsEntry>? capsCache = null)
    {
        byte[] dm;
        try
        {
            using var h = Winspool.Open(printerName);
            dm = WinspoolPaper.ReadEffectiveDevMode(h, printerName)
                 ?? throw new InvalidOperationException($"Không đọc được cấu hình in (DEVMODE) của '{printerName}'.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 1801 or 2 or 1722) // INVALID_PRINTER_NAME / FILE_NOT_FOUND / RPC unavailable (máy in mạng đã mất)
        {
            throw new PrinterNotFoundException(printerName);
        }

        var caps = (capsCache ?? CapsCache).GetOrAdd(printerName, DeviceCapsEntry.ForPrinter);
        bool color = true;
        try { color = caps.Color; } catch (Exception ex) when (ex is Win32Exception or DllNotFoundException) { }
        bool gray = o.Mono || !color;

        DevModeBuffer.SetOrientation(dm, landscape: false); // luôn đặt rõ ràng; từng trang đổi sau bằng ResetDC
        if (o.Mono) DevModeBuffer.SetMonochrome(dm);

        bool hardware = true;
        if (o.Copies > 1)
        {
            int max = 1;
            try { max = caps.MaxCopies; } catch (Exception ex) when (ex is Win32Exception or DllNotFoundException) { }
            hardware = o.Copies <= max;
        }
        DevModeBuffer.SetCopies(dm, (short)(hardware ? o.Copies : 1), collate: hardware && o.Copies > 1);

        if (o.Duplex != 0)
        {
            bool can = false;
            try { can = caps.Duplex; } catch (Exception ex) when (ex is Win32Exception or DllNotFoundException) { }
            if (can) DevModeBuffer.SetDuplex(dm, o.Duplex == 2 ? DevModeBuffer.DMDUP_HORIZONTAL : DevModeBuffer.DMDUP_VERTICAL);
            else Logger.Instance.Warn($"AirPrint: '{printerName}' không in hai mặt được — in một mặt.");
        }

        if (o.MediaWidthHundredthsMm > 0 && o.MediaHeightHundredthsMm > 0)
        {
            var paper = PaperMatcher.Find(caps.Papers, o.MediaWidthHundredthsMm, o.MediaHeightHundredthsMm);
            if (paper is not null) DevModeBuffer.SetPaperSize(dm, paper.Id, string.IsNullOrWhiteSpace(paper.Name) ? null : paper.Name);
        }

        IntPtr dc = CreateDevice(printerName, dm);
        try
        {
            var geo = ReadGeometry(dc);
            return new DirectGdiJob(printerName, o.OutputFile, dm, dc, gray, hardware, geo, t);
        }
        catch
        {
            DeleteDC(dc);
            throw;
        }
    }

    private static IntPtr CreateDevice(string printer, byte[] dm)
    {
        var pin = GCHandle.Alloc(dm, GCHandleType.Pinned);
        try
        {
            IntPtr dc = CreateDC(null, printer, null, pin.AddrOfPinnedObject());
            if (dc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateDC('{printer}') thất bại");
            return dc;
        }
        finally { pin.Free(); }
    }

    private static PageGeometry ReadGeometry(IntPtr dc) => new(
        GetDeviceCaps(dc, 8), GetDeviceCaps(dc, 10), GetDeviceCaps(dc, 110), GetDeviceCaps(dc, 111),
        GetDeviceCaps(dc, 112), GetDeviceCaps(dc, 113), GetDeviceCaps(dc, 88), GetDeviceCaps(dc, 90));

    public void StartDoc(string docName)
    {
        long t0 = PrintTimings.Now();
        var di = new DOCINFO { cbSize = Marshal.SizeOf<DOCINFO>(), lpszDocName = docName, lpszOutput = _outputFile, lpszDatatype = null, fwType = 0 };
        int id = StartDocW(_dc, ref di);
        if (id <= 0) throw new Win32Exception(Marshal.GetLastWin32Error(), $"StartDoc('{_printer}') thất bại");
        _docStarted = true;
        _t.AddGdi(PrintTimings.Now() - t0);
        _docName = docName;
    }

    private string _docName = "";

    /// <summary>Đổi hướng (ResetDC) nếu cần rồi StartPage; cập nhật <see cref="Page"/> theo hình học thật của trang.</summary>
    public void BeginPage(bool landscape)
    {
        long t0 = PrintTimings.Now();
        if (landscape != _landscape)
        {
            DevModeBuffer.SetOrientation(_devMode, landscape);
            var pin = GCHandle.Alloc(_devMode, GCHandleType.Pinned);
            try
            {
                if (ResetDC(_dc, pin.AddrOfPinnedObject()) == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "ResetDC (đổi hướng giấy) thất bại");
            }
            finally { pin.Free(); }
            _landscape = landscape;
        }
        if (StartPage(_dc) <= 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "StartPage thất bại");
        SetStretchBltMode(_dc, 3 /* COLORONCOLOR: nhân/bỏ điểm, không nội suy — driver tự xử lý */);
        Page = ReadGeometry(_dc);
        _t.AddGdi(PrintTimings.Now() - t0);
    }

    /// <summary>Đưa bitmap 8bpp xám hoặc 24bpp vào hình chữ nhật (x, y, w, h) theo điểm ảnh thiết bị của trang hiện tại.</summary>
    public void DrawBitmap(Bitmap bmp, int x, int y, int w, int h)
    {
        long t0 = PrintTimings.Now();
        Bitmap? conv = null;
        try
        {
            var use = bmp;
            if (bmp.PixelFormat is not (PixelFormat.Format8bppIndexed or PixelFormat.Format24bppRgb))
            {
                conv = bmp.Clone(new Rectangle(0, 0, bmp.Width, bmp.Height), PixelFormat.Format24bppRgb);
                use = conv;
            }
            bool indexed = use.PixelFormat == PixelFormat.Format8bppIndexed;
            var bd = use.LockBits(new Rectangle(0, 0, use.Width, use.Height), ImageLockMode.ReadOnly, use.PixelFormat);
            IntPtr bmi = IntPtr.Zero;
            try
            {
                if (bd.Stride <= 0) throw new InvalidOperationException("Bitmap bottom-up không được hỗ trợ.");
                int palette = indexed ? 256 * 4 : 0;
                bmi = Marshal.AllocHGlobal(40 + palette);
                for (int i = 0; i < 40 + palette; i++) Marshal.WriteByte(bmi, i, 0);
                Marshal.WriteInt32(bmi, 0, 40);                       // biSize
                Marshal.WriteInt32(bmi, 4, use.Width);                // biWidth
                Marshal.WriteInt32(bmi, 8, -use.Height);              // biHeight < 0 = từ trên xuống (khớp LockBits)
                Marshal.WriteInt16(bmi, 12, 1);                       // biPlanes
                Marshal.WriteInt16(bmi, 14, (short)(indexed ? 8 : 24)); // biBitCount
                if (indexed)
                {
                    Marshal.WriteInt32(bmi, 32, 256);                 // biClrUsed
                    var pal = use.Palette.Entries;
                    for (int i = 0; i < 256; i++)
                    {
                        var c = i < pal.Length ? pal[i] : Color.Black;
                        Marshal.WriteByte(bmi, 40 + i * 4, c.B);
                        Marshal.WriteByte(bmi, 41 + i * 4, c.G);
                        Marshal.WriteByte(bmi, 42 + i * 4, c.R);
                    }
                }
                int lines = StretchDIBits(_dc, x, y, w, h, 0, 0, use.Width, use.Height, bd.Scan0, bmi, 0 /* DIB_RGB_COLORS */, 0x00CC0020 /* SRCCOPY */);
                if (lines <= 0 || lines == -1) throw new Win32Exception(Marshal.GetLastWin32Error(), "StretchDIBits thất bại");
            }
            finally
            {
                if (bmi != IntPtr.Zero) Marshal.FreeHGlobal(bmi);
                use.UnlockBits(bd);
            }
        }
        finally { conv?.Dispose(); }
        _t.AddDraw(PrintTimings.Now() - t0);
    }

    public void EndPage()
    {
        long t0 = PrintTimings.Now();
        if (EndPageW(_dc) <= 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "EndPage thất bại");
        _t.AddGdi(PrintTimings.Now() - t0);
    }

    /// <summary>Kết thúc lệnh in (đóng job trong spooler). Đo cỡ spool NGAY TRƯỚC khi đóng (sau đó hàng đợi ảo/nhanh đã xoá mất job).</summary>
    public void EndDoc()
    {
        _t.SpoolBytes = SpoolProbe.TryGetJobSize(_printer, _docName);
        long t0 = PrintTimings.Now();
        _ended = true;
        if (EndDocW(_dc) <= 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "EndDoc thất bại");
        _t.AddEndDoc(PrintTimings.Now() - t0);
    }

    /// <summary>Huỷ lệnh in đang dở (không in phần đã spool). An toàn khi gọi nhiều lần / chưa StartDoc.</summary>
    public void Abort()
    {
        if (_dc == IntPtr.Zero || !_docStarted || _ended) return;
        _ended = true;
        AbortDocW(_dc);
    }

    public void Dispose()
    {
        if (_dc == IntPtr.Zero) return;
        if (_docStarted && !_ended) AbortDocW(_dc); // chưa kết thúc bình thường → huỷ, không để job treo trong spooler
        DeleteDC(_dc);
        _dc = IntPtr.Zero;
    }

    // ------------------------------------------------------------------ P/Invoke

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DOCINFO
    {
        public int cbSize;
        public string? lpszDocName;
        public string? lpszOutput;
        public string? lpszDatatype;
        public int fwType;
    }

    [DllImport("gdi32.dll", EntryPoint = "CreateDCW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateDC(string? driver, string device, string? port, IntPtr devMode);

    [DllImport("gdi32.dll", EntryPoint = "ResetDCW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr ResetDC(IntPtr dc, IntPtr devMode);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(IntPtr dc, int index);

    [DllImport("gdi32.dll", EntryPoint = "StartDocW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int StartDocW(IntPtr dc, ref DOCINFO di);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int StartPage(IntPtr dc);

    [DllImport("gdi32.dll", EntryPoint = "EndPage", SetLastError = true)]
    private static extern int EndPageW(IntPtr dc);

    [DllImport("gdi32.dll", EntryPoint = "EndDoc", SetLastError = true)]
    private static extern int EndDocW(IntPtr dc);

    [DllImport("gdi32.dll", EntryPoint = "AbortDoc")]
    private static extern int AbortDocW(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr dc, int mode);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int StretchDIBits(IntPtr dc, int xDest, int yDest, int wDest, int hDest, int xSrc, int ySrc, int wSrc, int hSrc,
        IntPtr bits, IntPtr bitmapInfo, uint usage, uint rop);
}
