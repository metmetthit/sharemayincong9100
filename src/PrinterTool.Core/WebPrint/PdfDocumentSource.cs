using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace PrinterTool.Core.WebPrint;

/// <summary>Lỗi đọc PDF với thông báo tiếng Việt cho người dùng điện thoại.</summary>
public sealed class PdfOpenException : Exception
{
    public PdfOpenException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Đọc/render PDF bằng WinRT Windows.Data.Pdf (có sẵn trong Windows 10+, không cần thư viện ngoài).
/// Gọi từ luồng nền (không phải luồng UI): chờ async bằng GetResult().
/// </summary>
public sealed class PdfDocumentSource : IDisposable
{
    private readonly FileStream _file;
    private readonly IRandomAccessStream _ras;
    private readonly PdfDocument _doc;

    private PdfDocumentSource(FileStream file, IRandomAccessStream ras, PdfDocument doc)
    {
        _file = file; _ras = ras; _doc = doc;
    }

    public int PageCount => (int)_doc.PageCount;

    public static PdfDocumentSource Open(string path)
    {
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        IRandomAccessStream? ras = null;
        try
        {
            ras = System.IO.WindowsRuntimeStreamExtensions.AsRandomAccessStream(fs);
            var doc = PdfDocument.LoadFromStreamAsync(ras).AsTask().GetAwaiter().GetResult();
            return new PdfDocumentSource(fs, ras, doc);
        }
        catch (Exception ex)
        {
            ras?.Dispose();
            fs.Dispose();
            // 0x80070056 = ERROR_INVALID_PASSWORD
            if (ex.HResult == unchecked((int)0x80070056))
                throw new PdfOpenException("PDF có mật khẩu nên không in được. Hãy mở PDF, bỏ mật khẩu rồi gửi lại.", ex);
            throw new PdfOpenException("Không đọc được file PDF (file hỏng hoặc dạng không hỗ trợ).", ex);
        }
    }

    private (double Width, double Height)[]? _sizes;

    /// <summary>Kích thước trang (đơn vị 1/96 inch) — đã tính hướng xoay của trang. Đọc một lần cho cả tài liệu rồi nhớ lại
    /// (không gọi GetPage lại trong lúc luồng nền đang dựng trang → không tranh chấp).</summary>
    public (double Width, double Height) PageSize(int index)
    {
        _sizes ??= ReadSizes();
        return _sizes[index];
    }

    private (double, double)[] ReadSizes()
    {
        var a = new (double, double)[PageCount];
        for (int i = 0; i < a.Length; i++)
        {
            using var p = _doc.GetPage((uint)i);
            a[i] = (p.Size.Width, p.Size.Height);
        }
        return a;
    }

    /// <summary>
    /// Dựng nhanh MỘT trang ra đúng <paramref name="pixelWidth"/>×<paramref name="pixelHeight"/> để đưa thẳng cho driver:
    /// mã hoá BMP (không nén, thay cho PNG — bỏ cả nén lẫn giải nén zlib) rồi chép hàng điểm ảnh sang Bitmap
    /// xám 8bpp (<paramref name="gray"/>) hoặc BGR 24bpp. Người gọi Dispose Bitmap. Có thể gọi từ luồng nền.
    /// </summary>
    public Bitmap RenderFast(int index, int pixelWidth, int pixelHeight, bool gray)
    {
        using var page = _doc.GetPage((uint)index);
        using var ras = new InMemoryRandomAccessStream();
        var opt = new PdfPageRenderOptions
        {
            DestinationWidth = (uint)Math.Max(1, pixelWidth),
            DestinationHeight = (uint)Math.Max(1, pixelHeight),
            BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255),
            BitmapEncoderId = BitmapEncoder.BmpEncoderId,
        };
        page.RenderToStreamAsync(ras, opt).AsTask().GetAwaiter().GetResult();
        uint size = (uint)ras.Size;
        var data = new byte[size];
        using (var input = ras.GetInputStreamAt(0))
        using (var reader = new DataReader(input))
        {
            reader.LoadAsync(size).AsTask().GetAwaiter().GetResult();
            reader.ReadBytes(data);
        }
        var bmp = BmpPixels.TryBuild(data, gray);
        if (bmp is not null) return bmp;
        // BMP lạ (không phải 24/32bpp thường): quay về GDI+ giải mã rồi đổi định dạng.
        using var ms = new MemoryStream(data, writable: false);
        using var decoded = new Bitmap(ms);
        return gray ? PixelConvert.ToGray8(decoded) : ToBgr24(decoded);
    }

    private static Bitmap ToBgr24(Bitmap src)
    {
        var dst = new Bitmap(src.Width, src.Height, PixelFormat.Format24bppRgb);
        try
        {
            using var g = Graphics.FromImage(dst);
            g.Clear(Color.White);
            g.DrawImageUnscaled(src, 0, 0);
            return dst;
        }
        catch { dst.Dispose(); throw; }
    }

    /// <summary>Render trang ra Bitmap 32bpp nền trắng kích thước điểm ảnh cho trước. Người gọi Dispose Bitmap.</summary>
    public Bitmap Render(int index, int pixelWidth, int pixelHeight)
    {
        using var page = _doc.GetPage((uint)index);
        using var ras = new InMemoryRandomAccessStream();
        var opt = new PdfPageRenderOptions
        {
            DestinationWidth = (uint)Math.Max(1, pixelWidth),
            DestinationHeight = (uint)Math.Max(1, pixelHeight),
            BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255),
        };
        page.RenderToStreamAsync(ras, opt).AsTask().GetAwaiter().GetResult();
        ras.Seek(0);
        using var net = System.IO.WindowsRuntimeStreamExtensions.AsStreamForRead(ras);
        using var decoded = new Bitmap(net);
        return new Bitmap(decoded); // tách khỏi luồng nguồn
    }

    public void Dispose()
    {
        _ras.Dispose();
        _file.Dispose();
    }
}

/// <summary>Đọc điểm ảnh từ tệp BMP (24/32bpp, không nén hoặc BITFIELDS chuẩn BGRA) sang Bitmap GDI+ — phần thuần để test.</summary>
public static class BmpPixels
{
    /// <summary>Phân tích tiêu đề BMP: trả false nếu không phải dạng hỗ trợ.</summary>
    public static bool TryParse(ReadOnlySpan<byte> d, out int width, out int height, out int bits, out bool topDown, out int dataOffset, out int stride)
    {
        width = height = bits = dataOffset = stride = 0; topDown = false;
        if (d.Length < 54 || d[0] != (byte)'B' || d[1] != (byte)'M') return false;
        dataOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(d[10..]);
        int hdr = (int)BinaryPrimitives.ReadUInt32LittleEndian(d[14..]);
        if (hdr < 40) return false;
        width = BinaryPrimitives.ReadInt32LittleEndian(d[18..]);
        int h = BinaryPrimitives.ReadInt32LittleEndian(d[22..]);
        int planes = BinaryPrimitives.ReadUInt16LittleEndian(d[26..]);
        bits = BinaryPrimitives.ReadUInt16LittleEndian(d[28..]);
        uint comp = BinaryPrimitives.ReadUInt32LittleEndian(d[30..]);
        topDown = h < 0;
        height = Math.Abs(h);
        if (planes != 1 || width <= 0 || height <= 0 || width > 32768 || height > 32768) return false;
        if (bits is not (24 or 32)) return false;
        if (comp == 3 /*BI_BITFIELDS*/)
        {
            if (bits != 32 || d.Length < 14 + 40 + 12) return false;
            uint r = BinaryPrimitives.ReadUInt32LittleEndian(d[(14 + 40)..]);
            uint g = BinaryPrimitives.ReadUInt32LittleEndian(d[(14 + 44)..]);
            uint b = BinaryPrimitives.ReadUInt32LittleEndian(d[(14 + 48)..]);
            if (r != 0x00FF0000 || g != 0x0000FF00 || b != 0x000000FF) return false;
        }
        else if (comp != 0 /*BI_RGB*/) return false;
        stride = (width * bits + 31) / 32 * 4;
        return dataOffset >= 54 && (long)dataOffset + (long)stride * height <= d.Length;
    }

    /// <summary>Dựng Bitmap xám 8bpp hoặc BGR 24bpp từ BMP; null nếu BMP không thuộc dạng hỗ trợ.</summary>
    public static Bitmap? TryBuild(byte[] data, bool gray)
    {
        if (!TryParse(data, out int w, out int h, out int bits, out bool topDown, out int off, out int stride)) return null;
        Bitmap bmp = gray ? PixelConvert.NewGrayBitmap(w, h) : new Bitmap(w, h, PixelFormat.Format24bppRgb);
        try
        {
            var fmt = gray ? PixelFormat.Format8bppIndexed : PixelFormat.Format24bppRgb;
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, fmt);
            try
            {
                var row = new byte[Math.Max(w * (gray ? 1 : 3), 1)];
                for (int y = 0; y < h; y++)
                {
                    var src = data.AsSpan(off + y * stride, w * (bits / 8));
                    if (gray)
                    {
                        if (bits == 32) PixelConvert.BgraRowToGray(src, row, w); else PixelConvert.BgrRowToGray(src, row, w);
                    }
                    else if (bits == 32) PixelConvert.BgraRowToBgr(src, row, w);
                    else src.CopyTo(row);
                    int dy = topDown ? y : h - 1 - y;
                    Marshal.Copy(row, 0, bd.Scan0 + dy * bd.Stride, w * (gray ? 1 : 3));
                }
            }
            finally { bmp.UnlockBits(bd); }
            return bmp;
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
    }
}
