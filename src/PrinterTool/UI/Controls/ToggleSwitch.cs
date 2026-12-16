using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PrinterTool.UI.Controls;

/// <summary>Công tắc dạng viên thuốc (owner-drawn). <see cref="Toggled"/> chỉ phát khi NGƯỜI DÙNG gạt (click/Space), không phát khi gán <see cref="Checked"/> bằng code.</summary>
public sealed class ToggleSwitch : Control
{
    private bool _checked;
    public event EventHandler? Toggled;

    public ToggleSwitch()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                 ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.StandardClick, true);
        TabStop = true;
        Cursor = Cursors.Hand;
        Size = new Size(44, 22);
        AccessibleRole = AccessibleRole.CheckButton;
    }

    [DefaultValue(false)]
    public bool Checked
    {
        get => _checked;
        set { if (_checked == value) return; _checked = value; Invalidate(); }
    }

    protected override Size DefaultSize => new(44, 22);

    /// <summary>Kích thước theo DPI: 44x22 ở 96 dpi.</summary>
    public static Size ScaledSize(int dpi) => new(44 * dpi / 96, 22 * dpi / 96);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Size = ScaledSize(DeviceDpi);
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Size = ScaledSize(DeviceDpi);
    }

    /// <summary>Hành động của người dùng: đổi trạng thái và phát sự kiện.</summary>
    public void ToggleByUser()
    {
        if (!Enabled) return;
        _checked = !_checked;
        Invalidate();
        Toggled?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnClick(EventArgs e) { base.OnClick(e); Focus(); ToggleByUser(); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Space) { ToggleByUser(); e.Handled = true; }
    }
    protected override bool IsInputKey(Keys keyData) => keyData == Keys.Space || base.IsInputKey(keyData);
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Cursor = Enabled ? Cursors.Hand : Cursors.Default; Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override AccessibleObject CreateAccessibilityInstance() => new ToggleAccessible(this);

    private sealed class ToggleAccessible : ControlAccessibleObject
    {
        private readonly ToggleSwitch _o;
        public ToggleAccessible(ToggleSwitch o) : base(o) => _o = o;
        public override AccessibleRole Role => AccessibleRole.CheckButton;
        public override AccessibleStates State =>
            (_o.Checked ? AccessibleStates.Checked : AccessibleStates.None) | (_o.Enabled ? AccessibleStates.Focusable : AccessibleStates.Unavailable) |
            (_o.Focused ? AccessibleStates.Focused : AccessibleStates.None);
        public override string DefaultAction => "Toggle";
        public override void DoDefaultAction() => _o.ToggleByUser();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent?.BackColor ?? BackColor);
        int h = Height - 4, w = Width - 4;
        var track = new Rectangle(2, 2, w, h);
        Color trackColor = !Enabled ? Color.FromArgb(225, 225, 225) : _checked ? Color.FromArgb(46, 160, 67) : Color.FromArgb(150, 150, 150);
        Color knobColor = Enabled ? Color.White : Color.FromArgb(245, 245, 245);
        using (var path = new GraphicsPath())
        {
            path.AddArc(track.X, track.Y, h, h, 90, 180);
            path.AddArc(track.Right - h, track.Y, h, h, 270, 180);
            path.CloseFigure();
            using var b = new SolidBrush(trackColor);
            g.FillPath(b, path);
        }
        int pad = Math.Max(2, h / 8), d = h - 2 * pad;
        int x = _checked ? track.Right - pad - d : track.X + pad;
        using (var kb = new SolidBrush(knobColor)) g.FillEllipse(kb, x, track.Y + pad, d, d);
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(g, new Rectangle(0, 0, Width, Height));
    }
}
