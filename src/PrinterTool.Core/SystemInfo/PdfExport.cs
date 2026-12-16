using System.Drawing;
using System.Drawing.Printing;

namespace PrinterTool.Core.SystemInfo;

/// <summary>Xuất PDF bằng PrintDocument → máy in "Microsoft Print to PDF" (PrintToFile). Không dùng thư viện PDF.</summary>
public static class PdfExport
{
    public const string PdfPrinterName = "Microsoft Print to PDF";

    public static bool IsPdfPrinterAvailable()
    {
        try
        {
            foreach (string p in PrinterSettings.InstalledPrinters)
                if (string.Equals(p, PdfPrinterName, StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch { /* spooler lỗi */ }
        return false;
    }

    /// <summary>Gom báo cáo thành các dòng đã định dạng: (chữ, kiểu) — kiểu 0 thường, 1 tiêu đề mục, 2 tiêu đề báo cáo.</summary>
    public static List<(string Text, int Kind)> BuildLines(SystemReport r)
    {
        var l = new List<(string, int)> { ($"CẤU HÌNH MÁY — {r.MachineName}", 2), ($"Ngày lập: {r.CreatedAt:dd/MM/yyyy HH:mm}", 0), ("", 0) };
        foreach (var s in r.Sections)
        {
            l.Add((s.Title, 1));
            foreach (var x in s.Rows) l.Add(($"{x.Key}\t{x.Value}", 0));
            l.Add(("", 0));
        }
        return l;
    }

    /// <summary>Ghi PDF vào <paramref name="path"/>. Ném InvalidOperationException (thông điệp tiếng Việt) nếu thiếu máy in PDF. Chạy được trên luồng nền.</summary>
    public static void Export(SystemReport report, string path)
    {
        if (!IsPdfPrinterAvailable())
            throw new InvalidOperationException("Máy này không có máy in \"Microsoft Print to PDF\" (Windows có thể đã tắt tính năng này). Hãy dùng \"Xuất Excel\" hoặc \"Sao chép\" thay thế.");
        var lines = BuildLines(report);
        int idx = 0;
        using var doc = new PrintDocument { DocumentName = report.DefaultFileName() };
        doc.PrinterSettings.PrinterName = PdfPrinterName;
        doc.PrinterSettings.PrintToFile = true;
        doc.PrinterSettings.PrintFileName = path;
        doc.DefaultPageSettings.Margins = new Margins(60, 60, 60, 60);
        using var fNormal = new Font("Segoe UI", 10F);
        using var fHead = new Font("Segoe UI", 11F, FontStyle.Bold);
        using var fTitle = new Font("Segoe UI", 15F, FontStyle.Bold);
        doc.PrintPage += (_, e) =>
        {
            var g = e.Graphics!;
            float x = e.MarginBounds.Left, y = e.MarginBounds.Top, bottom = e.MarginBounds.Bottom;
            float keyW = 190;
            while (idx < lines.Count)
            {
                var (text, kind) = lines[idx];
                var f = kind == 2 ? fTitle : kind == 1 ? fHead : fNormal;
                float h = f.GetHeight(g) + 3;
                if (kind == 0 && text.Contains('\t'))
                {
                    var parts = text.Split('\t', 2);
                    var valRect = new RectangleF(x + keyW, y, e.MarginBounds.Width - keyW, 1000);
                    float vh = Math.Max(h, g.MeasureString(parts[1], f, (int)valRect.Width).Height + 3);
                    if (y + vh > bottom && y > e.MarginBounds.Top) { e.HasMorePages = true; return; }
                    g.DrawString(parts[0], f, Brushes.DimGray, new RectangleF(x + 12, y, keyW - 12, vh));
                    g.DrawString(parts[1], f, Brushes.Black, new RectangleF(valRect.X, y, valRect.Width, vh));
                    y += vh;
                }
                else
                {
                    if (y + h > bottom && y > e.MarginBounds.Top) { e.HasMorePages = true; return; }
                    if (kind == 1) g.FillRectangle(Brushes.Gainsboro, x, y, e.MarginBounds.Width, h);
                    g.DrawString(text, f, Brushes.Black, x, y);
                    y += h;
                }
                idx++;
            }
            e.HasMorePages = false;
        };
        doc.Print();
    }
}
