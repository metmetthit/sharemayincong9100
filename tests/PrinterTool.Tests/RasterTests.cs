using System.Buffers.Binary;
using System.Drawing;
using System.Text;
using PrinterTool.Core.Ipp;
using PrinterTool.Core.WebPrint;

namespace PrinterTool.Tests;

/// <summary>Bộ mã hoá raster tổng hợp (dùng để tạo dữ liệu thử cho URF / PWG Raster).</summary>
internal static class RasterGen
{
    /// <summary>Nén theo PackBits-kiểu CUPS: byte lặp dòng, nhóm lặp (n ≤ 127) và nhóm nguyên văn (n ≥ 129).</summary>
    public static byte[] Compress(byte[][] lines, int bpp, bool useLineRepeat = true)
    {
        int px = bpp / 8;
        var ms = new MemoryStream();
        int y = 0;
        while (y < lines.Length)
        {
            int rep = 1;
            while (useLineRepeat && y + rep < lines.Length && rep < 256 && lines[y + rep].AsSpan().SequenceEqual(lines[y])) rep++;
            ms.WriteByte((byte)(rep - 1));
            var line = lines[y];
            int count = line.Length / px;
            int i = 0;
            while (i < count)
            {
                int run = 1;
                while (i + run < count && run < 128 && Same(line, i, i + run, px)) run++;
                if (run >= 2) { ms.WriteByte((byte)(run - 1)); ms.Write(line, i * px, px); i += run; continue; }
                int lit = 1;
                while (i + lit < count && lit < 128 && !(i + lit + 1 < count && Same(line, i + lit, i + lit + 1, px))) lit++;
                if (lit == 1) { ms.WriteByte(0); ms.Write(line, i * px, px); i += 1; continue; }
                ms.WriteByte((byte)(257 - lit));
                ms.Write(line, i * px, lit * px);
                i += lit;
            }
            y += rep;
        }
        return ms.ToArray();
    }

    private static bool Same(byte[] l, int a, int b, int px) => l.AsSpan(a * px, px).SequenceEqual(l.AsSpan(b * px, px));

    public static byte[] UrfFile(int pages) =>
        Encoding.ASCII.GetBytes("UNIRAST\0").Concat(new byte[] { 0, 0, (byte)(pages >> 8), (byte)pages }).ToArray();

    public static byte[] UrfPage(int w, int h, int bpp, int colorspace, int dpi, byte[] data, bool duplex = false)
    {
        var hd = new byte[32];
        hd[0] = (byte)bpp; hd[1] = (byte)colorspace; hd[2] = (byte)(duplex ? 2 : 1);
        BinaryPrimitives.WriteUInt32BigEndian(hd.AsSpan(12), (uint)w);
        BinaryPrimitives.WriteUInt32BigEndian(hd.AsSpan(16), (uint)h);
        BinaryPrimitives.WriteUInt32BigEndian(hd.AsSpan(20), (uint)dpi);
        return hd.Concat(data).ToArray();
    }

    public static byte[] PwgHeader(int w, int h, int bpc, int bpp, int cs, int dpi, uint order = 0, int? bytesPerLine = null)
    {
        var hd = new byte[1796];
        void U(int off, uint v) => BinaryPrimitives.WriteUInt32BigEndian(hd.AsSpan(off), v);
        Encoding.ASCII.GetBytes("PwgRaster").CopyTo(hd, 0);
        U(276, (uint)dpi); U(280, (uint)dpi);
        U(372, (uint)w); U(376, (uint)h); U(384, (uint)bpc); U(388, (uint)bpp);
        U(392, (uint)(bytesPerLine ?? w * bpp / 8)); U(396, order); U(400, (uint)cs); U(420, (uint)(bpp / bpc));
        return hd;
    }

    public static byte[] PwgPage(int w, int h, int bpp, int cs, byte[] data, int dpi = 300) =>
        PwgHeader(w, h, 8, bpp, cs, dpi).Concat(data).ToArray();

    public static byte[] PwgFile() => Encoding.ASCII.GetBytes("RaS2");

    public static byte[] GrayLine(int w, Func<int, byte> f) => Enumerable.Range(0, w).Select(f).ToArray();

    public static byte[] RgbLine(int w, Func<int, (byte R, byte G, byte B)> f) =>
        Enumerable.Range(0, w).SelectMany(x => { var p = f(x); return new[] { p.R, p.G, p.B }; }).ToArray();

    public static List<byte[]> ReadAll(RasterReader r, RasterPageHeader h)
    {
        var lines = new List<byte[]>();
        r.ReadPageLines(h, (y, l) => { Assert.Equal(lines.Count, y); lines.Add(l.ToArray()); });
        return lines;
    }
}

public class RasterTests
{
    [Fact]
    public void Urf_Gray8_RepeatAndLiteralRuns_AndLineRepeat_DecodeExactly()
    {
        int w = 40;
        var l0 = RasterGen.GrayLine(w, x => (byte)(x < 10 ? 200 : x < 20 ? x * 5 : 7)); // lặp + nguyên văn + lặp
        var l1 = RasterGen.GrayLine(w, x => (byte)(x * 6));                              // toàn nguyên văn
        var lines = new[] { l0, l0, l0, l1, l0 };                                          // 3 dòng lặp + khác + lại
        byte[] data = RasterGen.Compress(lines, 8);
        byte[] file = RasterGen.UrfFile(1).Concat(RasterGen.UrfPage(w, 5, 8, 0, 300, data)).ToArray();
        using var r = RasterReader.Open(new MemoryStream(file));
        Assert.Equal(RasterFormat.Urf, r.Format);
        Assert.Equal(1, r.DeclaredPages);
        Assert.True(r.TryReadPageHeader(out var h));
        Assert.Equal((w, 5, 8, RasterColor.Gray, 300), (h.Width, h.Height, h.BitsPerPixel, h.Color, h.XResolution));
        var got = RasterGen.ReadAll(r, h);
        Assert.Equal(5, got.Count);
        for (int i = 0; i < 5; i++) Assert.Equal(lines[i], got[i]);
        Assert.False(r.TryReadPageHeader(out _)); // hết file đúng ranh giới trang
    }

    [Fact]
    public void Urf_Srgb24_MultiPage_BothCompressionBranches()
    {
        int w = 33;
        var a = RasterGen.RgbLine(w, x => ((byte)(x * 7), (byte)(255 - x), (byte)(x % 3 == 0 ? 9 : 90)));       // gần như toàn nguyên văn
        var b = RasterGen.RgbLine(w, x => ((byte)(x < 20 ? 255 : 1), (byte)(x < 20 ? 0 : 2), (byte)(x < 20 ? 0 : 3))); // chạy lặp
        byte[] p1 = RasterGen.UrfPage(w, 3, 24, 1, 300, RasterGen.Compress(new[] { a, b, b }, 24));
        byte[] p2 = RasterGen.UrfPage(w, 2, 24, 1, 600, RasterGen.Compress(new[] { b, a }, 24), duplex: true);
        byte[] file = RasterGen.UrfFile(2).Concat(p1).Concat(p2).ToArray();
        using var r = RasterReader.Open(new MemoryStream(file));
        Assert.Equal(2, r.DeclaredPages);
        Assert.True(r.TryReadPageHeader(out var h1));
        Assert.Equal(RasterColor.Rgb, h1.Color);
        var g1 = RasterGen.ReadAll(r, h1);
        Assert.Equal(new[] { a, b, b }, g1.ToArray());
        Assert.True(r.TryReadPageHeader(out var h2));
        Assert.Equal(600, h2.XResolution);
        Assert.True(h2.TwoSided);
        Assert.Equal(new[] { b, a }, RasterGen.ReadAll(r, h2).ToArray());
        Assert.False(r.TryReadPageHeader(out _));
        Assert.Equal(2, r.PagesRead);
    }

    [Fact]
    public void ExplicitBytes_RepeatLiteralAndWhiteFill_FollowCupsSemantics()
    {
        // 6 điểm ảnh gray: [lặp dòng 0=1 lần][n=2: 3 điểm 0x10][n=254: nguyên văn 3 điểm: 1,2,3]
        // dòng 2: [lặp 0][n=0: 1 điểm 0x55][n=128: điền trắng 5 điểm còn lại]
        byte[] data = { 0, 2, 0x10, 254, 1, 2, 3, 0, 0, 0x55, 128 };
        byte[] file = RasterGen.UrfFile(1).Concat(RasterGen.UrfPage(6, 2, 8, 0, 300, data)).ToArray();
        using var r = RasterReader.Open(new MemoryStream(file));
        r.TryReadPageHeader(out var h);
        var l = RasterGen.ReadAll(r, h);
        Assert.Equal(new byte[] { 0x10, 0x10, 0x10, 1, 2, 3 }, l[0]);
        Assert.Equal(new byte[] { 0x55, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF }, l[1]);
    }

    [Fact]
    public void WhiteFill_Rgb_FillsAllBytes_And_LineRepeatBeyondHeight_IsClamped()
    {
        byte[] data = { 200, 128 }; // lặp dòng 201 lần (> chiều cao 3), toàn dòng trắng
        byte[] file = RasterGen.UrfFile(1).Concat(RasterGen.UrfPage(4, 3, 24, 1, 300, data)).ToArray();
        using var r = RasterReader.Open(new MemoryStream(file));
        r.TryReadPageHeader(out var h);
        var l = RasterGen.ReadAll(r, h);
        Assert.Equal(3, l.Count);
        Assert.All(l, line => Assert.Equal(Enumerable.Repeat((byte)0xFF, 12).ToArray(), line));
    }

    [Fact]
    public void Pwg_GrayAndRgb_TwoPages_DecodeWithHeaderFields()
    {
        int w = 21;
        var g = RasterGen.GrayLine(w, x => (byte)(x < 8 ? 50 : x * 11));
        var c = RasterGen.RgbLine(w, x => ((byte)x, (byte)(x * 2), (byte)(x < 10 ? 5 : 250)));
        byte[] file = RasterGen.PwgFile()
            .Concat(RasterGen.PwgPage(w, 4, 8, 18, RasterGen.Compress(new[] { g, g, g, g }, 8)))
            .Concat(RasterGen.PwgPage(w, 3, 24, 19, RasterGen.Compress(new[] { c, g.SelectMany(v => new[] { v, v, v }).ToArray(), c }, 24), dpi: 600)).ToArray();
        using var r = RasterReader.Open(new MemoryStream(file));
        Assert.Equal(RasterFormat.PwgRaster, r.Format);
        Assert.True(r.TryReadPageHeader(out var h1));
        Assert.Equal((w, 4, RasterColor.Gray, 300, 300), (h1.Width, h1.Height, h1.Color, h1.XResolution, h1.YResolution));
        Assert.All(RasterGen.ReadAll(r, h1), l => Assert.Equal(g, l));
        Assert.True(r.TryReadPageHeader(out var h2));
        Assert.Equal((RasterColor.Rgb, 600), (h2.Color, h2.XResolution));
        var l2 = RasterGen.ReadAll(r, h2);
        Assert.Equal(c, l2[0]);
        Assert.Equal(c, l2[2]);
        Assert.False(r.TryReadPageHeader(out _));
    }

    [Fact]
    public void Pwg_AcceptsAllGrayAndRgbColorSpaces()
    {
        foreach (var (cs, bpp) in new[] { (0, 8), (18, 8), (1, 24), (19, 24), (20, 24) })
        {
            byte[] file = RasterGen.PwgFile().Concat(RasterGen.PwgPage(2, 1, bpp, cs, new byte[] { 0, 128 })).ToArray();
            using var r = RasterReader.Open(new MemoryStream(file));
            Assert.True(r.TryReadPageHeader(out var h), $"cs={cs}");
            Assert.Equal(bpp == 8 ? RasterColor.Gray : RasterColor.Rgb, h.Color);
        }
    }

    public static IEnumerable<object[]> BadFiles()
    {
        // URF: 16 bit, CMYK, AdobeRGB 8 bit sai độ sâu
        yield return new object[] { RasterGen.UrfFile(1).Concat(RasterGen.UrfPage(4, 4, 16, 0, 300, new byte[4])).ToArray(), "URF" };
        yield return new object[] { RasterGen.UrfFile(1).Concat(RasterGen.UrfPage(4, 4, 32, 6, 300, new byte[4])).ToArray(), "URF" };
        yield return new object[] { RasterGen.UrfFile(1).Concat(RasterGen.UrfPage(4, 4, 24, 0, 300, new byte[4])).ToArray(), "URF" }; // gray colorspace + 24bpp
        // kích thước 0 / quá lớn
        yield return new object[] { RasterGen.UrfFile(1).Concat(RasterGen.UrfPage(0, 4, 8, 0, 300, new byte[4])).ToArray(), "kích thước" };
        yield return new object[] { RasterGen.UrfFile(1).Concat(RasterGen.UrfPage(19000, 19000, 24, 1, 300, new byte[4])).ToArray(), "quá lớn" };
        // PWG: 16 bit/kênh, planar, CMYK 32 bpp, bytes-per-line sai
        yield return new object[] { RasterGen.PwgFile().Concat(RasterGen.PwgHeader(4, 4, 16, 16, 18, 300)).ToArray(), "8 bit" };
        yield return new object[] { RasterGen.PwgFile().Concat(RasterGen.PwgHeader(4, 4, 8, 8, 18, 300, order: 1)).ToArray(), "chunky" };
        yield return new object[] { RasterGen.PwgFile().Concat(RasterGen.PwgHeader(4, 4, 8, 32, 6, 300)).ToArray(), "kiểu màu" };
        yield return new object[] { RasterGen.PwgFile().Concat(RasterGen.PwgHeader(4, 4, 8, 8, 18, 300, bytesPerLine: 9)).ToArray(), "cupsBytesPerLine" };
    }

    [Theory]
    [MemberData(nameof(BadFiles))]
    public void UnsupportedDepthsAndHeaders_GiveClearVietnameseError(byte[] file, string fragment)
    {
        using var r = RasterReader.Open(new MemoryStream(file));
        var ex = Assert.Throws<RasterFormatException>(() => r.TryReadPageHeader(out _));
        Assert.Contains(fragment, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Open_RejectsBadMagic_AndShortFiles()
    {
        Assert.Throws<RasterFormatException>(() => RasterReader.Open(new MemoryStream(new byte[] { 1, 2, 3 })));
        Assert.Throws<RasterFormatException>(() => RasterReader.Open(new MemoryStream(Encoding.ASCII.GetBytes("HELLOWORLD123"))));
        Assert.Throws<RasterFormatException>(() => RasterReader.Open(new MemoryStream(Encoding.ASCII.GetBytes("UNIRASX\0\0\0\0\0"))));
        Assert.Throws<RasterFormatException>(() => RasterReader.Open(new MemoryStream(Encoding.ASCII.GetBytes("UNIR"))));
        var le = Assert.Throws<RasterFormatException>(() => RasterReader.Open(new MemoryStream(Encoding.ASCII.GetBytes("2SaR"))));
        Assert.Contains("little-endian", le.Message);
    }

    [Fact]
    public void CorruptData_Overrun_And_Truncation_AreDetected()
    {
        // nhóm lặp 5 điểm trong dòng chỉ rộng 3
        byte[] over = { 0, 4, 0x11 };
        using (var r = RasterReader.Open(new MemoryStream(RasterGen.UrfFile(1).Concat(RasterGen.UrfPage(3, 1, 8, 0, 300, over)).ToArray())))
        {
            r.TryReadPageHeader(out var h);
            Assert.Throws<RasterFormatException>(() => r.ReadPageLines(h, (_, _) => { }));
        }
        // nguyên văn vượt dòng
        byte[] over2 = { 0, 250, 1, 2, 3, 4, 5, 6, 7 };
        using (var r = RasterReader.Open(new MemoryStream(RasterGen.UrfFile(1).Concat(RasterGen.UrfPage(3, 1, 8, 0, 300, over2)).ToArray())))
        {
            r.TryReadPageHeader(out var h);
            Assert.Throws<RasterFormatException>(() => r.ReadPageLines(h, (_, _) => { }));
        }
        // cắt cụt giữa trang
        var line = RasterGen.GrayLine(50, x => (byte)(x * 3));
        byte[] good = RasterGen.UrfFile(1).Concat(RasterGen.UrfPage(50, 4, 8, 0, 300, RasterGen.Compress(new[] { line, line, line, line }, 8))).ToArray();
        for (int cut = 13; cut < good.Length; cut += 5)
        {
            try
            {
                using var r = RasterReader.Open(new MemoryStream(good[..cut]));
                TryAll(r); // hoặc kết thúc sạch ở ranh giới trang, hoặc ném RasterFormatException — không bao giờ lỗi khác
            }
            catch (RasterFormatException) { }
        }
        using (var r = RasterReader.Open(new MemoryStream(good[..(good.Length - 3)])))
            Assert.Throws<RasterFormatException>(() => TryAll(r));
    }

    private static bool TryAll(RasterReader r)
    {
        while (r.TryReadPageHeader(out var h)) r.ReadPageLines(h, (_, _) => { });
        return true;
    }

    [Fact]
    public void Bitmap_Gray_And_Rgb_ArePlacedPixelExact()
    {
        int w = 6, h = 3;
        var l0 = RasterGen.RgbLine(w, x => ((byte)(x * 40), (byte)(100 + x), (byte)(255 - x * 40)));
        var l1 = RasterGen.RgbLine(w, x => (255, 0, 0));
        var l2 = RasterGen.RgbLine(w, x => (0, 0, 255));
        byte[] file = RasterGen.UrfFile(1).Concat(RasterGen.UrfPage(w, h, 24, 1, 300, RasterGen.Compress(new[] { l0, l1, l2 }, 24))).ToArray();
        using var r = RasterReader.Open(new MemoryStream(file));
        r.TryReadPageHeader(out var hd);
        using Bitmap bmp = RasterBitmap.Decode(r, hd);
        Assert.Equal((w, h), (bmp.Width, bmp.Height));
        Assert.Equal(Color.FromArgb(80, 102, 175), bmp.GetPixel(2, 0));
        Assert.Equal(Color.FromArgb(255, 0, 0), bmp.GetPixel(4, 1));
        Assert.Equal(Color.FromArgb(0, 0, 255), bmp.GetPixel(0, 2));
        Assert.Equal(300, (int)Math.Round(bmp.HorizontalResolution));

        var gl = RasterGen.GrayLine(w, x => (byte)(x * 50));
        byte[] gfile = RasterGen.PwgFile().Concat(RasterGen.PwgPage(w, 2, 8, 18, RasterGen.Compress(new[] { gl, gl }, 8))).ToArray();
        using var gr = RasterReader.Open(new MemoryStream(gfile));
        gr.TryReadPageHeader(out var gh);
        using Bitmap gb = RasterBitmap.Decode(gr, gh);
        Assert.Equal(Color.FromArgb(150, 150, 150), gb.GetPixel(3, 1));
        Assert.Equal(Color.FromArgb(0, 0, 0), gb.GetPixel(0, 0));
    }

    [Fact]
    public void ValidateRaster_CountsPages_AndRejectsCorruptOrEmptyFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ptras-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var l = RasterGen.GrayLine(10, x => (byte)x);
            byte[] page = RasterGen.UrfPage(10, 2, 8, 0, 300, RasterGen.Compress(new[] { l, l }, 8));
            string ok = Path.Combine(dir, "ok.urf");
            File.WriteAllBytes(ok, RasterGen.UrfFile(3).Concat(page).Concat(page).Concat(page).ToArray());
            Assert.Equal(3, GdiPrintProcessor.ValidateRaster(ok));

            string cut = Path.Combine(dir, "cut.urf");
            File.WriteAllBytes(cut, File.ReadAllBytes(ok)[..^2]);
            Assert.Throws<RasterFormatException>(() => GdiPrintProcessor.ValidateRaster(cut));

            string none = Path.Combine(dir, "none.urf");
            File.WriteAllBytes(none, RasterGen.UrfFile(0));
            Assert.Throws<RasterFormatException>(() => GdiPrintProcessor.ValidateRaster(none));

            // quá nhiều trang
            string many = Path.Combine(dir, "many.urf");
            var ms = new MemoryStream();
            ms.Write(RasterGen.UrfFile(200));
            for (int i = 0; i < GdiPrintProcessor.MaxRasterPages + 1; i++) ms.Write(page);
            File.WriteAllBytes(many, ms.ToArray());
            Assert.Throws<RasterFormatException>(() => GdiPrintProcessor.ValidateRaster(many));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Processor_Maps_RasterFormatError_To_BadFile_WithoutTouchingAnyPrinter()
    {
        string path = Path.Combine(Path.GetTempPath(), "ptras-bad-" + Guid.NewGuid().ToString("N") + ".urf");
        File.WriteAllBytes(path, RasterGen.UrfFile(1).Concat(RasterGen.UrfPage(4, 4, 16, 0, 300, new byte[4])).ToArray());
        try
        {
            var job = new WebPrintJob(path, WebFileKind.Urf, new PrinterTool.Core.Server.ServerEntry { PrinterName = "Máy không tồn tại" }, 1, "x", "1.2.3.4");
            var res = await new GdiPrintProcessor().PrintAsync(job, CancellationToken.None);
            Assert.False(res.Ok);
            Assert.Equal(400, res.HttpStatus);
            Assert.Contains("URF", res.Message);
        }
        finally { File.Delete(path); }
    }
}
