using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Server;

namespace PrinterTool;

/// <summary>
/// Tab "In từ điện thoại": gom 2 cách in từ điện thoại lên các máy in đang chia sẻ ở tab "Máy chủ (phát IP)":
/// 1) mã QR + PIN (D30, trang web), 2) nút In có sẵn của iPhone/Android (AirPrint / Mopria, D31, không PIN).
/// Bố cục dùng TableLayoutPanel + hàng AutoSize để không cắt/cuộn ở 1000x700 (100% và 125% DPI).
/// </summary>
public sealed class PhonePrintTab : OpTabBase
{
    private readonly WebPrintPanel _web;
    private readonly AirPrintPanel _air;
    private readonly Label _note = new()
    {
        AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(2, 0, 2, 0),
        Text = NoteText,
    };
    private const string NoteText = "In từ điện thoại dùng các máy in đang được chia sẻ ở tab 'Máy chủ (phát IP)'.";
    private const string HintText = "Chưa có máy in nào được chia sẻ: sang tab 'Máy chủ (phát IP)', tick 'Chia sẻ' rồi bấm 'Bật phát máy in'.";
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 4000 };
    private int _refreshing;
    private readonly Font _regular = new("Segoe UI", 9F);
    private readonly Font _bold = new("Segoe UI", 9F, FontStyle.Bold);

    public PhonePrintTab()
    {
        LogBox.Dispose(); // tab này không hiện log (log nằm ở tab Máy chủ); gỡ đăng ký sự kiện Logger
        _web = new WebPrintPanel((t, w) => RunExclusiveAsync(t, w)) { Dock = DockStyle.Top };
        _air = new AirPrintPanel((t, w) => RunExclusiveAsync(t, w)) { Dock = DockStyle.Top };

        var gWeb = Group("1. In qua mã QR (có PIN): quét mã QR rồi nhập PIN", _web);
        var gAir = Group("2. In bằng nút In của điện thoại (AirPrint / Mopria)", _air);

        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, LogicalToDeviceUnits(24)));
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        table.Controls.Add(_note, 0, 0);
        table.Controls.Add(gWeb, 0, 1);
        table.Controls.Add(gAir, 0, 2);

        Controls.Add(table);
        Controls.Add(StatusLabel);

        RegisterBusyControls(_web, _air);

        _timer.Tick += async (_, _) => { if (Visible) await RefreshAllAsync(); };
        VisibleChanged += async (_, _) => { if (Visible && IsHandleCreated) await RefreshAllAsync(); };
        Load += async (_, _) =>
        {
            if (DesignMode) return;
            await RefreshAllAsync();
            _timer.Start();
        };
    }

    private static GroupBox Group(string title, Control child)
    {
        var g = new GroupBox
        {
            Text = title, Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(8, 4, 8, 6), Margin = new Padding(0, 2, 0, 2),
        };
        child.Dock = DockStyle.Top;
        g.Controls.Add(child);
        return g;
    }

    private async Task RefreshAllAsync()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        try
        {
            int shared = 0;
            try { shared = ServerConfig.Load().Count(e => e.Enabled); }
            catch (Exception ex) when (ex is InvalidDataException or IOException) { }
            bool none = shared == 0;
            _note.Text = none ? HintText : NoteText;
            _note.ForeColor = none ? Color.Firebrick : SystemColors.ControlText;
            _note.Font = none ? _bold : _regular;
            try { await _web.RefreshAsync(Lifetime.Token); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Logger.Instance.Warn($"Không đọc được trạng thái In từ điện thoại: {ex.Message}"); }
            try { await _air.RefreshAsync(Lifetime.Token); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Logger.Instance.Warn($"Không đọc được trạng thái AirPrint: {ex.Message}"); }
        }
        catch (OperationCanceledException) { }
        finally { Interlocked.Exchange(ref _refreshing, 0); }
    }

    public override void Shutdown()
    {
        _timer.Stop();
        base.Shutdown();
    }
}
