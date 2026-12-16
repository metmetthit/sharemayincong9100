using System.Drawing.Drawing2D;

namespace PrinterTool.UI.Controls;

/// <summary>Đồng hồ cung tròn tự vẽ (double buffer, không nhấp nháy). Cung 270° mở phía dưới; màu đổi theo mức.</summary>
public sealed class GaugeControl : Control
{
    private double _value;
    private string _title = "", _center = "—", _sub = "";
    private bool _available = true;

    public GaugeControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        AccessibleRole = AccessibleRole.Text;
        TabStop = false;
    }

    public string Title { get => _title; set { if (_title == value) return; _title = value; UpdateAccessible(); Invalidate(); } }

    /// <summary>Cập nhật một lần: chỉ vẽ lại khi có thay đổi.</summary>
    public void SetValue(double percent, string centerText, string subText, bool available = true)
    {
        percent = double.IsNaN(percent) ? 0 : Math.Clamp(percent, 0, 100);
        if (Math.Abs(percent - _value) < 0.05 && centerText == _center && subText == _sub && available == _available) return;
        _value = percent; _center = centerText; _sub = subText; _available = available;
        UpdateAccessible();
        Invalidate();
    }

    private void UpdateAccessible()
    {
        AccessibleName = $"{_title}: {_center} {_sub}".Trim();
    }

    private int S(int px) => px * DeviceDpi / 96;

    private static Color LevelColor(double v) => v >= 90 ? Color.FromArgb(214, 69, 65) : v >= 75 ? Color.FromArgb(240, 150, 30) : Color.FromArgb(0, 120, 212);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor == Color.Transparent ? Color.White : BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int textH = S(40);
        int size = Math.Min(Width - S(16), Height - textH - S(4));
        if (size < S(30)) return;
        int pen = Math.Max(S(9), size / 11);
        var arc = new Rectangle((Width - size) / 2 + pen / 2, S(4) + pen / 2, size - pen, size - pen);
        using (var track = new Pen(Color.FromArgb(226, 229, 234), pen) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawArc(track, arc, 135, 270);
        if (_available && _value > 0.4)
        {
            using var val = new Pen(LevelColor(_value), pen) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawArc(val, arc, 135, (float)(270 * _value / 100.0));
        }
        using (var big = new Font(Font.FontFamily, Math.Max(11F, size / 6.2F * 72F / DeviceDpi), FontStyle.Bold))
            TextRenderer.DrawText(g, _available ? _center : "—", big, new Rectangle(0, arc.Y, Width, arc.Height), Color.FromArgb(30, 34, 42),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        using (var tf = new Font(Font, FontStyle.Bold))
            TextRenderer.DrawText(g, _title, tf, new Rectangle(0, S(4) + size, Width, S(20)), Color.FromArgb(40, 44, 52),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        using (var sf = new Font(Font.FontFamily, 8F))
            TextRenderer.DrawText(g, _sub, sf, new Rectangle(0, S(4) + size + S(18), Width, S(18)), Color.FromArgb(110, 116, 126),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
    }
}
