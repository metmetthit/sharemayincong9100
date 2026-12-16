using System.Text;
using PrinterTool.Core.Cleanup;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool;

/// <summary>Trang "Dọn dẹp": Quét (song song, hiện từng dòng khi xong) → tick → xác nhận → xoá có tiến độ → kết quả từng danh mục.</summary>
public sealed class CleanupTab : OpTabBase
{
    private readonly CleanupService _svc = new();
    private readonly Dictionary<string, CleanupScanResult> _results = new();
    private readonly Dictionary<string, bool> _checked = new();
    private readonly Dictionary<string, string> _outcome = new();

    private readonly Button _btnScan = new() { Text = "Quét", AutoSize = true };
    private readonly Button _btnClean = new() { Text = "Dọn dẹp", AutoSize = true, Enabled = false };
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
        RowHeadersVisible = false, BackgroundColor = Color.White, BorderStyle = BorderStyle.FixedSingle,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false,
        AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells, EditMode = DataGridViewEditMode.EditOnEnter,
    };
    private readonly Label _lblTotal = new() { Dock = DockStyle.Fill, AutoSize = true, Font = new Font("Segoe UI", 10F, FontStyle.Bold), Padding = new Padding(8, 4, 0, 4), Text = "Bấm \"Quét\" để xem có gì dọn được." };
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Fill, Minimum = 0, Maximum = 1000, Height = 14 };
    private bool _scanDone;

    public CleanupTab()
    {
        var title = new Label { Text = "Dọn dẹp máy", AutoSize = true, Font = new Font("Segoe UI", 12F, FontStyle.Bold), Padding = new Padding(8, 8, 0, 0) };
        var note = new Label
        {
            Text = "Chỉ dọn các vị trí rác quen thuộc của Windows (file tạm, cache, báo cáo lỗi...). Không đụng Downloads, Documents, Desktop hay dữ liệu cá nhân. File đang được dùng sẽ tự động bỏ qua.",
            AutoSize = true, MaximumSize = new Size(900, 0), ForeColor = Color.DimGray, Padding = new Padding(8, 2, 0, 4),
        };
        var buttons = new FlowLayoutPanel { AutoSize = true, Padding = new Padding(4), Dock = DockStyle.Fill };
        buttons.Controls.AddRange(new Control[] { _btnScan, _btnClean, CancelButton_ });

        var chk = new DataGridViewCheckBoxColumn { Name = "chk", HeaderText = "", Width = 32, SortMode = DataGridViewColumnSortMode.NotSortable };
        var name = new DataGridViewTextBoxColumn { Name = "name", HeaderText = "Danh mục", Width = 170, ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable, DefaultCellStyle = { Font = new Font("Segoe UI", 9F, FontStyle.Bold), WrapMode = DataGridViewTriState.True } };
        var desc = new DataGridViewTextBoxColumn { Name = "desc", HeaderText = "Mô tả", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = 100, MinimumWidth = 160, ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable, DefaultCellStyle = { WrapMode = DataGridViewTriState.True } };
        var files = new DataGridViewTextBoxColumn { Name = "files", HeaderText = "Số file", Width = 70, ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable, DefaultCellStyle = { Alignment = DataGridViewContentAlignment.TopRight } };
        var size = new DataGridViewTextBoxColumn { Name = "size", HeaderText = "Dung lượng", Width = 90, ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable, DefaultCellStyle = { Alignment = DataGridViewContentAlignment.TopRight } };
        var res = new DataGridViewTextBoxColumn { Name = "res", HeaderText = "Kết quả", Width = 150, ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable, DefaultCellStyle = { WrapMode = DataGridViewTriState.True } };
        _grid.Columns.AddRange(chk, name, desc, files, size, res);
        _grid.CurrentCellDirtyStateChanged += (_, _) => { if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        _grid.CellValueChanged += (_, e) => { if (e.ColumnIndex == 0 && e.RowIndex >= 0) OnCheckChanged(e.RowIndex); };

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 8 };
        // Cột 100% (mặc định AutoSize → bảng rộng theo nội dung, bị cắt mép phải ở cửa sổ 1000px).
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.Resize += (_, _) => note.MaximumSize = new Size(Math.Max(200, layout.ClientSize.Width - 24), 0);
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 16));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 110));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(title, 0, 0);
        layout.Controls.Add(note, 0, 1);
        layout.Controls.Add(buttons, 0, 2);
        layout.Controls.Add(_grid, 0, 3);
        layout.Controls.Add(_lblTotal, 0, 4);
        layout.Controls.Add(_bar, 0, 5);
        layout.Controls.Add(LogBox, 0, 6);
        StatusLabel.Dock = DockStyle.Fill;
        layout.Controls.Add(StatusLabel, 0, 7);
        Controls.Add(layout);
        RegisterBusyControls(_btnScan, _btnClean);

        _btnScan.Click += async (_, _) => await ScanAsync();
        _btnClean.Click += async (_, _) => await CleanAsync();
        // Mở trang lần đầu → tự quét (chỉ đọc, ~1 giây).
        VisibleChanged += async (_, _) => { if (Visible && !_autoScanned) { _autoScanned = true; await ScanAsync(); } };
    }

    private bool _autoScanned;

    /// <summary>Quét (có thể gọi từ ngoài, vd. khi mở trang).</summary>
    public Task ScanAsync() => ScanCoreAsync();

    private async Task ScanCoreAsync()
    {
        await RunExclusiveAsync("Quét", async ct =>
        {
            OnUi(() => { _results.Clear(); _outcome.Clear(); _scanDone = false; _bar.Value = 0; Rebuild(); _lblTotal.Text = "Đang quét..."; });
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var cats = await Task.Run(() => _svc.BuildCategories(), ct);
            var all = await _svc.ScanAsync(cats, r => OnUi(() => { _results[r.Category.Id] = r; if (!_checked.ContainsKey(r.Category.Id)) _checked[r.Category.Id] = DefaultTick(r); Rebuild(); }), ct);
            OnUi(() => { _scanDone = true; Rebuild(); });
            SetStatus($"Quét xong sau {sw.Elapsed.TotalSeconds:0.0} giây: {CleanupFormat.Count(all.Sum(r => r.FileCount))} file, {CleanupFormat.Bytes(all.Sum(r => r.Bytes))}.");
            Logger.Instance.Info($"Dọn dẹp: quét {all.Count} danh mục trong {sw.ElapsedMilliseconds} ms.");
        });
    }

    private static bool DefaultTick(CleanupScanResult r) => r.Category.DefaultChecked && r.Error is null && (r.FileCount > 0 || r.Bytes > 0);

    private bool _rebuilding;

    /// <summary>Dựng lại bảng theo thứ tự dung lượng giảm dần, giữ trạng thái tick.</summary>
    private void Rebuild()
    {
        _rebuilding = true;
        try
        {
            _grid.Rows.Clear();
            foreach (var r in _results.Values.OrderByDescending(r => r.Bytes).ThenBy(r => r.Category.Name))
            {
                var c = r.Category;
                string desc = c.Description;
                if (r.Note is not null) desc += "\n⚠ " + r.Note + ".";
                if (r.Error is not null) desc += "\nLỗi quét: " + r.Error;
                int i = _grid.Rows.Add(_checked.GetValueOrDefault(c.Id), c.Name, desc, CleanupFormat.Count(r.FileCount), CleanupFormat.Bytes(r.Bytes), _outcome.GetValueOrDefault(c.Id, ""));
                _grid.Rows[i].Tag = c.Id;
            }
        }
        finally { _rebuilding = false; }
        UpdateTotal();
    }

    private void OnCheckChanged(int row)
    {
        if (_rebuilding || row >= _grid.Rows.Count) return;
        string id = (string)_grid.Rows[row].Tag!;
        _checked[id] = _grid.Rows[row].Cells[0].Value is true;
        UpdateTotal();
    }

    private List<CleanupScanResult> Selected() =>
        _results.Values.Where(r => _checked.GetValueOrDefault(r.Category.Id) && (r.FileCount > 0 || r.Bytes > 0)).OrderByDescending(r => r.Bytes).ToList();

    private void UpdateTotal()
    {
        if (_results.Count == 0) return;
        long files = _results.Values.Sum(r => r.FileCount), bytes = _results.Values.Sum(r => r.Bytes);
        var sel = Selected();
        _lblTotal.Text = $"Tổng tìm thấy: {CleanupFormat.Count(files)} file, {CleanupFormat.Bytes(bytes)}   |   Đã chọn: {sel.Count} mục, {CleanupFormat.Bytes(sel.Sum(r => r.Bytes))}";
        _btnClean.Enabled = _scanDone && sel.Count > 0 && CancelButton_.Enabled == false;
    }

    private async Task CleanAsync()
    {
        var sel = Selected();
        if (sel.Count == 0) { Info("Chưa chọn mục nào để dọn."); return; }
        var sb = new StringBuilder();
        sb.AppendLine($"Sẽ xoá khoảng {CleanupFormat.Bytes(sel.Sum(r => r.Bytes))} ở {sel.Count} danh mục:");
        sb.AppendLine();
        foreach (var r in sel) sb.AppendLine($" •  {r.Category.Name} — {CleanupFormat.Bytes(r.Bytes)}");
        if (sel.Any(r => r.Category.Kind == CleanupKind.RecycleBin)) sb.AppendLine().AppendLine("Thùng rác sẽ bị xoá VĨNH VIỄN, không khôi phục được.");
        if (sel.Any(r => r.Category.StopServices.Count > 0)) sb.AppendLine().AppendLine("Dịch vụ Windows Update/BITS sẽ tạm dừng rồi bật lại như cũ.");
        sb.AppendLine().Append("Tiếp tục dọn dẹp?");
        if (MessageBox.Show(sb.ToString(), "Xác nhận dọn dẹp", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

        CleanupRunReport? report = null;
        long total = Math.Max(1, sel.Sum(r => r.Bytes));
        var done = new Dictionary<string, long>();
        var progress = new Progress<CleanupProgress>(p =>
        {
            done[p.CategoryId] = p.Freed;
            _bar.Value = (int)Math.Min(1000, done.Values.Sum() * 1000 / total);
            StatusLabel.Text = $"Đang dọn: {p.CategoryName} — đã xoá {CleanupFormat.Count(p.Deleted)} file, {CleanupFormat.Bytes(p.Freed)}" + (p.Skipped > 0 ? $", bỏ qua {CleanupFormat.Count(p.Skipped)} file đang dùng" : "");
        });
        await RunExclusiveAsync("Dọn dẹp", async ct => report = await _svc.RunAsync(sel, progress, ct));
        OnUi(() => _bar.Value = 0);
        if (report is null) return;

        foreach (var r in report.Categories)
        {
            _outcome[r.Id] = r.Error is not null ? "Lỗi: " + r.Error
                : $"Giải phóng {CleanupFormat.Bytes(r.FreedBytes)}" + (r.SkippedFiles > 0 ? $", bỏ qua {CleanupFormat.Count(r.SkippedFiles)} file đang dùng" : "") + (r.Cancelled ? " (đã huỷ giữa chừng)" : "");
            _checked[r.Id] = false;
        }
        Rebuild();
        var msg = new StringBuilder();
        msg.AppendLine(report.Cancelled ? "Đã huỷ giữa chừng. Phần đã làm:" : "Dọn dẹp xong:").AppendLine();
        foreach (var r in report.Categories) msg.AppendLine($" •  {r.Name}: {CleanupFormat.Bytes(r.FreedBytes)}" + (r.SkippedFiles > 0 ? $" (bỏ qua {CleanupFormat.Count(r.SkippedFiles)} file đang dùng)" : "") + (r.Error is not null ? $" — LỖI: {r.Error}" : ""));
        msg.AppendLine().AppendLine($"Tổng đã giải phóng: {CleanupFormat.Bytes(report.FreedBytes)}");
        if (report.DriveDelta is long d) msg.AppendLine($"Dung lượng trống ổ hệ thống: {(d >= 0 ? "tăng " : "giảm ")}{CleanupFormat.Bytes(Math.Abs(d))}");
        SetStatus($"Dọn dẹp xong: giải phóng {CleanupFormat.Bytes(report.FreedBytes)} trong {report.Elapsed.TotalSeconds:0.0} giây.");
        Info(msg.ToString(), "Kết quả dọn dẹp");
    }
}
