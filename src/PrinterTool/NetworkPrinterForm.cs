using System.Net;
using PrinterTool.Core.Drivers;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.NetPrinters;

namespace PrinterTool;

/// <summary>Cửa sổ "Máy in mạng (LAN/WiFi)": quét subnet, chọn máy in, chọn driver, cài 1 chạm.</summary>
public sealed class NetworkPrinterForm : Form
{
    private readonly ListView _grid = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false, GridLines = true };
    private readonly Button _scan = new() { Text = "Quét mạng", AutoSize = true };
    private readonly Button _cancel = new() { Text = "Hủy", AutoSize = true, Enabled = false };
    private readonly TextBox _manualIp = new() { Width = 120 };
    private readonly Button _check = new() { Text = "Kiểm tra", AutoSize = true };
    private readonly ComboBox _driver = new() { Width = 360, DropDownStyle = ComboBoxStyle.DropDown };
    private readonly Button _inf = new() { Text = "Chọn file .inf…", AutoSize = true };
    private readonly CheckBox _a4 = new() { Text = "Đặt khổ A4", Checked = true, AutoSize = true };
    private readonly CheckBox _test = new() { Text = "In trang thử", Checked = true, AutoSize = true };
    private readonly Button _install = new() { Text = "Cài máy in này", AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold) };
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Bottom, Height = 8 };
    private readonly LogView _log = new() { Dock = DockStyle.Fill };
    private readonly CancellationTokenSource _life = new();
    private CancellationTokenSource? _op;
    private string? _infPath;
    private List<DriverCandidate> _cands = new();

    public NetworkPrinterForm()
    {
        Text = "Máy in mạng (LAN/WiFi)";
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(920, 700);
        Font = new Font("Segoe UI", 9F);
        _grid.Columns.Add("IP", 120);
        _grid.Columns.Add("Cổng", 110);
        _grid.Columns.Add("Model", 280);
        _grid.Columns.Add("Tên máy", 120);
        _grid.Columns.Add("Ghi chú", 240);

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(4) };
        top.Controls.AddRange(new Control[] { _scan, _cancel, new Label { Text = "IP nhập tay:", AutoSize = true, Padding = new Padding(12, 6, 0, 0) }, _manualIp, _check });
        var drv = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(4) };
        drv.Controls.AddRange(new Control[] { new Label { Text = "Driver:", AutoSize = true, Padding = new Padding(0, 6, 0, 0) }, _driver, _inf, _a4, _test, _install });
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 260 };
        split.Panel1.Controls.Add(_grid);
        split.Panel2.Controls.Add(_log);
        Controls.Add(split);
        Controls.Add(_bar);
        Controls.Add(drv);
        Controls.Add(top);

        _scan.Click += async (_, _) => await ScanAsync();
        _cancel.Click += (_, _) => _op?.Cancel();
        _check.Click += async (_, _) => await CheckAsync();
        _inf.Click += (_, _) => PickInf();
        _grid.SelectedIndexChanged += async (_, _) => await OnSelectedAsync();
        _install.Click += async (_, _) => await InstallAsync();
        FormClosing += (_, _) => { _op?.Cancel(); _life.Cancel(); };
    }

    private void SetBusy(bool busy)
    {
        foreach (Control c in new Control[] { _scan, _check, _install, _inf }) c.Enabled = !busy;
        _cancel.Enabled = busy;
    }

    private async Task<bool> RunAsync(Func<CancellationToken, Task> work)
    {
        _op = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        SetBusy(true);
        try { await work(_op.Token); return true; }
        catch (OperationCanceledException) { Logger.Instance.Warn("Đã hủy."); return false; }
        catch (Exception ex) { Logger.Instance.Error("Lỗi", ex); MessageBox.Show(ex.Message, "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Warning); return false; }
        finally { _op.Dispose(); _op = null; SetBusy(false); _bar.Value = 0; }
    }

    private void AddRow(NetPrinterInfo p)
    {
        var it = new ListViewItem(new[] { p.Ip, p.PortsText, p.Model, p.HostName, p.Note }) { Tag = p };
        if (!p.CanInstall) it.ForeColor = Color.Gray;
        _grid.Items.Add(it);
    }

    private async Task ScanAsync()
    {
        _grid.Items.Clear();
        await RunAsync(async ct =>
        {
            var prog = new Progress<(int Done, int Total)>(v => { _bar.Maximum = Math.Max(1, v.Total); _bar.Value = Math.Min(v.Done, _bar.Maximum); });
            var found = await NetworkPrinterScanner.ScanAsync(prog, ct);
            foreach (var p in found) AddRow(p);
            Logger.Instance.Info(found.Count == 0 ? "Không thấy máy in mạng nào (thử nhập IP tay)." : "Chọn một máy in rồi bấm 'Cài máy in này'.");
        });
    }

    private async Task CheckAsync()
    {
        if (!IPAddress.TryParse(_manualIp.Text.Trim(), out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        { MessageBox.Show("IP không hợp lệ.", "PrinterTool", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        await RunAsync(async ct =>
        {
            var installed = await NetworkPrinterScanner.ReadInstalledByIpAsync(ct);
            var p = await NetworkPrinterScanner.ProbeAsync(ip, installed, ct);
            if (p is null) { Logger.Instance.Warn($"{ip}: không mở cổng 9100/631/515."); MessageBox.Show($"{ip} không mở cổng in nào (9100/631/515).", "Kiểm tra", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            _grid.Items.Cast<ListViewItem>().Where(i => i.Text == p.Ip).ToList().ForEach(i => _grid.Items.Remove(i));
            AddRow(p);
            _grid.Items[^1].Selected = true;
        });
    }

    private void PickInf()
    {
        using var dlg = new OpenFileDialog { Filter = "Driver INF (*.inf)|*.inf", Title = "Chọn file .inf của driver" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _infPath = dlg.FileName;
        var models = InfParser.TryParseFile(_infPath).Where(m => m.MatchesArchitecture(InfParser.MachineArchitecture)).ToList();
        string model = (_grid.SelectedItems.Count > 0 ? ((NetPrinterInfo)_grid.SelectedItems[0].Tag!).Model : "");
        var ranked = models.Count == 0 ? new List<DriverCandidate>()
            : DriverRanking.Rank(model, models.Select(m => new DriverCandidate(m.ModelName, CandidateSource.Library, m.InfPath, 0)), minScore: int.MinValue);
        if (ranked.Count == 0 && models.Count > 0) ranked = models.Select(m => new DriverCandidate(m.ModelName, CandidateSource.Library, m.InfPath, 0)).ToList();
        _driver.Items.Clear();
        foreach (var c in ranked) _driver.Items.Add(c.Name);
        if (_driver.Items.Count > 0) _driver.SelectedIndex = 0;
        Logger.Instance.Info($"INF '{Path.GetFileName(_infPath)}': {models.Count} model.");
    }

    private async Task OnSelectedAsync()
    {
        if (_grid.SelectedItems.Count == 0 || _grid.SelectedItems[0].Tag is not NetPrinterInfo p) return;
        _infPath = null;
        try
        {
            _cands = await NetworkPrinterInstaller.FindCandidatesAsync(p.Model, _life.Token);
            var installed = await PrinterTool.Core.Printing.PrinterOps.ListInstalledDriverNamesAsync(_life.Token);
            _driver.Items.Clear();
            foreach (var c in _cands) _driver.Items.Add(c.Name);
            foreach (string n in installed.OrderBy(x => x)) if (!_cands.Any(c => c.Name == n)) _driver.Items.Add(n);
            if (_driver.Items.Count > 0 && _cands.Count > 0) _driver.SelectedIndex = 0;
            else _driver.Text = "";
            Logger.Instance.Info(_cands.Count > 0 ? $"Gợi ý driver cho '{p.Model}': {_cands[0].Name} ({_cands[0].Source})" : "Không có driver gợi ý — chọn driver đã cài hoặc 'Chọn file .inf…'.");
        }
        catch (OperationCanceledException) { }
    }

    private async Task InstallAsync()
    {
        if (_grid.SelectedItems.Count == 0 || _grid.SelectedItems[0].Tag is not NetPrinterInfo p) { MessageBox.Show("Hãy chọn một máy in trong danh sách.", "PrinterTool", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        if (!p.CanInstall) { MessageBox.Show(p.IsPrinterToolServer ? "Đây là máy chủ PrinterTool — dùng tab Máy trạm (1-Click)." : "Máy in này chỉ hỗ trợ IPP — thêm bằng Settings > Printers & scanners.", "Không cài được", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        string driver = _driver.Text.Trim();
        if (driver.Length == 0) { MessageBox.Show("Hãy chọn driver.", "PrinterTool", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        string? inf = _infPath ?? _cands.FirstOrDefault(c => c.Name == driver && c.Source == CandidateSource.Library)?.InfPath;
        if (p.InstalledAs is not null && MessageBox.Show($"IP này đã có máy in '{p.InstalledAs}'. Vẫn cài thêm?", "Đã cài", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        NetPrinterInstallResult? res = null;
        await RunAsync(async ct => res = await NetworkPrinterInstaller.InstallAsync(new NetPrinterInstallRequest(p.Ip, p.Ports, p.Model, driver, inf, _a4.Checked, _test.Checked), ct));
        if (res is not null)
            MessageBox.Show(res.Message, res.Success ? "Hoàn tất" : "Có lỗi", MessageBoxButtons.OK, res.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }
}
