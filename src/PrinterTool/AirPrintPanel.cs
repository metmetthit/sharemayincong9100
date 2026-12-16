using System.ServiceProcess;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Ipp;
using PrinterTool.Core.Server;
using PrinterTool.UI.Controls;

namespace PrinterTool;

/// <summary>
/// Khung "In bằng nút In của điện thoại (AirPrint / Mopria)" (D31) trong tab "In từ điện thoại":
/// công tắc + MỘT dòng trạng thái + cảnh báo không có PIN + tên các máy in đang được quảng bá. Không cuộn ở 1000x700, 100% và 125% DPI.
/// </summary>
public sealed class AirPrintPanel : UserControl
{
    private readonly Func<string, Func<CancellationToken, Task>, Task<bool>> _run;
    private readonly ToggleSwitch _switch = new() { Margin = new Padding(2, 2, 8, 2) };
    private readonly Label _title = new() { Text = "Bật AirPrint / Mopria", AutoSize = true, Font = new Font("Segoe UI", 10F, FontStyle.Bold), Margin = new Padding(0, 3, 0, 0) };
    private readonly Label _status = new() { AutoSize = false, Height = 20, AutoEllipsis = true, Dock = DockStyle.Top, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(2, 0, 0, 0), Text = "Đang đọc..." };
    private readonly Label _warn = new() { AutoSize = false, Height = 20, AutoEllipsis = true, Dock = DockStyle.Top, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(2, 0, 0, 0), ForeColor = Color.DarkOrange, Text = "Không có PIN: ai cùng mạng cũng in được." };

    private readonly Label _names = new() { AutoSize = false, Height = 40, AutoEllipsis = true, Dock = DockStyle.Top, TextAlign = ContentAlignment.TopLeft, Padding = new Padding(2, 2, 0, 0), ForeColor = Color.DimGray };

    public AirPrintPanel(Func<string, Func<CancellationToken, Task>, Task<bool>> runExclusive)
    {
        _run = runExclusive;
        Height = LogicalToDeviceUnits(118);
        _names.Height = LogicalToDeviceUnits(36);
        _status.Height = _warn.Height = LogicalToDeviceUnits(22);
        _switch.AccessibleName = "In bằng nút In của điện thoại (AirPrint / Mopria)";

        var head = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Top };
        head.Controls.Add(_switch);
        head.Controls.Add(_title);

        // Thứ tự Add: control Add SAU nằm TRÊN (Dock.Top) → thêm ngược để head ở trên cùng.
        Controls.Add(_names);
        Controls.Add(_warn);
        Controls.Add(_status);
        Controls.Add(head);

        _switch.Toggled += async (_, _) => await OnToggledAsync(_switch.Checked);
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var st = await AirPrintAdmin.GetStatusAsync(ct, checkFirewall: false);
        ServiceControllerStatus? svc = null;
        try { svc = await ServiceManager.GetStatusAsync(ct); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        if (IsDisposed) return;
        void Apply()
        {
            _switch.Checked = st.Enabled;
            string text = st.Summary;
            bool ok = st.Enabled && st.Listening && st.Mdns is { Error: null, Advertised: > 0 };
            if (st.Enabled && !st.Listening && svc != ServiceControllerStatus.Running)
                text = "Service chưa chạy — bấm 'Bật phát máy in'.";
            _status.Text = text;
            _status.ForeColor = !st.Enabled ? Color.DimGray : ok ? Color.ForestGreen : st.ConfigError is not null || st.Mdns?.Error is not null ? Color.Firebrick : Color.DarkOrange;
            _warn.Visible = st.Enabled;
            var inst = st.Mdns?.Instances ?? new List<string>();
            _names.Text = !st.Enabled ? "" : inst.Count == 0 ? "Chưa quảng bá máy in nào." : "Điện thoại sẽ thấy: " + string.Join("; ", inst);
        }
        if (InvokeRequired) BeginInvoke(Apply); else Apply();
    }

    private async Task OnToggledAsync(bool on)
    {
        if (on && MessageBox.Show(
                "Bật in bằng nút In của điện thoại (AirPrint / Mopria)?\n\nKhông có PIN: bất kỳ ai cùng mạng (Wi-Fi/LAN) với máy chủ đều in được lên các máy in đang chia sẻ.\nChỉ bật ở mạng nội bộ tin cậy.",
                "AirPrint / Mopria", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            _switch.Checked = false;
            return;
        }
        AirPrintAdminResult? res = null;
        string? warn = null;
        bool done = await _run(on ? "Bật AirPrint / Mopria" : "Tắt AirPrint / Mopria", async ct =>
        {
            if (on)
            {
                res = await AirPrintAdmin.EnableAsync(ct);
                var svc = await ServiceManager.GetStatusAsync(ct);
                if (svc == ServiceControllerStatus.Running)
                {
                    SetStatusText("Đang chờ service mở cổng 631...");
                    if (!await AirPrintAdmin.WaitListeningAsync(TimeSpan.FromSeconds(8), true, ct))
                        warn = $"Service đang chạy nhưng chưa mở cổng {ServerConstants.IppPort} — có thể là bản service cũ hoặc cổng bị chương trình khác chiếm. Hãy bấm 'Bật phát máy in' để cập nhật service rồi thử lại.";
                }
                else warn = "Service phát máy in chưa chạy. Hãy bấm 'Bật phát máy in' — AirPrint chỉ hoạt động khi service chạy.";
                if (SharedCount() == 0)
                    warn = (warn is null ? "" : warn + "\n\n") + "Chưa có máy in nào được chia sẻ (tick 'Chia sẻ' rồi bấm 'Bật phát máy in'); điện thoại sẽ không thấy máy in nào.";
            }
            else
            {
                res = await AirPrintAdmin.DisableAsync(ct);
                await AirPrintAdmin.WaitListeningAsync(TimeSpan.FromSeconds(6), false, ct);
            }
        });
        await RefreshAsync();
        if (!done) return;
        if (res is { Ok: false }) MessageBox.Show(res.Message, "AirPrint / Mopria", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        else if (warn is not null) MessageBox.Show(warn, "AirPrint / Mopria", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void SetStatusText(string text) { if (!IsDisposed) BeginInvoke(() => _status.Text = text); }

    private static int SharedCount()
    {
        try { return ServerConfig.Load().Count(e => e.Enabled); }
        catch (Exception ex) when (ex is InvalidDataException or IOException) { return 0; }
    }
}
