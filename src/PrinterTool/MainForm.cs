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

    public MainForm()
    {
        Text = $"PrinterTool {AppInfo.Current} - Công cụ máy in cho kỹ thuật viên" + (AppLockRuntime.IsDevBuild ? AppLockRuntime.DevTitleSuffix : "");
        Font = new Font("Segoe UI", 9F);
        MinimumSize = new Size(900, 600);
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1000, 700);

        var tabs = new TabControl { Dock = DockStyle.Fill };

        var tabDriver = new TabPage("Cài Driver") { Padding = new Padding(4) };
        _driverTab.Dock = DockStyle.Fill;
        tabDriver.Controls.Add(_driverTab);

        tabs.TabPages.Add(tabDriver);
        tabs.TabPages.Add(CreateTab("Máy chủ (phát IP)", _serverTab));
        tabs.TabPages.Add(CreateTab("Máy trạm (1-Click)", _clientTab));
        tabs.TabPages.Add(CreateTab("In từ điện thoại", _phoneTab));
        tabs.TabPages.Add(CreateTab("Sửa lỗi in", _troubleTab));
        tabs.TabPages.Add(CreateTab("Mạng", _networkTab));
        tabs.TabPages.Add(CreateTab("Nguồn điện", _powerTab));
        Controls.Add(tabs);
        Controls.Add(BuildReportStrip());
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

    private static TabPage CreateTab(string title, Control content)
    {
        var page = new TabPage(title) { Padding = new Padding(4) };
        content.Dock = DockStyle.Fill;
        page.Controls.Add(content);
        return page;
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
        base.OnFormClosing(e);
    }
}
