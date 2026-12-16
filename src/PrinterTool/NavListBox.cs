using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PrinterTool;

/// <summary>Mục menu trái: tiêu đề nhóm (không chọn được) hoặc chức năng. ToString = tên → UI Automation đọc được tên.</summary>
public sealed class NavItem
{
    public string Text { get; }
    public NavEntry? Entry { get; }
    public bool IsHeader => Entry is null;
    public NavItem(string text, NavEntry? entry) { Text = text; Entry = entry; }
    public override string ToString() => Text;
}

/// <summary>Một dòng đăng ký menu: nhóm, tên, hàm tạo trang (gọi 1 lần rồi giữ), từ khoá tìm kiếm thêm.</summary>
public sealed record NavEntry(string Group, string Title, Func<Control> Factory, string Keywords = "");

/// <summary>ListBox tự vẽ: tiêu đề nhóm chữ nhỏ đậm xám, mục được chọn tô nền + vạch xanh; phím mũi tên bỏ qua tiêu đề.</summary>
public sealed class NavListBox : ListBox
{
    private static readonly Color Accent = Color.FromArgb(0, 120, 212);
    private bool _adjusting;
    private int _last = -1;

    public NavListBox()
    {
        DrawMode = DrawMode.OwnerDrawVariable;
        IntegralHeight = false;
        BorderStyle = BorderStyle.None;
        BackColor = Color.FromArgb(246, 247, 249);
        DoubleBuffered = true;
        AccessibleName = "Danh sách chức năng";
        AccessibleRole = AccessibleRole.List;
    }

    private int S(int px) => px * DeviceDpi / 96;

    /// <summary>Đổi danh sách mà KHÔNG phát SelectedIndexChanged; chọn lại <paramref name="keep"/> nếu còn.</summary>
    public void SetItems(IEnumerable<NavItem> items, NavEntry? keep)
    {
        _adjusting = true;
        try
        {
            BeginUpdate();
            Items.Clear();
            foreach (var i in items) Items.Add(i);
            int idx = keep is null ? -1 : Items.Cast<NavItem>().ToList().FindIndex(i => i.Entry == keep);
            SelectedIndex = idx;
            _last = idx;
            EndUpdate();
        }
        finally { _adjusting = false; }
    }

    public void SelectEntry(NavEntry e, bool raise)
    {
        int idx = Items.Cast<NavItem>().ToList().FindIndex(i => i.Entry == e);
        if (idx < 0) return;
        if (!raise) _adjusting = true;
        try { SelectedIndex = idx; _last = idx; } finally { _adjusting = false; }
    }

    public NavEntry? FirstEntry() => Items.Cast<NavItem>().FirstOrDefault(i => !i.IsHeader)?.Entry;

    protected override void OnMeasureItem(MeasureItemEventArgs e)
    {
        bool header = e.Index >= 0 && Items[e.Index] is NavItem { IsHeader: true };
        e.ItemHeight = header ? S(e.Index == 0 ? 30 : 36) : S(32);
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || Items[e.Index] is not NavItem it) return;
        var g = e.Graphics;
        using (var bg = new SolidBrush(BackColor)) g.FillRectangle(bg, e.Bounds);
        if (it.IsHeader)
        {
            using var f = new Font(Font.FontFamily, 7.5F, FontStyle.Bold);
            var r = new Rectangle(e.Bounds.X + S(14), e.Bounds.Y, e.Bounds.Width - S(14), e.Bounds.Height - S(4));
            TextRenderer.DrawText(g, it.Text, f, r, Color.FromArgb(120, 126, 136), TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            return;
        }
        bool sel = (e.State & DrawItemState.Selected) != 0;
        bool hot = !sel && e.Index == _hot;
        var row = new Rectangle(e.Bounds.X + S(6), e.Bounds.Y + S(1), e.Bounds.Width - S(12), e.Bounds.Height - S(2));
        if (sel || hot)
        {
            using var b = new SolidBrush(sel ? Color.FromArgb(222, 235, 249) : Color.FromArgb(234, 237, 241));
            g.FillRectangle(b, row);
        }
        if (sel) { using var ab = new SolidBrush(Accent); g.FillRectangle(ab, row.X, row.Y + S(5), S(3), row.Height - S(10)); }
        using var tf = new Font(Font, sel ? FontStyle.Bold : FontStyle.Regular);
        TextRenderer.DrawText(g, it.Text, tf, new Rectangle(row.X + S(14), row.Y, row.Width - S(16), row.Height),
            sel ? Color.FromArgb(20, 60, 120) : Color.FromArgb(40, 44, 52), TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
    }

    private int _hot = -1;
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int i = IndexFromPoint(e.Location);
        if (i != _hot) { int old = _hot; _hot = i; Redraw(old); Redraw(i); }
    }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); int old = _hot; _hot = -1; Redraw(old); }
    private void Redraw(int i) { if (i >= 0 && i < Items.Count) Invalidate(GetItemRectangle(i)); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        int i = IndexFromPoint(e.Location);
        if (i >= 0 && Items[i] is NavItem { IsHeader: true }) { Focus(); return; } // bấm tiêu đề nhóm: bỏ qua
        base.OnMouseDown(e);
    }

    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        if (_adjusting) { base.OnSelectedIndexChanged(e); return; }
        if (SelectedItem is NavItem { IsHeader: true })
        {
            int dir = SelectedIndex >= _last ? 1 : -1;
            int i = SelectedIndex + dir;
            while (i >= 0 && i < Items.Count && ((NavItem)Items[i]).IsHeader) i += dir;
            _adjusting = true;
            try { SelectedIndex = i >= 0 && i < Items.Count ? i : _last; } finally { _adjusting = false; }
        }
        _last = SelectedIndex;
        base.OnSelectedIndexChanged(e);
    }
}

internal static class NativeCue
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

    public static void Set(TextBox box, string text)
    {
        void Apply() { if (box.IsHandleCreated) SendMessage(box.Handle, 0x1501 /*EM_SETCUEBANNER*/, (IntPtr)1, text); }
        box.HandleCreated += (_, _) => Apply();
        Apply();
    }
}
