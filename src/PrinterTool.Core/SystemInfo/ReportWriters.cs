using System.Text;
using System.Text.Json;
using ClosedXML.Excel;

namespace PrinterTool.Core.SystemInfo;

/// <summary>Xuất báo cáo: văn bản thuần (Sao chép / CLI), JSON, Excel. Không phụ thuộc WMI nên test được bằng dữ liệu giả.</summary>
public static class ReportWriters
{
    public static string ToText(SystemReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"CẤU HÌNH MÁY — {r.MachineName} — {r.CreatedAt:dd/MM/yyyy HH:mm}");
        foreach (var s in r.Sections)
        {
            sb.AppendLine();
            sb.AppendLine($"[{s.Title}]");
            int w = s.Rows.Count == 0 ? 0 : Math.Min(24, s.Rows.Max(x => x.Key.Length));
            foreach (var row in s.Rows) sb.AppendLine($"  {row.Key.PadRight(w)} : {row.Value}");
        }
        return sb.ToString();
    }

    public static string ToJson(SystemReport r)
    {
        var obj = new
        {
            machine = r.MachineName,
            createdAt = r.CreatedAt.ToString("s"),
            sections = r.Sections.Select(s => new
            {
                id = s.Id,
                title = s.Title,
                rows = s.Rows.Select(x => new { key = x.Key, value = x.Value }),
            }),
            disks = new { headers = r.Disks.Headers, rows = r.Disks.Rows },
            ram = new { headers = r.Ram.Headers, rows = r.Ram.Rows },
        };
        return JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    /// <summary>Sheet "Cấu hình" (Mục/Giá trị, nhóm theo mục), "Ổ đĩa", "RAM".</summary>
    public static void ToExcel(SystemReport r, string path)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Cấu hình");
        ws.Cell(1, 1).Value = "Mục";
        ws.Cell(1, 2).Value = "Giá trị";
        StyleHeader(ws.Range(1, 1, 1, 2));
        int row = 2;
        foreach (var s in r.Sections)
        {
            ws.Cell(row, 1).Value = s.Title;
            var g = ws.Range(row, 1, row, 2);
            g.Style.Font.Bold = true;
            g.Style.Fill.BackgroundColor = XLColor.FromArgb(0xE8, 0xEE, 0xF6);
            row++;
            foreach (var x in s.Rows)
            {
                ws.Cell(row, 1).Value = "    " + x.Key;
                ws.Cell(row, 2).Value = x.Value;   // luôn là chuỗi: không để Excel đổi serial/MAC thành số
                ws.Cell(row, 2).Style.NumberFormat.Format = "@";
                row++;
            }
        }
        ws.Column(1).Width = 34;
        ws.Column(2).Width = 80;
        ws.SheetView.FreezeRows(1);
        WriteTable(wb.Worksheets.Add("Ổ đĩa"), r.Disks);
        WriteTable(wb.Worksheets.Add("RAM"), r.Ram);
        wb.SaveAs(path);
    }

    private static void WriteTable(IXLWorksheet ws, SimpleTable t)
    {
        for (int c = 0; c < t.Headers.Count; c++) ws.Cell(1, c + 1).Value = t.Headers[c];
        if (t.Headers.Count > 0) StyleHeader(ws.Range(1, 1, 1, t.Headers.Count));
        for (int i = 0; i < t.Rows.Count; i++)
            for (int c = 0; c < t.Rows[i].Length; c++)
            {
                ws.Cell(i + 2, c + 1).Value = t.Rows[i][c];
                ws.Cell(i + 2, c + 1).Style.NumberFormat.Format = "@";
            }
        ws.Columns().AdjustToContents(1, Math.Max(1, t.Rows.Count + 1), 8, 60);
    }

    private static void StyleHeader(IXLRange r)
    {
        r.Style.Font.Bold = true;
        r.Style.Font.FontColor = XLColor.White;
        r.Style.Fill.BackgroundColor = XLColor.FromArgb(0x2B, 0x57, 0x9A);
    }
}
