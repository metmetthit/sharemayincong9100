using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using PrinterTool.Core.Infrastructure;
using QRCoder;

namespace PrinterTool.Core.WebPrint;

/// <summary>Tạo mã QR (QRCoder, MIT) thành ma trận ô và Bitmap sắc nét (vẽ ô vuông tự làm, không nội suy).</summary>
public static class QrImage
{
    /// <summary>Ma trận ô tối (true) / sáng (false), chưa có viền trắng.</summary>
    public static bool[,] Modules(string text)
    {
        using var gen = new QRCodeGenerator();
        using QRCodeData data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var rows = data.ModuleMatrix;
        int total = rows.Count;
        // ModuleMatrix của QRCoder đã kèm viền trắng 4 ô: cắt về đúng khung biểu tượng
        // (3 finder pattern chạm 3 góc nên hộp bao các ô tối chính là khung thật).
        int min = total, max = -1;
        for (int y = 0; y < total; y++)
            for (int x = 0; x < total; x++)
                if (rows[y][x]) { min = Math.Min(min, Math.Min(x, y)); max = Math.Max(max, Math.Max(x, y)); }
        int n = max - min + 1;
        var m = new bool[n, n];
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++) m[y, x] = rows[y + min][x + min];
        return m;
    }

    /// <summary>Số ô mỗi cạnh kể cả viền trắng <paramref name="quiet"/> ô hai bên.</summary>
    public static int TotalModules(string text, int quiet = 4) => Modules(text).GetLength(0) + quiet * 2;

    /// <summary>Bitmap đen/trắng: mỗi ô vuông <paramref name="pixelsPerModule"/> điểm ảnh + viền trắng (chuẩn 4 ô).</summary>
    public static Bitmap Render(string text, int pixelsPerModule, int quiet = 4)
    {
        var m = Modules(text);
        int n = m.GetLength(0);
        int size = (n + quiet * 2) * pixelsPerModule;
        var bmp = new Bitmap(size, size, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.White);
        g.PixelOffsetMode = PixelOffsetMode.Half;
        using var black = new SolidBrush(Color.Black);
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
                if (m[y, x]) g.FillRectangle(black, (x + quiet) * pixelsPerModule, (y + quiet) * pixelsPerModule, pixelsPerModule, pixelsPerModule);
        return bmp;
    }
}

/// <summary>Phiếu hướng dẫn in từ điện thoại: tiêu đề, QR lớn, địa chỉ, PIN và 3 bước (D30).</summary>
public static class QrSheet
{
    public static readonly string[] Steps =
    {
        "Kết nối điện thoại cùng Wi-Fi với máy này.",
        "Mở camera và quét mã QR ở trên.",
        "Nhập mã PIN, chọn ảnh hoặc PDF rồi bấm In.",
    };

    /// <summary>Kích thước thiết kế (đơn vị 1/100 inch): rộng 700 × cao 1020.</summary>
    public const float DesignWidth = 700f, DesignHeight = 1020f;

    /// <summary>Vẽ vào <paramref name="area"/> (đơn vị 1/100 inch như khi in). Co giãn theo vùng in nhỏ nhất vừa; canh giữa ngang, sát trên.</summary>
    public static void Draw(Graphics g, RectangleF area, Bitmap qr, string url, string pin)
    {
        float s = Math.Min(area.Width / DesignWidth, area.Height / DesignHeight);
        if (s > 1.25f) s = 1.25f; // không phóng quá to trên giấy lớn
        if (s <= 0) return;
        float ox = area.X + (area.Width - DesignWidth * s) / 2f;
        float oy = area.Y + Math.Min(40f * s, Math.Max(0, area.Height - DesignHeight * s) / 2f);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near };
        var left = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Near };
        using var black = new SolidBrush(Color.Black);
        using var gray = new SolidBrush(Color.FromArgb(70, 70, 70));
        RectangleF R(float x, float y, float w, float h) => new(ox + x * s, oy + y * s, w * s, h * s);

        using (var f = new Font("Segoe UI", 34f * s, FontStyle.Bold, GraphicsUnit.Point))
            g.DrawString("In từ điện thoại", f, black, R(0, 0, DesignWidth, 70), center);
        using (var f = new Font("Segoe UI", 15f * s, FontStyle.Regular, GraphicsUnit.Point))
            g.DrawString("Không cần cài ứng dụng, không cần driver", f, gray, R(0, 72, DesignWidth, 36), center);

        float qrSize = 360f;
        var qrRect = R((DesignWidth - qrSize) / 2f, 120, qrSize, qrSize);
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(qr, qrRect.X, qrRect.Y, qrRect.Width, qrRect.Height);

        using (var f = new Font("Segoe UI", 13f * s, FontStyle.Regular, GraphicsUnit.Point))
            g.DrawString("Hoặc mở trình duyệt và gõ địa chỉ:", f, gray, R(0, 492, DesignWidth, 30), center);
        float urlPt = 22f * s;
        using (var fu = FitFont("Consolas", urlPt, FontStyle.Bold, g, url, DesignWidth * s))
            g.DrawString(url, fu, black, R(0, 524, DesignWidth, 44), center);

        using (var f = new Font("Segoe UI", 14f * s, FontStyle.Regular, GraphicsUnit.Point))
            g.DrawString("Mã PIN", f, gray, R(0, 586, DesignWidth, 30), center);
        using (var f = new Font("Consolas", 66f * s, FontStyle.Bold, GraphicsUnit.Point))
            g.DrawString(SpacedPin(pin), f, black, R(0, 612, DesignWidth, 110), center);

        using var fs = new Font("Segoe UI", 17f * s, FontStyle.Regular, GraphicsUnit.Point);
        float y = 760;
        for (int i = 0; i < Steps.Length; i++)
        {
            g.DrawString($"{i + 1}.  {Steps[i]}", fs, black, R(40, y, DesignWidth - 80, 60), left);
            y += 62;
        }
    }

    /// <summary>"123456" → "123 456" (dễ đọc, dễ gõ).</summary>
    public static string SpacedPin(string pin) => pin.Length == 6 ? pin[..3] + " " + pin[3..] : pin;

    /// <summary>Thu nhỏ cỡ chữ cho vừa bề rộng (URL dài).</summary>
    private static Font FitFont(string family, float pt, FontStyle style, Graphics g, string text, float maxWidth)
    {
        float size = pt;
        while (true)
        {
            var f = new Font(family, size, style, GraphicsUnit.Point);
            if (size <= 8f || g.MeasureString(text, f).Width <= maxWidth) return f;
            f.Dispose();
            size -= 1f;
        }
    }

    /// <summary>In một phiếu vào hàng đợi <paramref name="printerName"/> (khổ giấy mặc định). Ném khi máy in không có.</summary>
    public static void Print(string printerName, string url, string pin)
    {
        using var qr = QrImage.Render(url, 12);
        using var pd = new PrintDocument
        {
            DocumentName = "PrinterTool - Phiếu in từ điện thoại",
            PrintController = new StandardPrintController(),
            OriginAtMargins = false,
        };
        pd.PrinterSettings.PrinterName = printerName;
        if (!pd.PrinterSettings.IsValid) throw new InvalidPrinterException(pd.PrinterSettings);
        pd.PrintPage += (_, e) =>
        {
            var g = e.Graphics ?? throw new InvalidOperationException("Không có Graphics để in.");
            Draw(g, g.VisibleClipBounds, qr, url, pin);
            e.HasMorePages = false;
        };
        pd.Print();
        Logger.Instance.Info($"Đã in phiếu QR ra '{printerName}'.");
    }
}
