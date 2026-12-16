using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.WebPrint;

/// <summary>
/// In ảnh/PDF/raster bằng GDI trực tiếp (DirectGdiJob, không qua PrintDocument) vào hàng đợi GỐC (driver thật) với khổ giấy mặc định của hàng đợi:
/// mỗi trang tự chọn ngang/dọc, vừa vùng in giữ tỉ lệ, căn giữa. Chạy trên luồng nền (không UI).
/// <para>
/// TỐC ĐỘ (quy tắc "chế độ in mới phải nhanh"): mỗi trang được dựng MỘT lần ở đúng kích thước điểm ảnh sẽ in (tối đa 300 dpi hoặc độ phân
/// giải thật của máy in nếu thấp hơn), máy in đen trắng nhận ảnh xám 8bpp (không phải 32bpp), rồi vẽ NearestNeighbor để driver tự
/// nhân điểm — GDI+ không lấy mẫu lại lên 600 dpi. Trang kế được dựng trên luồng nền trong lúc trang này đang vào spooler.
/// Khổ giấy/hướng giấy chỉ hỏi driver một lần mỗi lệnh in.
/// </para>
/// </summary>
public sealed class GdiPrintProcessor : IWebPrintProcessor
{
    public const int MaxPdfPages = 50;
    public const long MaxImagePixels = 50_000_000;

    /// <summary>Chỉ để chẩn đoán/kiểm thử: nếu đặt, in ra file này (vd hàng đợi "Microsoft Print to PDF") thay vì hỏi tên file.</summary>
    public static string? PrintToFileForDiagnostics { get; set; }

    public Task<WebPrintResult> PrintAsync(WebPrintJob job, CancellationToken ct) =>
        Task.Factory.StartNew(() => Print(job), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static WebPrintResult Print(WebPrintJob job)
    {
        string docName = "Điện thoại - " + job.FileName;
        if (docName.Length > 200) docName = docName[..200];
        var t = new PrintTimings();
        long t0 = PrintTimings.Now();
        try
        {
            long o0 = PrintTimings.Now();
            (IPageSource? src, WebPrintResult? bad) = job.Kind switch
            {
                WebFileKind.Pdf => OpenPdf(job.TempPath),
                WebFileKind.Jpeg or WebFileKind.Png or WebFileKind.Bmp or WebFileKind.Gif => OpenImage(job),
                WebFileKind.Urf or WebFileKind.PwgRaster => OpenRaster(job.TempPath),
                WebFileKind.Heic => (null, WebPrintResult.BadFile(FileSniffer.HeicMessage)),
                _ => (null, WebPrintResult.BadFile(FileSniffer.UnsupportedMessage)),
            };
            t.AddOpen(PrintTimings.Now() - o0);
            if (src is null) return bad!;
            using (src)
            {
                var res = RunPrint(job, docName, src, t);
                t.SetTotal(PrintTimings.Now() - t0);
                return res with { Timings = t };
            }
        }
        catch (PrinterNotFoundException)
        {
            return WebPrintResult.PrintFailed($"Không tìm thấy máy in '{job.Printer.PrinterName}' trên máy chủ (đã bị xoá hoặc đổi tên?).");
        }
        catch (PdfOpenException ex)
        {
            return WebPrintResult.BadFile(ex.Message);
        }
        catch (Ipp.RasterFormatException ex)
        {
            return WebPrintResult.BadFile(ex.Message);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or OutOfMemoryException or ArgumentException)
        {
            Logger.Instance.Error($"In QR: lỗi in '{job.FileName}' → '{job.Printer.PrinterName}'", ex);
            return WebPrintResult.PrintFailed("Không in được: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ nguồn trang

    /// <summary>Nguồn các trang của một tài liệu: biết kích thước nội dung (để chọn ngang/dọc), dựng từng trang ra Bitmap sẵn sàng đưa cho driver.</summary>
    private interface IPageSource : IDisposable
    {
        int PageCount { get; }
        /// <summary>Kích thước nội dung (đơn vị bất kỳ; chỉ tỉ lệ có nghĩa) của trang <paramref name="page"/>.</summary>
        (double W, double H) ContentSize(int page);
        /// <summary>true: <see cref="Render"/> dựng đúng kích thước đích trong kế hoạch (PDF/ảnh); false: bitmap có sẵn độ phân giải (raster).</summary>
        bool UsesPlan { get; }
        /// <summary>Dựng trang (gọi tuần tự từ MỘT luồng nền). <paramref name="gray"/>: trả bitmap xám 8bpp thay vì 24bpp.</summary>
        Bitmap Render(int page, PrintLayout.PagePlan plan, bool gray);
    }

    // ---- PDF

    private static (IPageSource?, WebPrintResult?) OpenPdf(string path)
    {
        var pdf = PdfDocumentSource.Open(path);
        try
        {
            int pages = pdf.PageCount;
            if (pages <= 0) { pdf.Dispose(); return (null, WebPrintResult.BadFile("File PDF không có trang nào.")); }
            if (pages > MaxPdfPages) { pdf.Dispose(); return (null, WebPrintResult.BadFile($"PDF có {pages} trang, quá giới hạn {MaxPdfPages} trang. Hãy chia nhỏ file rồi in lại.")); }
            pdf.PageSize(0); // đọc kích thước mọi trang NGAY (luồng này), để luồng nền không phải gọi GetPage cùng lúc
            return (new PdfPageSource(pdf), null);
        }
        catch
        {
            pdf.Dispose();
            throw;
        }
    }

    private sealed class PdfPageSource : IPageSource
    {
        private readonly PdfDocumentSource _pdf;
        public PdfPageSource(PdfDocumentSource pdf) => _pdf = pdf;
        public int PageCount => _pdf.PageCount;
        public bool UsesPlan => true;
        public (double W, double H) ContentSize(int page) => _pdf.PageSize(page);
        public Bitmap Render(int page, PrintLayout.PagePlan plan, bool gray) => _pdf.RenderFast(page, plan.PixelWidth, plan.PixelHeight, gray);
        public void Dispose() => _pdf.Dispose();
    }

    // ---- ảnh (JPEG/PNG/BMP/GIF)

    private static (IPageSource?, WebPrintResult?) OpenImage(WebPrintJob job)
    {
        var fs = new FileStream(job.TempPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            int orientation = job.Kind == WebFileKind.Jpeg ? ExifOrientation.Read(fs) : ExifOrientation.Normal;
            fs.Position = 0;
            Image img;
            try { img = Image.FromStream(fs, useEmbeddedColorManagement: false, validateImageData: true); }
            catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException or ExternalException)
            {
                fs.Dispose();
                return (null, WebPrintResult.BadFile("Không đọc được ảnh (file hỏng?)."));
            }
            if ((long)img.Width * img.Height > MaxImagePixels)
            {
                img.Dispose();
                fs.Dispose();
                return (null, WebPrintResult.BadFile("Ảnh quá lớn (trên 50 megapixel). Hãy chọn ảnh nhỏ hơn."));
            }
            return (new ImagePageSource(fs, img, orientation), null);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    private sealed class ImagePageSource : IPageSource
    {
        private readonly FileStream _fs;
        private readonly Image _img;
        private readonly int _orientation;
        private readonly int _dw, _dh;

        public ImagePageSource(FileStream fs, Image img, int orientation)
        {
            _fs = fs; _img = img; _orientation = orientation;
            (_dw, _dh) = ExifOrientation.DisplayedSize(img.Width, img.Height, orientation);
        }

        public int PageCount => 1;
        public bool UsesPlan => true;
        public (double W, double H) ContentSize(int page) => (_dw, _dh);

        /// <summary>Xoay theo EXIF + co giãn đúng MỘT lần (thu nhỏ bilinear chất lượng cao) về kích thước sẽ in, rồi (nếu cần) chuyển xám 8bpp.</summary>
        public Bitmap Render(int page, PrintLayout.PagePlan plan, bool gray)
        {
            var mode = PrintLayout.ChooseResample(_dw, _dh, plan.PixelWidth, plan.PixelHeight);
            int ow = mode == PrintLayout.ResampleMode.Keep ? _dw : plan.PixelWidth;
            int oh = mode == PrintLayout.ResampleMode.Keep ? _dh : plan.PixelHeight;
            var bmp = new Bitmap(Math.Max(1, ow), Math.Max(1, oh), PixelFormat.Format24bppRgb);
            try
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.White); // PNG/GIF trong suốt in trên nền giấy trắng
                    g.CompositingQuality = CompositingQuality.HighSpeed;
                    g.SmoothingMode = SmoothingMode.None;
                    g.InterpolationMode = mode switch
                    {
                        PrintLayout.ResampleMode.Downscale => InterpolationMode.HighQualityBilinear,
                        PrintLayout.ResampleMode.Upscale => InterpolationMode.HighQualityBicubic,
                        _ => InterpolationMode.NearestNeighbor,
                    };
                    g.PixelOffsetMode = mode == PrintLayout.ResampleMode.Keep ? PixelOffsetMode.Half : PixelOffsetMode.HighQuality;
                    var pts = ExifOrientation.Destination(_orientation, new LayoutRect(0, 0, bmp.Width, bmp.Height))
                        .Select(p => new PointF((float)p.X, (float)p.Y)).ToArray();
                    using var attrs = new ImageAttributes();
                    attrs.SetWrapMode(WrapMode.TileFlipXY); // chống viền mờ ở mép khi co giãn
                    g.DrawImage(_img, pts, new RectangleF(0, 0, _img.Width, _img.Height), GraphicsUnit.Pixel, attrs);
                }
                if (!gray) return bmp;
                var g8 = PixelConvert.ToGray8(bmp);
                bmp.Dispose();
                return g8;
            }
            catch
            {
                bmp.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            _img.Dispose();
            _fs.Dispose();
        }
    }

    // ---- raster (AirPrint: image/urf, image/pwg-raster)

    public const int MaxRasterPages = 100;

    /// <summary>Duyệt hết file raster (không giữ ảnh trong RAM) để bắt lỗi/cắt cụt TRƯỚC khi mở lệnh in; trả số trang.</summary>
    public static int ValidateRaster(string path) => ReadRasterHeaders(path).Count;

    private static List<Ipp.RasterPageHeader> ReadRasterHeaders(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        using var reader = Ipp.RasterReader.Open(fs, leaveOpen: true);
        var pages = new List<Ipp.RasterPageHeader>();
        while (reader.TryReadPageHeader(out var h))
        {
            if (pages.Count + 1 > MaxRasterPages) throw new Ipp.RasterFormatException($"Tài liệu có hơn {MaxRasterPages} trang, quá giới hạn.");
            pages.Add(h);
            reader.ReadPageLines(h, static (_, _) => { });
        }
        if (pages.Count == 0) throw new Ipp.RasterFormatException("File raster không có trang nào.");
        return pages;
    }

    private static (IPageSource?, WebPrintResult?) OpenRaster(string path) => (new RasterPageSource(path, ReadRasterHeaders(path)), null);

    private sealed class RasterPageSource : IPageSource
    {
        private readonly string _path;
        private readonly List<Ipp.RasterPageHeader> _headers;
        private FileStream? _fs;
        private Ipp.RasterReader? _reader;

        public RasterPageSource(string path, List<Ipp.RasterPageHeader> headers) { _path = path; _headers = headers; }

        public int PageCount => _headers.Count;
        public bool UsesPlan => false;
        public (double W, double H) ContentSize(int page) => (_headers[page].Width, _headers[page].Height);

        /// <summary>Giải mã tuần tự (luồng đọc không quay lui): trang 0 → mở lại file (lượt in mới khi tự lặp bản).</summary>
        public Bitmap Render(int page, PrintLayout.PagePlan plan, bool gray)
        {
            if (page == 0 || _reader is null)
            {
                CloseReader();
                _fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
                _reader = Ipp.RasterReader.Open(_fs, leaveOpen: true);
            }
            if (!_reader.TryReadPageHeader(out var h)) throw new Ipp.RasterFormatException("File raster bị cắt giữa chừng.");
            return Ipp.RasterBitmap.Decode(_reader, h, gray);
        }

        private void CloseReader()
        {
            _reader?.Dispose();
            _fs?.Dispose();
            _reader = null; _fs = null;
        }

        public void Dispose() => CloseReader();
    }

    // ------------------------------------------------------------------ lõi in

    /// <summary>
    /// Mọi lệnh GDI đi qua MỘT cổng toàn tiến trình: QR (D30) và AirPrint (D31) không bao giờ in song song,
    /// dù mỗi bên có hàng đợi riêng (driver GDI không an toàn khi in đồng thời nhiều lệnh vào cùng một máy).
    /// </summary>
    private static readonly SemaphoreSlim PrintGate = new(1, 1);

    /// <summary>In mọi trang của <paramref name="src"/> (hoặc nhiều bản) vào hàng đợi gốc bằng GDI trực tiếp.</summary>
    private static WebPrintResult RunPrint(WebPrintJob job, string docName, IPageSource src, PrintTimings t)
    {
        PrintGate.Wait();
        try
        {
            long s0 = PrintTimings.Now();
            var o = job.Options;
            using var gj = DirectGdiJob.Open(job.Printer.PrinterName,
                new GdiJobOptions(job.Copies, o?.Monochrome == true, o?.Duplex ?? 0, o?.MediaWidthHundredthsMm ?? 0, o?.MediaHeightHundredthsMm ?? 0, PrintToFileForDiagnostics), t);
            int pages = src.PageCount;
            var sequence = BuildSequence(pages, gj.HardwareCopies ? 1 : job.Copies);
            var geo = gj.Portrait;
            var plans = new PrintLayout.PagePlan[pages];
            for (int i = 0; i < pages; i++)
            {
                var (cw, ch) = src.ContentSize(i);
                plans[i] = PrintLayout.PlanPage(cw, ch, geo.PhysW, geo.PhysH, geo.PrintW, geo.PrintH, geo.DpiX, geo.DpiY);
            }
            t.AddSetup(PrintTimings.Now() - s0);
            t.Pages = pages;
            t.Gray = gj.Gray;
            bool gray = gj.Gray;
            var cancelled = o?.IsCancelled;

            // Dựng trang 0 (và 1) ngay, song song với StartDoc/ResetDC/EndPage của driver.
            using var pipe = new PagePipeline<Bitmap>(sequence.Count, k => src.Render(sequence[k], plans[sequence[k]], gray),
                lookahead: 1, clock: PrintTimings.Now, onWait: t.AddRenderWait, onRender: t.AddRender);
            try
            {
                gj.StartDoc(docName);
                for (int k = 0; k < sequence.Count; k++)
                {
                    if (cancelled?.Invoke() == true) { gj.Abort(); return WebPrintResult.Success(pages, job.Copies); }
                    int page = sequence[k];
                    using var lease = pipe.Take(k);
                    gj.BeginPage(plans[page].Landscape);
                    DrawPage(gj, lease.Value, src, page, plans[page], gray, t);
                    gj.EndPage();
                }
                gj.EndDoc();
            }
            catch
            {
                gj.Abort(); // dừng lệnh in thay vì để driver in nốt các trang dở
                throw;
            }
            return WebPrintResult.Success(pages, job.Copies);
        }
        finally { PrintGate.Release(); }
    }

    /// <summary>Vẽ bitmap đã dựng sẵn vào vùng in thật của trang: vừa khổ giữ tỉ lệ, căn giữa; driver tự nhân điểm (không lấy mẫu lại).</summary>
    private static void DrawPage(DirectGdiJob gj, Bitmap bmp, IPageSource src, int page, PrintLayout.PagePlan plan, bool gray, PrintTimings t)
    {
        var pg = gj.Page; // hình học thật của trang (sau ResetDC/StartPage); gốc toạ độ = góc vùng in được
        var fit = PrintLayout.FitCentered(bmp.Width, bmp.Height, pg.PrintW, pg.PrintH);
        Bitmap? redo = null;
        try
        {
            var use = bmp;
            if (src.UsesPlan)
            {
                // Kế hoạch giả định vùng in ≈ hoán đổi của trang dọc; nếu vùng in thật lệch hẳn (>15 %) so với kế hoạch thì dựng lại đúng cỡ (hiếm).
                var (ew, eh) = PrintLayout.TargetPixels(fit.Width, fit.Height, pg.DpiX, pg.DpiY);
                if (!PrintLayout.CloseEnough(plan.PixelWidth, plan.PixelHeight, ew, eh, 0.15))
                {
                    long r0 = PrintTimings.Now();
                    redo = src.Render(page, plan with { PixelWidth = ew, PixelHeight = eh }, gray);
                    long dt = PrintTimings.Now() - r0;
                    t.AddRender(dt); t.AddRenderWait(dt);
                    Logger.Instance.Warn($"In: vùng in thật lệch kế hoạch ({plan.PixelWidth}x{plan.PixelHeight} so với {ew}x{eh}) — dựng lại trang {page + 1}.");
                    use = redo;
                    fit = PrintLayout.FitCentered(use.Width, use.Height, pg.PrintW, pg.PrintH);
                }
            }
            int w = Math.Max(1, (int)Math.Round(fit.Width)), h = Math.Max(1, (int)Math.Round(fit.Height));
            int x = (int)Math.Round(fit.X), y = (int)Math.Round(fit.Y);
            gj.DrawBitmap(use, x, y, w, h);
        }
        finally { redo?.Dispose(); }
    }

    /// <summary>Thứ tự trang in: 0..n-1 lặp <paramref name="repeats"/> lần (đã sắp theo bản).</summary>
    public static List<int> BuildSequence(int pageCount, int repeats)
    {
        var l = new List<int>(pageCount * Math.Max(1, repeats));
        for (int r = 0; r < Math.Max(1, repeats); r++)
            for (int p = 0; p < pageCount; p++) l.Add(p);
        return l;
    }
}
