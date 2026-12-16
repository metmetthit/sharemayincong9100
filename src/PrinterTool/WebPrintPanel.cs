using System.ServiceProcess;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Network;
using PrinterTool.Core.Server;
using PrinterTool.Core.WebPrint;
using PrinterTool.UI.Controls;

namespace PrinterTool;

/// <summary>Khung "In qua mã QR (có PIN)" (D30) trong tab "In từ điện thoại": công tắc, mã QR hiện sẵn, địa chỉ, PIN, Đổi PIN, In phiếu QR.</summary>
public sealed class WebPrintPanel : UserControl
{
    private readonly Func<string, Func<CancellationToken, Task>, Task<bool>> _run;
    private readonly ToggleSwitch _switch = new() { Margin = new Padding(2, 4, 8, 4) };
    private readonly Label _title = new() { Text = "Bật in qua mã QR", AutoSize = true, Font = new Font("Segoe UI", 10F, FontStyle.Bold), Margin = new Padding(0, 6, 0, 0) };
    private readonly Label _status = new() { AutoSize = false, Height = 20, AutoEllipsis = true, Dock = DockStyle.Top, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(2, 0, 0, 0) };
    private readonly TextBox _txtUrl = new() { ReadOnly = true, Width = 170, BackColor = SystemColors.Window };
    private readonly ComboBox _cmbIp = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
    private readonly Label _lblPin = new() { AutoSize = true, Font = new Font("Segoe UI", 12F, FontStyle.Bold), Margin = new Padding(0, 3, 3, 0) };
    private readonly Button _btnQr = new() { Text = "Xem mã QR", AutoSize = true };
    private readonly Button _btnNewPin = new() { Text = "Đổi PIN", AutoSize = true };
    private readonly Button _btnSheet = new() { Text = "In phiếu QR", AutoSize = true };
    private readonly Button _btnCopy = new() { Text = "Chép link", AutoSize = true };
    private readonly Control _details;
    private readonly PictureBox _qr = new() { SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle, Dock = DockStyle.Left, Visible = false };
    private List<LanAddress> _addrs = new();
    private bool _updatingCombo;
    private string _pin = "";
    private string _url = "";

    public WebPrintPanel(Func<string, Func<CancellationToken, Task>, Task<bool>> runExclusive)
    {
        _run = runExclusive;
        AutoScroll = false;
        Height = LogicalToDeviceUnits(64);
        _qr.Width = LogicalToDeviceUnits(196);
        _switch.AccessibleName = "In từ điện thoại (quét QR)";

        var head = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Top };
        head.Controls.Add(_switch);
        head.Controls.Add(_title);

        // Hàng 3: Link + (IP) + PIN. Hàng 4: các nút.
        var link = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Top };
        link.Controls.Add(new Label { Text = "Link:", AutoSize = true, Margin = new Padding(3, 6, 0, 0) });
        link.Controls.Add(_txtUrl);
        link.Controls.Add(_cmbIp);
        link.Controls.Add(new Label { Text = "PIN:", AutoSize = true, Margin = new Padding(6, 6, 0, 0) });
        link.Controls.Add(_lblPin);

        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Dock = DockStyle.Top };
        buttons.Controls.AddRange(new Control[] { _btnQr, _btnSheet, _btnNewPin, _btnCopy });

        var details = new Panel { AutoSize = true, Dock = DockStyle.Top };
        details.Controls.Add(buttons);
        details.Controls.Add(link);
        _details = details;

        Controls.Add(details);
        Controls.Add(_status);
        Controls.Add(head);
        Controls.Add(_qr); // thêm SAU CÙNG → neo trái, chiếm hết chiều cao; các hàng còn lại nằm bên phải

        _details.Visible = false;
        _status.Text = "Đang đọc...";

        _btnQr.Click += (_, _) => ShowQrDialog();
        _switch.Toggled += async (_, _) => await OnToggledAsync(_switch.Checked);
        _btnNewPin.Click += async (_, _) => await NewPinAsync();
        _btnSheet.Click += async (_, _) => await PrintSheetAsync();
        _btnCopy.Click += (_, _) => CopyLink();
        _cmbIp.SelectedIndexChanged += (_, _) => { if (!_updatingCombo) UpdateUrl(); };
    }

    // ------------------------------------------------------------------ trạng thái

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        WebPrintConfig cfg = WebPrintConfigStore.LoadOrDefault();
        var addrs = NetworkInfo.GetLanAddresses().Where(a => !a.Address.StartsWith("169.254.", StringComparison.Ordinal)).ToList();
        string? primary = null;
        try { primary = (await StaticIpManager.GetPrimaryAdapterAsync(ct))?.Ip; } catch (Exception ex) when (ex is not OperationCanceledException) { }
        bool listening = cfg.Enabled && await WebPrintAdmin.IsListeningAsync(ServerConstants.WebPrintPort, ct);
        ServiceControllerStatus? svc = null;
        try { svc = await ServiceManager.GetStatusAsync(ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        if (IsDisposed) return;
        void Apply() => ApplyState(cfg, addrs, primary, listening, svc);
        if (InvokeRequired) BeginInvoke(Apply); else Apply();
    }

    private void ApplyState(WebPrintConfig cfg, List<LanAddress> addrs, string? primaryIp, bool listening, ServiceControllerStatus? svc)
    {
        _addrs = addrs;
        _switch.Checked = cfg.Enabled;
        _pin = cfg.Pin;
        _details.Visible = cfg.Enabled && WebPrintConfigStore.IsValidPin(cfg.Pin);
        Height = LogicalToDeviceUnits(_details.Visible ? 214 : 64);

        _updatingCombo = true;
        _cmbIp.Items.Clear();
        foreach (var a in addrs) _cmbIp.Items.Add($"{a.Address}  ({a.Interface})");
        int sel = primaryIp is null ? 0 : Math.Max(0, addrs.FindIndex(a => a.Address == primaryIp));
        if (addrs.Count > 0) _cmbIp.SelectedIndex = Math.Min(sel, addrs.Count - 1);
        _cmbIp.Visible = addrs.Count > 1;
        _updatingCombo = false;

        if (!cfg.Enabled)
        {
            _status.Text = "Đang TẮT. Gạt công tắc để in từ điện thoại, không cần app.";
            _status.ForeColor = Color.DimGray;
        }
        else if (listening)
        {
            _status.Text = $"ĐANG BẬT — cổng {ServerConstants.WebPrintPort} đang chạy.";
            _status.ForeColor = Color.ForestGreen;
        }
        else if (svc == ServiceControllerStatus.Running)
        {
            _status.Text = $"Service chưa mở cổng {ServerConstants.WebPrintPort} — bấm 'Bật phát máy in' để cập nhật.";
            _status.ForeColor = Color.DarkOrange;
        }
        else
        {
            _status.Text = "Service chưa chạy — bấm 'Bật phát máy in'.";
            _status.ForeColor = Color.DarkOrange;
        }
        UpdateUrl();
    }

    private void UpdateUrl()
    {
        if (!_details.Visible) { SetQr(null); return; }
        string? ip = _cmbIp.SelectedIndex >= 0 && _cmbIp.SelectedIndex < _addrs.Count ? _addrs[_cmbIp.SelectedIndex].Address : null;
        if (ip is null)
        {
            _url = "";
            SetQr(null);
            _txtUrl.Text = "(không có IP mạng LAN)";
            _lblPin.Text = _pin;
            _status.Text = "Chưa có IP mạng LAN — hãy kết nối mạng.";
            _status.ForeColor = Color.Firebrick;
            return;
        }
        _url = WebPrintAdmin.BuildUrl(ip);
        _txtUrl.Text = _url;
        _lblPin.Text = _pin;
        SetQr(_url);
    }

    /// <summary>Vẽ mã QR chứa link (tab riêng đủ chỗ nên hiện sẵn ~190 px, không cần mở hộp thoại).</summary>
    private void SetQr(string? url)
    {
        var old = _qr.Image;
        _qr.Image = null;
        old?.Dispose();
        if (url is null) { _qr.Visible = false; return; }
        int target = LogicalToDeviceUnits(186);
        int ppm = Math.Max(2, target / QrImage.TotalModules(url));
        _qr.Image = QrImage.Render(url, ppm);
        _qr.Visible = true;
    }

    private void ShowQrDialog()
    {
        if (_url.Length == 0 || !WebPrintConfigStore.IsValidPin(_pin)) return;
        using var f = new Form
        {
            Text = "Mã QR in từ điện thoại", StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, Font = Font,
            AutoScaleMode = AutoScaleMode.Font, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(16),
        };
        int target = LogicalToDeviceUnits(300);
        int ppm = Math.Max(2, target / QrImage.TotalModules(_url));
        using Bitmap bmp = QrImage.Render(_url, ppm);
        var pic = new PictureBox { Image = bmp, SizeMode = PictureBoxSizeMode.Normal, Size = bmp.Size, Anchor = AnchorStyles.None, BackColor = Color.White };
        var url = new Label { Text = _url, AutoSize = true, Font = new Font("Segoe UI", 11F, FontStyle.Bold), Anchor = AnchorStyles.None, Margin = new Padding(3, 10, 3, 0) };
        var pin = new Label { Text = "PIN: " + QrSheet.SpacedPin(_pin), AutoSize = true, Font = new Font("Consolas", 28F, FontStyle.Bold), Anchor = AnchorStyles.None };
        var close = new Button { Text = "Đóng", DialogResult = DialogResult.OK, AutoSize = true, Anchor = AnchorStyles.None, Margin = new Padding(3, 10, 3, 0) };
        var t = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, RowCount = 4 };
        t.Controls.Add(pic); t.Controls.Add(url); t.Controls.Add(pin); t.Controls.Add(close);
        f.Controls.Add(t);
        f.AcceptButton = f.CancelButton = close;
        f.ShowDialog(FindForm());
    }

    // ------------------------------------------------------------------ hành động

    private async Task OnToggledAsync(bool on)
    {
        WebPrintAdminResult? res = null;
        string? warn = null;
        bool done = await _run(on ? "Bật In từ điện thoại" : "Tắt In từ điện thoại", async ct =>
        {
            if (on)
            {
                res = await WebPrintAdmin.EnableAsync(ct);
                var svc = await ServiceManager.GetStatusAsync(ct);
                if (svc == ServiceControllerStatus.Running)
                {
                    SetStatusText("Đang chờ service mở cổng...");
                    if (!await WebPrintAdmin.WaitListeningAsync(TimeSpan.FromSeconds(8), true, ct))
                        warn = $"Service đang chạy nhưng chưa mở cổng {ServerConstants.WebPrintPort} — có thể là bản service cũ. Hãy bấm 'Bật phát máy in' (tab Máy chủ) để cập nhật service rồi thử lại.";
                }
                else warn = "Service phát máy in chưa chạy. Hãy bấm 'Bật phát máy in' — mã QR chỉ dùng được khi service chạy.";
                if (SharedPrinterCount() == 0)
                    warn = (warn is null ? "" : warn + "\n\n") + "Chưa có máy in nào được chia sẻ (tick 'Chia sẻ' trong bảng rồi bấm 'Bật phát máy in'); điện thoại sẽ không có máy in để chọn.";
            }
            else
            {
                res = await WebPrintAdmin.DisableAsync(ct);
                await WebPrintAdmin.WaitListeningAsync(TimeSpan.FromSeconds(6), false, ct);
            }
        });
        await RefreshAsync();
        if (!done) return;
        if (res is { Ok: false }) MessageBox.Show(res.Message, "In từ điện thoại", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        else if (warn is not null) MessageBox.Show(warn, "In từ điện thoại", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void SetStatusText(string text) { if (!IsDisposed) BeginInvoke(() => _status.Text = text); }

    private static int SharedPrinterCount() => SharedPrinters().Count;

    private static List<string> SharedPrinters()
    {
        try { return ServerConfig.Load().Where(e => e.Enabled).Select(e => e.PrinterName).ToList(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException) { return new List<string>(); }
    }

    private async Task NewPinAsync()
    {
        if (MessageBox.Show("Đổi PIN mới?\nCác điện thoại đang đăng nhập sẽ bị đăng xuất và phải nhập PIN mới (phiếu QR đã in cần in lại).",
                "Đổi PIN", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        await _run("Đổi PIN", ct =>
        {
            WebPrintAdmin.NewPin();
            return Task.CompletedTask;
        });
        await RefreshAsync();
    }

    private async Task PrintSheetAsync()
    {
        if (_url.Length == 0 || !WebPrintConfigStore.IsValidPin(_pin)) { MessageBox.Show("Chưa có địa chỉ/PIN để in.", "In phiếu QR", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        var printers = SharedPrinters();
        if (printers.Count == 0)
        {
            MessageBox.Show("Chưa có máy in nào được chia sẻ. Tick 'Chia sẻ' ở bảng rồi bấm 'Bật phát máy in' trước.", "In phiếu QR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        string? printer = printers.Count == 1 ? printers[0] : PickPrinter(printers);
        if (printer is null) return;
        if (MessageBox.Show($"In 1 tờ phiếu hướng dẫn (mã QR + PIN) ra máy in '{printer}'?", "In phiếu QR", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        string url = _url, pin = _pin;
        string? error = null;
        await _run("In phiếu QR", async ct =>
        {
            try { await Task.Run(() => QrSheet.Print(printer, url, pin), ct); }
            catch (Exception ex) when (ex is System.Drawing.Printing.InvalidPrinterException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Logger.Instance.Error("In phiếu QR lỗi", ex);
                error = ex.Message;
            }
        });
        if (error is not null) MessageBox.Show("Không in được phiếu: " + error, "In phiếu QR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private string? PickPrinter(List<string> printers)
    {
        using var f = new Form
        {
            Text = "Chọn máy in để in phiếu", StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false, ClientSize = new Size(380, 110), Font = Font,
        };
        var cmb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Left = 12, Top = 14, Width = 356 };
        cmb.Items.AddRange(printers.Cast<object>().ToArray());
        cmb.SelectedIndex = 0;
        var ok = new Button { Text = "In", DialogResult = DialogResult.OK, Left = 212, Top = 60, Width = 75 };
        var cancel = new Button { Text = "Hủy", DialogResult = DialogResult.Cancel, Left = 293, Top = 60, Width = 75 };
        f.Controls.AddRange(new Control[] { cmb, ok, cancel });
        f.AcceptButton = ok; f.CancelButton = cancel;
        return f.ShowDialog(FindForm()) == DialogResult.OK ? cmb.SelectedItem as string : null;
    }

    private void CopyLink()
    {
        if (_url.Length == 0) return;
        try { Clipboard.SetText(_url); _status.Text = "Đã chép link vào clipboard."; }
        catch (System.Runtime.InteropServices.ExternalException ex) { Logger.Instance.Warn("Không chép được clipboard: " + ex.Message); }
    }

}
