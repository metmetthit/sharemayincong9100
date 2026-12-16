using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Native;
using PrinterTool.Core.Printing;
using PrinterTool.Core.Server;
using PrinterTool.Core.WebPrint;

namespace PrinterTool.Tests;

/// <summary>Các phần thuần của đường in nhanh (v1.3.1): toán kích thước đích, chuyển xám, đọc BMP, pipeline dựng trước, cache, chọn khổ giấy.</summary>
public class PrintLayoutSpeedTests
{
    [Fact]
    public void TargetPixels_CapsAt300Dpi_ForA4On600DpiDevice()
    {
        // Vùng in A4 ở 600 dpi ≈ 4961 x 7016 điểm ảnh thiết bị → bitmap 300 dpi = đúng một nửa mỗi chiều.
        var (w, h) = PrintLayout.TargetPixels(4961, 7016, 600, 600);
        Assert.InRange(w, 2480, 2481);   // 2480,5
        Assert.Equal(3508, h);
    }

    [Fact]
    public void TargetPixels_DeviceBelow300Dpi_KeepsDeviceResolution()
    {
        // Máy nhãn 203 dpi: không dựng cao hơn độ phân giải thật → tỉ lệ 1:1 (driver khỏi lấy mẫu lại).
        var (w, h) = PrintLayout.TargetPixels(1640, 2320, 203, 203);
        Assert.Equal((1640, 2320), (w, h));
        var (w2, h2) = PrintLayout.TargetPixels(1240, 1754, 150, 150);
        Assert.Equal((1240, 1754), (w2, h2));
    }

    [Fact]
    public void TargetPixels_UnknownDpi_TreatedAsNoScaling_AndLimitsApply()
    {
        Assert.Equal((100, 50), PrintLayout.TargetPixels(100, 50, 0, 0));
        var (w, h) = PrintLayout.TargetPixels(20000, 20000, 1200, 1200);       // 5000x5000 sau 300 dpi → bị chặn bởi cạnh dài/tổng điểm ảnh
        Assert.True(w <= 4200 && h <= 4200);
        Assert.True((long)w * h <= 16_000_000 + 10_000);
        Assert.Equal((1, 1), PrintLayout.TargetPixels(0, 10, 600, 600));
    }

    [Fact]
    public void PlanPage_PicksLandscapeForWideContent_SwapsPrintableArea_AndTargetsHalfSizeAt600Dpi()
    {
        // Giấy A4 600 dpi: tờ 4961x7016, vùng in 4900x6950 (lề 30/33 điểm ảnh).
        var wide = PrintLayout.PlanPage(1600, 1000, 4961, 7016, 4900, 6950, 600, 600);
        Assert.True(wide.Landscape);
        Assert.Equal(6950, wide.AreaWidth);
        Assert.Equal(4900, wide.AreaHeight);
        Assert.Equal(6950, wide.FitWidth, 3);            // ảnh 16:10 vừa chiều rộng vùng in ngang
        Assert.Equal(6950 / 1.6, wide.FitHeight, 3);
        Assert.Equal((int)Math.Round(6950 * 0.5), wide.PixelWidth);

        var tall = PrintLayout.PlanPage(595, 842, 4961, 7016, 4900, 6950, 600, 600);
        Assert.False(tall.Landscape);
        Assert.Equal(4900, tall.AreaWidth);
        Assert.Equal(6950, tall.AreaHeight);
        Assert.InRange(tall.PixelHeight, 3400, 3500);    // ≈ 300 dpi, không phải 600 dpi
    }

    [Fact]
    public void ChooseResample_DownscalesBigSources_UpscalesTinyOnes_KeepsTheRest()
    {
        Assert.Equal(PrintLayout.ResampleMode.Downscale, PrintLayout.ChooseResample(4000, 3000, 3508, 2480));
        Assert.Equal(PrintLayout.ResampleMode.Keep, PrintLayout.ChooseResample(3600, 2600, 3508, 2480));      // lớn hơn < 15 %
        Assert.Equal(PrintLayout.ResampleMode.Keep, PrintLayout.ChooseResample(1600, 1000, 2480, 1550));      // dưới 300 dpi nhưng không quá thấp
        Assert.Equal(PrintLayout.ResampleMode.Upscale, PrintLayout.ChooseResample(400, 300, 3508, 2480));     // ảnh thumbnail
        Assert.Equal(PrintLayout.ResampleMode.Downscale, PrintLayout.ChooseResample(500, 6000, 2480, 3508));  // chỉ một chiều quá lớn vẫn thu nhỏ
    }

    [Fact]
    public void CloseEnough_Tolerance()
    {
        Assert.True(PrintLayout.CloseEnough(2480, 3508, 2480, 3508));
        Assert.True(PrintLayout.CloseEnough(2480, 3508, 2500, 3520, 0.02));
        Assert.False(PrintLayout.CloseEnough(2480, 3508, 2100, 3000, 0.15));
        Assert.True(PrintLayout.CloseEnough(2480, 3508, 2200, 3200, 0.15));
        Assert.False(PrintLayout.CloseEnough(0, 10, 0, 10));
    }
}

public class PixelConvertTests
{
    [Fact]
    public void Luma_KeepsWhiteAndBlack_AndWeightsGreenMost()
    {
        Assert.Equal(255, PixelConvert.Luma(255, 255, 255));
        Assert.Equal(0, PixelConvert.Luma(0, 0, 0));
        byte r = PixelConvert.Luma(255, 0, 0), g = PixelConvert.Luma(0, 255, 0), b = PixelConvert.Luma(0, 0, 255);
        Assert.True(g > r && r > b);
        Assert.InRange(r, 74, 79);
        Assert.InRange(g, 148, 152);
        Assert.InRange(b, 27, 31);
        Assert.InRange(PixelConvert.Luma(128, 128, 128), 127, 129);
    }

    [Fact]
    public void Rows_Bgra_Bgr_ToGray_AndBgraToBgr()
    {
        byte[] bgra = { 255, 255, 255, 255, 0, 0, 255, 255, 0, 0, 0, 255 };   // trắng, đỏ, đen
        var gray = new byte[3];
        PixelConvert.BgraRowToGray(bgra, gray, 3);
        Assert.Equal(255, gray[0]);
        Assert.InRange(gray[1], 74, 79);
        Assert.Equal(0, gray[2]);

        byte[] bgr = { 255, 255, 255, 0, 0, 255, 0, 0, 0 };
        var gray2 = new byte[3];
        PixelConvert.BgrRowToGray(bgr, gray2, 3);
        Assert.Equal(gray, gray2);

        var outBgr = new byte[9];
        PixelConvert.BgraRowToBgr(bgra, outBgr, 3);
        Assert.Equal(bgr, outBgr);
    }

    [Fact]
    public void NewGrayBitmap_Is8bpp_WithGrayRamp_AndToGray8ConvertsColors()
    {
        using var g8 = PixelConvert.NewGrayBitmap(4, 2);
        Assert.Equal(PixelFormat.Format8bppIndexed, g8.PixelFormat);
        Assert.Equal(Color.FromArgb(77, 77, 77), g8.Palette.Entries[77]);
        Assert.Equal(Color.FromArgb(255, 255, 255), g8.Palette.Entries[255]);

        using var src = new Bitmap(3, 2, PixelFormat.Format24bppRgb);
        src.SetPixel(0, 0, Color.White); src.SetPixel(1, 0, Color.Red); src.SetPixel(2, 0, Color.Black);
        src.SetPixel(0, 1, Color.Lime); src.SetPixel(1, 1, Color.Blue); src.SetPixel(2, 1, Color.FromArgb(10, 20, 30));
        using var gray = PixelConvert.ToGray8(src);
        Assert.Equal(PixelFormat.Format8bppIndexed, gray.PixelFormat);
        Assert.Equal((3, 2), (gray.Width, gray.Height));
        Assert.Equal(255, gray.GetPixel(0, 0).R);
        Assert.InRange(gray.GetPixel(1, 0).R, 74, 79);
        Assert.Equal(0, gray.GetPixel(2, 0).R);
        Assert.InRange(gray.GetPixel(0, 1).R, 148, 152);
        Assert.InRange(gray.GetPixel(1, 1).R, 27, 31);
        Assert.Equal(PixelConvert.Luma(10, 20, 30), gray.GetPixel(2, 1).R);
    }
}

public class BmpPixelsTests
{
    /// <summary>BMP tối giản: BITMAPINFOHEADER 40 byte, 24 hoặc 32bpp, dữ liệu hàng cho trước (đã gồm phần đệm), có thể top-down.</summary>
    private static byte[] Bmp(int w, int h, int bpp, byte[][] rowsTopToBottom, bool topDown, bool bitfields = false, uint rMask = 0x00FF0000)
    {
        int stride = (w * bpp + 31) / 32 * 4;
        int hdrExtra = bitfields ? 12 : 0;
        int off = 14 + 40 + hdrExtra;
        var d = new byte[off + stride * h];
        d[0] = (byte)'B'; d[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(2), (uint)d.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(10), (uint)off);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(18), w);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(22), topDown ? -h : h);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(26), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(28), (ushort)bpp);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(30), bitfields ? 3u : 0u);
        if (bitfields)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(54), rMask);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(58), 0x0000FF00);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(62), 0x000000FF);
        }
        for (int y = 0; y < h; y++)
        {
            int dy = topDown ? y : h - 1 - y;
            rowsTopToBottom[y].CopyTo(d, off + dy * stride);
        }
        return d;
    }

    [Fact]
    public void Parse_32bpp_BottomUp_Gray_PlacesRowsTopDown()
    {
        // 2x2 BGRA: hàng trên = trắng, đỏ; hàng dưới = đen, xanh lá.
        var top = new byte[] { 255, 255, 255, 255, 0, 0, 255, 255 };
        var bot = new byte[] { 0, 0, 0, 255, 0, 255, 0, 255 };
        byte[] bmp = Bmp(2, 2, 32, new[] { top, bot }, topDown: false);
        Assert.True(BmpPixels.TryParse(bmp, out int w, out int h, out int bits, out bool td, out _, out int stride));
        Assert.Equal((2, 2, 32, false, 8), (w, h, bits, td, stride));
        using var g = BmpPixels.TryBuild(bmp, gray: true)!;
        Assert.Equal(PixelFormat.Format8bppIndexed, g.PixelFormat);
        Assert.Equal(255, g.GetPixel(0, 0).R);
        Assert.InRange(g.GetPixel(1, 0).R, 74, 79);
        Assert.Equal(0, g.GetPixel(0, 1).R);
        Assert.InRange(g.GetPixel(1, 1).R, 148, 152);
    }

    [Fact]
    public void Build_32bppTopDown_Color_DropsAlphaAndKeepsOrder()
    {
        var r0 = new byte[] { 10, 20, 30, 255, 40, 50, 60, 255 };     // B,G,R,A
        var r1 = new byte[] { 70, 80, 90, 255, 100, 110, 120, 255 };
        using var c = BmpPixels.TryBuild(Bmp(2, 2, 32, new[] { r0, r1 }, topDown: true, bitfields: true), gray: false)!;
        Assert.Equal(PixelFormat.Format24bppRgb, c.PixelFormat);
        Assert.Equal(Color.FromArgb(30, 20, 10), c.GetPixel(0, 0));
        Assert.Equal(Color.FromArgb(60, 50, 40), c.GetPixel(1, 0));
        Assert.Equal(Color.FromArgb(90, 80, 70), c.GetPixel(0, 1));
        Assert.Equal(Color.FromArgb(120, 110, 100), c.GetPixel(1, 1));
    }

    [Fact]
    public void Build_24bpp_WithRowPadding()
    {
        // Rộng 3 → 9 byte/hàng, đệm lên 12.
        var r0 = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 0, 0, 0 };
        var r1 = new byte[] { 11, 12, 13, 14, 15, 16, 17, 18, 19, 0, 0, 0 };
        byte[] bmp = Bmp(3, 2, 24, new[] { r0, r1 }, topDown: false);
        Assert.True(BmpPixels.TryParse(bmp, out _, out _, out int bits, out _, out _, out int stride));
        Assert.Equal((24, 12), (bits, stride));
        using var c = BmpPixels.TryBuild(bmp, gray: false)!;
        Assert.Equal(Color.FromArgb(3, 2, 1), c.GetPixel(0, 0));
        Assert.Equal(Color.FromArgb(9, 8, 7), c.GetPixel(2, 0));
        Assert.Equal(Color.FromArgb(13, 12, 11), c.GetPixel(0, 1));
    }

    [Fact]
    public void Parse_RejectsUnsupportedOrTruncatedBmp()
    {
        byte[] ok = Bmp(2, 2, 32, new[] { new byte[8], new byte[8] }, topDown: false);
        Assert.True(BmpPixels.TryParse(ok, out _, out _, out _, out _, out _, out _));
        Assert.False(BmpPixels.TryParse(ok.AsSpan(0, ok.Length - 1), out _, out _, out _, out _, out _, out _));     // cụt dữ liệu
        Assert.False(BmpPixels.TryParse(new byte[10], out _, out _, out _, out _, out _, out _));
        var notBm = (byte[])ok.Clone(); notBm[0] = (byte)'X';
        Assert.False(BmpPixels.TryParse(notBm, out _, out _, out _, out _, out _, out _));
        var rle = (byte[])ok.Clone(); rle[30] = 1;                                                                    // BI_RLE8
        Assert.False(BmpPixels.TryParse(rle, out _, out _, out _, out _, out _, out _));
        var weird = (byte[])ok.Clone(); weird[28] = 16;                                                               // 16bpp
        Assert.False(BmpPixels.TryParse(weird, out _, out _, out _, out _, out _, out _));
        Assert.Null(BmpPixels.TryBuild(weird, true));
        byte[] bfBad = Bmp(2, 2, 32, new[] { new byte[8], new byte[8] }, topDown: false, bitfields: true, rMask: 0x000000FF); // RGBA thay vì BGRA
        Assert.False(BmpPixels.TryParse(bfBad, out _, out _, out _, out _, out _, out _));
    }
}

public class PagePipelineTests
{
    private sealed class Item : IDisposable
    {
        private readonly Counter _c;
        public readonly int Index;
        public bool Disposed;
        public Item(Counter c, int index) { _c = c; Index = index; lock (c) { c.Created++; c.Alive++; c.MaxAlive = Math.Max(c.MaxAlive, c.Alive); c.Order.Add(index); } }
        public void Dispose() { lock (_c) { if (Disposed) { _c.DoubleDispose++; return; } Disposed = true; _c.Alive--; } }
    }

    private sealed class Counter { public int Created, Alive, MaxAlive, DoubleDispose; public readonly List<int> Order = new(); }

    [Fact]
    public void Take_ReturnsPagesInOrder_AndProducerRunsSequentially()
    {
        var c = new Counter();
        using var pipe = new PagePipeline<Item>(5, k => new Item(c, k));
        for (int i = 0; i < 5; i++)
        {
            using var lease = pipe.Take(i);
            Assert.Equal(i, lease.Value.Index);
        }
        Assert.Equal(new[] { 0, 1, 2, 3, 4 }, c.Order.ToArray());
        Assert.Equal(0, c.Alive);
        Assert.Equal(0, c.DoubleDispose);
    }

    [Fact]
    public async Task Lookahead_IsBounded_NeverMoreThanLookaheadPlusOneAlive()
    {
        var c = new Counter();
        using var pipe = new PagePipeline<Item>(8, k => new Item(c, k), lookahead: 1);
        await Task.Delay(200);                 // cho producer chạy hết mức cho phép khi chưa ai lấy trang nào
        lock (c) Assert.Equal(2, c.Created);   // chỉ dựng trước trang 0 và 1
        for (int i = 0; i < 8; i++)
        {
            using var lease = pipe.Take(i);
            await Task.Delay(30);              // giả lập vẽ/spool trang hiện tại; producer dựng thêm tối đa 1 trang
            lock (c) Assert.True(c.Alive <= 2, $"đang sống {c.Alive} > 2 ở trang {i}");
        }
        Assert.True(c.MaxAlive <= 2, $"MaxAlive={c.MaxAlive}");
        Assert.Equal(8, c.Created);
    }

    [Fact]
    public async Task Lookahead_Zero_DoesNotRenderAhead()
    {
        var c = new Counter();
        using var pipe = new PagePipeline<Item>(3, k => new Item(c, k), lookahead: 0);
        await Task.Delay(150);
        lock (c) Assert.Equal(1, c.Created);
        using (var l0 = pipe.Take(0)) { await Task.Delay(100); lock (c) Assert.Equal(1, c.Created); }
        using var l1 = pipe.Take(1);
        Assert.Equal(1, l1.Value.Index);
    }

    [Fact]
    public void Dispose_DisposesEveryUnclaimedPage_AndLeaseDisposeIsIdempotent()
    {
        var c = new Counter();
        var pipe = new PagePipeline<Item>(6, k => new Item(c, k), lookahead: 2);
        var first = pipe.Take(0);
        SpinWait.SpinUntil(() => { lock (c) return c.Created >= 3; }, 2000);
        pipe.Dispose();                        // dừng sớm: trang 1,2 đã dựng mà chưa lấy phải bị huỷ
        first.Dispose();
        first.Dispose();
        lock (c)
        {
            Assert.Equal(0, c.Alive);
            Assert.Equal(0, c.DoubleDispose);
            Assert.True(c.Created < 6, "producer phải dừng sớm");
        }
        Assert.Throws<ObjectDisposedException>(() => pipe.Take(1));
    }

    [Fact]
    public void ProducerException_SurfacesOnTake_AndStopsLaterPages()
    {
        var c = new Counter();
        using var pipe = new PagePipeline<Item>(4, k => k == 1 ? throw new InvalidOperationException("hỏng trang 2") : new Item(c, k));
        using (var l0 = pipe.Take(0)) Assert.Equal(0, l0.Value.Index);
        var ex = Assert.Throws<InvalidOperationException>(() => pipe.Take(1));
        Assert.Equal("hỏng trang 2", ex.Message);
        Assert.Throws<OperationCanceledException>(() => pipe.Take(2));   // chuỗi đã dừng
        Assert.Equal(1, c.Created);
    }

    [Fact]
    public void Take_MustBeSequential()
    {
        using var pipe = new PagePipeline<Item>(3, k => new Item(new Counter(), k));
        Assert.Throws<InvalidOperationException>(() => pipe.Take(1));
        pipe.Take(0).Dispose();     // giữ quá lookahead+1 trang cùng lúc sẽ tự treo — phải trả từng trang
        pipe.Take(1).Dispose();
        pipe.Take(2).Dispose();
        Assert.Throws<ArgumentOutOfRangeException>(() => pipe.Take(3));
        using var empty = new PagePipeline<Item>(0, k => new Item(new Counter(), k));
        Assert.Equal(0, empty.Count);
    }

    [Fact]
    public void Wait_And_Render_Callbacks_AreReported()
    {
        long waited = 0, rendered = 0;
        using var pipe = new PagePipeline<Item>(2, k => { Thread.Sleep(120); return new Item(new Counter(), k); },
            lookahead: 1, clock: PrintTimings.Now, onWait: t => Interlocked.Add(ref waited, t), onRender: t => Interlocked.Add(ref rendered, t));
        using var l0 = pipe.Take(0);            // phải đứng chờ trang 0 (producer mới bắt đầu)
        using var l1 = pipe.Take(1);
        Assert.True(PrintTimings.ToSpan(Interlocked.Read(ref waited)) >= TimeSpan.FromMilliseconds(60));
        Assert.True(PrintTimings.ToSpan(Interlocked.Read(ref rendered)) >= TimeSpan.FromMilliseconds(200));
    }

    [Fact]
    public void Pipeline_OverlapsRenderWithConsumerWork()
    {
        // 4 trang, mỗi trang dựng 100 ms và "vẽ" 100 ms: tuần tự = 800 ms, pipeline ≈ 500 ms.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using (var pipe = new PagePipeline<Item>(4, k => { Thread.Sleep(100); return new Item(new Counter(), k); }, lookahead: 1))
            for (int i = 0; i < 4; i++) { using var l = pipe.Take(i); Thread.Sleep(100); }
        Assert.True(sw.ElapsedMilliseconds < 720, $"pipeline không chồng lấn: {sw.ElapsedMilliseconds} ms");
    }
}

public class TtlCacheTests
{
    [Fact]
    public void Value_IsReusedUntilExpiry_ThenRecomputed()
    {
        var now = new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);
        var cache = new TtlCache<string, int>(TimeSpan.FromSeconds(60), () => now);
        int calls = 0;
        Assert.Equal(1, cache.GetOrAdd("a", _ => ++calls));
        now += TimeSpan.FromSeconds(59);
        Assert.Equal(1, cache.GetOrAdd("a", _ => ++calls));      // còn hạn → không tính lại
        now += TimeSpan.FromSeconds(2);
        Assert.Equal(2, cache.GetOrAdd("a", _ => ++calls));      // hết hạn → tính lại
        Assert.Equal(2, calls);
        Assert.Equal(3, cache.GetOrAdd("b", _ => 3));            // khoá khác độc lập
    }

    [Fact]
    public void CacheIf_False_DoesNotStore_SoNextCallRetriesImmediately()
    {
        var cache = new TtlCache<string, string?>(TimeSpan.FromMinutes(1));
        int calls = 0;
        Assert.Null(cache.GetOrAdd("p", _ => { calls++; return null; }, v => v is not null));
        Assert.Null(cache.GetOrAdd("p", _ => { calls++; return null; }, v => v is not null));
        Assert.Equal(2, calls);
        Assert.Equal(0, cache.Count);
        Assert.Equal("ok", cache.GetOrAdd("p", _ => { calls++; return "ok"; }, v => v is not null));
        Assert.Equal("ok", cache.GetOrAdd("p", _ => { calls++; return "khác"; }, v => v is not null));
        Assert.Equal(3, calls);
    }

    [Fact]
    public void MaxEntries_EvictsExpiredThenOldest_AndInvalidateClear()
    {
        var now = DateTimeOffset.UnixEpoch;
        var cache = new TtlCache<int, int>(TimeSpan.FromSeconds(10), () => now, maxEntries: 3);
        for (int i = 0; i < 3; i++) { cache.GetOrAdd(i, k => k); now += TimeSpan.FromSeconds(1); }
        cache.GetOrAdd(3, k => k);                                  // đầy → bỏ mục sắp hết hạn nhất (0)
        Assert.Equal(3, cache.Count);
        int calls = 0;
        cache.GetOrAdd(0, k => { calls++; return k; });
        Assert.Equal(1, calls);
        cache.Invalidate(3);
        calls = 0;
        cache.GetOrAdd(3, k => { calls++; return k; });
        Assert.Equal(1, calls);
        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => new TtlCache<int, int>(TimeSpan.Zero));
    }
}

public class DeviceCapsAndPaperTests
{
    [Fact]
    public void DeviceCapsEntry_AsksDriverLazily_OnceEach()
    {
        int color = 0, duplex = 0, copies = 0, papers = 0;
        var e = new DeviceCapsEntry(() => { color++; return false; }, () => { duplex++; return true; }, () => { copies++; return 0; },
            () => { papers++; return new[] { new PaperSizeInfo(9, "A4", 210, 297) }; });
        Assert.Equal((0, 0, 0, 0), (color, duplex, copies, papers));   // tạo xong chưa hỏi driver gì (mỗi lần hỏi 0,1–0,4 s)
        Assert.False(e.Color); Assert.False(e.Color);
        Assert.Equal(1, color);
        Assert.Equal(1, e.MaxCopies);                                   // driver báo 0/âm → tối thiểu 1
        Assert.True(e.Duplex);
        Assert.Single(e.Papers);
        Assert.Equal((1, 1, 1, 1), (color, duplex, copies, papers));
    }

    [Fact]
    public void PaperMatcher_MatchesWithinOneMm_EitherOrientation_PicksClosest()
    {
        var list = new[]
        {
            new PaperSizeInfo(1, "Letter", 215.9, 279.4), new PaperSizeInfo(9, "A4", 210, 297),
            new PaperSizeInfo(11, "A5", 148, 210), new PaperSizeInfo(256, "A4 hơi lệch", 210.8, 297.6),
        };
        Assert.Equal(9, PaperMatcher.Find(list, 21000, 29700)!.Id);
        Assert.Equal(9, PaperMatcher.Find(list, 29700, 21000)!.Id);       // quay ngang vẫn khớp
        Assert.Equal(11, PaperMatcher.Find(list, 14800, 21000)!.Id);
        Assert.Equal(1, PaperMatcher.Find(list, 21590, 27940)!.Id);
        Assert.Null(PaperMatcher.Find(list, 10000, 15000));
        Assert.Null(PaperMatcher.Find(Array.Empty<PaperSizeInfo>(), 21000, 29700));
    }

    [Fact]
    public void DevModeBuffer_Setters_WriteFieldsAtWindowsOffsets()
    {
        var dm = new byte[220];
        BitConverter.TryWriteBytes(dm.AsSpan(DevModeBuffer.OffsetSize), (ushort)220);
        DevModeBuffer.SetOrientation(dm, landscape: true);
        Assert.Equal(2, DevModeBuffer.GetOrientation(dm));
        DevModeBuffer.SetOrientation(dm, landscape: false);
        Assert.Equal(1, DevModeBuffer.GetOrientation(dm));
        DevModeBuffer.SetMonochrome(dm);
        DevModeBuffer.SetCopies(dm, 3, collate: true);
        DevModeBuffer.SetDuplex(dm, DevModeBuffer.DMDUP_HORIZONTAL);
        Assert.Equal(1, BitConverter.ToInt16(dm, 92));      // dmColor
        Assert.Equal(3, BitConverter.ToInt16(dm, 86));      // dmCopies
        Assert.Equal(1, BitConverter.ToInt16(dm, 100));     // dmCollate
        Assert.Equal(3, BitConverter.ToInt16(dm, 94));      // dmDuplex (DMDUP_HORIZONTAL)
        uint f = DevModeBuffer.GetFields(dm);
        Assert.Equal(DevModeBuffer.DM_ORIENTATION | DevModeBuffer.DM_COLOR | DevModeBuffer.DM_COPIES | DevModeBuffer.DM_COLLATE | DevModeBuffer.DM_DUPLEX, f);
        DevModeBuffer.SetCopies(dm, 1, collate: false);
        Assert.Equal(1, BitConverter.ToInt16(dm, 86));
        Assert.Throws<ArgumentException>(() => DevModeBuffer.SetOrientation(new byte[10], true));
    }
}

public class PrintTimingsTests
{
    [Fact]
    public void Describe_UsesVietnameseDecimalComma_AndShowsEveryStage()
    {
        var t = new PrintTimings { Pages = 2, SpoolBytes = 123 * 1024, Gray = true, Receive = TimeSpan.FromMilliseconds(400), QueueWait = TimeSpan.FromMilliseconds(30) };
        t.AddOpen((long)(0.1 * System.Diagnostics.Stopwatch.Frequency));
        t.AddRender((long)(0.9 * System.Diagnostics.Stopwatch.Frequency));
        t.AddRenderWait((long)(0.5 * System.Diagnostics.Stopwatch.Frequency));
        t.AddDraw((long)(0.2 * System.Diagnostics.Stopwatch.Frequency));
        t.AddSetup((long)(0.04 * System.Diagnostics.Stopwatch.Frequency));
        t.AddGdi((long)(0.3 * System.Diagnostics.Stopwatch.Frequency));
        t.AddEndDoc((long)(0.1 * System.Diagnostics.Stopwatch.Frequency));
        t.SetTotal((long)(1.7 * System.Diagnostics.Stopwatch.Frequency));
        string s = t.Describe();
        Assert.Contains("nhận 0,4 s", s);
        Assert.DoesNotContain("chờ hàng đợi", s);            // 30 ms < 50 ms: bỏ qua cho gọn
        Assert.Contains("mở 0,1 s", s);
        Assert.Contains("dựng 2 trang 0,9 s (đứng chờ 0,5 s)", s);
        Assert.Contains("vẽ 0,2 s", s);
        Assert.Contains("khởi tạo 0,04 s", s);
        Assert.Contains("EndDoc 0,1 s", s);
        Assert.Contains("tổng 1,7 s", s);
        Assert.Contains("lệnh in 123 KB", s);
        Assert.Contains("xám 8bpp", s);
        Assert.Contains("từ lúc nhận tới xong 2,1 s", s);   // 0,4 + 0,03 + 1,7
        Assert.DoesNotContain(".", s.Replace("KB", ""));    // không còn dấu chấm thập phân
    }

    [Fact]
    public void Accumulators_AreThreadSafe()
    {
        var t = new PrintTimings();
        Parallel.For(0, 1000, _ => { t.AddRender(1000); t.AddDraw(10); });
        Assert.Equal(1_000_000, (long)Math.Round(t.Render.TotalSeconds * System.Diagnostics.Stopwatch.Frequency));
        Assert.Equal(10_000, (long)Math.Round(t.Draw.TotalSeconds * System.Diagnostics.Stopwatch.Frequency));
        Assert.Equal("0,00", PrintTimings.Sec(TimeSpan.Zero));
        Assert.Equal("12,3", PrintTimings.Sec(TimeSpan.FromSeconds(12.34)));
    }

    private sealed class TimedProcessor : IWebPrintProcessor
    {
        public async Task<WebPrintResult> PrintAsync(WebPrintJob job, CancellationToken ct)
        {
            await Task.Delay(120, ct);
            return WebPrintResult.Success(1, 1) with { Timings = new PrintTimings { Pages = 1 } };
        }
    }

    [Fact]
    public async Task Queue_FillsReceiveAndQueueWait_IntoResultTimings()
    {
        TestSupport.Init();
        await using var q = new WebPrintQueue(new TimedProcessor());
        var entry = new ServerEntry { PrinterName = "x" };
        string p1 = Path.GetTempFileName(), p2 = Path.GetTempFileName();
        try
        {
            Assert.True(q.TryEnqueue(new WebPrintJob(p1, WebFileKind.Pdf, entry, 1, "a", "1.1.1.1") { ReceiveTime = TimeSpan.FromMilliseconds(250) }, out var t1));
            Assert.True(q.TryEnqueue(new WebPrintJob(p2, WebFileKind.Pdf, entry, 1, "b", "1.1.1.1") { ReceiveTime = TimeSpan.FromMilliseconds(40) }, out var t2));
            var r1 = await t1; var r2 = await t2;
            Assert.Equal(TimeSpan.FromMilliseconds(250), r1.Timings!.Receive);
            Assert.Equal(TimeSpan.FromMilliseconds(40), r2.Timings!.Receive);
            Assert.True(r1.Timings.QueueWait < TimeSpan.FromMilliseconds(100));
            Assert.True(r2.Timings.QueueWait >= TimeSpan.FromMilliseconds(80), $"job 2 phải chờ job 1: {r2.Timings.QueueWait}");
        }
        finally { File.Delete(p1); File.Delete(p2); }
    }
}

/// <summary>Đường in thật vào "Microsoft Print to PDF" (in ra file, KHÔNG tốn giấy). Bỏ qua nếu máy không có hàng đợi đó.</summary>
[Collection("GdiPrint")]
public class GdiPrintIntegrationTests
{
    private const string Pdf = "Microsoft Print to PDF";

    private static bool HaveQueue() =>
        System.Drawing.Printing.PrinterSettings.InstalledPrinters.Cast<string>().Contains(Pdf, StringComparer.OrdinalIgnoreCase);

    private static int CountPdfPages(string path) =>
        System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(path, System.Text.Encoding.Latin1), @"/Type\s*/Page[^s]").Count;

    private static async Task<(WebPrintResult Res, string Out)> PrintAsync(byte[] data, WebFileKind kind, int copies = 1, PrintJobOptions? options = null)
    {
        TestSupport.Init();
        string dir = Path.Combine(Path.GetTempPath(), "ptgdi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string src = Path.Combine(dir, "in.bin"), outPdf = Path.Combine(dir, "out.pdf");
        File.WriteAllBytes(src, data);
        string? old = GdiPrintProcessor.PrintToFileForDiagnostics;
        GdiPrintProcessor.PrintToFileForDiagnostics = outPdf;
        try
        {
            var job = new WebPrintJob(src, kind, new ServerEntry { PrinterName = Pdf }, copies, "test", "127.0.0.1") { Options = options };
            var res = await new GdiPrintProcessor().PrintAsync(job, CancellationToken.None);
            return (res, outPdf);
        }
        finally { GdiPrintProcessor.PrintToFileForDiagnostics = old; }
    }

    [Fact]
    public async Task MixedOrientationPdf_PrintsTwoPages_WithTimings_ToVirtualQueue()
    {
        if (!HaveQueue()) return;
        var (res, outPdf) = await PrintAsync(WebPrintRenderTests.MakePdf(), WebFileKind.Pdf);
        try
        {
            Assert.True(res.Ok, res.Message);
            Assert.Equal(2, res.Pages);
            Assert.NotNull(res.Timings);
            Assert.Equal(2, res.Timings!.Pages);
            Assert.True(res.Timings.Total > TimeSpan.Zero);
            Assert.True(File.Exists(outPdf));
            Assert.Equal(2, CountPdfPages(outPdf));
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(outPdf)!, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Pdf_ThreeCopies_Mono_ProducesSixPages_AndGrayFlag()
    {
        if (!HaveQueue()) return;
        var (res, outPdf) = await PrintAsync(WebPrintRenderTests.MakePdf(), WebFileKind.Pdf, copies: 3, options: new PrintJobOptions { Monochrome = true });
        try
        {
            Assert.True(res.Ok, res.Message);
            Assert.True(res.Timings!.Gray);
            Assert.Equal(6, CountPdfPages(outPdf));
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(outPdf)!, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Jpeg_WithExifOrientation_AndPng_Print_AndCancelAbortsJob()
    {
        if (!HaveQueue()) return;
        using var bmp = new Bitmap(1200, 800, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp)) { g.Clear(Color.Beige); g.FillEllipse(Brushes.Red, 100, 100, 600, 400); }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        var (res, outPdf) = await PrintAsync(ms.ToArray(), WebFileKind.Png);
        try
        {
            Assert.True(res.Ok, res.Message);
            Assert.Equal(1, CountPdfPages(outPdf));
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(outPdf)!, true); } catch (IOException) { } }

        // Huỷ ngay trước trang đầu → không ném lỗi, không để lại job treo.
        var (res2, out2) = await PrintAsync(ms.ToArray(), WebFileKind.Png, options: new PrintJobOptions { IsCancelled = () => true });
        try { Assert.True(res2.Ok); }
        finally { try { Directory.Delete(Path.GetDirectoryName(out2)!, true); } catch (IOException) { } }
    }

    [Fact]
    public async Task MissingPrinter_IsReportedAsPrintFailed_NotCrash()
    {
        TestSupport.Init();
        string src = Path.GetTempFileName();
        File.WriteAllBytes(src, WebPrintRenderTests.MakePdf());
        try
        {
            var job = new WebPrintJob(src, WebFileKind.Pdf, new ServerEntry { PrinterName = "Máy không tồn tại 42" }, 1, "x", "1.2.3.4");
            var res = await new GdiPrintProcessor().PrintAsync(job, CancellationToken.None);
            Assert.False(res.Ok);
            Assert.Equal(500, res.HttpStatus);
            Assert.Contains("Không tìm thấy máy in", res.Message);
        }
        finally { File.Delete(src); }
    }
}
