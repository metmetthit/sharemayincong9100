using System.Drawing;
using System.Text;
using PrinterTool.Core.Diagnostics;
using PrinterTool.Core.Server;
using PrinterTool.Core.WebPrint;

namespace PrinterTool.Tests;

public class WebPrintRenderTests
{
    /// <summary>PDF tối giản 2 trang (A5 ngang + A4 dọc), tạo bằng tay — không cần thư viện.</summary>
    internal static byte[] MakePdf()
    {
        var sb = new StringBuilder("%PDF-1.4\n");
        var offs = new List<int>();
        void Obj(string body) { offs.Add(sb.Length); sb.Append($"{offs.Count} 0 obj\n{body}\nendobj\n"); }
        Obj("<< /Type /Catalog /Pages 2 0 R >>");
        Obj("<< /Type /Pages /Kids [3 0 R 5 0 R] /Count 2 >>");
        Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 420] /Contents 4 0 R /Resources << /Font << /F1 7 0 R >> >> >>");
        string c1 = "BT /F1 48 Tf 50 200 Td (Hello PDF page 1) Tj ET 0 0 1 rg 20 20 200 50 re f";
        Obj($"<< /Length {c1.Length} >>\nstream\n{c1}\nendstream");
        Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 6 0 R /Resources << /Font << /F1 7 0 R >> >> >>");
        string c2 = "BT /F1 36 Tf 50 700 Td (Page two portrait) Tj ET 1 0 0 rg 50 50 300 300 re f";
        Obj($"<< /Length {c2.Length} >>\nstream\n{c2}\nendstream");
        Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        int xref = sb.Length;
        sb.Append($"xref\n0 {offs.Count + 1}\n0000000000 65535 f \n");
        foreach (int o in offs) sb.Append($"{o:D10} 00000 n \n");
        sb.Append($"trailer\n<< /Size {offs.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    [Fact]
    public void Pdf_Windows_Data_Pdf_RendersPagesToGdiBitmaps()
    {
        string path = Path.Combine(Path.GetTempPath(), "ptwp-" + Guid.NewGuid().ToString("N") + ".pdf");
        File.WriteAllBytes(path, MakePdf());
        try
        {
            Assert.Equal(WebFileKind.Pdf, FileSniffer.Detect(File.ReadAllBytes(path)));
            using var pdf = PdfDocumentSource.Open(path);
            Assert.Equal(2, pdf.PageCount);
            var (w0, h0) = pdf.PageSize(0);
            var (w1, h1) = pdf.PageSize(1);
            Assert.True(w0 > h0, "trang 1 ngang");
            Assert.True(h1 > w1, "trang 2 dọc");
            var (pw, ph) = PrintLayout.PdfRenderSize(w1 * 100 / 96, h1 * 100 / 96);
            using var bmp = pdf.Render(1, pw, ph);
            Assert.Equal(pw, bmp.Width);
            Assert.Equal(ph, bmp.Height);
            bool anyInk = false;
            for (int y = 0; y < bmp.Height && !anyInk; y += 37)
                for (int x = 0; x < bmp.Width; x += 37)
                    if (bmp.GetPixel(x, y).ToArgb() != Color.White.ToArgb()) { anyInk = true; break; }
            Assert.True(anyInk, "trang render ra phải có nội dung");
            Assert.Equal(Color.White.ToArgb(), bmp.GetPixel(2, 2).ToArgb()); // nền trắng, không trong suốt
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Pdf_Garbage_ThrowsPdfOpenException()
    {
        string path = Path.Combine(Path.GetTempPath(), "ptwp-" + Guid.NewGuid().ToString("N") + ".pdf");
        File.WriteAllText(path, "%PDF-1.4\nđây không phải PDF thật");
        try { Assert.Throws<PdfOpenException>(() => PdfDocumentSource.Open(path)); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Qr_Modules_AreSquare_AndRenderScalesWithPpm()
    {
        const string url = "http://192.168.1.94:9190/";
        var m = QrImage.Modules(url);
        Assert.Equal(m.GetLength(0), m.GetLength(1));
        Assert.Equal(25, m.GetLength(0));   // phiên bản 2, không kèm viền
        Assert.True(m[0, 0] && m[0, 6] && m[6, 0], "finder pattern góc trái trên");
        using var a = QrImage.Render(url, 4);
        using var b = QrImage.Render(url, 8);
        Assert.Equal(QrImage.TotalModules(url) * 4, a.Width);
        Assert.Equal(a.Width, a.Height);
        Assert.Equal(a.Width * 2, b.Width);
        Assert.Equal(Color.White.ToArgb(), a.GetPixel(0, 0).ToArgb());   // vùng yên tĩnh trắng
        Assert.Equal(Color.Black.ToArgb(), a.GetPixel(4 * 4 + 1, 4 * 4 + 1).ToArgb());
    }

    [Fact]
    public void QrSheet_Draw_FillsBitmap_WithoutThrowing_AndSpacesPin()
    {
        Assert.Equal("123 456", QrSheet.SpacedPin("123456"));
        Assert.Equal(3, QrSheet.Steps.Length);
        Assert.Contains("Wi-Fi", QrSheet.Steps[0]);
        using var qr = QrImage.Render("http://192.168.1.94:9190/", 6);
        using var bmp = new Bitmap(700, 1020);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            QrSheet.Draw(g, new RectangleF(0, 0, 700, 1020), qr, "http://192.168.1.94:9190/", "123456");
        }
        int ink = 0;
        for (int y = 0; y < bmp.Height; y += 5)
            for (int x = 0; x < bmp.Width; x += 5)
                if (bmp.GetPixel(x, y).GetBrightness() < 0.5f) ink++;
        Assert.True(ink > 500, "phiếu phải có chữ và QR");
    }

    [Fact]
    public void ReportDescribe_ShowsState_NeverThePin()
    {
        var on = new WebPrintConfig { Enabled = true, Pin = "987654" };
        string text = StandardCollectors.WebPrintDescribe("TCP 0.0.0.0:9190 PID 4 PrinterToolRawServer\nTCP 0.0.0.0:9100 PID 4 x", on);
        Assert.Contains("BẬT", text);
        Assert.Contains("đang lắng nghe", text);
        Assert.DoesNotContain("987654", text);
        string off = StandardCollectors.WebPrintDescribe("TCP 0.0.0.0:9100 PID 4 x", new WebPrintConfig { Enabled = false, Pin = "987654" });
        Assert.Contains("TẮT", off);
        Assert.Contains("KHÔNG lắng nghe", off);
        Assert.DoesNotContain("987654", off);
        Assert.Contains("KHÔNG lắng nghe", StandardCollectors.WebPrintDescribe("TCP 0.0.0.0:91900 PID 4 x", on));
    }

    [Fact]
    public void Firewall_WebPrintRule_IsTcp9190_PrivateDomain()
    {
        Assert.Equal("PrinterTool WEBPRINT 9190", Firewall.WebPrintRuleName);
        string args = Firewall.BuildAddArgs(Firewall.WebPrintRuleName, "TCP", ServerConstants.WebPrintPort);
        Assert.Contains("protocol=TCP", args);
        Assert.Contains("localport=9190", args);
        Assert.Contains("dir=in", args);
        Assert.DoesNotContain("public", args, StringComparison.OrdinalIgnoreCase);
    }
}
