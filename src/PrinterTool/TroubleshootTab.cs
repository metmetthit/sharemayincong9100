using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Troubleshoot;
using PrinterTool.UI.Controls;

namespace PrinterTool;

/// <summary>Tab "Sửa lỗi in" (D25): tình trạng máy in, hàng đợi lệnh in, sửa nhanh Spooler.</summary>
public sealed class TroubleshootTab : OpTabBase
{
    private readonly DataGridView _printers = MakeGrid();
    private readonly DataGridView _jobs = MakeGrid();
    private readonly Button _btnOnline = new() { Text = "Bỏ Offline / Tiếp tục in", AutoSize = true };
    private readonly Button _btnDelJob = new() { Text = "Xoá lệnh đã chọn", AutoSize = true };
    private readonly Button _btnClear = new() { Text = "Xoá hết lệnh của máy in đang chọn", AutoSize = true };
    private readonly Button _btnRefresh = new() { Text = "Làm mới", AutoSize = true };
    private readonly ToggleSwitch _auto = new() { Checked = true };
    private readonly Button _btnRestart = new() { Text = "Khởi động lại dịch vụ in", AutoSize = true };
    private readonly Button _btnSpool = new() { Text = "Xoá lệnh kẹt + dọn spool", AutoSize = true };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 3000 };
    private readonly RefreshGuard _guard = new();
    private IReadOnlyList<PrintJobInfo> _jobList = Array.Empty<PrintJobInfo>();

    private static DataGridView MakeGrid() => new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        BackgroundColor = SystemColors.Window,
    };

    public TroubleshootTab()
    {
        _printers.Columns.Add("name", "Máy in");
        _printers.Columns.Add("status", "Trạng thái");
        foreach (var h in new[] { ("printer", "Máy in"), ("doc", "Tài liệu"), ("sender", "Máy gửi"), ("status", "Trạng thái"), ("kb", "Dung lượng (KB)"), ("pages", "Trang"), ("time", "Thời gian") })
            _jobs.Columns.Add(h.Item1, h.Item2);

        var gp = new GroupBox { Text = "Máy in", Dock = DockStyle.Top, Height = 170 };
        var pb = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true };
        pb.Controls.Add(_btnOnline);
        gp.Controls.Add(_printers);
        gp.Controls.Add(pb);

        var gq = new GroupBox { Text = "Lệnh in đang chờ", Dock = DockStyle.Fill };
        var qb = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true };
        var autoLabel = new Label { Text = "Tự làm mới (3 giây)", AutoSize = true, Margin = new Padding(12, 8, 0, 0) };
        _auto.AccessibleName = "Tự làm mới (3 giây)";
        qb.Controls.AddRange(new Control[] { _btnDelJob, _btnClear, _btnRefresh, _auto, autoLabel });
        gq.Controls.Add(_jobs);
        gq.Controls.Add(qb);

        var gf = new GroupBox { Text = "Sửa nhanh", Dock = DockStyle.Bottom, AutoSize = true };
        var fb = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        fb.Controls.AddRange(new Control[] { _btnRestart, _btnSpool, CancelButton_ });
        gf.Controls.Add(fb);

        LogBox.Dock = DockStyle.Bottom;
        LogBox.Height = 130;

        Controls.Add(gq);
        Controls.Add(gp);
        Controls.Add(gf);
        Controls.Add(LogBox);
        Controls.Add(StatusLabel);
        RegisterBusyControls(_btnOnline, _btnDelJob, _btnClear, _btnRefresh, _btnRestart, _btnSpool);

        _btnRefresh.Click += async (_, _) => await RefreshDataAsync();
        _btnOnline.Click += async (_, _) => await OnlineAsync();
        _btnDelJob.Click += async (_, _) => await DeleteJobAsync();
        _btnClear.Click += async (_, _) => await ClearPrinterAsync();
        _btnRestart.Click += async (_, _) => await RestartAsync();
        _btnSpool.Click += async (_, _) => await SpoolAsync();
        _auto.Toggled += (_, _) => UpdateTimer();
        _timer.Tick += async (_, _) => await RefreshDataAsync();
        VisibleChanged += async (_, _) =>
        {
            UpdateTimer();
            if (Visible && !DesignMode) await RefreshDataAsync();
        };
    }

    private void UpdateTimer()
    {
        if (_auto.Checked && Visible && !Lifetime.IsCancellationRequested) { _guard.Start(); _timer.Start(); }
        else { _timer.Stop(); }
    }

    private string? SelectedPrinter => _printers.CurrentRow?.Cells[0].Value as string
        ?? (_jobs.CurrentRow is { Index: >= 0 } r && r.Index < _jobList.Count ? _jobList[r.Index].PrinterName : null);

    /// <summary>Đọc lại dữ liệu; không chạy chồng; giữ lựa chọn hiện tại.</summary>
    private async Task RefreshDataAsync()
    {
        if (!_guard.TryEnter()) return;
        try
        {
            var health = await PrintQueueService.ListPrinterHealthAsync(Lifetime.Token);
            var jobs = await PrintQueueService.ListJobsAsync(Lifetime.Token);
            if (IsDisposed || Lifetime.IsCancellationRequested) return;
            string? selP = _printers.CurrentRow?.Cells[0].Value as string;
            (string, int)? selJ = _jobs.CurrentRow is { Index: >= 0 } cr && cr.Index < _jobList.Count ? (_jobList[cr.Index].PrinterName, _jobList[cr.Index].JobId) : null;

            _jobList = jobs;
            _printers.Rows.Clear();
            foreach (var p in health)
            {
                int i = _printers.Rows.Add(p.Name, p.Status);
                _printers.Rows[i].Cells[1].Style.ForeColor = p.Level switch { HealthLevel.Ok => Color.ForestGreen, HealthLevel.Busy => Color.RoyalBlue, HealthLevel.Warn => Color.DarkOrange, _ => Color.Firebrick };
                if (p.Name == selP) _printers.CurrentCell = _printers.Rows[i].Cells[0];
            }
            _jobs.Rows.Clear();
            foreach (var j in jobs)
            {
                int i = _jobs.Rows.Add(j.PrinterName, j.Document, j.Sender, j.Status.Length == 0 ? "Đang chờ" : j.Status,
                    (j.SizeBytes / 1024).ToString(), j.TotalPages > 0 ? $"{j.PagesPrinted}/{j.TotalPages}" : "", j.Submitted?.ToString("HH:mm:ss") ?? "");
                if (selJ is { } s && s.Item1 == j.PrinterName && s.Item2 == j.JobId) _jobs.CurrentCell = _jobs.Rows[i].Cells[0];
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Logger.Instance.Warn("Không đọc được hàng đợi in: " + ex.Message); }
        finally { _guard.Release(); }
    }

    private async Task OnlineAsync()
    {
        string? p = _printers.CurrentRow?.Cells[0].Value as string;
        if (p is null) { Warn("Hãy chọn một máy in trong bảng 'Máy in'."); return; }
        await RunExclusiveAsync("Bỏ Offline / Tiếp tục in", async ct =>
        {
            var r = await PrintQueueService.SetOnlineAsync(p, ct);
            Logger.Instance.Info($"'{p}': {r.Message}");
        });
        await RefreshDataAsync();
    }

    private async Task DeleteJobAsync()
    {
        if (_jobs.CurrentRow is not { Index: >= 0 } r || r.Index >= _jobList.Count) { Warn("Hãy chọn một lệnh in."); return; }
        var j = _jobList[r.Index];
        if (MessageBox.Show($"Xoá lệnh in '{j.Document}' của máy in '{j.PrinterName}'?", "Xoá lệnh in", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        await RunExclusiveAsync("Xoá lệnh in", async ct =>
        {
            var res = await PrintQueueService.DeleteJobAsync(j.PrinterName, j.JobId, ct);
            Logger.Instance.Info($"Xoá lệnh {j.JobId}: {res.Message}");
            if (!res.Ok) OnUi(() => Warn(res.Message));
        });
        await RefreshDataAsync();
    }

    private async Task ClearPrinterAsync()
    {
        string? p = SelectedPrinter;
        if (p is null) { Warn("Hãy chọn một máy in (hoặc một lệnh in)."); return; }
        if (MessageBox.Show($"Xoá HẾT lệnh in đang chờ của máy in '{p}'?", "Xoá hết lệnh", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        await RunExclusiveAsync("Xoá hết lệnh của máy in", async ct =>
        {
            var res = await PrintQueueService.ClearPrinterAsync(p, ct);
            Logger.Instance.Info($"'{p}': {res.Message}");
            if (!res.Ok) OnUi(() => Warn(res.Message));
        });
        await RefreshDataAsync();
    }

    private async Task RestartAsync()
    {
        if (MessageBox.Show("Khởi động lại dịch vụ in (Spooler)? Máy in sẽ ngừng trong vài giây. Dịch vụ phát máy in của PrinterTool sẽ được bật lại nếu đã cài.",
                "Khởi động lại dịch vụ in", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        RepairResult? res = null;
        await RunExclusiveAsync("Khởi động lại dịch vụ in", async ct => res = await PrintQueueService.RestartSpoolerAsync(ct));
        Report(res);
        await RefreshDataAsync();
    }

    private async Task SpoolAsync()
    {
        if (MessageBox.Show("Dừng Spooler, XOÁ MỌI lệnh in đang chờ trên máy này (của tất cả máy in, kể cả máy trạm gửi tới) rồi chạy lại.\n\nCác lệnh đang chờ sẽ MẤT. Tiếp tục?",
                "Xoá lệnh kẹt + dọn spool", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        RepairResult? res = null;
        await RunExclusiveAsync("Dọn spool", async ct => res = await PrintQueueService.ClearSpoolAsync(ct));
        Report(res);
        await RefreshDataAsync();
    }

    private static void Report(RepairResult? r)
    {
        if (r is null) return;
        MessageBox.Show(string.Join("\n", r.Steps), r.Ok ? "Hoàn tất" : "Có bước lỗi", MessageBoxButtons.OK, r.Ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    public override void Shutdown()
    {
        _guard.Stop();
        _timer.Stop();
        base.Shutdown();
    }
}
