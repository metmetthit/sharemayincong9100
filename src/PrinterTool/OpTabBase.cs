using PrinterTool.Core.Infrastructure;

namespace PrinterTool;

/// <summary>Ô log dùng chung: hiển thị mọi dòng Logger.</summary>
public sealed class LogView : UserControl
{
    private readonly TextBox _box = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
        Font = new Font("Consolas", 9F), BackColor = Color.White, WordWrap = true,
    };

    public LogView()
    {
        Controls.Add(_box);
        Logger.Instance.LineLogged += OnLine;
    }

    private void OnLine(LogLevel level, string line)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (_box.TextLength > 200_000) _box.Text = _box.Text[^100_000..];
                _box.AppendText(line + Environment.NewLine);
            });
        }
        catch (InvalidOperationException) { /* form đang đóng */ }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Logger.Instance.LineLogged -= OnLine;
        base.Dispose(disposing);
    }
}

/// <summary>Nền chung cho tab: chạy 1 thao tác tại một thời điểm, huỷ được, trạng thái, hộp thoại.</summary>
public abstract class OpTabBase : UserControl
{
    protected readonly LogView LogBox = new() { Dock = DockStyle.Fill };
    protected readonly Label StatusLabel = new() { Dock = DockStyle.Bottom, Height = 22, TextAlign = ContentAlignment.MiddleLeft, Text = "Sẵn sàng." };
    protected readonly Button CancelButton_ = new() { Text = "Hủy", AutoSize = true, Enabled = false };
    protected readonly CancellationTokenSource Lifetime = new();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _opCts;
    private readonly List<Control> _busyControls = new();

    protected OpTabBase() => CancelButton_.Click += (_, _) => _opCts?.Cancel();

    protected void RegisterBusyControls(params Control[] controls) => _busyControls.AddRange(controls);

    protected void SetStatus(string text) => OnUi(() => StatusLabel.Text = text);

    protected void OnUi(Action a)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(a); } catch (InvalidOperationException) { } }
        else a();
    }

    protected static void Warn(string text) =>
        MessageBox.Show(text, "PrinterTool", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    protected static void Info(string text, string title = "PrinterTool") =>
        MessageBox.Show(text, title, MessageBoxButtons.OK, MessageBoxIcon.Information);

    protected async Task<bool> RunExclusiveAsync(string title, Func<CancellationToken, Task> work)
    {
        if (!await _gate.WaitAsync(0))
        {
            Warn("Đang có thao tác khác chạy, vui lòng đợi.");
            return false;
        }
        _opCts = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token);
        SetBusy(true, title);
        try
        {
            await work(_opCts.Token);
            // Thao tác không tự đặt trạng thái → không để kẹt "…" (lỗi thanh trạng thái).
            OnUi(() => { if (StatusLabel.Text == $"{title}...") StatusLabel.Text = $"{title}: xong."; });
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
            OnUi(() => Warn($"{title} thất bại:\n{ex.Message}"));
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
            foreach (var c in _busyControls) c.Enabled = !busy;
            CancelButton_.Enabled = busy;
            if (busy) StatusLabel.Text = $"{title}...";
        });
    }

    public virtual void Shutdown() => Lifetime.Cancel();
}
