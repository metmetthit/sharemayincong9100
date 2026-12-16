using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Security;

namespace PrinterTool.AppLockUi;

/// <summary>Hộp thoại nhập mật khẩu hiện trước MainForm. OK = đã mở khoá; Cancel (Thoát / đóng) = thoát app.</summary>
internal sealed class UnlockForm : Form
{
    private readonly AppLockService _svc;
    private readonly TextBox _pw = new() { UseSystemPasswordChar = true, MaxLength = 256 };
    private readonly Label _status = new() { ForeColor = Color.DimGray, Margin = new Padding(0, 8, 0, 0) };
    private readonly Button _ok = new() { Text = "Mở khoá", AutoSize = true, MinimumSize = new Size(90, 28) };
    private readonly Button _exit = new() { Text = "Thoát", AutoSize = true, MinimumSize = new Size(90, 28), DialogResult = DialogResult.Cancel };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private DateTime _lockoutEnd = DateTime.MinValue; // UtcNow
    private bool _busy;

    public UnlockForm(AppLockService svc)
    {
        _svc = svc;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9F);
        Text = "PrinterTool — Nhập mật khẩu";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false; MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        AcceptButton = _ok;
        CancelButton = _exit;

        var prompt = new Label { Text = "Nhập mật khẩu để dùng PrinterTool:", AutoSize = true, Margin = new Padding(0, 0, 0, 6) };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 12, 0, 0), WrapContents = false };
        buttons.Controls.Add(_exit);
        buttons.Controls.Add(_ok);
        _pw.Dock = DockStyle.Fill;
        _status.MaximumSize = new Size(0, 0);
        _status.AutoSize = false;
        _status.Dock = DockStyle.Fill;
        _status.Height = 34;

        var layout = new TableLayoutPanel { ColumnCount = 1, RowCount = 4, Dock = DockStyle.Fill, Padding = new Padding(16, 14, 16, 14) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(prompt, 0, 0);
        layout.Controls.Add(_pw, 0, 1);
        layout.Controls.Add(_status, 0, 2);
        layout.Controls.Add(buttons, 0, 3);
        Controls.Add(layout);
        ClientSize = new Size(380, 180); // thiết kế ở 96 DPI; AutoScaleMode.Dpi tự nhân theo 125%/150%

        _ok.Click += async (_, _) => await TryUnlockAsync();
        _timer.Tick += (_, _) => Tick();
        Shown += (_, _) => { ApplyLockoutFromState(); _pw.Focus(); };
        FormClosed += (_, _) => { _timer.Stop(); _timer.Dispose(); _pw.Clear(); };
    }

    private void ApplyLockoutFromState()
    {
        var wait = _svc.LockoutRemaining();
        if (wait > TimeSpan.Zero) BeginLockout(wait);
        else
        {
            int left = _svc.RemainingAttempts();
            if (left < AppLockService.MaxAttempts) _status.Text = $"Còn {left} lần thử.";
        }
    }

    private void BeginLockout(TimeSpan wait)
    {
        _lockoutEnd = DateTime.UtcNow + wait;
        _pw.Enabled = false; _ok.Enabled = false;
        _pw.Clear();
        _status.ForeColor = Color.Firebrick;
        Tick();
        _timer.Start();
    }

    private void Tick()
    {
        double sec = (_lockoutEnd - DateTime.UtcNow).TotalSeconds;
        if (sec > 0)
        {
            _status.Text = $"Nhập sai quá {AppLockService.MaxAttempts} lần. Thử lại sau {Math.Ceiling(sec):0} giây.";
            return;
        }
        _timer.Stop();
        _pw.Enabled = true; _ok.Enabled = true;
        _status.ForeColor = Color.DimGray;
        _status.Text = "Hết thời gian chờ — mời nhập lại mật khẩu.";
        _pw.Focus();
    }

    private async Task TryUnlockAsync()
    {
        if (_busy || !_pw.Enabled) return;
        _busy = true;
        _ok.Enabled = false; _pw.Enabled = false;
        string text = _pw.Text;
        try
        {
            var r = await Task.Run(() => _svc.TryUnlock(text)); // PBKDF2 ~0,1–0,3 giây: không treo giao diện
            if (r.Outcome == AppLockOutcome.Success)
            {
                Logger.Instance.Info("Mở khoá bằng mật khẩu thành công (GUI), nhớ 8 giờ.");
                DialogResult = DialogResult.OK;
                return;
            }
            Logger.Instance.Warn("Nhập sai mật khẩu (GUI).");
            _pw.Clear();
            if (r.LockoutRemaining > TimeSpan.Zero) { BeginLockout(r.LockoutRemaining); return; }
            _status.ForeColor = Color.Firebrick;
            _status.Text = $"Sai mật khẩu (còn {r.RemainingAttempts} lần)";
            _pw.Enabled = true; _ok.Enabled = true; _pw.Focus();
        }
        finally { _busy = false; if (DialogResult != DialogResult.OK && _lockoutEnd <= DateTime.UtcNow) { _pw.Enabled = true; _ok.Enabled = true; } }
    }
}
