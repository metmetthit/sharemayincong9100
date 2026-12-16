using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PrinterTool.Core.WebPrint;

/// <summary>
/// Chuyển điểm ảnh cho đường in nhanh: BGRA/BGR → xám 8bpp (máy in đen trắng: dữ liệu spool nhỏ hơn 3-4 lần so với 24/32bpp)
/// hoặc BGRA → BGR 24bpp (máy in màu: nhỏ hơn 25 % so với 32bpp). Phần thuần (mảng byte) tách riêng để test được.
/// </summary>
public static class PixelConvert
{
    /// <summary>Độ sáng Rec.601 bằng số nguyên: (77 R + 150 G + 29 B) / 256 — trắng 255 giữ nguyên 255 (77+150+29 = 256).</summary>
    public static byte Luma(byte r, byte g, byte b) => (byte)((77 * r + 150 * g + 29 * b + 128) >> 8);

    /// <summary>Một hàng BGRA (4 byte/điểm) → xám 8bpp. <paramref name="gray"/> phải đủ <paramref name="width"/> byte.</summary>
    public static void BgraRowToGray(ReadOnlySpan<byte> bgra, Span<byte> gray, int width)
    {
        for (int x = 0, i = 0; x < width; x++, i += 4)
            gray[x] = Luma(bgra[i + 2], bgra[i + 1], bgra[i]);
    }

    /// <summary>Một hàng BGR (3 byte/điểm) → xám 8bpp.</summary>
    public static void BgrRowToGray(ReadOnlySpan<byte> bgr, Span<byte> gray, int width)
    {
        for (int x = 0, i = 0; x < width; x++, i += 3)
            gray[x] = Luma(bgr[i + 2], bgr[i + 1], bgr[i]);
    }

    /// <summary>Một hàng BGRA → BGR (bỏ kênh alpha; nền đã là trắng đặc nên không cần trộn).</summary>
    public static void BgraRowToBgr(ReadOnlySpan<byte> bgra, Span<byte> bgr, int width)
    {
        for (int x = 0, i = 0, o = 0; x < width; x++, i += 4, o += 3)
        {
            bgr[o] = bgra[i]; bgr[o + 1] = bgra[i + 1]; bgr[o + 2] = bgra[i + 2];
        }
    }

    /// <summary>Bảng màu xám 256 mức (0 = đen … 255 = trắng) cho Bitmap 8bpp.</summary>
    public static Color[] GrayRamp()
    {
        var c = new Color[256];
        for (int i = 0; i < 256; i++) c[i] = Color.FromArgb(i, i, i);
        return c;
    }

    /// <summary>Tạo Bitmap xám 8bpp (bảng màu xám). Người gọi Dispose.</summary>
    public static Bitmap NewGrayBitmap(int width, int height)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format8bppIndexed);
        var pal = bmp.Palette;
        for (int i = 0; i < 256; i++) pal.Entries[i] = Color.FromArgb(i, i, i);
        bmp.Palette = pal;
        return bmp;
    }

    /// <summary>
    /// Chuyển một Bitmap bất kỳ (thường 24/32bpp) sang xám 8bpp. Không thay đổi ảnh gốc; người gọi Dispose cả hai.
    /// </summary>
    public static Bitmap ToGray8(Bitmap src)
    {
        int w = src.Width, h = src.Height;
        var dst = NewGrayBitmap(w, h);
        try
        {
            bool alpha = src.PixelFormat is PixelFormat.Format32bppArgb or PixelFormat.Format32bppPArgb or PixelFormat.Format32bppRgb;
            var fmt = alpha ? PixelFormat.Format32bppRgb : PixelFormat.Format24bppRgb;
            var sd = src.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, fmt);
            var dd = dst.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format8bppIndexed);
            try
            {
                int bpp = alpha ? 4 : 3;
                var srow = new byte[w * bpp];
                var drow = new byte[w];
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(sd.Scan0 + y * sd.Stride, srow, 0, srow.Length);
                    if (alpha) BgraRowToGray(srow, drow, w); else BgrRowToGray(srow, drow, w);
                    Marshal.Copy(drow, 0, dd.Scan0 + y * dd.Stride, w);
                }
            }
            finally { src.UnlockBits(sd); dst.UnlockBits(dd); }
            if (src.HorizontalResolution > 0 && src.VerticalResolution > 0) dst.SetResolution(src.HorizontalResolution, src.VerticalResolution);
            return dst;
        }
        catch
        {
            dst.Dispose();
            throw;
        }
    }
}
