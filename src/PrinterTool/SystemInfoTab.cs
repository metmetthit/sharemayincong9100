using System.Diagnostics;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.SystemInfo;
using PrinterTool.UI.Controls;

namespace PrinterTool;

/// <summary>
/// Trang "Cấu hình máy" (D33): 5 đồng hồ trực tiếp + thẻ thông tin phần cứng/OS, xuất Excel/PDF/sao chép.
/// Nhanh mặc định: trang hiện ngay với "Đang đọc…", mỗi mục hiện khi xong (quét song song ở luồng nền), đồng hồ chỉ chạy khi trang hiện và cửa sổ không thu nhỏ.
/// </summary>
public sealed class SystemInfoTab : OpTabBase
{
    private readonly GaugeControl _gCpu = new() { Title = "CPU", Dock = DockStyle.Fill };
    private readonly GaugeControl _gRam = new() { Title = "RAM", Dock = DockStyle.Fill };
    private readonly GaugeControl _gGpu = new() { Title = "GPU", Dock = DockStyle.Fill };
    private readonly GaugeControl _gNet = new() { Title = "Mạng", Dock = DockStyle.Fill };
    private readonly GaugeControl _gDisk = new() { Title = "Ổ cứng", Dock = DockStyle.Fill };
    private readonly Button _btnScan = new() { Text = "Quét lại", AutoSize = true };
    private readonly Button _btnCopy = new() { Text = "Sao chép", AutoSize = true };
    private readonly Button _btnXlsx = new() { Text = "Xuất Excel", AutoSize = true };
    private readonly Button _btnPdf = new() { Text = "Xuất PDF", AutoSize = true };
    private readonly Panel _scroll = new() { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.FromArgb(243, 244, 247) };
    private readonly Panel _canvas = new() { BackColor = Color.FromArgb(243, 244, 247) };
    private readonly Dictionary<string, InfoCard> _cards = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private PerfSampler? _sampler;
    private Task? _samplerInit;
    private bool _sampling, _started, _firstGaugeLogged;
    private readonly Stopwatch _sinceShown = new();
    private Form? _form;
    private SystemReport? _report;

    public SystemInfoTab()
    {
        AccessibleName = "Cấu hình máy";
        BackColor = Color.White;
        RegisterBusyControls(_btnScan, _btnCopy, _btnXlsx, _btnPdf);

        var gauges = new TableLayoutPanel { Dock = DockStyle.Top, Height = 150 * DeviceDpi / 96, ColumnCount = 5, RowCount = 1, BackColor = Color.White, Padding = new Padding(6, 4, 6, 0) };
        for (int i = 0; i < 5; i++) gauges.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        gauges.Controls.AddRange(new Control[] { _gCpu, _gRam, _gGpu, _gNet, _gDisk });
        foreach (var g in new[] { _gCpu, _gRam, _gGpu, _gNet, _gDisk }) g.SetValue(0, "…", "Đang đọc…");
        _gGpu.SetValue(0, "—", "", available: false);

        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6, 2, 6, 4), WrapContents = true };
        bar.Controls.AddRange(new Control[] { _btnScan, _btnCopy, _btnXlsx, _btnPdf });
        _btnScan.Click += async (_, _) => await ScanAsync();
        _btnCopy.Click += (_, _) => CopyReport();
        _btnXlsx.Click += async (_, _) => await ExportAsync("xlsx");
        _btnPdf.Click += async (_, _) => await ExportAsync("pdf");

        foreach (var (id, title) in SystemInfoCollector.SectionOrder)
        {
            var c = new InfoCard(title);
            c.MouseEnter += (_, _) => FocusScroll();
            _cards[id] = c;
            _canvas.Controls.Add(c);
        }
        _canvas.MouseEnter += (_, _) => FocusScroll();
        _scroll.Controls.Add(_canvas);
        _scroll.Resize += (_, _) => LayoutCards();

        StatusLabel.Text = "Đang đọc cấu hình…";
        // Thứ tự Dock: Fill thêm đầu tiên, rồi Bottom, rồi Top (cái thêm sau xếp trước).
        Controls.Add(_scroll);
        Controls.Add(StatusLabel);
        Controls.Add(bar);
        Controls.Add(gauges);

        _timer.Tick += (_, _) => TickSample();
        Load += (_, _) =>
        {
            if (DesignMode || _started) return;
            _started = true;
            _sinceShown.Start();
            _form = FindForm();
            if (_form is not null) { _form.SizeChanged += OnFormStateChanged; _form.VisibleChanged += OnFormStateChanged; }
            LayoutCards();
            _ = ScanAsync();
            BeginInvoke(new Action(UpdateTimerState));   // lúc Load, Visible có thể chưa true → kiểm tra lại sau khi hiện xong
        };
        VisibleChanged += (_, _) => UpdateTimerState();
    }

    private void FocusScroll() { if (!_scroll.Focused && Visible) _scroll.Focus(); }

    // ------------------------------------------------------------------ bố cục thẻ (2 cột, xếp vào cột thấp hơn)
    private void LayoutCards()
    {
        if (_scroll.ClientSize.Width <= 0) return;
        int dpi = DeviceDpi, gap = 10 * dpi / 96, sb = 18 * dpi / 96;
        int width = _scroll.ClientSize.Width - sb;
        bool two = width >= 640 * dpi / 96;
        int cols = two ? 2 : 1;
        int colW = (width - gap * (cols + 1)) / cols;
        var heights = new int[cols];
        for (int i = 0; i < cols; i++) heights[i] = gap;
        _canvas.SuspendLayout();
        foreach (var (id, _) in SystemInfoCollector.SectionOrder)
        {
            var card = _cards[id];
            int col = 0;
            for (int i = 1; i < cols; i++) if (heights[i] < heights[col]) col = i;
            int h = card.MeasureHeight(colW);
            card.SetBounds(gap + col * (colW + gap), heights[col], colW, h);
            heights[col] += h + gap;
        }
        int total = heights.Max();
        _canvas.SetBounds(0, 0, width, total);
        _canvas.ResumeLayout();
        _scroll.AutoScrollMinSize = new Size(0, total);
    }

    // ------------------------------------------------------------------ quét thông tin
    private async Task ScanAsync()
    {
        await RunExclusiveAsync("Quét cấu hình", async ct =>
        {
            OnUi(() => { foreach (var c in _cards.Values) c.SetLoading(); LayoutCards(); });
            var sw = Stopwatch.StartNew();
            var rep = await SystemInfoCollector.ScanAsync(sec => OnUi(() => ApplySection(sec)), ct);
            _report = rep;
            SetStatus($"Đã đọc xong cấu hình trong {sw.ElapsedMilliseconds} ms ({rep.CreatedAt:HH:mm:ss}).");
        });
    }

    private void ApplySection(ReportSection s)
    {
        if (!_cards.TryGetValue(s.Id, out var card)) return;
        card.SetRows(s.Rows);
        LayoutCards();
    }

    // ------------------------------------------------------------------ xuất báo cáo
    private bool HasReport()
    {
        if (_report is not null) return true;
        Info("Chưa đọc xong cấu hình, vui lòng đợi vài giây rồi thử lại.");
        return false;
    }

    private void CopyReport()
    {
        if (!HasReport()) return;
        try { Clipboard.SetText(ReportWriters.ToText(_report!)); SetStatus("Đã sao chép báo cáo vào Clipboard."); }
        catch (Exception ex) { Logger.Instance.Warn("Sao chép báo cáo lỗi: " + ex.Message); Warn("Không sao chép được: " + ex.Message); }
    }

    private async Task ExportAsync(string kind)
    {
        if (!HasReport()) return;
        var rep = _report!;
        bool pdf = kind == "pdf";
        if (pdf && !PdfExport.IsPdfPrinterAvailable())
        {
            Warn("Máy này không có máy in \"Microsoft Print to PDF\", nên không xuất PDF được.\n\nHãy dùng \"Xuất Excel\" hoặc \"Sao chép\" thay thế.");
            return;
        }
        using var dlg = new SaveFileDialog
        {
            Title = pdf ? "Xuất PDF" : "Xuất Excel",
            Filter = pdf ? "PDF (*.pdf)|*.pdf" : "Excel (*.xlsx)|*.xlsx",
            FileName = rep.DefaultFileName() + (pdf ? ".pdf" : ".xlsx"),
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
        string path = dlg.FileName;
        bool ok = await RunExclusiveAsync(pdf ? "Xuất PDF" : "Xuất Excel", ct => Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            if (pdf) PdfExport.Export(rep, path); else ReportWriters.ToExcel(rep, path);
            Logger.Instance.Info($"Cấu hình máy: xuất {(pdf ? "PDF" : "Excel")} {sw.ElapsedMilliseconds} ms → {path}");
        }, ct));
        if (ok)
        {
            SetStatus("Đã lưu: " + path);
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); } catch { }
        }
    }

    // ------------------------------------------------------------------ đồng hồ: chỉ chạy khi trang hiện và cửa sổ không thu nhỏ
    private bool ShouldRun => _started && Visible && IsHandleCreated && !IsDisposed && (_form is null || (_form.WindowState != FormWindowState.Minimized && _form.Visible));

    private void OnFormStateChanged(object? s, EventArgs e) => UpdateTimerState();

    private void UpdateTimerState()
    {
        if (ShouldRun)
        {
            if (_timer.Enabled) return;
            _timer.Start();
            if (_samplerInit is null) _samplerInit = WarmUpAsync();
        }
        else _timer.Stop();
    }

    private async Task WarmUpAsync()
    {
        var s = new PerfSampler();
        try
        {
            await Task.Run(s.Init);
            if (IsDisposed) { s.Dispose(); return; }
            _sampler = s;
            await Task.Delay(500);   // bộ đếm cần 2 mẫu cách nhau để ra giá trị đầu tiên
            TickSample();
        }
        catch (Exception ex) { Logger.Instance.Warn("Đồng hồ hiệu năng lỗi khởi tạo: " + ex.Message); }
    }

    private async void TickSample()
    {
        var s = _sampler;
        if (s is null || _sampling || !ShouldRun) return;
        _sampling = true;
        try
        {
            s.BaseMhz = SystemInfoCollector.CpuMaxMhz;
            var snap = await Task.Run(s.Sample);
            if (!IsDisposed && ShouldRun) ApplySnapshot(snap);
        }
        catch (Exception ex) { Logger.Instance.Warn("Lấy mẫu hiệu năng lỗi: " + ex.Message); }
        finally { _sampling = false; }
    }

    private void ApplySnapshot(PerfSnapshot p)
    {
        if (!_firstGaugeLogged) { _firstGaugeLogged = true; Logger.Instance.Info($"SystemInfo: đồng hồ có giá trị đầu tiên sau {_sinceShown.ElapsedMilliseconds} ms kể từ khi trang hiện"); }
        _gCpu.SetValue(p.CpuPercent, $"{p.CpuPercent:0}%", p.CpuMhz is { } mhz ? $"{mhz / 1000.0:0.00} GHz" : "");
        double ramPct = p.RamTotal > 0 ? 100.0 * p.RamUsed / p.RamTotal : 0;
        _gRam.SetValue(ramPct, $"{ramPct:0}%", p.RamTotal > 0 ? $"{p.RamUsed / 1073741824.0:0.0} / {p.RamTotal / 1073741824.0:0.0} GB" : "");
        if (p.GpuPercent is { } gp) _gGpu.SetValue(gp, $"{gp:0}%", "Engine 3D"); else _gGpu.SetValue(0, "—", "Không có bộ đếm", available: false);
        double netPct = p.NetLinkBitsPerSec > 0 ? Math.Min(100, p.NetBytesPerSec * 8 * 100.0 / p.NetLinkBitsPerSec) : Math.Min(100, p.NetBytesPerSec / 1048576.0 * 10);
        string rate = SysFormat.Rate(p.NetBytesPerSec);
        _gNet.SetValue(netPct, rate, p.NetLinkBitsPerSec > 0 ? (p.NetLinkBitsPerSec >= 1_000_000_000 ? $"Liên kết {p.NetLinkBitsPerSec / 1e9:0.#} Gbps" : $"Liên kết {p.NetLinkBitsPerSec / 1_000_000} Mbps") : "");
        _gDisk.SetValue(p.DiskPercent, $"{p.DiskPercent:0}%", "Hoạt động");
    }

    public override void Shutdown()
    {
        _timer.Stop();
        _sampler?.Dispose();
        base.Shutdown();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_form is not null) { _form.SizeChanged -= OnFormStateChanged; _form.VisibleChanged -= OnFormStateChanged; }
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }
}
