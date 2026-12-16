using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Network;

namespace PrinterTool;

/// <summary>Nhóm "IP máy chủ": xem IP hiện tại, gợi ý IP trống, đặt IP tĩnh, trả về DHCP (D18).</summary>
public sealed class StaticIpPanel : GroupBox
{
    private readonly Func<string, Func<CancellationToken, Task>, Task<bool>> _run;
    private readonly Label _lblAdapter = new() { AutoSize = true };
    private readonly Label _lblMode = new() { AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold) };
    private readonly TextBox _txtIp = new() { Width = 110 };
    private readonly TextBox _txtMask = new() { Width = 110 };
    private readonly TextBox _txtGw = new() { Width = 110 };
    private readonly TextBox _txtDns1 = new() { Width = 110 };
    private readonly TextBox _txtDns2 = new() { Width = 110 };
    private readonly Button _btnSuggest = new() { Text = "Gợi ý IP trống", AutoSize = true };
    private readonly Button _btnStatic = new() { Text = "Đặt IP tĩnh", AutoSize = true };
    private readonly Button _btnDhcp = new() { Text = "Trả về DHCP", AutoSize = true };
    private AdapterInfo? _adapter;

    public StaticIpPanel(Func<string, Func<CancellationToken, Task>, Task<bool>> runExclusive)
    {
        _run = runExclusive;
        Text = "IP máy chủ";
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Dock = DockStyle.Top;

        var fields = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Dock = DockStyle.Top };
        void Add(string label, Control c) { fields.Controls.Add(new Label { Text = label, AutoSize = true, Padding = new Padding(8, 6, 0, 0) }); fields.Controls.Add(c); }
        Add("IP:", _txtIp); Add("Mask:", _txtMask); Add("Gateway:", _txtGw); Add("DNS 1:", _txtDns1); Add("DNS 2:", _txtDns2);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top };
        buttons.Controls.AddRange(new Control[] { _btnSuggest, _btnStatic, _btnDhcp });
        var head = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        head.Controls.AddRange(new Control[] { _lblAdapter, _lblMode });

        Controls.Add(buttons);
        Controls.Add(fields);
        Controls.Add(head);

        _btnSuggest.Click += async (_, _) => await SuggestAsync();
        _btnStatic.Click += async (_, _) => await ApplyAsync();
        _btnDhcp.Click += async (_, _) => await DhcpAsync();
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        _adapter = await StaticIpManager.GetPrimaryAdapterAsync(ct);
        if (_adapter is null)
        {
            _lblAdapter.Text = "Không thấy card mạng IPv4 có gateway.";
            _lblMode.Text = "";
            foreach (var t in new[] { _txtIp, _txtMask, _txtGw, _txtDns1, _txtDns2 }) t.Text = "";
            return;
        }
        var a = _adapter;
        _lblAdapter.Text = $"Card: {a.Alias}   MAC: {a.Mac}   IP: {a.Ip}/{a.Mask}   Gateway: {a.Gateway}   DNS: {string.Join(", ", a.DnsServers)}";
        _lblMode.Text = a.DhcpEnabled ? "Đang dùng: DHCP (IP có thể đổi)" : "Đang dùng: IP tĩnh";
        _lblMode.ForeColor = a.DhcpEnabled ? Color.DarkOrange : Color.ForestGreen;
        _txtIp.Text = a.Ip; _txtMask.Text = a.Mask; _txtGw.Text = a.Gateway;
        _txtDns1.Text = a.DnsServers.ElementAtOrDefault(0) ?? "";
        _txtDns2.Text = a.DnsServers.ElementAtOrDefault(1) ?? "";
    }

    private async Task SuggestAsync()
    {
        if (_adapter is null) { Warn("Chưa đọc được card mạng."); return; }
        List<string> free = new();
        await _run("Tìm IP trống", async ct =>
        {
            free = await new StaticIpManager().FindFreeIpsAsync(_adapter, 10, ct);
            if (free.Count > 0) _txtIp.Text = free[0];
            Logger.Instance.Info("IP trống gợi ý: " + string.Join(", ", free));
        });
        if (free.Count == 0) Warn("Không tìm thấy IP trống trong dải .200-.250. Hãy nhập tay một IP chưa dùng.");
        else MessageBox.Show($"Đã điền IP trống: {free[0]}\nCác IP trống khác: {string.Join(", ", free.Skip(1))}\n\nChưa áp dụng — bấm 'Đặt IP tĩnh' để áp dụng.",
            "Gợi ý IP", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private async Task ApplyAsync()
    {
        if (_adapter is null) { Warn("Chưa đọc được card mạng."); return; }
        string ip = _txtIp.Text.Trim(), mask = _txtMask.Text.Trim(), gw = _txtGw.Text.Trim();
        var errs = StaticIpManager.Validate(ip, mask, gw);
        if (errs.Count > 0) { Warn(string.Join("\n", errs)); return; }
        var dns = new[] { _txtDns1.Text.Trim(), _txtDns2.Text.Trim() }.Where(d => d.Length > 0).ToList();
        if (dns.Any(d => !StaticIpManager.TryParseIPv4(d, out _))) { Warn("DNS không hợp lệ."); return; }

        bool changes = ip != _adapter.Ip;
        string msg = $"Đặt IP tĩnh cho card '{_adapter.Alias}':\n  IP {ip}   Mask {mask}   Gateway {gw}\n  DNS: {string.Join(", ", StaticIpManager.EffectiveDns(dns, gw))}\n\n" +
                     "Mạng sẽ rớt vài giây khi áp dụng. Nếu không vào được mạng, tool tự khôi phục cấu hình cũ.\n\n" +
                     (changes ? $"LƯU Ý: IP mới ({ip}) KHÁC IP hiện tại ({_adapter.Ip}) — mọi máy trạm đã gắn tới IP cũ phải bấm 1-Click lại.\n\n" : "IP giữ nguyên nên các máy trạm đã gắn không cần làm lại.\n\n") +
                     "Khuyến nghị: giữ IP hiện tại là được, nhưng chọn IP NGOÀI dải DHCP của router (vd .200 trở lên) sẽ an toàn hơn; " +
                     "hoặc đặt 'DHCP reservation' trên router.\n\nTiếp tục?";
        if (MessageBox.Show(msg, "Đặt IP tĩnh", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        IpOpResult? res = null;
        var cfg = new StaticIpConfig(_adapter.Alias, ip, mask, gw, dns);
        await _run("Đặt IP tĩnh", async ct => res = await new StaticIpManager().ApplyStaticAsync(cfg, ct));
        await Report(res);
    }

    private async Task DhcpAsync()
    {
        if (_adapter is null) { Warn("Chưa đọc được card mạng."); return; }
        if (MessageBox.Show("Trả card mạng về DHCP (IP do router cấp, có thể đổi).\nCác máy trạm đã gắn tới IP hiện tại có thể mất kết nối. Tiếp tục?",
                "Trả về DHCP", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        IpOpResult? res = null;
        string alias = _adapter.Alias;
        await _run("Trả về DHCP", async ct => res = await new StaticIpManager().RevertToDhcpAsync(alias, ct));
        await Report(res);
    }

    private async Task Report(IpOpResult? res)
    {
        if (res is not null)
        {
            Logger.Instance.Info(res.Message);
            MessageBox.Show(res.Message, res.Success ? "Hoàn tất" : "Có lỗi", MessageBoxButtons.OK, res.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
        try { await RefreshAsync(); } catch (Exception ex) { Logger.Instance.Warn($"Không đọc lại card mạng: {ex.Message}"); }
    }

    private static void Warn(string t) => MessageBox.Show(t, "PrinterTool", MessageBoxButtons.OK, MessageBoxIcon.Warning);
}
