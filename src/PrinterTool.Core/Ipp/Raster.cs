using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PrinterTool.Core.Ipp;

public delegate void RasterLineHandler(int y, ReadOnlySpan<byte> line);

public enum RasterFormat { Urf, PwgRaster }

public enum RasterColor { Gray, Rgb }

/// <summary>Lỗi dữ liệu raster (thông báo tiếng Việt, hiển thị được cho kỹ thuật viên).</summary>
public sealed class RasterFormatException : Exception
{
    public RasterFormatException(string message) : base(message) { }
}

/// <summary>Thông tin một trang raster đã kiểm tra. Mỗi điểm ảnh: Gray = 1 byte, Rgb = 3 byte (R,G,B).</summary>
public sealed record RasterPageHeader(int Width, int Height, int BitsPerPixel, RasterColor Color, int XResolution, int YResolution, bool TwoSided)
{
    public int BytesPerPixel => BitsPerPixel / 8;
    public int BytesPerLine => Width * BytesPerPixel;
}

/// <summary>
/// Bộ đọc luồng raster của AirPrint (image/urf, "UNIRAST\0") và PWG Raster (image/pwg-raster, "RaS2", PWG 5102.4).
/// Đọc từng trang một: <see cref="TryReadPageHeader"/> rồi <see cref="ReadPageLines"/> (giải nén từng dòng, có dòng lặp).
/// Nén (cả hai định dạng): mỗi dòng bắt đầu bằng 1 byte "số dòng lặp − 1"; sau đó các nhóm điểm ảnh:
/// byte n ≤ 127 → lặp 1 điểm ảnh (n+1) lần; n = 128 → điền trắng (0xFF) hết dòng; n ≥ 129 → (257−n) điểm ảnh nguyên văn.
/// Nguồn: CUPS cups/raster-stream.c (_cupsRasterReadHeader/_cupsRasterReadPixels), PWG 5102.4.
/// </summary>
public sealed class RasterReader : IDisposable
{
    public const int UrfPageHeaderBytes = 32;
    public const int PwgPageHeaderBytes = 1796;
    public const int MaxDimension = 20000;
    public const long MaxPageBytes = 160L * 1024 * 1024;

    private readonly Stream _s;
    private readonly bool _leaveOpen;
    private readonly byte[] _buf = new byte[64 * 1024];
    private int _pos, _len;
    private bool _eof;

    public RasterFormat Format { get; }
    /// <summary>Số trang khai báo trong header URF (0 = không rõ; PWG luôn 0).</summary>
    public int DeclaredPages { get; }
    public int PagesRead { get; private set; }

    private RasterReader(Stream s, bool leaveOpen, RasterFormat f, int declaredPages)
    {
        _s = s; _leaveOpen = leaveOpen; Format = f; DeclaredPages = declaredPages;
    }

    /// <summary>Nhận dạng và đọc header file. Ném <see cref="RasterFormatException"/> nếu không phải URF / PWG raster (v2 nén).</summary>
    public static RasterReader Open(Stream s, bool leaveOpen = false)
    {
        var sync = new byte[4];
        ReadExactRaw(s, sync, 4, "File raster quá ngắn.");
        if (sync[0] == 'U' && sync[1] == 'N' && sync[2] == 'I' && sync[3] == 'R')
        {
            var rest = new byte[8];
            ReadExactRaw(s, rest, 8, "Header URF bị cắt.");
            if (rest[0] != 'A' || rest[1] != 'S' || rest[2] != 'T' || rest[3] != 0)
                throw new RasterFormatException("Không phải file Apple Raster (URF): sai chữ ký 'UNIRAST'.");
            int pages = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(rest.AsSpan(4, 4)));
            return new RasterReader(s, leaveOpen, RasterFormat.Urf, pages);
        }
        if (sync[0] == 'R' && sync[1] == 'a' && sync[2] == 'S' && sync[3] == '2')
            return new RasterReader(s, leaveOpen, RasterFormat.PwgRaster, 0);
        if (sync[0] == '2' && sync[1] == 'S' && sync[2] == 'a' && sync[3] == 'R')
            throw new RasterFormatException("PWG Raster dạng little-endian ('2SaR') không được hỗ trợ.");
        if ((sync[0] == 'R' && sync[1] == 'a' && sync[2] == 'S' && sync[3] is (byte)'3') || (sync[0] == 'R' && sync[1] == 'a' && sync[2] == 'S' && sync[3] == '1'))
            throw new RasterFormatException("Raster không nén (CUPS v1/v3) không được hỗ trợ; cần PWG Raster / URF.");
        throw new RasterFormatException("Không nhận ra định dạng raster (chữ ký đầu file lạ).");
    }

    private static void ReadExactRaw(Stream s, byte[] dst, int n, string errorIfShort)
    {
        int got = 0;
        while (got < n)
        {
            int r = s.Read(dst, got, n - got);
            if (r <= 0) throw new RasterFormatException(errorIfShort);
            got += r;
        }
    }

    // ------------------------------------------------------------------ đọc có đệm

    private int ReadByteOrThrow()
    {
        if (_pos >= _len && !Fill()) throw new RasterFormatException("Dữ liệu raster bị cắt giữa chừng.");
        return _buf[_pos++];
    }

    private bool Fill()
    {
        if (_eof) return false;
        _pos = 0;
        _len = _s.Read(_buf, 0, _buf.Length);
        if (_len <= 0) { _len = 0; _eof = true; return false; }
        return true;
    }

    private void ReadExact(byte[] dst, int offset, int count)
    {
        while (count > 0)
        {
            if (_pos >= _len && !Fill()) throw new RasterFormatException("Dữ liệu raster bị cắt giữa chừng.");
            int n = Math.Min(count, _len - _pos);
            Buffer.BlockCopy(_buf, _pos, dst, offset, n);
            _pos += n; offset += n; count -= n;
        }
    }

    // ------------------------------------------------------------------ header trang

    /// <summary>Đọc header trang kế tiếp. false = hết file (đúng ranh giới trang). Cắt giữa header → ném lỗi.</summary>
    public bool TryReadPageHeader(out RasterPageHeader header)
    {
        header = null!;
        if (_pos >= _len && !Fill()) return false;
        int size = Format == RasterFormat.Urf ? UrfPageHeaderBytes : PwgPageHeaderBytes;
        var h = new byte[size];
        ReadExact(h, 0, size);
        header = Format == RasterFormat.Urf ? ParseUrf(h) : ParsePwg(h);
        PagesRead++;
        return true;
    }

    private static void CheckSize(int w, int h, int bpp)
    {
        if (w < 1 || h < 1 || w > MaxDimension || h > MaxDimension)
            throw new RasterFormatException($"Kích thước trang raster không hợp lệ ({w}×{h}).");
        if ((long)w * h * (bpp / 8) > MaxPageBytes)
            throw new RasterFormatException($"Trang raster quá lớn ({w}×{h} điểm ảnh). Hãy in khổ nhỏ hơn.");
    }

    // Apple URF: bpp@0, colorspace@1 (0=sGray 1=sRGB 2=Lab 3=AdobeRGB 4=W 5=RGB 6=CMYK), duplex@2, quality@3, width@12, height@16, res@20 (đều big-endian).
    internal static RasterPageHeader ParseUrf(byte[] h)
    {
        int bpp = h[0], cs = h[1];
        RasterColor color;
        if (bpp == 8 && cs is 0 or 4) color = RasterColor.Gray;
        else if (bpp == 24 && cs is 1 or 3 or 5) color = RasterColor.Rgb;
        else throw new RasterFormatException($"Kiểu màu URF không hỗ trợ (bit/điểm ảnh {bpp}, không gian màu {cs}); chỉ nhận gray 8-bit và sRGB 24-bit.");
        int w = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(12, 4)));
        int ht = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(16, 4)));
        int res = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(20, 4)));
        CheckSize(w, ht, bpp);
        return new RasterPageHeader(w, ht, bpp, color, res, res, h[2] >= 2);
    }

    // PWG Raster (cups_page_header2_t, 1796 byte, big-endian): HWResolution@276, Duplex@272, cupsWidth@372, cupsHeight@376,
    // cupsBitsPerColor@384, cupsBitsPerPixel@388, cupsBytesPerLine@392, cupsColorOrder@396, cupsColorSpace@400, cupsNumColors@420.
    internal static RasterPageHeader ParsePwg(byte[] h)
    {
        uint U(int off) => BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(off, 4));
        int w = (int)Math.Min(int.MaxValue, U(372)), ht = (int)Math.Min(int.MaxValue, U(376));
        uint bpc = U(384), bpp = U(388), bpl = U(392), order = U(396), cs = U(400);
        if (order != 0) throw new RasterFormatException("PWG Raster: chỉ nhận dữ liệu chunky (cupsColorOrder = 0).");
        if (bpc != 8) throw new RasterFormatException($"PWG Raster: chỉ nhận 8 bit mỗi kênh (nhận {bpc}).");
        RasterColor color;
        // Không gian màu CUPS/PWG: 0=W, 1=RGB, 18=sGray, 19=sRGB, 20=AdobeRGB.
        if (bpp == 8 && cs is 0 or 18) color = RasterColor.Gray;
        else if (bpp == 24 && cs is 1 or 19 or 20) color = RasterColor.Rgb;
        else throw new RasterFormatException($"PWG Raster: kiểu màu không hỗ trợ (bit/điểm ảnh {bpp}, không gian màu {cs}); chỉ nhận sGray 8-bit và sRGB 24-bit.");
        CheckSize(w, ht, (int)bpp);
        if (bpl != (uint)w * (bpp / 8)) throw new RasterFormatException($"PWG Raster: cupsBytesPerLine ({bpl}) không khớp chiều rộng.");
        int xr = (int)Math.Min(int.MaxValue, U(276)), yr = (int)Math.Min(int.MaxValue, U(280));
        return new RasterPageHeader(w, ht, (int)bpp, color, xr, yr, U(272) != 0);
    }

    // ------------------------------------------------------------------ giải nén

    /// <summary>
    /// Giải nén dữ liệu của trang hiện tại, gọi <paramref name="onLine"/>(chỉ số dòng, dữ liệu dòng) cho TỪNG dòng (dòng lặp gọi nhiều lần
    /// với cùng dữ liệu). Phải đọc hết trang trước khi gọi <see cref="TryReadPageHeader"/> tiếp.
    /// </summary>
    public void ReadPageLines(RasterPageHeader h, RasterLineHandler onLine)
    {
        int bpl = h.BytesPerLine, bpp = h.BytesPerPixel;
        var line = new byte[bpl];
        int y = 0;
        while (y < h.Height)
        {
            int repeat = ReadByteOrThrow() + 1;
            int pos = 0;
            while (pos < bpl)
            {
                int n = ReadByteOrThrow();
                if (n == 128)
                {
                    Array.Fill(line, (byte)0xFF, pos, bpl - pos); // điền trắng đến hết dòng
                    pos = bpl;
                }
                else if (n < 128)
                {
                    int count = n + 1;
                    if (pos + count * bpp > bpl) throw new RasterFormatException("Dữ liệu raster hỏng: nhóm điểm ảnh lặp vượt quá độ rộng dòng.");
                    ReadExact(line, pos, bpp); // điểm ảnh mẫu
                    for (int k = 1; k < count; k++) Buffer.BlockCopy(line, pos, line, pos + k * bpp, bpp);
                    pos += count * bpp;
                }
                else
                {
                    int count = 257 - n;
                    if (pos + count * bpp > bpl) throw new RasterFormatException("Dữ liệu raster hỏng: nhóm điểm ảnh nguyên văn vượt quá độ rộng dòng.");
                    ReadExact(line, pos, count * bpp);
                    pos += count * bpp;
                }
            }
            int times = Math.Min(repeat, h.Height - y); // dòng lặp vượt quá chiều cao: cắt bớt (dung thứ)
            for (int k = 0; k < times; k++) onLine(y + k, line);
            y += times;
        }
    }

    public void Dispose()
    {
        if (!_leaveOpen) _s.Dispose();
    }
}

/// <summary>Chuyển một trang raster đã giải nén thành Bitmap 24bpp (BGR) — mỗi lần chỉ giữ MỘT trang trong RAM.</summary>
public static class RasterBitmap
{
    /// <summary>Giải mã một trang ra Bitmap: ảnh xám → 8bpp (bảng màu xám, nhỏ hơn 3 lần so với 24bpp); ảnh màu → 24bpp,
    /// hoặc xám 8bpp khi <paramref name="forceGray"/> (máy in đen trắng / lệnh in đơn sắc).</summary>
    public static Bitmap Decode(RasterReader reader, RasterPageHeader h, bool forceGray = false)
    {
        bool gray8 = h.Color == RasterColor.Gray || forceGray;
        var bmp = gray8 ? WebPrint.PixelConvert.NewGrayBitmap(h.Width, h.Height) : new Bitmap(h.Width, h.Height, PixelFormat.Format24bppRgb);
        try
        {
            if (h.XResolution > 0 && h.YResolution > 0) bmp.SetResolution(h.XResolution, h.YResolution);
            var fmt = gray8 ? PixelFormat.Format8bppIndexed : PixelFormat.Format24bppRgb;
            var data = bmp.LockBits(new Rectangle(0, 0, h.Width, h.Height), ImageLockMode.WriteOnly, fmt);
            try
            {
                var outRow = new byte[Math.Abs(data.Stride)];
                reader.ReadPageLines(h, (y, line) =>
                {
                    if (gray8) ConvertLineGray(h, line, outRow);
                    else ConvertLine(h, line, outRow);
                    IntPtr dst = data.Stride > 0 ? data.Scan0 + y * data.Stride : data.Scan0 + (h.Height - 1 - y) * -data.Stride;
                    Marshal.Copy(outRow, 0, dst, gray8 ? h.Width : h.Width * 3);
                });
            }
            finally { bmp.UnlockBits(data); }
            return bmp;
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
    }

    /// <summary>Một hàng → xám 8bpp: Gray giữ nguyên, RGB → độ sáng Rec.601 (số nguyên).</summary>
    internal static void ConvertLineGray(RasterPageHeader h, ReadOnlySpan<byte> line, byte[] gray)
    {
        if (h.Color == RasterColor.Gray) line[..h.Width].CopyTo(gray);
        else
            for (int x = 0, i = 0; x < h.Width; x++, i += 3) gray[x] = WebPrint.PixelConvert.Luma(line[i], line[i + 1], line[i + 2]);
    }

    /// <summary>Gray → BGR (lặp 3 lần), RGB → BGR (đổi chỗ R và B).</summary>
    internal static void ConvertLine(RasterPageHeader h, ReadOnlySpan<byte> line, byte[] bgr)
    {
        if (h.Color == RasterColor.Gray)
        {
            for (int x = 0, o = 0; x < h.Width; x++, o += 3) { byte g = line[x]; bgr[o] = g; bgr[o + 1] = g; bgr[o + 2] = g; }
        }
        else
        {
            for (int x = 0, i = 0; x < h.Width; x++, i += 3) { bgr[i] = line[i + 2]; bgr[i + 1] = line[i + 1]; bgr[i + 2] = line[i]; }
        }
    }
}
