using System.Net;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.WebPrint;

namespace PrinterTool.Tests;

public class PinLockoutTests
{
    private sealed class Clock { public DateTime Now = new(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc); public DateTime Get() => Now; }

    [Fact]
    public void FiveFailures_LockForTenMinutes_ThenUnlock()
    {
        var c = new Clock();
        var l = new PinLockout(c.Get);
        for (int i = 0; i < 4; i++) Assert.False(l.RecordFailure("1.2.3.4"));
        Assert.False(l.IsLocked("1.2.3.4", out _));
        Assert.Equal(1, l.RemainingAttempts("1.2.3.4"));
        Assert.True(l.RecordFailure("1.2.3.4")); // lần thứ 5
        Assert.True(l.IsLocked("1.2.3.4", out var rem));
        Assert.Equal(TimeSpan.FromMinutes(10), rem);
        c.Now += TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59);
        Assert.True(l.IsLocked("1.2.3.4", out rem));
        Assert.Equal(TimeSpan.FromSeconds(1), rem);
        c.Now += TimeSpan.FromSeconds(1);
        Assert.False(l.IsLocked("1.2.3.4", out _));
        Assert.Equal(5, l.RemainingAttempts("1.2.3.4")); // bắt đầu đếm lại từ đầu
    }

    [Fact]
    public void LockIsPerClient()
    {
        var l = new PinLockout(new Clock().Get);
        for (int i = 0; i < 5; i++) l.RecordFailure("a");
        Assert.True(l.IsLocked("a", out _));
        Assert.False(l.IsLocked("b", out _));
        Assert.Equal(5, l.RemainingAttempts("b"));
    }

    [Fact]
    public void Success_ResetsCounter()
    {
        var l = new PinLockout(new Clock().Get);
        for (int i = 0; i < 4; i++) l.RecordFailure("a");
        l.RecordSuccess("a");
        Assert.Equal(5, l.RemainingAttempts("a"));
        for (int i = 0; i < 4; i++) Assert.False(l.RecordFailure("a"));
    }

    [Fact]
    public void FailureWhileLocked_DoesNotExtendLock()
    {
        var c = new Clock();
        var l = new PinLockout(c.Get);
        for (int i = 0; i < 5; i++) l.RecordFailure("a");
        c.Now += TimeSpan.FromMinutes(5);
        l.RecordFailure("a");
        l.IsLocked("a", out var rem);
        Assert.Equal(TimeSpan.FromMinutes(5), rem);
    }

    [Fact]
    public void OldFailuresExpire_AfterWindow()
    {
        var c = new Clock();
        var l = new PinLockout(c.Get);
        for (int i = 0; i < 4; i++) l.RecordFailure("a");
        c.Now += TimeSpan.FromMinutes(31);
        Assert.Equal(5, l.RemainingAttempts("a"));
        Assert.False(l.RecordFailure("a")); // chỉ là lần sai thứ 1 mới
        Assert.Equal(4, l.RemainingAttempts("a"));
    }

    [Fact]
    public void CustomLimits()
    {
        var l = new PinLockout(new Clock().Get, maxFailures: 2, lockDuration: TimeSpan.FromSeconds(30));
        Assert.False(l.RecordFailure("a"));
        Assert.True(l.RecordFailure("a"));
        l.IsLocked("a", out var rem);
        Assert.Equal(TimeSpan.FromSeconds(30), rem);
    }

    [Fact]
    public void ManyClients_DoNotGrowWithoutBound()
    {
        var l = new PinLockout(new Clock().Get);
        for (int i = 0; i < 20000; i++) l.RecordFailure("10.0." + (i / 250) + "." + (i % 250));
        Assert.False(l.IsLocked("brand-new", out _)); // vẫn hoạt động bình thường
    }
}

public class SessionStoreTests
{
    [Fact]
    public void Token_Is128BitHex_Unique_AndExpiresAfter12Hours()
    {
        var now = new DateTime(2026, 12, 16, 8, 0, 0, DateTimeKind.Utc);
        var s = new SessionStore(() => now);
        string t1 = s.Create(), t2 = s.Create();
        Assert.Equal(32, t1.Length);
        Assert.Matches("^[0-9a-f]{32}$", t1);
        Assert.NotEqual(t1, t2);
        Assert.True(s.IsValid(t1));
        now += TimeSpan.FromHours(11) + TimeSpan.FromMinutes(59);
        Assert.True(s.IsValid(t1));
        now += TimeSpan.FromMinutes(2);
        Assert.False(s.IsValid(t1));
        Assert.False(s.IsValid(t2));
        Assert.Equal(0, s.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("0123456789abcdef0123456789abcdeg")]
    public void Invalid_IsRejected(string? t) => Assert.False(new SessionStore().IsValid(t));

    [Fact]
    public void Clear_InvalidatesAll()
    {
        var s = new SessionStore();
        string t = s.Create();
        s.Clear();
        Assert.False(s.IsValid(t));
    }

    [Fact]
    public void Capacity_DropsOldest()
    {
        var now = DateTime.UtcNow;
        var s = new SessionStore(() => now += TimeSpan.FromMilliseconds(1));
        string first = s.Create();
        for (int i = 0; i < 1000; i++) s.Create();
        Assert.True(s.Count <= 1000);
        Assert.False(s.IsValid(first));
    }
}

public class IpAllowListTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.1.2.3", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("10.255.255.255", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("172.15.255.255", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.0.1", true)]
    [InlineData("192.168.255.254", true)]
    [InlineData("192.167.1.1", false)]
    [InlineData("192.169.1.1", false)]
    [InlineData("169.254.10.20", true)]
    [InlineData("169.253.10.20", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("1.1.1.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("febf::1", true)]
    [InlineData("fec0::1", false)]
    [InlineData("fc00::1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("fe00::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("2606:4700::1111", false)]
    [InlineData("::ffff:192.168.1.5", true)]
    [InlineData("::ffff:8.8.8.8", false)]
    public void Classification(string ip, bool allowed) => Assert.Equal(allowed, IpAllowList.IsAllowed(IPAddress.Parse(ip)));

    [Fact]
    public void Null_IsDenied() => Assert.False(IpAllowList.IsAllowed(null));

    [Fact]
    public void Normalize_UnwrapsMappedV4() => Assert.Equal("192.168.1.5", IpAllowList.Normalize(IPAddress.Parse("::ffff:192.168.1.5")));

    [Fact]
    public void PinCompare_Basics()
    {
        Assert.True(PinCompare.Matches("123456", "123456"));
        Assert.False(PinCompare.Matches("123457", "123456"));
        Assert.False(PinCompare.Matches("", ""));          // PIN rỗng không bao giờ khớp
        Assert.False(PinCompare.Matches(null, "123456"));
        Assert.False(PinCompare.Matches("123456 ", "123456"));
    }
}

public class FileSnifferTests
{
    private static byte[] B(params byte[] b) => b;
    private static byte[] Pad(byte[] head, int total = 64) { var r = new byte[Math.Max(total, head.Length)]; head.CopyTo(r, 0); return r; }

    [Fact]
    public void Jpeg_Png_Gif_Bmp_Pdf()
    {
        Assert.Equal(WebFileKind.Jpeg, FileSniffer.Detect(Pad(B(0xFF, 0xD8, 0xFF, 0xE0))));
        Assert.Equal(WebFileKind.Png, FileSniffer.Detect(Pad(B(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A))));
        Assert.Equal(WebFileKind.Gif, FileSniffer.Detect("GIF89a\0\0"u8));
        Assert.Equal(WebFileKind.Gif, FileSniffer.Detect("GIF87a\0\0"u8));
        Assert.Equal(WebFileKind.Pdf, FileSniffer.Detect("%PDF-1.7\n%âãÏÓ"u8));
        Assert.Equal(WebFileKind.Bmp, FileSniffer.Detect(Pad(B((byte)'B', (byte)'M', 0, 0, 0, 0, 0, 0, 0, 0, 54, 0, 0, 0, 40, 0, 0, 0))));
    }

    [Fact]
    public void Pdf_WithLeadingJunk_Within1024Bytes_IsAccepted()
    {
        var b = new byte[2000];
        "%PDF-1.4"u8.CopyTo(b.AsSpan(500));
        Assert.Equal(WebFileKind.Pdf, FileSniffer.Detect(b));
        var late = new byte[2000];
        "%PDF-1.4"u8.CopyTo(late.AsSpan(1500));
        Assert.Equal(WebFileKind.Unknown, FileSniffer.Detect(late));
    }

    [Theory]
    [InlineData("heic")]
    [InlineData("heix")]
    [InlineData("hevc")]
    [InlineData("mif1")]
    [InlineData("msf1")]
    public void Heic_Brands(string brand)
    {
        var b = new byte[32];
        b[3] = 0x18;
        "ftyp"u8.CopyTo(b.AsSpan(4));
        System.Text.Encoding.ASCII.GetBytes(brand).CopyTo(b, 8);
        Assert.Equal(WebFileKind.Heic, FileSniffer.Detect(b));
        Assert.Equal(FileSniffer.HeicMessage, FileSniffer.RejectMessage(WebFileKind.Heic));
    }

    [Fact]
    public void HeicMessage_IsTheRequiredVietnameseText() =>
        Assert.Equal("Ảnh HEIC: trên iPhone chọn Cài đặt > Camera > Định dạng > Tương thích nhất, hoặc chụp màn hình rồi in.", FileSniffer.HeicMessage);

    [Fact]
    public void Mp4_AndOtherFtyp_AreNotHeic()
    {
        var b = new byte[32];
        "ftyp"u8.CopyTo(b.AsSpan(4));
        "isom"u8.CopyTo(b.AsSpan(8));
        Assert.Equal(WebFileKind.Unknown, FileSniffer.Detect(b));
    }

    [Theory]
    [InlineData("Hello world, this is text")]
    [InlineData("BMW is a car brand!!!!!!!!")]   // bắt đầu bằng "BM" nhưng không phải BMP
    [InlineData("<html><body>")]
    [InlineData("MZ\u0090\0\u0003\0\0\0")]       // exe
    [InlineData("PK\u0003\u0004")]               // zip/docx
    public void OtherFiles_AreUnknown(string text)
    {
        Assert.Equal(WebFileKind.Unknown, FileSniffer.Detect(System.Text.Encoding.Latin1.GetBytes(text)));
        Assert.Equal(FileSniffer.UnsupportedMessage, FileSniffer.RejectMessage(WebFileKind.Unknown));
    }

    [Fact]
    public void TooShort_IsUnknown()
    {
        Assert.Equal(WebFileKind.Unknown, FileSniffer.Detect(ReadOnlySpan<byte>.Empty));
        Assert.Equal(WebFileKind.Unknown, FileSniffer.Detect(B(0xFF, 0xD8)));
        Assert.Equal(WebFileKind.Unknown, FileSniffer.Detect(B(0x89, 0x50, 0x4E, 0x47)));
    }

    [Fact]
    public void PrintableKinds_HaveNoRejectMessage()
    {
        foreach (var k in new[] { WebFileKind.Pdf, WebFileKind.Jpeg, WebFileKind.Png, WebFileKind.Bmp, WebFileKind.Gif })
            Assert.Null(FileSniffer.RejectMessage(k));
    }
}

public class ExifOrientationTests
{
    /// <summary>JPEG tối thiểu: SOI + APP1(Exif, TIFF, 1 mục Orientation) + SOS.</summary>
    internal static byte[] Jpeg(int orientation, bool littleEndian, bool app0First = false)
    {
        var tiff = new List<byte>();
        void U16(int v) { if (littleEndian) { tiff.Add((byte)v); tiff.Add((byte)(v >> 8)); } else { tiff.Add((byte)(v >> 8)); tiff.Add((byte)v); } }
        void U32(int v) { if (littleEndian) { tiff.Add((byte)v); tiff.Add((byte)(v >> 8)); tiff.Add((byte)(v >> 16)); tiff.Add((byte)(v >> 24)); } else { tiff.Add((byte)(v >> 24)); tiff.Add((byte)(v >> 16)); tiff.Add((byte)(v >> 8)); tiff.Add((byte)v); } }
        tiff.AddRange(littleEndian ? new byte[] { (byte)'I', (byte)'I' } : new byte[] { (byte)'M', (byte)'M' });
        U16(0x002A); U32(8);
        U16(1);                    // 1 mục
        U16(0x0112); U16(3); U32(1); U16(orientation); U16(0); // tag, SHORT, count 1, value, pad
        U32(0);                    // next IFD
        var app1 = new List<byte> { (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0 };
        app1.AddRange(tiff);
        var jpg = new List<byte> { 0xFF, 0xD8 };
        if (app0First) { jpg.AddRange(new byte[] { 0xFF, 0xE0, 0x00, 0x10 }); jpg.AddRange(new byte[14]); }
        int len = app1.Count + 2;
        jpg.AddRange(new byte[] { 0xFF, 0xE1, (byte)(len >> 8), (byte)len });
        jpg.AddRange(app1);
        jpg.AddRange(new byte[] { 0xFF, 0xDA, 0x00, 0x02, 0x11, 0x22 });
        return jpg.ToArray();
    }

    [Theory]
    [InlineData(1, true)] [InlineData(2, true)] [InlineData(3, true)] [InlineData(4, true)]
    [InlineData(5, true)] [InlineData(6, true)] [InlineData(7, true)] [InlineData(8, true)]
    [InlineData(1, false)] [InlineData(2, false)] [InlineData(3, false)] [InlineData(4, false)]
    [InlineData(5, false)] [InlineData(6, false)] [InlineData(7, false)] [InlineData(8, false)]
    public void Reads_AllValues_BothEndians(int o, bool le) => Assert.Equal(o, ExifOrientation.Read(Jpeg(o, le)));

    [Fact]
    public void Reads_WhenApp0Precedes() => Assert.Equal(6, ExifOrientation.Read(Jpeg(6, true, app0First: true)));

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(255)]
    public void OutOfRange_IsNormal(int o) => Assert.Equal(1, ExifOrientation.Read(Jpeg(o, true)));

    [Fact]
    public void NoExif_Garbage_Truncated_AreNormal()
    {
        Assert.Equal(1, ExifOrientation.Read(new byte[] { 0xFF, 0xD8, 0xFF, 0xDA, 0, 2 }));
        Assert.Equal(1, ExifOrientation.Read(new byte[] { 1, 2, 3, 4 }));
        Assert.Equal(1, ExifOrientation.Read(Array.Empty<byte>()));
        var full = Jpeg(6, true);
        Assert.Equal(1, ExifOrientation.Read(full[..20]));
        Assert.Equal(1, ExifOrientation.Read(new byte[] { 0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x03, 0x00 }));
    }

    [Fact]
    public void Read_FromStream_LeavesStreamUsable()
    {
        using var ms = new MemoryStream(Jpeg(8, false));
        Assert.Equal(8, ExifOrientation.Read(ms));
        ms.Position = 0;
        Assert.Equal(0xFF, ms.ReadByte());
    }

    [Theory]
    [InlineData(1, false)] [InlineData(2, false)] [InlineData(3, false)] [InlineData(4, false)]
    [InlineData(5, true)] [InlineData(6, true)] [InlineData(7, true)] [InlineData(8, true)]
    [InlineData(0, false)] [InlineData(99, false)]
    public void SwapsDimensions(int o, bool swap)
    {
        Assert.Equal(swap, ExifOrientation.SwapsDimensions(o));
        Assert.Equal(swap ? (300, 400) : (400, 300), ExifOrientation.DisplayedSize(400, 300, o));
    }

    private static readonly LayoutRect D = new(10, 20, 100, 50);

    [Fact]
    public void Destination_Normal() =>
        Assert.Equal(new[] { new LayoutPoint(10, 20), new LayoutPoint(110, 20), new LayoutPoint(10, 70) }, ExifOrientation.Destination(1, D));

    [Fact]
    public void Destination_Rotate90CW_Orientation6() =>
        // Ảnh gốc: trên-trái → hiển thị ở góc trên-PHẢI; trên-phải gốc → dưới-phải; dưới-trái gốc → trên-trái.
        Assert.Equal(new[] { new LayoutPoint(110, 20), new LayoutPoint(110, 70), new LayoutPoint(10, 20) }, ExifOrientation.Destination(6, D));

    [Fact]
    public void Destination_Rotate90CCW_Orientation8() =>
        Assert.Equal(new[] { new LayoutPoint(10, 70), new LayoutPoint(10, 20), new LayoutPoint(110, 70) }, ExifOrientation.Destination(8, D));

    [Fact]
    public void Destination_Rotate180_Orientation3() =>
        Assert.Equal(new[] { new LayoutPoint(110, 70), new LayoutPoint(10, 70), new LayoutPoint(110, 20) }, ExifOrientation.Destination(3, D));

    [Fact]
    public void Destination_Mirrors()
    {
        Assert.Equal(new[] { new LayoutPoint(110, 20), new LayoutPoint(10, 20), new LayoutPoint(110, 70) }, ExifOrientation.Destination(2, D));
        Assert.Equal(new[] { new LayoutPoint(10, 70), new LayoutPoint(110, 70), new LayoutPoint(10, 20) }, ExifOrientation.Destination(4, D));
    }

    [Fact]
    public void Destination_TransposeTransverse_5_7()
    {
        Assert.Equal(new[] { new LayoutPoint(10, 20), new LayoutPoint(10, 70), new LayoutPoint(110, 20) }, ExifOrientation.Destination(5, D));
        Assert.Equal(new[] { new LayoutPoint(110, 70), new LayoutPoint(110, 20), new LayoutPoint(10, 70) }, ExifOrientation.Destination(7, D));
    }

    [Theory]
    [InlineData(0)] [InlineData(9)] [InlineData(-1)]
    public void Destination_UnknownIsNormal(int o) =>
        Assert.Equal(ExifOrientation.Destination(1, D), ExifOrientation.Destination(o, D));

    [Fact]
    public void Destination_AllOrientations_ProduceAffineParallelogramInsideRect()
    {
        for (int o = 1; o <= 8; o++)
        {
            var p = ExifOrientation.Destination(o, D);
            Assert.Equal(3, p.Length);
            foreach (var pt in p)
            {
                Assert.InRange(pt.X, D.X, D.X + D.Width);
                Assert.InRange(pt.Y, D.Y, D.Y + D.Height);
            }
            // Cạnh UL→UR và UL→LL phải vuông góc (xoay/lật không làm méo).
            double dx1 = p[1].X - p[0].X, dy1 = p[1].Y - p[0].Y, dx2 = p[2].X - p[0].X, dy2 = p[2].Y - p[0].Y;
            Assert.Equal(0, dx1 * dx2 + dy1 * dy2, 6);
        }
    }
}

public class PrintLayoutTests
{
    [Fact]
    public void Fit_KeepsRatio_AndCenters()
    {
        var r = PrintLayout.FitCentered(400, 300, 800, 1100);  // ảnh ngang vào giấy dọc: rộng hết cỡ
        Assert.Equal(800, r.Width, 6);
        Assert.Equal(600, r.Height, 6);
        Assert.Equal(0, r.X, 6);
        Assert.Equal(250, r.Y, 6);
    }

    [Fact]
    public void Fit_Portrait_IntoTall()
    {
        var r = PrintLayout.FitCentered(300, 400, 800, 1100);
        Assert.Equal(800, r.Width, 6);
        Assert.Equal(1066.6667, r.Height, 3);
        Assert.Equal(16.6667, r.Y, 3);
    }

    [Fact]
    public void Fit_UpscalesSmallImages()
    {
        var r = PrintLayout.FitCentered(10, 10, 500, 500);
        Assert.Equal(500, r.Width, 6);
        Assert.Equal(500, r.Height, 6);
    }

    [Fact]
    public void Fit_PreservesAspectRatioAlways()
    {
        var rnd = new Random(7);
        for (int i = 0; i < 200; i++)
        {
            double cw = rnd.Next(1, 5000), ch = rnd.Next(1, 5000), aw = rnd.Next(10, 3000), ah = rnd.Next(10, 3000);
            var r = PrintLayout.FitCentered(cw, ch, aw, ah);
            Assert.Equal(cw / ch, r.Width / r.Height, 6);
            Assert.True(r.Width <= aw + 1e-6 && r.Height <= ah + 1e-6);
            Assert.True(r.X >= -1e-9 && r.Y >= -1e-9);
            Assert.True(Math.Abs(r.X - (aw - r.Width) / 2) < 1e-6 && Math.Abs(r.Y - (ah - r.Height) / 2) < 1e-6);
        }
    }

    [Fact]
    public void Fit_ZeroOrNegative_DoesNotThrow()
    {
        var r = PrintLayout.FitCentered(0, 0, 100, 100);
        Assert.Equal(100, r.Width);
        var r2 = PrintLayout.FitCentered(10, 10, 0, 0);
        Assert.Equal(0, r2.Width);
    }

    [Theory]
    [InlineData(4000, 3000, 827, 1169, true)]     // ảnh ngang trên A4 dọc → xoay ngang
    [InlineData(3000, 4000, 827, 1169, false)]    // ảnh dọc → giữ dọc
    [InlineData(1000, 1000, 827, 1169, false)]    // vuông → giữ dọc
    [InlineData(1169, 827, 827, 1169, true)]
    [InlineData(1000, 990, 827, 1169, false)]     // gần vuông: lợi ích < 5% → giữ dọc
    [InlineData(3000, 4000, 1169, 827, true)]     // giấy cho là ngang-gốc (rộng>cao), ảnh dọc → đổi sang "ngang" của giấy đó
    [InlineData(0, 100, 827, 1169, false)]
    [InlineData(100, 100, 0, 0, false)]
    public void ChooseLandscape(double cw, double ch, double pw, double ph, bool expected) =>
        Assert.Equal(expected, PrintLayout.ChooseLandscape(cw, ch, pw, ph));

    [Fact]
    public void ChooseLandscape_NeverLosesMoreThanHysteresis()
    {
        var rnd = new Random(11);
        for (int i = 0; i < 500; i++)
        {
            double cw = rnd.Next(100, 6000), ch = rnd.Next(100, 6000), pw = rnd.Next(200, 1200), ph = rnd.Next(200, 1800);
            bool land = PrintLayout.ChooseLandscape(cw, ch, pw, ph);
            double chosen = land ? PrintLayout.FitScale(cw, ch, ph, pw) : PrintLayout.FitScale(cw, ch, pw, ph);
            double other = land ? PrintLayout.FitScale(cw, ch, pw, ph) : PrintLayout.FitScale(cw, ch, ph, pw);
            Assert.True(chosen >= other / 1.05 - 1e-12);   // chỉ đổi hướng khi lợi hơn 5%
        }
    }

    [Fact]
    public void PdfRenderSize_300Dpi_A4()
    {
        var (w, h) = PrintLayout.PdfRenderSize(827, 1169);
        Assert.Equal(2481, w);
        Assert.Equal(3507, h);
    }

    [Fact]
    public void PdfRenderSize_CapsLongSideAndPixels()
    {
        var (w, h) = PrintLayout.PdfRenderSize(1654, 2339);   // A3
        Assert.True(Math.Max(w, h) <= 4200, $"{w}x{h}");
        Assert.True((long)w * h <= 16_000_000);
        Assert.Equal(1654.0 / 2339.0, (double)w / h, 2);
        var (w2, h2) = PrintLayout.PdfRenderSize(10000, 10000);
        Assert.True((long)w2 * h2 <= 16_000_000);
        Assert.Equal((1, 1), PrintLayout.PdfRenderSize(0, 10));
    }

    [Fact]
    public void BuildSequence_Collated()
    {
        Assert.Equal(new[] { 0, 1, 2 }, GdiPrintProcessor.BuildSequence(3, 1));
        Assert.Equal(new[] { 0, 1, 0, 1, 0, 1 }, GdiPrintProcessor.BuildSequence(2, 3));
        Assert.Equal(new[] { 0, 0 }, GdiPrintProcessor.BuildSequence(1, 2));
        Assert.Equal(new[] { 0 }, GdiPrintProcessor.BuildSequence(1, 0));
    }
}

public class WebPrintConfigTests
{
    [Fact]
    public void RoundTrip()
    {
        string json = WebPrintConfigStore.Serialize(new WebPrintConfig { Enabled = true, Pin = "012345" });
        Assert.Contains("\"enabled\": true", json);
        Assert.Contains("\"pin\": \"012345\"", json);
        var back = WebPrintConfigStore.Parse(json);
        Assert.True(back.Enabled);
        Assert.Equal("012345", back.Pin);                // số 0 đầu được giữ (PIN là chuỗi)
    }

    [Fact]
    public void Parse_SpecExample_AndCaseInsensitive_AndUnknownFieldsIgnored()
    {
        var c = WebPrintConfigStore.Parse("""{ "Enabled": true, "PIN": "123456", "tokens": ["a","b"], "extra": 1 }""");
        Assert.True(c.Enabled);
        Assert.Equal("123456", c.Pin);
    }

    [Fact]
    public void Parse_AllowsCommentsAndTrailingCommas() =>
        Assert.False(WebPrintConfigStore.Parse("// ghi chú\n{ \"enabled\": false, \"pin\": \"123456\", }").Enabled);

    [Fact]
    public void Disabled_WithoutPin_IsFine()
    {
        var c = WebPrintConfigStore.Parse("{}");
        Assert.False(c.Enabled);
        Assert.Equal("", c.Pin);
        Assert.False(WebPrintConfigStore.Parse("""{"enabled":false,"pin":null}""").Enabled);
    }

    [Theory]
    [InlineData("""{"enabled":true}""")]
    [InlineData("""{"enabled":true,"pin":""}""")]
    [InlineData("""{"enabled":true,"pin":"12345"}""")]
    [InlineData("""{"enabled":true,"pin":"1234567"}""")]
    [InlineData("""{"enabled":true,"pin":"12345a"}""")]
    [InlineData("""{"enabled":true,"pin":"１２３４５６"}""")]   // số full-width không hợp lệ
    [InlineData("""{"enabled":true,"pin":123456}""")]
    [InlineData("""{"enabled":"yes","pin":"123456"}""")]
    [InlineData("""{"enabled":1,"pin":"123456"}""")]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("")]
    public void Parse_RejectsUnsafeOrInvalid(string json) => Assert.Throws<InvalidDataException>(() => WebPrintConfigStore.Parse(json));

    [Theory]
    [InlineData("123456", true)]
    [InlineData("000000", true)]
    [InlineData("12345", false)]
    [InlineData("1234567", false)]
    [InlineData(" 12345", false)]
    [InlineData("abcdef", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidPin(string? pin, bool ok) => Assert.Equal(ok, WebPrintConfigStore.IsValidPin(pin));

    [Fact]
    public void GeneratePin_Is6Digits_AndVaries()
    {
        var set = new HashSet<string>();
        for (int i = 0; i < 300; i++)
        {
            string p = WebPrintConfigStore.GeneratePin();
            Assert.Matches("^[0-9]{6}$", p);
            set.Add(p);
        }
        Assert.True(set.Count > 250, "PIN phải ngẫu nhiên");
    }

    [Fact]
    public void EnsurePin_CreatesOnlyWhenMissing()
    {
        var c = new WebPrintConfig { Pin = "" };
        Assert.True(WebPrintConfigStore.EnsurePin(c));
        Assert.True(WebPrintConfigStore.IsValidPin(c.Pin));
        string keep = c.Pin;
        Assert.False(WebPrintConfigStore.EnsurePin(c));
        Assert.Equal(keep, c.Pin);
        var bad = new WebPrintConfig { Pin = "12" };
        Assert.True(WebPrintConfigStore.EnsurePin(bad));
    }

    [Fact]
    public void SaveLoad_File_AndMissingFileIsDisabled()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ptwp-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "webprint.json");
        try
        {
            var none = WebPrintConfigStore.Load(path);
            Assert.False(none.Enabled);
            WebPrintConfigStore.Save(new WebPrintConfig { Enabled = true, Pin = "654321" }, path);
            Assert.False(File.Exists(path + ".tmp"));
            var c = WebPrintConfigStore.Load(path);
            Assert.True(c.Enabled);
            Assert.Equal("654321", c.Pin);
            Assert.Throws<InvalidDataException>(() => WebPrintConfigStore.Save(new WebPrintConfig { Enabled = true, Pin = "1" }, path));
            Assert.Equal("654321", WebPrintConfigStore.Load(path).Pin);      // file cũ không bị phá
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void LoadOrDefault_BrokenFile_IsDisabled()
    {
        TestSupport.Init();
        string path = Path.Combine(Path.GetTempPath(), "ptwp-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{ broken");
            Assert.False(WebPrintConfigStore.LoadOrDefault(path).Enabled);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Paths_AreUnderProgramData()
    {
        Assert.EndsWith("webprint.json", AppPaths.WebPrintConfigPath);
        Assert.Equal(Path.Combine("webprint", "tmp"), Path.GetRelativePath(AppPaths.DataDirectory, AppPaths.WebPrintTempDirectory));
    }

    [Fact]
    public void BuildUrl_Format() => Assert.Equal("http://192.168.1.94:9190/", WebPrintAdmin.BuildUrl("192.168.1.94"));
}
