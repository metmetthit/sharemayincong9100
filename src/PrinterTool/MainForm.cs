using PrinterTool.AppLockUi;
using PrinterTool.Core.Diagnostics;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool;

public sealed class MainForm : Form
{
    private readonly DriverTab _driverTab = new();
    private readonly ServerTab _serverTab = new();
    private readonly ClientTab _clientTab = new();
    private readonly PhonePrintTab _phoneTab = new();
    private readonly TroubleshootTab _troubleTab = new();
    private readonly NetworkTab _networkTab = new();
    private readonly PowerTab _powerTab = new();

    // ------------------------------------------------------------------ menu trái (D33)
    // Đăng ký chức năng: thêm một dòng vào RegisterEntries(). Trang tạo 1 lần (khi mở lần đầu) rồi giữ nguyên.
    private readonly List<NavEntry> _entries = new();
    private readonly Dictionary<NavEntry, Control> _pages = new();
    private readonly NavListBox _nav = new() { Dock = DockStyle.Fill, TabStop = true };
    private readonly TextBox _search = new() { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, AccessibleName = "Tìm nhanh chức năng" };
    private readonly Panel _host = new() { Dock = DockStyle.Fill, Padding = new Padding(4) };
    private NavEntry? _current;

    private const string GroupPrinter = "MÁY IN", GroupPc = "MÁY TÍNH", GroupServer = "MÁY CHỦ";

    private void Register(string group, string title, Func<Control> factory, string keywords = "") =>
        _entries.Add(new NavEntry(group, title, factory, keywords));

    private void RegisterEntries()
    {
        Register(GroupPrinter, "Cài Driver", () => _driverTab, "driver may in cai dat usb");
        Register(GroupPrinter, "Máy chủ (phát IP)", () => _serverTab, "server may chu chia se in ip cong 9100");
        Register(GroupPrinter, "Máy trạm (1-Click)", () => _clientTab, "client may tram ket noi 1 click");
        Register(GroupPrinter, "In từ điện thoại", () => _phoneTab, "airprint mopria qr dien thoai phone");
        Register(GroupPrinter, "Sửa lỗi in", () => _troubleTab, "loi in hang doi spooler troubleshoot");
        Register(GroupPc, "Cấu hình máy", () => new SystemInfoTab(), "thong tin cpu ram gpu mainboard bios serial uuid o cung windows kich hoat");
        // Opus: thay bằng new PcDriverTab() / new CleanupTab() khi gộp nhánh.
        Register(GroupPc, "Driver máy tính", () => Placeholder("Driver máy tính"), "driver thieu loi thiet bi sao luu khoi phuc");
        Register(GroupPc, "Dọn dẹp", () => Placeholder("Dọn dẹp"), "don rac temp cache thung rac giai phong dung luong");
        Register(GroupServer, "Mạng", () => _networkTab, "network ip tinh public private lan");
        Register(GroupServer, "Nguồn điện", () => _powerTab, "dien sleep nguon power usb");
    }

    private static Control Placeholder(string title) => new Label
    {
        Text = title + Environment.NewLine + Environment.NewLine + "Đang phát triển…",
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.Gray, Font = new Font("Segoe UI", 12F),
        AccessibleName = title + " - đang phát triển",
    };

    public MainForm()
    {
        Text = $"PrinterTool {AppInfo.Current} - Công cụ máy in cho kỹ thuật viên" + (AppLockRuntime.IsDevBuild ? AppLockRuntime.DevTitleSuffix : "");
        Font = new Font("Segoe UI", 9F);
        MinimumSize = new Size(900, 600);
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1000, 700);

        RegisterEntries();

        int dpi = DeviceDpi;
        var left = new Panel { Dock = DockStyle.Left, Width = 210 * dpi / 96, BackColor = Color.FromArgb(246, 247, 249), Padding = new Padding(0) };
        var searchBox = new Panel { Dock = DockStyle.Top, Height = 44 * dpi / 96, Padding = new Padding(10 * dpi / 96, 10 * dpi / 96, 10 * dpi / 96, 8 * dpi / 96), BackColor = left.BackColor };
        searchBox.Controls.Add(_search);
        NativeCue.Set(_search, "Tìm nhanh chức năng…");
        var divider = new Panel { Dock = DockStyle.Right, Width = 1, BackColor = Color.FromArgb(218, 221, 226) };
        left.Controls.Add(_nav);
        left.Controls.Add(searchBox);
        left.Controls.Add(divider);

        Controls.Add(_host);
        Controls.Add(left);
        Controls.Add(BuildReportStrip());

        _search.TextChanged += (_, _) => ApplyFilter();
        _search.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.Handled = e.SuppressKeyPress = true;
                if (_nav.FirstEntry() is { } first) { _nav.SelectEntry(first, raise: true); }
            }
            else if (e.KeyCode == Keys.Down) { e.Handled = e.SuppressKeyPress = true; _nav.Focus(); }
            else if (e.KeyCode == Keys.Escape) { e.Handled = e.SuppressKeyPress = true; _search.Clear(); }
        };
        _nav.SelectedIndexChanged += (_, _) =>
        {
            if (_nav.SelectedItem is NavItem { Entry: { } en } && en != _current) ShowEntry(en);
        };

        ApplyFilter();
        var start = _entries[0]; // "Cài Driver" chọn sẵn khi mở app
        _nav.SelectEntry(start, raise: false);
        ShowEntry(start);
    }

    /// <summary>Mở trang theo tên (không phân biệt dấu/hoa thường), vd. ShowPage("Cấu hình máy"). Trả false nếu không có.</summary>
    public bool ShowPage(string name)
    {
        string n = NavSearch.Normalize(name);
        var e = _entries.FirstOrDefault(x => NavSearch.Normalize(x.Title) == n) ?? _entries.FirstOrDefault(x => NavSearch.Normalize(x.Title).Contains(n));
        if (e is null) return false;
        if (_search.Text.Length > 0) _search.Clear(); // ApplyFilter dựng lại danh sách đầy đủ
        _nav.SelectEntry(e, raise: false);
        ShowEntry(e);
        return true;
    }

    private void ApplyFilter()
    {
        string q = _search.Text;
        var items = new List<NavItem>();
        foreach (var g in _entries.GroupBy(x => x.Group))
        {
            var hit = g.Where(x => NavSearch.Matches(q, x.Title, x.Keywords)).ToList();
            if (hit.Count == 0) continue;
            items.Add(new NavItem(g.Key, null));
            items.AddRange(hit.Select(x => new NavItem(x.Title, x)));
        }
        _nav.SetItems(items, _current);
    }

    private void ShowEntry(NavEntry e)
    {
        if (!_pages.TryGetValue(e, out var page))
        {
            page = e.Factory();
            page.Dock = DockStyle.Fill;
            page.Visible = false;
            _host.Controls.Add(page);
            _pages[e] = page;
        }
        if (_current is not null && _current != e && _pages.TryGetValue(_current, out var old)) old.Visible = false;
        _current = e;
        page.Visible = true;
        page.BringToFront();
    }

    private Control BuildReportStrip()
    {
        var btn = new Button { Text = "Xuất báo cáo lỗi", AutoSize = true, Dock = DockStyle.Left, Padding = new Padding(8, 2, 8, 2) };
        var lbl = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Text = "Gặp lỗi? Bấm nút bên trái rồi gửi file báo cáo cho người hỗ trợ." };
        var strip = new Panel { Dock = DockStyle.Bottom, Height = 34, Padding = new Padding(4, 2, 4, 2) };
        strip.Controls.Add(lbl);
        var btnUn = new Button { Text = "Gỡ cài đặt…", AutoSize = true, Dock = DockStyle.Left, Padding = new Padding(8, 2, 8, 2) };
        btnUn.Click += (_, _) => { using var f = new UninstallForm(); f.ShowDialog(this); };
        strip.Controls.Add(btnUn);
        var btnLock = new Button { Text = "Khoá app", AutoSize = true, Dock = DockStyle.Left, Padding = new Padding(8, 2, 8, 2), Enabled = !AppLockRuntime.IsDevBuild };
        btnLock.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Khoá app và đóng? Lần sau mở lại phải nhập mật khẩu.", "PrinterTool", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            AppLockRuntime.Service.Lock();
            Logger.Instance.Info("Đã khoá app (nút Khoá app) — xoá trạng thái mở khoá.");
            Close();
        };
        strip.Controls.Add(btnLock);
        strip.Controls.Add(btn);
        btn.Click += async (_, _) =>
        {
            btn.Enabled = false;
            lbl.Text = "Đang thu thập thông tin (có thể mất vài chục giây)...";
            try
            {
                string path = await new ReportBuilder().BuildAsync();
                lbl.Text = $"Đã tạo file báo cáo: {path}. Gửi file này cho người hỗ trợ.";
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
                catch (Exception ex) { Logger.Instance.Warn("Không mở được Explorer: " + ex.Message); }
            }
            catch (Exception ex)
            {
                Logger.Instance.Error("Xuất báo cáo lỗi thất bại", ex);
                lbl.Text = "Không tạo được báo cáo: " + ex.Message;
            }
            finally { btn.Enabled = true; }
        };
        return strip;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _driverTab.Shutdown();
        _serverTab.Shutdown();
        _clientTab.Shutdown();
        _phoneTab.Shutdown();
        _troubleTab.Shutdown();
        _networkTab.Shutdown();
        _powerTab.Shutdown();
        foreach (var p in _pages.Values.OfType<OpTabBase>()) p.Shutdown();
        base.OnFormClosing(e);
    }
}
