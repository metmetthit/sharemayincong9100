using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Setup;

namespace PrinterTool;

/// <summary>Hộp thoại gỡ cài đặt (D24): phát hiện cái gì đang có, cho chọn, xác nhận, chạy từng bước và báo kết quả.</summary>
public sealed class UninstallForm : Form
{
    private readonly CheckBox _server = new() { AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold) };
    private readonly CheckBox _client = new() { AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold) };
    private readonly CheckBox _power = new() { AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold) };
    private readonly CheckBox _data = new() { AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold) };
    private readonly Label _serverInfo = new() { AutoSize = true, MaximumSize = new Size(640, 0), ForeColor = Color.DimGray };
    private readonly Label _clientInfo = new() { AutoSize = true, MaximumSize = new Size(640, 0), ForeColor = Color.DimGray };
    private readonly Label _powerInfo = new() { AutoSize = true, MaximumSize = new Size(640, 0), ForeColor = Color.DimGray };
    private readonly Label _dataInfo = new() { AutoSize = true, MaximumSize = new Size(640, 0), ForeColor = Color.DimGray };
    private readonly Button _go = new() { Text = "Gỡ", AutoSize = true, Enabled = false };
    private readonly Button _close = new() { Text = "Đóng", AutoSize = true };
    private readonly LogView _log = new() { Dock = DockStyle.Fill };
    private UninstallDetection? _det;
    private readonly CancellationTokenSource _cts = new();

    public UninstallForm()
    {
        Text = "Gỡ cài đặt PrinterTool";
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(720, 640);
        MinimumSize = new Size(640, 520);
        Font = new Font("Segoe UI", 9F);

        _server.Text = "Phần phát máy in (máy chủ)";
        _client.Text = "Máy in mạng đã thêm bằng 1-Click trên máy này (máy trạm)";
        _power.Text = "Trả nguồn điện về như cũ";
        _data.Text = "Xoá cấu hình và log";

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(10) };
        top.Controls.AddRange(new Control[]
        {
            _server, _serverInfo, new Label { Height = 6 },
            _client, _clientInfo, new Label { Height = 6 },
            _power, _powerInfo, new Label { Height = 6 },
            _data, _dataInfo, new Label { Height = 6 },
            new Label { Text = "Không đụng tới: driver máy in, máy in gốc, IP tĩnh, loại mạng.", AutoSize = true, ForeColor = Color.Gray },
        });
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
        buttons.Controls.AddRange(new Control[] { _close, _go });

        Controls.Add(_log);
        Controls.Add(buttons);
        Controls.Add(top);

        _close.Click += (_, _) => Close();
        _go.Click += async (_, _) => await RunAsync();
        FormClosing += (_, _) => _cts.Cancel();
        Load += async (_, _) => await DetectAsync();
    }

    private static string Short(IEnumerable<string> items, int max = 6)
    {
        var l = items.ToList();
        return string.Join("; ", l.Take(max)) + (l.Count > max ? $"; … (+{l.Count - max})" : "");
    }

    private async Task DetectAsync()
    {
        _go.Enabled = false;
        Logger.Instance.Info("Đang kiểm tra những gì đang có trên máy...");
        try { _det = await Uninstaller.DetectAsync(_cts.Token); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Instance.Error("Không kiểm tra được", ex);
            MessageBox.Show("Không kiểm tra được: " + ex.Message, "Gỡ cài đặt", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        catch (OperationCanceledException) { return; }
        var d = _det;
        const string none = "không có gì để gỡ";

        var srv = new List<string>();
        if (d.ServiceInstalled) srv.Add($"Service {Core.Server.ServerConstants.ServiceName}");
        if (d.FirewallRules.Count > 0) srv.Add($"{d.FirewallRules.Count} rule tường lửa");
        if (d.PassthroughQueues.Count > 0) srv.Add("hàng đợi: " + Short(d.PassthroughQueues));
        if (d.InstallDirExists) srv.Add(d.InstallDir);
        Setup(_server, _serverInfo, d.HasServer, string.Join("; ", srv), none);
        Setup(_client, _clientInfo, d.HasClient, Short(d.ClientPrinters.Select(p => $"{p.Name} ({p.Port})")), none);
        Setup(_power, _powerInfo, d.HasPower, "đã đổi: " + d.PowerItemsText, none);
        Setup(_data, _dataInfo, d.HasData, d.DataDir, none);

        var def = Uninstaller.DefaultOptions(d);
        _server.Checked = def.Server; _client.Checked = def.Client; _power.Checked = def.Power; _data.Checked = def.Data;
        _go.Enabled = d.HasServer || d.HasClient || d.HasPower || d.HasData;
        Logger.Instance.Info(_go.Enabled ? "Chọn mục cần gỡ rồi bấm 'Gỡ'." : "Không có gì để gỡ.");
    }

    private static void Setup(CheckBox cb, Label info, bool has, string detail, string none)
    {
        cb.Enabled = has;
        cb.Checked = false;
        info.Text = "    " + (has ? detail : none);
    }

    private UninstallOptions Current() => new(_server.Checked, _client.Checked, _power.Checked, _data.Checked);

    private async Task RunAsync()
    {
        if (_det is null) return;
        var opts = Uninstaller.Effective(Current(), _det);
        var plan = Uninstaller.DescribePlan(opts, _det);
        if (plan.Count == 0) { MessageBox.Show("Chưa chọn mục nào.", "Gỡ cài đặt", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        string warn = opts.Server ? "\n\nLƯU Ý: Máy trạm sẽ KHÔNG in được qua máy này nữa." : "";
        if (MessageBox.Show("Sẽ thực hiện:\n- " + string.Join("\n- ", plan) + warn + "\n\nKhông đụng tới driver, máy in gốc, IP tĩnh, loại mạng.\n\nTiếp tục gỡ?",
                "Xác nhận gỡ cài đặt", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        _go.Enabled = false; _close.Enabled = false;
        foreach (var c in new[] { _server, _client, _power, _data }) c.Enabled = false;
        List<StepResult> res;
        try { res = await Task.Run(() => Uninstaller.RunAsync(opts, _det, new SystemUninstallExecutor(), null, _cts.Token)); }
        catch (OperationCanceledException) { _close.Enabled = true; return; }
        _close.Enabled = true;
        int bad = res.Count(r => !r.Ok);
        string summary = string.Join("\n", res.Select(r => $"{(r.Ok ? "OK  " : "LỖI")} {r.Title}" + (r.Ok ? "" : $": {r.Message}")));
        string tail = opts.Data ? "\n\nBạn có thể đóng ứng dụng và xoá thư mục chứa ứng dụng." : "";
        Logger.Instance.Write(bad == 0 ? LogLevel.Info : LogLevel.Warn, $"Xong: {res.Count - bad}/{res.Count} bước OK.");
        MessageBox.Show(summary + tail, bad == 0 ? "Gỡ xong" : "Gỡ xong, có bước lỗi", MessageBoxButtons.OK, bad == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }
}
