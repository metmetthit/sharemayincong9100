using System.Net.Sockets;
using System.ServiceProcess;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Network;
using PrinterTool.Core.Printing;
using PrinterTool.Core.Server;

namespace PrinterTool;

/// <summary>Tab "Máy chủ (phát IP)": chọn máy in + cổng RAW, bật/tắt service, firewall, test vòng lặp.</summary>
public sealed class ServerTab : OpTabBase
{
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        BackgroundColor = SystemColors.Window,
    };
    private readonly Button _btnRefresh = new() { Text = "Làm mới", AutoSize = true };
    private readonly Button _btnEnable = new() { Text = "Bật phát máy in", AutoSize = true };
    private readonly Button _btnDisable = new() { Text = "Tắt phát", AutoSize = true };
    private readonly Button _btnLoop = new() { Text = "Test vòng lặp", AutoSize = true };
    private readonly Label _lblService = new() { AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold), Padding = new Padding(4, 6, 4, 2) };
    private readonly Label _lblIps = new() { AutoSize = true, Padding = new Padding(4, 2, 4, 2) };
    private readonly Label _lblDhcp = new() { AutoSize = true, ForeColor = Color.Firebrick, Padding = new Padding(4, 2, 4, 2) };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 3000 };
    private int _timerBusy;
        private readonly Label _netLine = new() { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6, 4, 0, 4), Font = new Font("Segoe UI", 9F, FontStyle.Bold) };

    private const string ColMode = "mode", ColShare = "share", ColName = "name", ColDriver = "driver", ColPort = "port", ColInfo = "info";

    public ServerTab()
    {
        _grid.Columns.Add(new DataGridViewCheckBoxColumn { Name = ColShare, HeaderText = "Chia sẻ", FillWeight = 12 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = ColName, HeaderText = "Máy in", ReadOnly = true, FillWeight = 40 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = ColDriver, HeaderText = "Driver", ReadOnly = true, FillWeight = 30 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = ColPort, HeaderText = "Cổng RAW", FillWeight = 12 });
        var modeCol = new DataGridViewComboBoxColumn
        {
            Name = ColMode, HeaderText = "Chế độ", FillWeight = 18, FlatStyle = FlatStyle.Flat,
            HeaderCell = { ToolTipText = "Tự động: dùng hàng đợi trung chuyển 'PrinterTool RAW - <tên>' (Generic / Text Only, cùng cổng USB) nếu driver gốc không có language monitor, ngược lại dùng hàng đợi gốc.\n" +
                                          "Trung chuyển: luôn dùng hàng đợi trung chuyển (cần cho driver XPS/PCLm như HP M15w).\n" +
                                          "Hàng đợi gốc: ghi thẳng vào hàng đợi gốc (cần cho máy in host-based như Canon LBP2900)." },
        };
        foreach (var m in new[] { ShareMode.Auto, ShareMode.Passthrough, ShareMode.Queue }) modeCol.Items.Add(Passthrough.DisplayName(m));
        _grid.Columns.Add(modeCol);
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = ColInfo, HeaderText = "Cổng máy in", ReadOnly = true, FillWeight = 14 });

        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(4) };
        top.Controls.AddRange(new Control[] { _btnRefresh, _btnEnable, _btnDisable, _btnLoop, CancelButton_ });
        var info = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        info.Controls.AddRange(new Control[] { _lblService, _lblIps, _lblDhcp });

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 185 };
        split.Panel1.Controls.Add(_grid);
        // Nửa dưới: log toàn chiều rộng (như trước 1.2.0) + một dòng chỉ sang tab "In từ điện thoại" (D30/D31 đã chuyển sang tab riêng).
        split.Panel2.Controls.Add(LogBox);
        split.Panel2.Controls.Add(new Label
        {
            Dock = DockStyle.Bottom, Height = 20, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.DimGray,
            Text = "In từ điện thoại (mã QR, AirPrint / Mopria): xem tab 'In từ điện thoại'.",
        });

        Controls.Add(split);
        Controls.Add(StatusLabel);
        Controls.Add(_netLine);
        Controls.Add(info);
        Controls.Add(top);

        RegisterBusyControls(_btnRefresh, _btnEnable, _btnDisable, _btnLoop);

        _btnRefresh.Click += async (_, _) => await RefreshAsync();
        _btnEnable.Click += async (_, _) => await EnableAsync();
        _btnDisable.Click += async (_, _) => await DisableAsync();
        _btnLoop.Click += async (_, _) => await LoopbackTestAsync();
        _grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_grid.IsCurrentCellDirty && _grid.CurrentCell is DataGridViewCheckBoxCell) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _grid.CellValueChanged += OnCellChanged;
        _timer.Tick += async (_, _) => await UpdateStatusAsync();

        Load += async (_, _) =>
        {
            if (DesignMode) return;
            ShowLanAddresses();
            await RefreshNetLineAsync();
            await RefreshAsync();
            await UpdateStatusAsync();
            _timer.Start();
        };
    }

    // ------------------------------------------------------------ dữ liệu

    private void OnCellChanged(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex < 0 || _grid.Columns[e.ColumnIndex].Name != ColShare) return;
        var row = _grid.Rows[e.RowIndex];
        if (row.Cells[ColShare].Value is true && string.IsNullOrWhiteSpace(row.Cells[ColPort].Value?.ToString()))
            row.Cells[ColPort].Value = ServerConfig.SuggestPort(UsedPorts(except: row)).ToString();
    }

    private IEnumerable<int> UsedPorts(DataGridViewRow? except = null)
    {
        foreach (DataGridViewRow r in _grid.Rows)
        {
            if (ReferenceEquals(r, except)) continue;
            if (r.Cells[ColShare].Value is true && int.TryParse(r.Cells[ColPort].Value?.ToString(), out int p)) yield return p;
        }
    }

    private async Task RefreshAsync()
    {
        await RefreshNetLineAsync();
        await RefreshPrintersAsync();
    }

    private async Task RefreshPrintersAsync()
    {
        await RunExclusiveAsync("Làm mới danh sách", async ct =>
        {
            var printers = await PrinterOps.ListPrintersAsync(ct);
            List<ServerEntry> cfg;
            try { cfg = ServerConfig.Load(); }
            catch (InvalidDataException ex) { Logger.Instance.Error("server.json lỗi, bỏ qua", ex); cfg = new(); }

            _grid.Rows.Clear();
            foreach (var p in printers.Where(p => !PrinterFilter.IsVirtual(p)).OrderBy(p => p.Name))
            {
                var entry = cfg.FirstOrDefault(e => e.PrinterName.Equals(p.Name, StringComparison.OrdinalIgnoreCase));
                int idx = _grid.Rows.Add(entry?.Enabled == true, p.Name, p.DriverName, entry?.Port.ToString() ?? "", Passthrough.DisplayName(entry?.Mode ?? ShareMode.Auto), p.PortName);
                _grid.Rows[idx].Tag = p;
            }
            // Mục trong server.json nhưng máy in không còn: báo.
            foreach (var e in cfg.Where(e => printers.All(p => !p.Name.Equals(e.PrinterName, StringComparison.OrdinalIgnoreCase))))
                Logger.Instance.Warn($"server.json có '{e.PrinterName}' nhưng máy in này không còn trên máy.");
            // Tooltip ô "Chế độ": cho biết chế độ tự động sẽ chọn gì và vì sao.
            Dictionary<string, Passthrough.DriverTraits>? traits = null;
            try { traits = await Task.Run(PassthroughManager.QueryAllTraits, ct); }
            catch (Exception ex) { Logger.Instance.Warn($"Không tra được thông tin driver: {ex.Message}"); }
            foreach (DataGridViewRow r in _grid.Rows)
            {
                string drv = r.Cells[ColDriver].Value?.ToString() ?? "";
                var t = traits is not null && traits.TryGetValue(drv, out var tt) ? tt : null;
                var (m, why) = Passthrough.Decide(ShareMode.Auto, t);
                r.Cells[ColMode].ToolTipText = $"Tự động sẽ chọn: {Passthrough.DisplayName(m == EffectiveMode.Passthrough ? ShareMode.Passthrough : ShareMode.Queue)} — {why}";
            }
            Logger.Instance.Info($"{_grid.Rows.Count} máy in thật (đã bỏ máy in ảo).");
            SetStatus($"{_grid.Rows.Count} máy in.");
        });
    }

    private void ShowLanAddresses()
    {
        var addrs = NetworkInfo.GetLanAddresses();
        if (addrs.Count == 0)
        {
            _lblIps.Text = "IP LAN: (không thấy card mạng IPv4 đang chạy)";
            _lblDhcp.Text = "";
            return;
        }
        _lblIps.Text = "IP LAN máy này: " + string.Join("   |   ", addrs.Select(a => $"{a.Address} ({a.Interface})"));
        var dhcp = addrs.Where(a => a.IsDhcp).ToList();
        _lblDhcp.Text = dhcp.Count == 0 ? "" :
            $"Cảnh báo: {string.Join(", ", dhcp.Select(a => a.Address))} là IP cấp tự động (DHCP) — có thể đổi khi khởi động lại. " +
            "Hãy đặt IP tĩnh trên Windows hoặc 'DHCP reservation' trên router để máy trạm không mất kết nối.";
    }

    private async Task UpdateStatusAsync()
    {
        if (Interlocked.Exchange(ref _timerBusy, 1) == 1) return;
        try
        {
            var st = await ServiceManager.GetStatusAsync(Lifetime.Token);
            _lblService.Text = $"Service {ServerConstants.ServiceName}: {ServiceManager.DescribeStatus(st)}";
            _lblService.ForeColor = st == ServiceControllerStatus.Running ? Color.ForestGreen : Color.DimGray;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Logger.Instance.Warn($"Không đọc được trạng thái service: {ex.Message}"); }
        finally { Interlocked.Exchange(ref _timerBusy, 0); }
    }

    /// <summary>Lấy các dòng được tick; null nếu dữ liệu sai (đã báo lỗi).</summary>
    private List<ServerEntry>? CollectEntries()
    {
        var list = new List<ServerEntry>();
        foreach (DataGridViewRow r in _grid.Rows)
        {
            if (r.Cells[ColShare].Value is not true) continue;
            string name = r.Cells[ColName].Value?.ToString() ?? "";
            if (!int.TryParse(r.Cells[ColPort].Value?.ToString()?.Trim(), out int port))
            {
                Warn($"Cổng của '{name}' không phải số hợp lệ.");
                return null;
            }
            list.Add(new ServerEntry { PrinterName = name, Port = port, Enabled = true, Mode = Passthrough.ParseDisplay(r.Cells[ColMode].Value?.ToString()) });
        }
        try { ServerConfig.Validate(list); }
        catch (InvalidDataException ex) { Warn(ex.Message); return null; }
        return list;
    }

    // ------------------------------------------------------------ hành động

    private async Task RefreshNetLineAsync()
    {
        try
        {
            var ad = await StaticIpManager.GetPrimaryAdapterAsync(Lifetime.Token);
            var cat = ad is null ? NetworkCategory.Unknown : await NetworkProfile.GetAsync(ad.Index, Lifetime.Token);
            var (text, level) = NetworkSummary.Format(ad, cat);
            OnUi(() =>
            {
                _netLine.Text = text;
                _netLine.ForeColor = level switch { NetworkSummary.Level.Ok => Color.ForestGreen, NetworkSummary.Level.Warn => Color.DarkOrange, NetworkSummary.Level.Bad => Color.Firebrick, _ => Color.DimGray };
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Logger.Instance.Warn($"Không đọc được thông tin mạng: {ex.Message}"); }
    }

    /// <summary>Khi "Bật phát": mạng Public → hỏi chuyển Private (No → chỉ ghi WARN).</summary>
    private async Task OfferPrivateAsync()
    {
        try
        {
            var ad = await StaticIpManager.GetPrimaryAdapterAsync(Lifetime.Token);
            if (ad is null) return;
            if (!NetworkProfile.BlocksClients(await NetworkProfile.GetAsync(ad.Index, Lifetime.Token))) return;
            var r = MessageBox.Show("Mạng hiện là Public: các máy trạm sẽ KHÔNG kết nối được tới máy chủ.\n\nChuyển sang Private trước khi bật phát?\n(Windows sẽ coi đây là mạng tin cậy nhà/văn phòng; nên chọn cho LAN văn phòng. Có thể chỉnh ở tab Mạng.)",
                "Loại mạng Public", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (r != DialogResult.Yes) { Logger.Instance.Warn("Mạng đang là Public và người dùng không chuyển sang Private — máy trạm có thể không kết nối được."); return; }
            var res = await NetworkProfile.SetPrivateAsync(ad.Index, Lifetime.Token);
            Logger.Instance.Info(res.Message);
            await RefreshNetLineAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Logger.Instance.Warn($"Không kiểm tra được loại mạng: {ex.Message}"); }
    }

    /// <summary>Khi "Bật phát": nếu nguồn điện chưa tối ưu thì hỏi Yes/No (No → chỉ ghi WARN). Chi tiết ở tab "Nguồn điện".</summary>
    private async Task OfferPowerAsync()
    {
        Core.Power.PowerState st;
        try { st = await Core.Power.PowerOptimizer.ReadAsync(Lifetime.Token); } catch (Exception) { return; }
        if (st.IsOptimized) return;
        var r = MessageBox.Show("Máy chủ có thể tự ngủ khi cắm điện, khi đó máy trạm sẽ không in được:\n- " + string.Join("\n- ", st.NeedFix.Select(i => i.Label)) +
            "\n\nTối ưu nguồn điện ngay (không ngủ)? Màn hình vẫn tắt bình thường. Có thể chỉnh từng mục ở tab Nguồn điện.",
            "Nguồn điện", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (r != DialogResult.Yes) { Logger.Instance.Warn("Nguồn điện chưa tối ưu và người dùng bỏ qua — máy chủ có thể tự ngủ (xem tab Nguồn điện)."); return; }
        var res = await Core.Power.PowerOptimizer.OptimizeAsync(Lifetime.Token);
        foreach (string s in res.Steps) Logger.Instance.Info("Nguồn điện: " + s);
        Logger.Instance.Info("Đã tối ưu nguồn điện — xem tab Nguồn điện.");
    }

    private async Task EnableAsync()
    {
        var entries = CollectEntries();
        if (entries is null) return;
        if (entries.Count == 0) { Warn("Hãy tick chọn ít nhất một máy in để phát."); return; }

        await OfferPrivateAsync();
        await OfferPowerAsync();
        string? summary = null;
        await RunExclusiveAsync("Bật phát máy in", async ct =>
        {
            await Firewall.EnsureAppRuleAsync(ct);
            var old = SafeLoad();

            // F8: cổng bị chương trình khác chiếm → báo rõ tên tiến trình + gợi ý cổng khác, không bật.
            bool svcRunning = await ServiceManager.GetStatusAsync(ct) == ServiceControllerStatus.Running;
            var conflicts = new List<string>();
            foreach (var e in entries)
            {
                if (svcRunning && old.Any(o => o.Enabled && o.Port == e.Port)) continue; // do chính service của ta giữ
                if (PortOwner.IsPortFree(e.Port)) continue;
                var owner = await PortOwner.FindOwnerAsync(e.Port, ct);
                if (owner is { IsSelf: true }) continue;
                int sug = PortOwner.SuggestFreePort(entries.Select(x => x.Port).Append(e.Port));
                conflicts.Add(PortOwner.BuildConflictMessage(e.PrinterName, e.Port, owner, sug));
            }
            if (conflicts.Count > 0)
            {
                string msg = string.Join("\n\n", conflicts);
                Logger.Instance.Error(msg);
                SetStatus("Cổng bị chiếm — chưa bật phát.");
                OnUi(() => Warn(msg));
                return;
            }

            // D16: tạo / cập nhật hàng đợi trung chuyển.
            var pm = new PassthroughManager();
            var ptErrors = new List<string>();
            foreach (var e in entries)
            {
                if (await pm.ResolveAsync(e, ct) != EffectiveMode.Passthrough) continue;
                var pr = await pm.EnsureAsync(e.PrinterName, ct);
                Logger.Instance.Info(pr.Message);
                if (!pr.Ok) ptErrors.Add(pr.Message);
            }
            // Máy in không còn chia sẻ / đổi sang chế độ hàng đợi gốc → xoá hàng đợi trung chuyển cũ.
            foreach (var o in old)
            {
                var now = entries.FirstOrDefault(e => e.PrinterName.Equals(o.PrinterName, StringComparison.OrdinalIgnoreCase));
                if (now is null || await pm.ResolveAsync(now, ct) != EffectiveMode.Passthrough) await pm.RemoveAsync(o.PrinterName, ct);
            }
            ServerConfig.Save(entries);
            Logger.Instance.Info($"Đã lưu {AppPaths.ServerConfigPath} ({entries.Count} máy in).");

            // Bỏ rule firewall của cổng không còn dùng.
            foreach (int p in old.Select(e => e.Port).Except(entries.Select(e => e.Port)))
                await Firewall.RemoveRuleAsync(Firewall.RawRuleName(p), ct);

            var fwErrors = await Firewall.OpenForAsync(entries.Select(e => e.Port), ct);
            var svc = await new ServiceManager().InstallAsync(ct);
            var lines = new List<string> { svc.Message };
            lines.AddRange(fwErrors);
            lines.AddRange(ptErrors);
            summary = string.Join(Environment.NewLine, lines);
            bool ok = svc.Success && fwErrors.Count == 0 && ptErrors.Count == 0;
            Logger.Instance.Info("KẾT QUẢ BẬT PHÁT: " + (ok ? "THÀNH CÔNG" : "CÓ LỖI"));
            if (ok)
            {
                string ips = string.Join(", ", NetworkInfo.GetLanAddresses().Select(a => a.Address));
                summary = $"Đã bật phát {entries.Count} máy in.\nMáy trạm gắn tới IP: {ips}\n" +
                          string.Join("\n", entries.Select(e => $"  {e.PrinterName}  →  cổng {e.Port}"));
            }
            SetStatus(ok ? "Đã bật phát máy in." : "Bật phát có lỗi — xem log.");
            OnUi(() => MessageBox.Show(summary, ok ? "Hoàn tất" : "Có lỗi", MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning));
        });
        await UpdateStatusAsync();
    }

    private async Task DisableAsync()
    {
        if (MessageBox.Show("Tắt phát: dừng và gỡ service, đóng firewall các cổng đã mở.\nMáy trạm sẽ không in được tới máy này nữa. Tiếp tục?",
                "Tắt phát", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        await RunExclusiveAsync("Tắt phát máy in", async ct =>
        {
            var svc = await new ServiceManager().UninstallAsync(ct);
            Logger.Instance.Info(svc.Message);
            await new PassthroughManager().RemoveAllAsync(SafeLoad(), ct);
            await Firewall.CloseForAsync(SafeLoad().Select(e => e.Port), ct);
            SetStatus(svc.Success ? "Đã tắt phát." : "Tắt phát có lỗi — xem log.");
            OnUi(() => MessageBox.Show(svc.Message, svc.Success ? "Hoàn tất" : "Có lỗi", MessageBoxButtons.OK, svc.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning));
        });
        await UpdateStatusAsync();
    }

    private static List<ServerEntry> SafeLoad()
    {
        try { return ServerConfig.Load(); }
        catch (InvalidDataException ex) { Logger.Instance.Warn($"server.json cũ lỗi, bỏ qua: {ex.Message}"); return new(); }
    }

    private async Task LoopbackTestAsync()
    {
        if (_grid.CurrentRow is null || _grid.CurrentRow.Cells[ColShare].Value is not true
            || !int.TryParse(_grid.CurrentRow.Cells[ColPort].Value?.ToString(), out int port))
        {
            Warn("Chọn một dòng máy in đã tick chia sẻ (có cổng) để test.");
            return;
        }
        string name = _grid.CurrentRow.Cells[ColName].Value?.ToString() ?? "";
        if (MessageBox.Show($"Gửi một job thử (vài dòng chữ) tới 127.0.0.1:{port} → máy in '{name}'.\n" +
                            "Máy in sẽ in ra giấy; với máy in chỉ hiểu ngôn ngữ riêng (GDI/CAPT) có thể in ký tự lạ. Tiếp tục?",
                "Test vòng lặp", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        await RunExclusiveAsync("Test vòng lặp", async ct =>
        {
            try
            {
                using var tcp = new TcpClient();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                await tcp.ConnectAsync("127.0.0.1", port, cts.Token);
                byte[] data = System.Text.Encoding.ASCII.GetBytes($"\r\nPrinterTool - test vong lap\r\nMay in: {name}\r\nCong: {port}\r\n{DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n\f");
                await tcp.GetStream().WriteAsync(data, ct);
                Logger.Instance.Info($"Đã gửi {data.Length} byte tới 127.0.0.1:{port}.");
                SetStatus("Test vòng lặp: đã gửi.");
                OnUi(() => Info("Đã gửi job thử. Kiểm tra hàng đợi / tờ in của máy in.", "Test vòng lặp"));
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                Logger.Instance.Error($"Không kết nối được 127.0.0.1:{port}", ex);
                OnUi(() => Warn($"Không kết nối được 127.0.0.1:{port}. Service đã chạy chưa? Hãy bấm 'Bật phát máy in' trước."));
            }
        });
    }

    public override void Shutdown()
    {
        _timer.Stop();
        base.Shutdown();
    }
}
