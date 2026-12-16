using System.Collections.Concurrent;
using System.Diagnostics;
using PrinterTool.Core.Devices;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Printing;
using PrinterTool.Core.Workflow;

namespace PrinterTool;

/// <summary>Tab "Cài Driver": danh sách máy in USB, cài driver 1 chạm, set A4, in thử, log.</summary>
public sealed class DriverTab : UserControl
{
    private sealed record Row(UsbPrinterDevice Device, PrinterInfo? Queue);

    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false, GridLines = true,
    };
    private readonly TextBox _log = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
        Font = new Font("Consolas", 9F), BackColor = Color.White, WordWrap = true,
    };
    private readonly CheckBox _chkAuto = new() { Text = "Tự động cài khi cắm USB", Checked = true, AutoSize = true };
    private readonly CheckBox _chkA4 = new() { Text = "Đặt khổ A4", Checked = true, AutoSize = true };
    private readonly CheckBox _chkTest = new() { Text = "In trang thử sau khi cài", Checked = true, AutoSize = true };
    private readonly Button _btnScan = new() { Text = "Quét lại", AutoSize = true };
    private readonly Button _btnInstall = new() { Text = "Cài driver", AutoSize = true };
    private readonly Button _btnA4 = new() { Text = "Set A4", AutoSize = true };
    private readonly Button _btnTest = new() { Text = "In thử", AutoSize = true };
    private readonly Button _btnOpen = new() { Text = "Mở thư mục Drivers", AutoSize = true };
    private readonly Button _btnCancel = new() { Text = "Hủy", AutoSize = true, Enabled = false };
    private readonly Label _status = new() { Dock = DockStyle.Bottom, Height = 22, TextAlign = ContentAlignment.MiddleLeft, Text = "Sẵn sàng." };

    private readonly UsbPrinterWatcher _watcher = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _opCts;
    private volatile bool _autoEnabled = true;
    private int _debounceRunning;

    public DriverTab()
    {
        _list.Columns.Add("Tên thiết bị", 230);
        _list.Columns.Add("Hardware ID", 330);
        _list.Columns.Add("Trạng thái driver", 130);
        _list.Columns.Add("Hàng đợi máy in", 220);

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(4) };
        var btnNet = new Button { Text = "Máy in mạng (LAN/WiFi)…", AutoSize = true };
        btnNet.Click += (_, _) => { using var f = new NetworkPrinterForm(); f.ShowDialog(this); };
        top.Controls.AddRange(new Control[] { _btnScan, _btnInstall, _btnA4, _btnTest, _btnOpen, btnNet, _btnCancel });
        var opts = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(8, 2, 4, 2) };
        opts.Controls.AddRange(new Control[] { _chkAuto, _chkA4, _chkTest });

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 220 };
        split.Panel1.Controls.Add(_list);
        split.Panel2.Controls.Add(_log);

        Controls.Add(split);
        Controls.Add(_status);
        Controls.Add(opts);
        Controls.Add(top);

        _btnScan.Click += async (_, _) => await RefreshListAsync();
        _btnInstall.Click += async (_, _) => await InstallSelectedAsync();
        _btnA4.Click += async (_, _) => await SetA4SelectedAsync();
        _btnTest.Click += async (_, _) => await TestSelectedAsync();
        _btnOpen.Click += (_, _) => OpenDriversFolder();
        _btnCancel.Click += (_, _) => _opCts?.Cancel();
        _chkAuto.CheckedChanged += (_, _) => _autoEnabled = _chkAuto.Checked;

        Logger.Instance.LineLogged += OnLogLine;
        _watcher.DeviceArrived += OnDeviceArrived;
        Load += async (_, _) =>
        {
            if (DesignMode) return;
            Logger.Instance.Info($"PrinterTool khởi động. Kiến trúc: {Core.Drivers.InfParser.MachineArchitecture}. Log: {AppPaths.LogDirectory}");
            try { _watcher.Start(); }
            catch (Exception ex) { Logger.Instance.Error("Không bật được theo dõi USB (cần quyền Administrator?)", ex); }
            await RefreshListAsync();
        };
    }

    // ------------------------------------------------------------ log

    private void OnLogLine(LogLevel level, string line)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (_log.TextLength > 200_000) _log.Text = _log.Text[^100_000..];
                _log.AppendText(line + Environment.NewLine);
            });
        }
        catch (InvalidOperationException) { /* form đang đóng */ }
    }

    private void SetStatus(string text) => OnUi(() => _status.Text = text);

    private void OnUi(Action a)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(a); } catch (InvalidOperationException) { } }
        else a();
    }

    // ------------------------------------------------------------ danh sách

    private async Task RefreshListAsync()
    {
        try
        {
            SetStatus("Đang quét thiết bị...");
            var devices = await UsbPrinterWatcher.ScanAsync(_lifetime.Token);
            var printers = await PrinterOps.ListPrintersAsync(_lifetime.Token);

            _list.BeginUpdate();
            string? selected = (_list.SelectedItems.Count > 0 ? (_list.SelectedItems[0].Tag as Row)?.Device.PnpDeviceId : null);
            _list.Items.Clear();
            foreach (var d in devices.OrderBy(d => d.Name))
            {
                var q = DeviceQueueMatcher.FindQueue(d, printers);
                var item = new ListViewItem(new[]
                {
                    d.Name, d.HardwareIds.FirstOrDefault() ?? d.PnpDeviceId,
                    d.StatusText + (d.Present ? "" : " (không cắm)"), q?.Name ?? "(chưa có)",
                }) { Tag = new Row(d, q) };
                if (d.NeedsDriver || q is null) item.ForeColor = Color.Firebrick;
                _list.Items.Add(item);
                if (string.Equals(d.PnpDeviceId, selected, StringComparison.OrdinalIgnoreCase)) item.Selected = true;
            }
            _list.EndUpdate();
            Logger.Instance.Info($"Quét xong: {devices.Count} thiết bị máy in.");
            SetStatus($"{devices.Count} thiết bị máy in.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Instance.Error("Quét thiết bị lỗi", ex);
            SetStatus("Quét thiết bị lỗi — xem log.");
        }
    }

    private Row? Selected()
    {
        if (_list.SelectedItems.Count == 0)
        {
            MessageBox.Show("Hãy chọn một máy in trong danh sách.", "PrinterTool", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return null;
        }
        return _list.SelectedItems[0].Tag as Row;
    }

    // ------------------------------------------------------------ thao tác

    private async Task<bool> RunExclusiveAsync(string title, Func<CancellationToken, Task> work)
    {
        if (!await _gate.WaitAsync(0))
        {
            MessageBox.Show("Đang có thao tác khác chạy, vui lòng đợi.", "PrinterTool", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }
        _opCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        SetBusy(true, title);
        try
        {
            await work(_opCts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            Logger.Instance.Warn("Đã hủy thao tác.");
            SetStatus("Đã hủy.");
            return false;
        }
        catch (Exception ex)
        {
            Logger.Instance.Error($"{title} lỗi", ex);
            SetStatus($"{title}: lỗi — xem log.");
            return false;
        }
        finally
        {
            _opCts.Dispose();
            _opCts = null;
            SetBusy(false, null);
            _gate.Release();
        }
    }

    private void SetBusy(bool busy, string? title)
    {
        OnUi(() =>
        {
            foreach (var b in new[] { _btnScan, _btnInstall, _btnA4, _btnTest }) b.Enabled = !busy;
            _btnCancel.Enabled = busy;
            if (busy) _status.Text = $"{title}...";
        });
    }

    private async Task InstallSelectedAsync()
    {
        var row = Selected();
        if (row is null) return;
        await RunOneTouchAsync(row.Device);
    }

    private async Task RunOneTouchAsync(UsbPrinterDevice device)
    {
        bool setA4 = _chkA4.Checked, test = _chkTest.Checked;
        OneTouchResult? result = null;
        bool ran = await RunExclusiveAsync("Cài driver", async ct =>
        {
            var svc = new OneTouchService { SetA4 = setA4, PrintTestPage = test };
            result = await svc.RunAsync(device, ct);
        });
        if (ran && result is not null) ReportResult(result);
        await RefreshListAsync();
    }

    private void ReportResult(OneTouchResult r)
    {
        var lines = new List<string> { r.Driver.Message };
        if (r.Paper is not null) lines.Add(r.Paper.Message);
        if (r.TestPage is not null) lines.Add(r.TestPage.Message);
        string text = string.Join(Environment.NewLine, lines);
        Logger.Instance.Info("KẾT QUẢ: " + (r.Success ? "THÀNH CÔNG" : "CÓ LỖI"));
        SetStatus(r.Success ? "Hoàn tất." : "Hoàn tất nhưng có lỗi — xem log.");
        OnUi(() => MessageBox.Show(text, r.Success ? "Hoàn tất" : "Có lỗi",
            MessageBoxButtons.OK, r.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning));
    }

    private async Task SetA4SelectedAsync()
    {
        var row = Selected();
        if (row is null) return;
        if (row.Queue is null) { Warn("Máy in này chưa có hàng đợi. Hãy bấm 'Cài driver' trước."); return; }
        PaperSetResult? res = null;
        await RunExclusiveAsync("Đặt khổ A4", async ct => res = await PrinterOps.SetA4Async(row.Queue.Name, row.Queue.DriverName, ct));
        if (res is not null)
            MessageBox.Show(res.Message, "Khổ giấy", MessageBoxButtons.OK, res.Ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        await RefreshListAsync();
    }

    private async Task TestSelectedAsync()
    {
        var row = Selected();
        if (row is null) return;
        if (row.Queue is null) { Warn("Máy in này chưa có hàng đợi. Hãy bấm 'Cài driver' trước."); return; }
        TestPageResult? res = null;
        await RunExclusiveAsync("In trang thử", async ct => res = await PrinterOps.PrintTestPageAsync(row.Queue.Name, ct));
        if (res is not null)
        {
            Logger.Instance.Info(res.Message);
            MessageBox.Show(res.Message, "In trang thử", MessageBoxButtons.OK, res.Ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
    }

    private static void Warn(string text) =>
        MessageBox.Show(text, "PrinterTool", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    private void OpenDriversFolder()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DriversDirectory);
            Process.Start(new ProcessStartInfo { FileName = AppPaths.DriversDirectory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Instance.Error("Không mở được thư mục Drivers", ex);
            Warn($"Không mở được thư mục Drivers:\n{ex.Message}");
        }
    }

    // ------------------------------------------------------------ tự động khi cắm USB

    private void OnDeviceArrived(UsbPrinterDevice device)
    {
        if (!_autoEnabled) return;
        _pending[device.PnpDeviceId] = 0;
        // Gom nhiều sự kiện (USB\VID, USBPRINT\...) trong vài giây rồi xử lý một lần.
        if (Interlocked.Exchange(ref _debounceRunning, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), _lifetime.Token);
                await ProcessPendingAsync();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Logger.Instance.Error("Tự động cài khi cắm USB lỗi", ex); }
            finally { Interlocked.Exchange(ref _debounceRunning, 0); }
        });
    }

    private async Task ProcessPendingAsync()
    {
        var ids = _pending.Keys.ToList();
        foreach (string id in ids) _pending.TryRemove(id, out _);
        if (ids.Count == 0) return;

        var tcs = new TaskCompletionSource();
        OnUi(async () =>
        {
            try
            {
                await RefreshListAsync();
                var printers = await PrinterOps.ListPrintersAsync(_lifetime.Token);
                foreach (string id in ids)
                {
                    var dev = await UsbPrinterWatcher.RefreshAsync(id, _lifetime.Token);
                    if (dev is null) continue;
                    var queue = DeviceQueueMatcher.FindQueue(dev, printers);
                    if (dev.ConfigManagerErrorCode == 0 && queue is not null)
                    {
                        Logger.Instance.Info($"'{dev.Name}' đã có driver và hàng đợi — không cần cài tự động.");
                        continue;
                    }
                    await RunOneTouchAsync(dev);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Logger.Instance.Error("Tự động cài lỗi", ex); }
            finally { tcs.TrySetResult(); }
        });
        await tcs.Task;
    }

    public void Shutdown()
    {
        _lifetime.Cancel();
        _watcher.Dispose();
        Logger.Instance.LineLogged -= OnLogLine;
    }
}
