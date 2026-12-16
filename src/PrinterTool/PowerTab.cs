using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Power;
using PrinterTool.UI.Controls;
using PowerState = PrinterTool.Core.Power.PowerState;

namespace PrinterTool;

/// <summary>Tab "Nguồn điện" (D22): mỗi mục một công tắc; gạt là áp dụng ngay (chỉ khi cắm điện), đọc lại để lấy trạng thái thật.</summary>
public sealed class PowerTab : OpTabBase
{
    private sealed class Row
    {
        public string Key = "";
        public ToggleSwitch Switch = new();
        public Label Name = new();
        public Label Desc = new();
        public Label Status = new();
    }

    private static readonly Dictionary<string, (string Name, string Desc)> Texts = new()
    {
        ["sleep"] = ("Không tự ngủ (Sleep) khi cắm điện", "Máy chủ luôn thức khi cắm điện."),
        ["hibernate"] = ("Không ngủ đông (Hibernate) khi cắm điện", "Không tự tắt máy để ngủ đông."),
        ["usb"] = ("Giữ điện cổng USB (máy in không bị mất kết nối)", "Tắt USB selective suspend."),
        ["nic"] = ("Không cho Windows tắt card mạng", "Card mạng không bị tắt để tiết kiệm điện."),
        ["lid"] = ("Gập nắp laptop vẫn chạy", "Gập nắp khi cắm điện không làm gì."),
    };

    private readonly TableLayoutPanel _table = new() { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 4, Padding = new Padding(8) };
    private readonly Button _btnAll = new() { Text = "Bật tất cả (khuyên dùng cho máy chủ)", AutoSize = true };
    private readonly Button _btnRefresh = new() { Text = "Làm mới", AutoSize = true };
    private readonly Dictionary<string, Row> _rows = new();
    private readonly PowerBackupStore _store = PowerBackupStore.Default();
    private PowerState? _state;

    public PowerTab()
    {
        var title = new Label { Text = "Nguồn điện máy chủ", AutoSize = true, Font = new Font("Segoe UI", 12F, FontStyle.Bold), Padding = new Padding(8, 8, 0, 0), Dock = DockStyle.Top };
        var note = new Label { Text = "Các tuỳ chọn chỉ áp dụng khi máy cắm điện. Màn hình vẫn tắt bình thường.", AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(8, 2, 0, 4), Dock = DockStyle.Top };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(4) };
        buttons.Controls.AddRange(new Control[] { _btnAll, _btnRefresh, CancelButton_ });

        _table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        Controls.Add(LogBox);
        Controls.Add(StatusLabel);
        Controls.Add(_table);
        Controls.Add(buttons);
        Controls.Add(note);
        Controls.Add(title);
        RegisterBusyControls(_btnAll, _btnRefresh);

        _btnRefresh.Click += async (_, _) => await RefreshAsync();
        _btnAll.Click += async (_, _) => await AllOnAsync();
        Load += async (_, _) => { if (!DesignMode) await RefreshAsync(); };
    }

    private async Task RefreshAsync()
    {
        PowerState? st = null;
        await RunExclusiveAsync("Đọc nguồn điện", async ct => st = await PowerOptimizer.ReadAsync(ct));
        if (st is not null) Render(st);
    }

    private void Render(PowerState st)
    {
        _state = st;
        SetStatus($"Nguồn điện: {PowerOptimizer.Summary(st)}");
        _table.SuspendLayout();
        _table.Controls.Clear();
        _table.RowStyles.Clear();
        _rows.Clear();
        int r = 0;
        foreach (var item in st.Items)
        {
            if (!Texts.TryGetValue(item.Key, out var t)) continue;
            var row = new Row { Key = item.Key };
            row.Switch.Checked = item.Applicable && item.Ok;
            row.Switch.Enabled = item.Applicable;
            row.Switch.AccessibleName = t.Name;
            row.Switch.Margin = new Padding(4, 6, 8, 6);
            string name = item.Key == "nic" && item.Target is { Length: > 0 } ? $"{t.Name} ({item.Target})" : t.Name;
            row.Name = new Label { Text = name, AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 8, 12, 0) };
            row.Desc = new Label { Text = t.Desc, AutoSize = true, ForeColor = Color.Gray, Margin = new Padding(0, 8, 12, 0) };
            row.Status = new Label
            {
                AutoSize = true, Margin = new Padding(0, 8, 0, 0),
                Text = item.Applicable ? item.Detail : "không áp dụng",
                ForeColor = !item.Applicable ? Color.Gray : item.Ok ? Color.ForestGreen : Color.DarkOrange,
            };
            string key = item.Key;
            row.Switch.Toggled += async (_, _) => await ToggleAsync(key, row.Switch.Checked);
            _table.Controls.Add(row.Switch, 0, r);
            _table.Controls.Add(row.Name, 1, r);
            _table.Controls.Add(row.Desc, 2, r);
            _table.Controls.Add(row.Status, 3, r);
            _rows[item.Key] = row;
            r++;
        }
        _table.ResumeLayout();
    }

    private void SetSwitchesEnabled(bool on)
    {
        foreach (var row in _rows.Values)
            row.Switch.Enabled = on && (_state?.Items.FirstOrDefault(i => i.Key == row.Key)?.Applicable ?? false);
    }

    private async Task ToggleAsync(string key, bool wanted)
    {
        var item = _state?.Items.FirstOrDefault(i => i.Key == key);
        if (item is null) return;
        SetSwitchesEnabled(false);
        bool ok = false; string msg = "";
        PowerState? after = null;
        await RunExclusiveAsync($"{(wanted ? "Bật" : "Tắt")}: {item.Label}", async ct =>
        {
            (ok, msg) = await PowerOptimizer.SetItemAsync(item, wanted, _store, ct);
            Logger.Instance.Info($"Nguồn điện '{item.Label}' -> {(wanted ? "BẬT" : "TẮT")}: {(ok ? "OK" : msg)}");
            after = await PowerOptimizer.ReadAsync(CancellationToken.None);
        });
        if (after is not null) Render(after); // công tắc lấy theo trạng thái THẬT
        else { SetSwitchesEnabled(true); if (_rows.TryGetValue(key, out var rw)) rw.Switch.Checked = !wanted; }
        if (!ok) Warn($"Không đổi được '{item.Label}':\n{msg}");
    }

    private async Task AllOnAsync()
    {
        if (MessageBox.Show("Máy chủ sẽ không tự ngủ khi cắm điện (và giữ điện USB, card mạng). Màn hình vẫn tắt bình thường. Chỉ đổi khi cắm điện.\n\nTiếp tục?",
                "Bật tất cả", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        PowerFixResult? res = null;
        await RunExclusiveAsync("Bật tất cả nguồn điện", async ct =>
        {
            res = await PowerOptimizer.OptimizeAsync(ct, _store);
            foreach (string s in res.Steps) Logger.Instance.Info("Nguồn điện: " + s);
        });
        if (res is not null) { Render(res.After); if (!res.AllOk) Warn("Một số mục chưa đổi được (xem log)."); }
    }
}
