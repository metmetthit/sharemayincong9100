using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Network;
using PrinterTool.UI.Controls;

namespace PrinterTool;

/// <summary>Tab "Mạng" (D23): công tắc loại mạng Private/Public và khung IP máy chủ (tĩnh/DHCP).</summary>
public sealed class NetworkTab : OpTabBase
{
    private readonly ToggleSwitch _switch = new() { Margin = new Padding(4, 6, 8, 6) };
    private readonly Label _status = new() { AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
    private readonly Button _btnRefresh = new() { Text = "Làm mới", AutoSize = true };
    private readonly StaticIpPanel _ipPanel;
    private AdapterInfo? _adapter;
    private NetworkCategory _category = NetworkCategory.Unknown;

    public NetworkTab()
    {
        var title = new Label { Text = "Mạng máy chủ", AutoSize = true, Font = new Font("Segoe UI", 12F, FontStyle.Bold), Padding = new Padding(8, 8, 0, 0), Dock = DockStyle.Top };
        var note = new Label { Text = "Máy chủ nên dùng mạng Private và IP tĩnh để máy trạm luôn kết nối được.", AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(8, 2, 0, 4), Dock = DockStyle.Top };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(4) };
        buttons.Controls.AddRange(new Control[] { _btnRefresh, CancelButton_ });

        var section = new Label { Text = "Loại mạng Windows", AutoSize = true, Font = new Font("Segoe UI", 9.5F, FontStyle.Bold), Padding = new Padding(8, 6, 0, 0), Dock = DockStyle.Top };
        var row = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4, Padding = new Padding(8) };
        _switch.AccessibleName = "Loại mạng Private";
        var name = new Label { Text = "Loại mạng Private (máy trạm kết nối được)", AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 8, 12, 0) };
        var desc = new Label { Text = "BẬT = Private, TẮT = Public.", AutoSize = true, ForeColor = Color.Gray, Margin = new Padding(0, 8, 12, 0) };
        row.Controls.Add(_switch, 0, 0);
        row.Controls.Add(name, 1, 0);
        row.Controls.Add(desc, 2, 0);
        row.Controls.Add(_status, 3, 0);

        _ipPanel = new StaticIpPanel((t, w) => RunExclusiveAsync(t, w));
        _ipPanel.Text = ""; // đã có tiêu đề "IP máy chủ" phía trên — tránh lặp
        var ipTitle = new Label { Text = "IP máy chủ", AutoSize = true, Font = new Font("Segoe UI", 9.5F, FontStyle.Bold), Padding = new Padding(8, 6, 0, 0), Dock = DockStyle.Top };

        Controls.Add(LogBox);
        Controls.Add(StatusLabel);
        Controls.Add(_ipPanel);
        Controls.Add(ipTitle);
        Controls.Add(row);
        Controls.Add(section);
        Controls.Add(buttons);
        Controls.Add(note);
        Controls.Add(title);
        RegisterBusyControls(_btnRefresh, _ipPanel);

        _btnRefresh.Click += async (_, _) => await RefreshAsync();
        _switch.Toggled += async (_, _) => await ToggleAsync(_switch.Checked);
        Load += async (_, _) => { if (!DesignMode) await RefreshAsync(); };
    }

    private async Task RefreshAsync()
    {
        await RunExclusiveAsync("Đọc thông tin mạng", async ct =>
        {
            _adapter = await StaticIpManager.GetPrimaryAdapterAsync(ct);
            string? profileName = null;
            _category = NetworkCategory.Unknown;
            if (_adapter is not null)
            {
                _category = await NetworkProfile.GetAsync(_adapter.Index, ct);
                profileName = await NetworkProfile.GetNameAsync(_adapter.Index, ct);
            }
            OnUi(() => RenderCategory(profileName));
            await _ipPanel.RefreshAsync(ct);
        });
    }

    private void RenderCategory(string? profileName)
    {
        bool known = _adapter is not null && _category != NetworkCategory.Unknown;
        string net = profileName is { Length: > 0 } ? $"{_adapter?.Alias} ({profileName})" : _adapter?.Alias ?? "";
        _switch.Checked = _category is NetworkCategory.Private;
        _switch.Enabled = known && _category != NetworkCategory.DomainAuthenticated;
        switch (_category)
        {
            case NetworkCategory.Private: _status.Text = $"Private — {net}"; _status.ForeColor = Color.ForestGreen; break;
            case NetworkCategory.Public: _status.Text = "Public — máy trạm KHÔNG kết nối được"; _status.ForeColor = Color.Firebrick; break;
            case NetworkCategory.DomainAuthenticated: _status.Text = "Domain — do quản trị mạng quyết định"; _status.ForeColor = Color.DimGray; break;
            default: _status.Text = "không xác định"; _status.ForeColor = Color.DimGray; break;
        }
    }

    private async Task ToggleAsync(bool wantPrivate)
    {
        if (_adapter is null) { _switch.Checked = !wantPrivate; return; }
        if (!wantPrivate && MessageBox.Show("Chuyển sang mạng Public: máy trạm sẽ KHÔNG kết nối được tới máy chủ và không in được.\n\nVẫn chuyển?",
                "Chuyển sang Public", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            _switch.Checked = true;
            return;
        }
        _switch.Enabled = false;
        NetworkProfileResult? res = null;
        await RunExclusiveAsync(wantPrivate ? "Chuyển mạng sang Private" : "Chuyển mạng sang Public", async ct =>
        {
            res = await NetworkProfile.SetCategoryAsync(_adapter.Index, wantPrivate ? NetworkCategory.Private : NetworkCategory.Public, ct);
            Logger.Instance.Info(res.Message);
        });
        await RefreshAsync(); // công tắc lấy theo trạng thái thật
        if (res is not null && !res.Success) Warn(res.Message);
    }
}
