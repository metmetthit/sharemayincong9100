using System.Net;
using PrinterTool.Core.Client;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Server;

namespace PrinterTool;

/// <summary>Tab "Máy trạm (1-Click)": tìm máy chủ, lấy danh sách máy in, gắn cổng IP + driver + A4 + in thử.</summary>
public sealed class ClientTab : OpTabBase
{
    private readonly TextBox _txtIp = new() { Width = 140 };
    private readonly Button _btnFind = new() { Text = "Tìm máy chủ", AutoSize = true };
    private readonly Button _btnList = new() { Text = "Lấy danh sách", AutoSize = true };
    private readonly Button _btnGo = new() { Text = "1-Click gắn máy in", AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold) };
    private readonly CheckBox _chkA4 = new() { Text = "Đặt khổ A4 (trừ máy bill/tem)", Checked = true, AutoSize = true };
    private readonly CheckBox _chkTest = new() { Text = "In trang thử", Checked = true, AutoSize = true };
    private readonly CheckBox _chkHost = new() { Text = "Kết nối bằng tên máy chủ (không phụ thuộc IP)", Checked = false, AutoSize = true };
    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false, GridLines = true,
    };

    private readonly Dictionary<string, string> _hostNames = new(StringComparer.OrdinalIgnoreCase);

    public ClientTab()
    {
        _list.Columns.Add("Máy in trên máy chủ", 300);
        _list.Columns.Add("Driver", 260);
        _list.Columns.Add("Cổng RAW", 80);
        _list.Columns.Add("Loại", 120);

        var row1 = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(4) };
        row1.Controls.Add(new Label { Text = "IP máy chủ:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) });
        row1.Controls.AddRange(new Control[] { _txtIp, _btnFind, _btnList });
        var row2 = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(4) };
        row2.Controls.AddRange(new Control[] { _chkA4, _chkTest, _chkHost, _btnGo, CancelButton_ });

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 230 };
        split.Panel1.Controls.Add(_list);
        split.Panel2.Controls.Add(LogBox);

        Controls.Add(split);
        Controls.Add(StatusLabel);
        Controls.Add(row2);
        Controls.Add(row1);
        RegisterBusyControls(_btnFind, _btnList, _btnGo);

        _btnFind.Click += async (_, _) => await FindAsync();
        _btnList.Click += async (_, _) => await ListAsync();
        _btnGo.Click += async (_, _) => await OneClickAsync();
        _list.DoubleClick += async (_, _) => await OneClickAsync();
    }

    private async Task FindAsync()
    {
        IReadOnlyList<DiscoveredServer> found = Array.Empty<DiscoveredServer>();
        bool ran = await RunExclusiveAsync("Tìm máy chủ", async ct =>
        {
            await Firewall.EnsureAppRuleAsync(ct);
            Logger.Instance.Info("Gửi UDP broadcast tìm máy chủ (cổng 9181, chờ 2 giây)...");
            found = await DiscoveryClient.FindServersAsync(TimeSpan.FromSeconds(2), ct);
        });
        if (!ran) return;
        if (found.Count == 0)
        {
            SetStatus("Không tìm thấy máy chủ.");
            Warn("Không thấy máy chủ nào trả lời.\nKiểm tra máy chủ: service đang chạy, loại mạng là Private (tab Máy chủ), cùng mạng LAN; hoặc gõ IP thủ công.");
            return;
        }
        foreach (var f in found) { _hostNames[f.Address.ToString()] = f.Host; Logger.Instance.Info($"Máy chủ: {f.Host} ({f.Address})"); }

        DiscoveredServer pick = found[0];
        if (found.Count > 1)
        {
            var chosen = Pick(found);
            if (chosen is null) return;
            pick = chosen;
        }
        _txtIp.Text = pick.Address.ToString();
        SetStatus($"Máy chủ: {pick.Host} ({pick.Address})");
        await ListAsync();
    }

    private static DiscoveredServer? Pick(IReadOnlyList<DiscoveredServer> found)
    {
        using var f = new Form { Text = "Chọn máy chủ", StartPosition = FormStartPosition.CenterParent, Size = new Size(420, 300), FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
        var lb = new ListBox { Dock = DockStyle.Fill };
        foreach (var s in found) lb.Items.Add($"{s.Host}  ({s.Address})");
        lb.SelectedIndex = 0;
        var ok = new Button { Text = "Chọn", Dock = DockStyle.Bottom, DialogResult = DialogResult.OK };
        f.Controls.Add(lb); f.Controls.Add(ok); f.AcceptButton = ok;
        return f.ShowDialog() == DialogResult.OK && lb.SelectedIndex >= 0 ? found[lb.SelectedIndex] : null;
    }

    private async Task ListAsync()
    {
        if (!ClientNaming.TryParseIPv4(_txtIp.Text, out string ip))
        {
            Warn("Hãy nhập IP máy chủ dạng a.b.c.d (hoặc bấm 'Tìm máy chủ').");
            return;
        }
        List<RemotePrinter>? printers = null;
        await RunExclusiveAsync("Lấy danh sách máy in", async ct =>
        {
            try { printers = await ServerClient.GetPrintersAsync(ip, ServerConstants.InfoPort, ct); }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidDataException)
            {
                Logger.Instance.Error($"Không lấy được danh sách từ {ip}", ex);
                OnUi(() => Warn($"Không lấy được danh sách máy in từ {ip}:{ServerConstants.InfoPort}\n{ex.Message}\n\nKiểm tra máy chủ: service đang chạy, loại mạng là Private (tab Máy chủ), cùng mạng LAN."));
                return;
            }
            _list.Items.Clear();
            foreach (var p in printers)
                _list.Items.Add(new ListViewItem(new[] { p.PrinterName, p.DriverName, p.Port.ToString(), p.IsReceipt ? "Bill/tem (giữ khổ)" : "Máy in thường" }) { Tag = p });
            Logger.Instance.Info($"Máy chủ {ip} đang phát {printers.Count} máy in.");
            SetStatus($"{printers.Count} máy in từ {ip}.");
            if (printers.Count > 0) _list.Items[0].Selected = true;
        });
    }

    private async Task OneClickAsync()
    {
        if (!ClientNaming.TryParseIPv4(_txtIp.Text, out string ip)) { Warn("IP máy chủ không hợp lệ."); return; }
        if (_list.SelectedItems.Count == 0 || _list.SelectedItems[0].Tag is not RemotePrinter p)
        {
            Warn("Hãy chọn một máy in trong danh sách (bấm 'Lấy danh sách' trước).");
            return;
        }
        bool a4 = _chkA4.Checked, test = _chkTest.Checked, useHost = _chkHost.Checked;
        ClientSetupResult? res = null;
        await RunExclusiveAsync("Gắn máy in", async ct =>
        {
            string host = _hostNames.TryGetValue(ip, out var h) ? h : await ResolveHostAsync(ip, ct);
            var req = new ClientSetupRequest(ip, p.Port, p.PrinterName, p.DriverName, host, p.IsReceipt, ServerConstants.InfoPort, useHost);
            res = await new ClientSetupService().SetupAsync(req, new ClientSetupOptions(a4, test), ct);
        });
        if (res is null) return;
        Logger.Instance.Info("KẾT QUẢ: " + (res.Success ? "THÀNH CÔNG" : "CÓ LỖI"));
        SetStatus(res.Success ? "Hoàn tất." : "Có lỗi — xem log.");
        MessageBox.Show(res.Message + (res.Success ? "\n\nTừ giờ bạn in bình thường từ Word/Excel/PDF; không cần mở PrinterTool." : ""),
            res.Success ? "Hoàn tất" : "Có lỗi", MessageBoxButtons.OK, res.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    /// <summary>Tên máy chủ cho tên máy in: DNS ngược (tối đa 2 giây), không được thì dùng IP.</summary>
    private static async Task<string> ResolveHostAsync(string ip, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            var e = await Dns.GetHostEntryAsync(ip, cts.Token);
            string n = e.HostName.Split('.')[0];
            return n.Length > 0 ? n : ip;
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return ip;
        }
    }
}
