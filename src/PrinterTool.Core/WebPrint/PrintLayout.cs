namespace PrinterTool.Core.WebPrint;

/// <summary>Điểm/hình chữ nhật thuần (không phụ thuộc System.Drawing) để test được toán bố cục.</summary>
public readonly record struct LayoutRect(double X, double Y, double Width, double Height);
public readonly record struct LayoutPoint(double X, double Y);

/// <summary>Toán bố cục khi in ảnh/PDF: vừa khổ giấy giữ tỉ lệ, căn giữa, tự chọn ngang/dọc, xoay theo EXIF.</summary>
public static class PrintLayout
{
    /// <summary>Phóng/thu nội dung <paramref name="cw"/>×<paramref name="ch"/> vào vùng <paramref name="aw"/>×<paramref name="ah"/> giữ tỉ lệ, căn giữa. Cho phép phóng to (ảnh nhỏ in đầy trang).</summary>
    public static LayoutRect FitCentered(double cw, double ch, double aw, double ah)
    {
        if (cw <= 0 || ch <= 0 || aw <= 0 || ah <= 0) return new LayoutRect(0, 0, Math.Max(aw, 0), Math.Max(ah, 0));
        double scale = Math.Min(aw / cw, ah / ch);
        double w = cw * scale, h = ch * scale;
        return new LayoutRect((aw - w) / 2, (ah - h) / 2, w, h);
    }

    /// <summary>Hệ số phóng khi vừa vào giấy rộng <paramref name="pw"/> cao <paramref name="ph"/>.</summary>
    public static double FitScale(double cw, double ch, double pw, double ph) =>
        cw <= 0 || ch <= 0 || pw <= 0 || ph <= 0 ? 0 : Math.Min(pw / cw, ph / ch);

    /// <summary>
    /// Trang nên in NGANG không? Giấy cho theo hướng DỌC (<paramref name="pw"/> × <paramref name="ph"/>, đơn vị bất kỳ).
    /// Chọn ngang chỉ khi nội dung được phóng lớn hơn rõ rệt (&gt; 5 %) so với dọc → vuông vức/hoà giữ dọc.
    /// </summary>
    public static bool ChooseLandscape(double cw, double ch, double pw, double ph)
    {
        if (cw <= 0 || ch <= 0 || pw <= 0 || ph <= 0) return false;
        double portrait = FitScale(cw, ch, pw, ph);
        double landscape = FitScale(cw, ch, ph, pw);
        return landscape > portrait * 1.05;
    }

    /// <summary>Cách đưa ảnh nguồn về bitmap in: giữ nguyên / thu nhỏ một lần / phóng to một lần.</summary>
    public enum ResampleMode { Keep, Downscale, Upscale }

    /// <summary>
    /// Nguồn lớn hơn đích quá 15 % ở chiều nào → Downscale (đúng một lần, về đúng kích thước đích). Nguồn nhỏ hơn nửa đích ở CẢ hai chiều
    /// (ảnh độ phân giải thấp) → Upscale mượt một lần (như bản cũ). Còn lại giữ nguyên, để driver tự co giãn nhẹ (không tạo bitmap 600 dpi khổng lồ).
    /// </summary>
    public static ResampleMode ChooseResample(int srcW, int srcH, int targetW, int targetH, double downTolerance = 0.15)
    {
        if (srcW > targetW * (1 + downTolerance) || srcH > targetH * (1 + downTolerance)) return ResampleMode.Downscale;
        if (srcW * 2 < targetW && srcH * 2 < targetH) return ResampleMode.Upscale;
        return ResampleMode.Keep;
    }

    /// <summary>Hai kích thước điểm ảnh có "đủ giống" (lệch ≤ <paramref name="tolerance"/> mỗi chiều) để dùng bitmap dựng sẵn thay vì dựng lại.</summary>
    public static bool CloseEnough(int aw, int ah, int bw, int bh, double tolerance = 0.02) =>
        aw > 0 && ah > 0 && bw > 0 && bh > 0 &&
        Math.Abs(aw - bw) <= Math.Max(2, bw * tolerance) && Math.Abs(ah - bh) <= Math.Max(2, bh * tolerance);

    /// <summary>Kế hoạch dựng một trang (mọi kích thước tính bằng ĐIỂM ẢNH THIẾT BỊ trừ <see cref="PixelWidth"/>/<see cref="PixelHeight"/>):
    /// hướng giấy, vùng in được, hình chữ nhật vừa và kích thước bitmap sẽ dựng (đã hạ về tối đa 300 dpi).</summary>
    public readonly record struct PagePlan(bool Landscape, double AreaWidth, double AreaHeight, double FitWidth, double FitHeight, int PixelWidth, int PixelHeight);

    /// <summary>
    /// Kích thước bitmap cần dựng cho vùng vừa <paramref name="fitW"/>×<paramref name="fitH"/> (điểm ảnh thiết bị, độ phân giải
    /// <paramref name="devDpiX"/>/<paramref name="devDpiY"/>): hạ về tối đa <paramref name="dpiCap"/> (300 dpi) — máy in thấp hơn thì giữ đúng
    /// độ phân giải máy in — rồi giới hạn cạnh dài / tổng điểm ảnh (RAM). Độ phân giải máy in không rõ (≤ 0) coi như bằng trần.
    /// </summary>
    public static (int Width, int Height) TargetPixels(double fitW, double fitH, double devDpiX, double devDpiY,
        int dpiCap = 300, int maxLongSide = 4200, long maxPixels = 16_000_000)
    {
        if (fitW <= 0 || fitH <= 0) return (1, 1);
        double kx = devDpiX > 0 ? Math.Min(1.0, dpiCap / devDpiX) : 1.0;
        double ky = devDpiY > 0 ? Math.Min(1.0, dpiCap / devDpiY) : 1.0;
        double w = fitW * kx, h = fitH * ky;
        double k = 1, longSide = Math.Max(w, h);
        if (longSide > maxLongSide) k = Math.Min(k, maxLongSide / longSide);
        if (w * h * k * k > maxPixels) k = Math.Min(k, Math.Sqrt(maxPixels / (w * h)));
        return (Math.Max(1, (int)Math.Round(w * k)), Math.Max(1, (int)Math.Round(h * k)));
    }

    /// <summary>
    /// Tính trước cho trang nội dung tỉ lệ <paramref name="cw"/>×<paramref name="ch"/> (đơn vị bất kỳ) lên tờ giấy DỌC
    /// <paramref name="physW"/>×<paramref name="physH"/> với vùng in được dọc <paramref name="printW"/>×<paramref name="printH"/> (điểm ảnh thiết bị):
    /// chọn ngang/dọc (hoán đổi vùng in khi ngang), hình chữ nhật vừa giữ tỉ lệ, rồi kích thước bitmap đích.
    /// </summary>
    public static PagePlan PlanPage(double cw, double ch, double physW, double physH, double printW, double printH, double devDpiX, double devDpiY,
        int dpiCap = 300, int maxLongSide = 4200, long maxPixels = 16_000_000)
    {
        bool land = ChooseLandscape(cw, ch, physW, physH);
        double aw = land ? printH : printW, ah = land ? printW : printH;
        var fit = FitCentered(cw, ch, aw, ah);
        var (px, py) = TargetPixels(fit.Width, fit.Height, devDpiX, devDpiY, dpiCap, maxLongSide, maxPixels);
        return new PagePlan(land, aw, ah, fit.Width, fit.Height, px, py);
    }

    /// <summary>Kích thước điểm ảnh để render một trang PDF: theo dpi nhưng giới hạn cạnh dài và tổng số điểm ảnh (tránh tốn RAM).</summary>
    public static (int Width, int Height) PdfRenderSize(double destWidthHundredthsInch, double destHeightHundredthsInch,
        int dpi = 300, int maxLongSide = 4200, long maxPixels = 16_000_000)
    {
        if (destWidthHundredthsInch <= 0 || destHeightHundredthsInch <= 0) return (1, 1);
        double w = destWidthHundredthsInch / 100.0 * dpi;
        double h = destHeightHundredthsInch / 100.0 * dpi;
        double k = 1;
        double longSide = Math.Max(w, h);
        if (longSide > maxLongSide) k = Math.Min(k, maxLongSide / longSide);
        if (w * h * k * k > maxPixels) k = Math.Min(k, Math.Sqrt(maxPixels / (w * h)));
        return (Math.Max(1, (int)Math.Round(w * k)), Math.Max(1, (int)Math.Round(h * k)));
    }
}

/// <summary>EXIF Orientation (tag 0x0112) của JPEG và cách ánh xạ khi vẽ.</summary>
public static class ExifOrientation
{
    public const int Normal = 1;

    /// <summary>Đọc orientation 1..8 từ luồng JPEG; mọi lỗi/không có → 1. Chỉ đọc đoạn APP1 đầu file, không giải mã ảnh.</summary>
    public static int Read(Stream jpeg)
    {
        try
        {
            if (!jpeg.CanRead) return Normal;
            var two = new byte[2];
            if (ReadFully(jpeg, two, 2) != 2 || two[0] != 0xFF || two[1] != 0xD8) return Normal;
            for (int guard = 0; guard < 64; guard++)
            {
                int b;
                do { b = jpeg.ReadByte(); } while (b != -1 && b != 0xFF);
                if (b == -1) return Normal;
                int marker;
                do { marker = jpeg.ReadByte(); } while (marker == 0xFF);
                if (marker == -1 || marker == 0xDA || marker == 0xD9) return Normal; // hết metadata
                if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) continue;                // marker không có độ dài
                var lenBuf = new byte[2];
                if (ReadFully(jpeg, lenBuf, 2) != 2) return Normal;
                int len = lenBuf[0] << 8 | lenBuf[1];
                if (len < 2) return Normal;
                int payload = len - 2;
                if (marker == 0xE1 && payload >= 14)
                {
                    var seg = new byte[payload];
                    if (ReadFully(jpeg, seg, payload) != payload) return Normal;
                    int o = ParseApp1(seg);
                    if (o != 0) return o;
                }
                else
                {
                    var skip = new byte[Math.Min(payload, 4096)];
                    int left = payload;
                    while (left > 0)
                    {
                        int n = ReadFully(jpeg, skip, Math.Min(left, skip.Length));
                        if (n <= 0) return Normal;
                        left -= n;
                    }
                }
            }
            return Normal;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ObjectDisposedException) { return Normal; }
    }

    public static int Read(byte[] jpeg)
    {
        using var ms = new MemoryStream(jpeg, writable: false);
        return Read(ms);
    }

    private static int ReadFully(Stream s, byte[] buf, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = s.Read(buf, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>Phân tích đoạn APP1 "Exif\0\0" + TIFF; trả 1..8 hoặc 0 nếu không phải/không có tag.</summary>
    internal static int ParseApp1(byte[] seg)
    {
        if (seg.Length < 14) return 0;
        if (seg[0] != 'E' || seg[1] != 'x' || seg[2] != 'i' || seg[3] != 'f' || seg[4] != 0 || seg[5] != 0) return 0;
        int t = 6; // đầu TIFF
        bool le;
        if (seg[t] == 'I' && seg[t + 1] == 'I') le = true;
        else if (seg[t] == 'M' && seg[t + 1] == 'M') le = false;
        else return 0;
        int U16(int off) => off + 2 > seg.Length ? -1 : le ? seg[off] | seg[off + 1] << 8 : seg[off] << 8 | seg[off + 1];
        long U32(int off) => off + 4 > seg.Length ? -1 : le
            ? seg[off] | (long)seg[off + 1] << 8 | (long)seg[off + 2] << 16 | (long)seg[off + 3] << 24
            : (long)seg[off] << 24 | (long)seg[off + 1] << 16 | (long)seg[off + 2] << 8 | seg[off + 3];
        if (U16(t + 2) != 0x002A) return 0;
        long ifd = U32(t + 4);
        if (ifd < 8 || t + ifd + 2 > seg.Length) return 0;
        int pos = (int)(t + ifd);
        int count = U16(pos);
        if (count <= 0) return 0;
        for (int i = 0; i < count; i++)
        {
            int e = pos + 2 + i * 12;
            if (e + 12 > seg.Length) return 0;
            if (U16(e) != 0x0112) continue;
            int type = U16(e + 2);
            long n = U32(e + 4);
            if (type != 3 || n < 1) return 0;           // SHORT
            int v = U16(e + 8);                          // giá trị SHORT nằm ngay trong ô
            return v is >= 1 and <= 8 ? v : 0;
        }
        return 0;
    }

    /// <summary>Orientation 5..8 hoán đổi rộng/cao khi hiển thị.</summary>
    public static bool SwapsDimensions(int orientation) => orientation is >= 5 and <= 8;

    /// <summary>Kích thước SAU khi áp orientation.</summary>
    public static (int Width, int Height) DisplayedSize(int width, int height, int orientation) =>
        SwapsDimensions(orientation) ? (height, width) : (width, height);

    /// <summary>
    /// Ba đỉnh đích (trên-trái, trên-phải, dưới-trái của ẢNH GỐC) trong hình chữ nhật hiển thị <paramref name="d"/>,
    /// dùng cho Graphics.DrawImage(img, destPoints, srcRect, ...). Orientation ngoài 1..8 coi như 1.
    /// </summary>
    public static LayoutPoint[] Destination(int orientation, LayoutRect d)
    {
        double l = d.X, t = d.Y, r = d.X + d.Width, b = d.Y + d.Height;
        return orientation switch
        {
            2 => new[] { new LayoutPoint(r, t), new LayoutPoint(l, t), new LayoutPoint(r, b) },   // lật ngang
            3 => new[] { new LayoutPoint(r, b), new LayoutPoint(l, b), new LayoutPoint(r, t) },   // xoay 180°
            4 => new[] { new LayoutPoint(l, b), new LayoutPoint(r, b), new LayoutPoint(l, t) },   // lật dọc
            5 => new[] { new LayoutPoint(l, t), new LayoutPoint(l, b), new LayoutPoint(r, t) },   // chuyển vị
            6 => new[] { new LayoutPoint(r, t), new LayoutPoint(r, b), new LayoutPoint(l, t) },   // xoay 90° CW
            7 => new[] { new LayoutPoint(r, b), new LayoutPoint(r, t), new LayoutPoint(l, b) },   // chuyển vị ngược
            8 => new[] { new LayoutPoint(l, b), new LayoutPoint(l, t), new LayoutPoint(r, b) },   // xoay 90° CCW
            _ => new[] { new LayoutPoint(l, t), new LayoutPoint(r, t), new LayoutPoint(l, b) },
        };
    }
}
