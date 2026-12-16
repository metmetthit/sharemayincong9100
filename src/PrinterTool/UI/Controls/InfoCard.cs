using PrinterTool.Core.SystemInfo;

namespace PrinterTool.UI.Controls;

/// <summary>Thẻ thông tin tự vẽ: tiêu đề + lưới 2 cột (Mục/Giá trị, tự xuống dòng). Chiều cao tính theo bề rộng → xếp cột không cần cuộn ngang.</summary>
public sealed class InfoCard : Control
{
    private const TextFormatFlags Flags = TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
    private List<InfoRow> _rows = new();
    private string _title;
    private bool _loading = true;
    private (int Width, int Dpi, int Total, List<(int Y, int H)> Rows, List<string> Values)? _layout;

    public InfoCard(string title)
    {
        _title = title;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        AccessibleRole = AccessibleRole.Grouping;
        AccessibleName = title;
        TabStop = false;
    }

    public string CardTitle => _title;

    public void SetLoading()
    {
        _loading = true; _rows = new(); _layout = null; AccessibleDescription = "Đang đọc…"; Invalidate();
    }

    public void SetRows(IEnumerable<InfoRow> rows)
    {
        _loading = false; _rows = rows.ToList(); _layout = null;
        AccessibleDescription = string.Join("; ", _rows.Select(r => $"{r.Key}: {r.Value}"));
        Invalidate();
    }

    private int S(int px) => px * DeviceDpi / 96;
    private int Pad => S(12);
    private int TitleH => S(30);
    private int KeyW(int w) => Math.Max(S(96), (int)((w - 2 * Pad) * 0.34));

    /// <summary>Từ dài không có khoảng trắng (UUID, serial) không tự xuống dòng → cắt tay theo bề rộng để không bị mất chữ.</summary>
    private string WrapLong(string text, int maxW)
    {
        var parts = text.Split(' ');
        for (int i = 0; i < parts.Length; i++)
        {
            string w = parts[i];
            if (w.Length < 8 || TextRenderer.MeasureText(w, Font, new Size(int.MaxValue, int.MaxValue), Flags).Width <= maxW) continue;
            var sb = new System.Text.StringBuilder();
            int start = 0;
            while (start < w.Length)
            {
                int len = 1;
                while (start + len < w.Length && TextRenderer.MeasureText(w.Substring(start, len + 1), Font, new Size(int.MaxValue, int.MaxValue), Flags).Width <= maxW) len++;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(w, start, len);
                start += len;
            }
            parts[i] = sb.ToString();
        }
        return string.Join(' ', parts);
    }

    private (int Total, List<(int Y, int H)> Rows, List<string> Values) Measure(int width)
    {
        if (_layout is { } l && l.Width == width && l.Dpi == DeviceDpi) return (l.Total, l.Rows, l.Values);
        var rows = new List<(int, int)>();
        var values = new List<string>();
        int y = TitleH;
        int kw = KeyW(width), vw = width - 2 * Pad - kw - S(8);
        if (_loading || _rows.Count == 0) { y += S(24); }
        else
            foreach (var r in _rows)
            {
                int hk = TextRenderer.MeasureText(r.Key, Font, new Size(kw, int.MaxValue), Flags).Height;
                string wv = WrapLong(r.Value, Math.Max(vw, S(40)));
                values.Add(wv);
                int hv = TextRenderer.MeasureText(wv, Font, new Size(Math.Max(vw, S(40)), int.MaxValue), Flags).Height;
                int h = Math.Max(hk, hv) + S(4);
                rows.Add((y, h));
                y += h;
            }
        y += S(10);
        _layout = (width, DeviceDpi, y, rows, values);
        return (y, rows, values);
    }

    public int MeasureHeight(int width) => Measure(width).Total;

    protected override void OnFontChanged(EventArgs e) { _layout = null; base.OnFontChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Color.White);
        using (var border = new Pen(Color.FromArgb(222, 225, 230))) g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
        using (var accent = new SolidBrush(Color.FromArgb(0, 120, 212))) g.FillRectangle(accent, 0, 0, S(3), TitleH);
        using (var tf = new Font(Font.FontFamily, 10F, FontStyle.Bold))
            TextRenderer.DrawText(g, _title, tf, new Rectangle(Pad, 0, Width - 2 * Pad, TitleH), Color.FromArgb(30, 34, 42), TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        using (var sep = new Pen(Color.FromArgb(235, 237, 240))) g.DrawLine(sep, Pad, TitleH - 1, Width - Pad, TitleH - 1);
        var (_, rows, values) = Measure(Width);
        if (_loading || _rows.Count == 0)
        {
            using var it = new Font(Font, FontStyle.Italic);
            TextRenderer.DrawText(g, _loading ? "Đang đọc…" : "Không có dữ liệu", it, new Rectangle(Pad, TitleH + S(4), Width - 2 * Pad, S(20)), Color.Gray, Flags);
            return;
        }
        int kw = KeyW(Width), vw = Width - 2 * Pad - kw - S(8);
        for (int i = 0; i < _rows.Count; i++)
        {
            var (y, h) = rows[i];
            TextRenderer.DrawText(g, _rows[i].Key, Font, new Rectangle(Pad, y + S(2), kw, h), Color.FromArgb(112, 118, 128), Flags);
            bool bad = _rows[i].Value == SysText.Unreadable;
            TextRenderer.DrawText(g, values[i], Font, new Rectangle(Pad + kw + S(8), y + S(2), Math.Max(vw, S(40)), h), bad ? Color.FromArgb(170, 120, 40) : Color.FromArgb(30, 34, 42), Flags);
        }
    }
}
