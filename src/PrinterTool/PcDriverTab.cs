using System.Diagnostics;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.PcDrivers;

namespace PrinterTool;

/// <summary>Trang "Driver máy tính": quét thiết bị lỗi, tìm &amp; cài driver (có xác nhận), sao lưu / khôi phục driver.</summary>
public sealed class PcDriverTab : OpTabBase
{
    private sealed class BufferedListView : ListView
    {
        public BufferedListView() => DoubleBuffered = true;
    }

    private readonly ListView _list = new BufferedListView
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = true, HideSelection = false, GridLines = true,
    };
    private readonly CheckBox _chkAll = new() { Text = "Hiện tất cả thiết bị (kèm nhà cung cấp / phiên bản / ngày driver)", AutoSize = true };
    private readonly Button _btnScan = new() { Text = "Quét thiết bị", AutoSize = true };
    private readonly Button _btnFind = new() { Text = "Tìm && cài driver", AutoSize = true };
    private readonly Button _btnBackup = new() { Text = "Sao lưu driver…", AutoSize = true };
    private readonly Button _btnRestore = new() { Text = "Khôi phục driver…", AutoSize = true };
    private readonly Label _summary = new() { AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(8, 2, 0, 2), Dock = DockStyle.Top };

    private List<PcDevice> _devices = new();
    private int _scanSeq;
    private bool _allShown;

    public PcDriverTab()
    {
        Dock = DockStyle.Fill;
        var title = new Label
        {
            Text = "Driver máy tính", AutoSize = true, Font = new Font("Segoe UI", 12F, FontStyle.Bold),
            Padding = new Padding(8, 8, 0, 0), Dock = DockStyle.Top,
        };
        var note = new Label
        {
            Text = "Quét thiết bị thiếu/lỗi driver, tìm driver (thư mục Drivers → Driver Store → Windows Update → Microsoft Update Catalog), sao lưu và khôi phục driver. Chỉ thêm driver sau khi bạn xác nhận; không gỡ driver, không tắt thiết bị.",
            AutoSize = false, Height = 38, ForeColor = Color.DimGray, Padding = new Padding(8, 2, 8, 2), Dock = DockStyle.Top,
        };

        _list.Columns.Add("Thiết bị", 220);
        _list.Columns.Add("Lớp", 90);
        _list.Columns.Add("Mã lỗi / ý nghĩa", 270);
        _list.Columns.Add("Hardware ID chính", 240);
        _list.Columns.Add("Nhà cung cấp driver", 130);
        _list.Columns.Add("Phiên bản", 100);
        _list.Columns.Add("Ngày", 80);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(4) };
        buttons.Controls.AddRange(new Control[] { _btnScan, _chkAll, _btnFind, _btnBackup, _btnRestore, CancelButton_ });
        _chkAll.Margin = new Padding(8, 7, 12, 0);

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 240 };
        split.Panel1.Controls.Add(_list);
        split.Panel2.Controls.Add(LogBox);

        Controls.Add(split);
        Controls.Add(StatusLabel);
        Controls.Add(_summary);
        Controls.Add(buttons);
        Controls.Add(note);
        Controls.Add(title);
        RegisterBusyControls(_btnScan, _chkAll, _btnFind, _btnBackup, _btnRestore);

        _btnScan.Click += async (_, _) => await ScanAsync();
        _chkAll.CheckedChanged += async (_, _) => await ScanAsync();
        _btnFind.Click += async (_, _) => await FindAndInstallAsync();
        _btnBackup.Click += async (_, _) => await BackupAsync();
        _btnRestore.Click += async (_, _) => await RestoreAsync();
        Load += async (_, _) => { if (!DesignMode) await ScanAsync(); };
    }

    // ------------------------------------------------------------ quét

    private async Task ScanAsync()
    {
        bool all = _chkAll.Checked;
        int seq = Interlocked.Increment(ref _scanSeq);
        List<PcDevice>? list = null;
        var sw = Stopwatch.StartNew();
        bool ok = await RunExclusiveAsync("Quét thiết bị", async ct => list = await PcDeviceScanner.ScanAsync(all, ct));
        if (!ok || list is null) return;
        long ms = sw.ElapsedMilliseconds;
        _devices = list;
        _allShown = all;
        Render();
        SetStatus(all ? $"{list.Count} thiết bị ({ms} ms) — đang đọc thông tin driver..." : $"{list.Count} thiết bị lỗi ({ms} ms).");
        if (all) _ = LoadDriverInfoAsync(seq, list);
    }

    /// <summary>Win32_PnPSignedDriver chậm (~3,5 s) nên chạy nền sau khi danh sách đã hiện, không chiếm cổng thao tác.</summary>
    private async Task LoadDriverInfoAsync(int seq, List<PcDevice> baseList)
    {
        try
        {
            var merged = await PcDeviceScanner.AddDriverInfoAsync(baseList, Lifetime.Token);
            OnUi(() =>
            {
                if (seq != _scanSeq || IsDisposed) return; // đã quét lại
                _devices = merged;
                Render();
                SetStatus($"{merged.Count} thiết bị ({merged.Count(d => d.HasProblem)} lỗi).");
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.Instance.Warn("Không đọc được thông tin driver: " + ex.Message);
        }
    }

    private void Render()
    {
        string? keep = _list.SelectedItems.Count > 0 ? (_list.SelectedItems[0].Tag as PcDevice)?.PnpDeviceId : null;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var d in _devices)
        {
            var item = new ListViewItem(new[]
            {
                d.Name, d.DisplayClass, d.ErrorText, d.PrimaryHardwareId,
                d.DriverProvider ?? "", d.DriverVersion ?? "", d.DriverDate?.ToString("yyyy-MM-dd") ?? "",
            }) { Tag = d };
            if (d.HasProblem) item.ForeColor = d.ErrorCode == 28 ? Color.Firebrick : Color.DarkOrange;
            _list.Items.Add(item);
            if (keep is not null && string.Equals(keep, d.PnpDeviceId, StringComparison.OrdinalIgnoreCase)) item.Selected = true;
        }
        _list.EndUpdate();
        int bad = _devices.Count(d => d.HasProblem), noDrv = _devices.Count(d => d.ErrorCode == 28);
        _summary.Text = _devices.Count == 0 && !_allShown
            ? "Không có thiết bị nào báo lỗi driver."
            : $"{_devices.Count} thiết bị hiển thị; {bad} lỗi, trong đó {noDrv} chưa có driver (mã 28).";
    }

    // ------------------------------------------------------------ tìm & cài

    private async Task FindAndInstallAsync()
    {
        var selected = _list.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<PcDevice>().Where(d => d.HasProblem).ToList();
        var targets = selected.Count > 0 ? selected : PcDriverService.DefaultTargets(_devices);
        if (targets.Count == 0)
        {
            Info(selected.Count == 0 && _devices.Any(d => d.HasProblem)
                ? "Các thiết bị lỗi hiện tại không do thiếu driver (vd. đang bị tắt/không kết nối) nên không cần tìm driver.\nChọn thiết bị cụ thể trong danh sách nếu vẫn muốn thử."
                : "Không có thiết bị nào cần tìm driver. Bấm 'Quét thiết bị' để quét lại.");
            return;
        }

        var service = new PcDriverService();
        List<PcDriverPlanItem>? plan = null;
        bool ok = await RunExclusiveAsync("Tìm driver", async ct => plan = await service.PlanAsync(targets, SetStatus, ct));
        if (!ok || plan is null) return;

        var found = plan.Where(p => p.Candidate is not null).ToList();
        var missing = plan.Where(p => p.Candidate is null).ToList();
        foreach (var m in missing) Logger.Instance.Warn($"Không tìm thấy driver cho '{m.Device.Name}': {m.Note}");
        if (found.Count == 0)
        {
            SetStatus($"Không tìm thấy driver nào cho {plan.Count} thiết bị.");
            Info($"Không tìm thấy driver cho {plan.Count} thiết bị.\nĐặt driver của hãng (thư mục chứa .inf) vào thư mục 'Drivers' cạnh PrinterTool.exe rồi thử lại.");
            return;
        }

        if (!ConfirmInstall(found, missing.Count)) { SetStatus("Đã bỏ qua cài driver."); Logger.Instance.Info("Người dùng không xác nhận cài driver."); return; }

        List<PcDriverOutcome>? outcomes = null;
        await RunExclusiveAsync("Cài driver", async ct => outcomes = await service.InstallAsync(found, SetStatus, ct));
        if (outcomes is null) return;

        foreach (var o in outcomes)
            Logger.Instance.Info($"KẾT QUẢ '{o.Device.Name}': {(o.Fixed ? "ĐÃ SỬA" : o.InstallOk ? "đã cài, còn lỗi" : "THẤT BẠI")} — {o.Message}");
        int fixedCount = outcomes.Count(o => o.Fixed);
        SetStatus($"Cài xong: {fixedCount}/{outcomes.Count} thiết bị hết lỗi.");
        await ScanAsync();
        var lines = outcomes.Take(20).Select(o => $"{(o.Fixed ? "[OK]  " : o.InstallOk ? "[...] " : "[LỖI] ")}{o.Device.Name}: {o.Message}");
        Info($"Kết quả: {fixedCount}/{outcomes.Count} thiết bị hết lỗi.\n\n" + string.Join("\n", lines) +
             (outcomes.Any(o => o.RebootRequired) ? "\n\nCẦN KHỞI ĐỘNG LẠI Windows để hoàn tất." : ""), "Driver máy tính");
    }

    private static bool ConfirmInstall(List<PcDriverPlanItem> found, int missingCount)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Tìm thấy driver cho {found.Count} thiết bị" + (missingCount > 0 ? $" (còn {missingCount} thiết bị không tìm thấy)." : "."));
        sb.AppendLine("Driver sẽ được THÊM vào Windows (pnputil /add-driver /install); không gỡ driver nào.");
        sb.AppendLine();
        foreach (var p in found.Take(15))
        {
            var c = p.Candidate!;
            sb.AppendLine($"• {p.Device.Name}");
            sb.AppendLine($"    Nguồn: {c.SourceText} | Phiên bản: {c.Version ?? "?"} | Ngày: {(c.Date is { } dt ? dt.ToString("yyyy-MM-dd") : "?")}");
        }
        if (found.Count > 15) sb.AppendLine($"… và {found.Count - 15} thiết bị khác (xem log).");
        sb.AppendLine().Append("Cài tất cả?");
        return MessageBox.Show(sb.ToString(), "Xác nhận cài driver", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
    }

    // ------------------------------------------------------------ sao lưu / khôi phục

    private async Task BackupAsync()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Chọn thư mục để sao lưu driver (thư mục mặc định đã chọn sẵn)",
            UseDescriptionForTitle = true, ShowNewFolderButton = true,
        };
        string def = BackupNaming.DefaultFolderNow();
        dlg.InitialDirectory = Path.GetDirectoryName(def) ?? "";
        dlg.SelectedPath = Directory.Exists(def) ? def : Path.GetDirectoryName(def) ?? "";
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        string target = dlg.SelectedPath;
        // Người dùng chọn thư mục gốc có sẵn (không phải thư mục đặt tên sẵn) → tạo thư mục con theo quy ước.
        if (!string.Equals(target.TrimEnd('\\'), def.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) && Directory.Exists(target)
            && Directory.EnumerateFileSystemEntries(target).Any())
        {
            var sub = Path.Combine(target, BackupNaming.FolderName(Environment.MachineName, DateTime.Now));
            if (MessageBox.Show($"Thư mục đã chọn không trống.\nSao lưu vào thư mục con:\n{sub}\n?", "Sao lưu driver", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            target = sub;
        }

        BackupResult? res = null;
        await RunExclusiveAsync("Sao lưu driver", async ct =>
        {
            res = await new PcDriverBackupService().ExportAsync(target, SetStatus, ct);
            if (!string.IsNullOrWhiteSpace(res.RawOutput)) Logger.Instance.Info("Output:" + Environment.NewLine + Truncate(res.RawOutput));
        });
        if (res is null) return;
        SetStatus(res.Message);
        if (res.Success) Info(res.Message, "Sao lưu driver"); else Warn(res.Message);
    }

    private async Task RestoreAsync()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Chọn thư mục sao lưu driver cần khôi phục",
            UseDescriptionForTitle = true, ShowNewFolderButton = false,
        };
        string def = BackupNaming.DefaultFolderNow();
        if (Directory.Exists(Path.GetDirectoryName(def))) dlg.InitialDirectory = Path.GetDirectoryName(def)!;
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        string folder = dlg.SelectedPath;
        var (inf, folders, bytes) = PcDriverBackupService.Measure(folder);
        if (inf == 0) { Warn("Thư mục này không có file .inf nào — không phải bản sao lưu driver."); return; }
        if (MessageBox.Show($"Khôi phục driver từ:\n{folder}\n\n{folders} gói, {inf} file INF, {PcDriverBackupService.FormatBytes(bytes)}.\n" +
                            "Driver sẽ được THÊM vào Windows (pnputil /add-driver /subdirs /install), không gỡ driver nào.\n\nTiếp tục?",
                "Xác nhận khôi phục driver", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        RestoreResult? res = null;
        await RunExclusiveAsync("Khôi phục driver", async ct =>
        {
            res = await new PcDriverBackupService().RestoreAsync(folder, SetStatus, ct);
            Logger.Instance.Info("Output pnputil:" + Environment.NewLine + Truncate(res.RawOutput));
        });
        if (res is null) return;
        SetStatus(res.Message);
        if (res.Success) Info(res.Message + (res.RebootRequired ? "" : "\n\nBấm 'Quét thiết bị' để kiểm tra lại."), "Khôi phục driver");
        else Warn(res.Message + "\n\nXem log để biết chi tiết từng gói.");
    }

    private static string Truncate(string s) => s.Length <= 6000 ? s : s[..3000] + "\n...\n" + s[^3000..];
}
