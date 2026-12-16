using PrinterTool.Core.Devices;
using PrinterTool.Core.Drivers;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Printing;
using PrinterTool.Core.Server;

namespace PrinterTool.Core.Client;

public sealed record ClientSetupRequest(
    string ServerIp, int RawPort, string RemotePrinterName, string DriverName, string ServerHostName,
    bool IsReceipt = false, int InfoPort = ServerConstants.InfoPort, bool UseHostname = false);

public sealed record ClientSetupOptions(bool SetA4 = true, bool PrintTestPage = true);

public sealed record ClientSetupResult(
    bool Success, string Message, string? LocalPrinterName, string? PortName, string? DriverSource,
    PaperSetResult? Paper, TestPageResult? TestPage);

/// <summary>Máy trạm 1-Click (SPEC mục 4): port → driver → máy in → A4 → trang thử. KHÔNG cài service.</summary>
public sealed class ClientSetupService
{
    public string MachineArch { get; set; } = InfParser.MachineArchitecture;
    private readonly Logger _log = Logger.Instance;

    public async Task<ClientSetupResult> SetupAsync(ClientSetupRequest req, ClientSetupOptions? options, CancellationToken ct = default)
    {
        options ??= new ClientSetupOptions();
        if (!ClientNaming.TryParseIPv4(req.ServerIp, out string ip))
            return Fail("IP máy chủ không hợp lệ (cần dạng a.b.c.d).");
        if (req.RawPort is < 1 or > 65535) return Fail("Cổng RAW không hợp lệ.");
        if (string.IsNullOrWhiteSpace(req.DriverName)) return Fail("Máy chủ không cho biết tên driver.");

        _log.Info($"=== 1-Click: '{req.RemotePrinterName}' từ {ip}:{req.RawPort} (driver '{req.DriverName}') ===");

        // 0. kiểm tra kết nối
        if (!await ServerClient.CanConnectAsync(ip, req.RawPort, TimeSpan.FromSeconds(4), ct).ConfigureAwait(false))
            return Fail($"Không kết nối được tới {ip}:{req.RawPort}. Kiểm tra máy chủ: service đang chạy, loại mạng là Private (tab Máy chủ), cùng mạng LAN.");
        _log.Info($"Kết nối TCP {ip}:{req.RawPort} OK — xác nhận đúng máy chủ PrinterTool...");
        List<RemotePrinter>? listed = null;
        try { listed = await ServerClient.GetPrintersAsync(ip, req.InfoPort, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidDataException)
        {
            _log.Warn($"Không lấy được /printers từ {ip}:{req.InfoPort}: {ex.Message}");
        }
        var chk = ClientServerCheck.Evaluate(ip, req.RawPort, listed);
        if (!chk.Ok) return Fail(chk.Message);

        // 1. cổng
        string portHost = ip;
        string portName = ClientNaming.PortName(ip, req.RawPort);
        if (req.UseHostname)
        {
            var dec = await ResolveHostnameAsync(req.ServerHostName, ip, ct).ConfigureAwait(false);
            _log.Info(dec.Message);
            if (dec.Use) { portHost = req.ServerHostName.Trim(); portName = ClientNaming.HostPortName(portHost, req.RawPort); }
        }
        var portErr = await EnsurePortAsync(portName, portHost, req.RawPort, ct).ConfigureAwait(false);
        if (portErr is not null) return Fail(portErr);

        // 2. driver
        var drv = await EnsureDriverAsync(req, ip, ct).ConfigureAwait(false);
        if (!drv.Ok) return Fail(drv.Message, portName);
        _log.Info(drv.Message);

        // 3. máy in
        string local = ClientNaming.LocalPrinterName(req.RemotePrinterName, string.IsNullOrWhiteSpace(req.ServerHostName) ? ip : req.ServerHostName);
        var printers = await PrinterOps.ListPrintersAsync(ct).ConfigureAwait(false);
        var existing = printers.FirstOrDefault(p => string.Equals(p.Name, local, StringComparison.OrdinalIgnoreCase));
        ProcessResult pr;
        if (existing is null)
        {
            pr = await PrinterOps.AddPrinterAsync(local, req.DriverName, portName, ct, Setup.ClientDetection.Marker).ConfigureAwait(false);
        }
        else
        {
            _log.Info($"Máy in '{local}' đã có — cập nhật cổng/driver.");
            pr = await PrinterOps.SetPrinterAsync(local, req.DriverName, portName, ct).ConfigureAwait(false);
        }
        if (!pr.Success) return Fail($"Không tạo/cập nhật được máy in '{local}': {ProcessRunner.Truncate(pr.Combined, 300)}", portName, drv.Source);
        _log.Info($"Đã có máy in '{local}' → cổng {portName}.");
        Setup.ClientRegistry.Record(new Setup.ClientPrinterEntry(local, portName, ip, req.RawPort, DateTime.Now));
        var bidi = await PrinterOps.DisableBidiAsync(local, ct).ConfigureAwait(false);
        if (!bidi.Success) _log.Warn("Không tắt được hỗ trợ hai chiều (bidirectional); in vẫn hoạt động nhưng có thể chờ ~10 s mỗi job.");

        // 4. A4 + trang thử
        PaperSetResult? paper = null;
        TestPageResult? test = null;
        if (options.SetA4)
        {
            if (req.IsReceipt)
            {
                paper = new PaperSetResult(PaperSetOutcome.SkippedReceiptLabel, $"'{req.RemotePrinterName}' là máy in bill/tem (theo máy chủ): giữ nguyên khổ giấy.");
                _log.Info(paper.Message);
            }
            else
            {
                paper = await PrinterOps.SetA4Async(local, req.DriverName, ct).ConfigureAwait(false);
                if (paper.Ok) _log.Info(paper.Message); else _log.Error(paper.Message);
            }
        }
        if (options.PrintTestPage)
        {
            _log.Info($"Đang in trang thử trên '{local}'...");
            test = await PrinterOps.PrintTestPageAsync(local, ct).ConfigureAwait(false);
            if (test.Ok) _log.Info(test.Message); else _log.Error(test.Message);
        }

        bool ok = (paper?.Ok ?? true) && (test?.Ok ?? true);
        string msg = $"Đã gắn máy in '{local}' (cổng {portName}, driver '{req.DriverName}' từ {drv.Source})." +
                     (paper is null ? "" : " " + paper.Message) + (test is null ? "" : " " + test.Message);
        return new ClientSetupResult(ok, msg, local, portName, drv.Source, paper, test);
    }

    private ClientSetupResult Fail(string msg, string? port = null, string? source = null)
    {
        _log.Error(msg);
        return new ClientSetupResult(false, msg, null, port, source, null, null);
    }

    private static async Task<HostnameDecision> ResolveHostnameAsync(string host, string serverIp, CancellationToken ct)
    {
        if (!ClientNaming.IsValidHostname(host)) return HostnameDecision.Decide(host, serverIp, null);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            var addrs = await System.Net.Dns.GetHostAddressesAsync(host.Trim(), cts.Token).ConfigureAwait(false);
            return HostnameDecision.Decide(host, serverIp, addrs.Select(a => a.ToString()).ToList());
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            return HostnameDecision.Decide(host, serverIp, null);
        }
    }

    // ------------------------------------------------------------ port

    private async Task<string?> EnsurePortAsync(string portName, string ip, int port, CancellationToken ct)
    {
        var info = await PrinterOps.GetTcpPortAsync(portName, ct).ConfigureAwait(false);
        if (!info.Exists)
        {
            _log.Info($"Tạo cổng TCP/IP '{portName}' (RAW, không SNMP)...");
            var r = await PrinterOps.AddTcpPortAsync(portName, ip, port, ct).ConfigureAwait(false);
            if (!r.Success) return $"Không tạo được cổng '{portName}': {ProcessRunner.Truncate(r.Combined, 300)}";
            info = await PrinterOps.GetTcpPortAsync(portName, ct).ConfigureAwait(false);
            if (!info.Exists) return $"Đã chạy Add-PrinterPort nhưng không thấy cổng '{portName}'.";
        }
        else _log.Info($"Cổng '{portName}' đã có.");

        if (info.Protocol != 1) _log.Warn($"Cổng '{portName}' có Protocol={info.Protocol} (mong đợi 1 = RAW).");
        // SNMPEnabled chỉ đọc qua CIM (không tắt được từ đây); Add-PrinterPort vốn tạo cổng với SNMP tắt.
        _log.Info($"Cổng '{portName}': Protocol={info.Protocol} (1=RAW), SNMP={(info.SnmpEnabled ? "BẬT" : "tắt")}.");
        if (info.SnmpEnabled) _log.Warn("Cổng đang bật SNMP — in có thể chậm hơn; tắt trong Printer Properties > Ports > Configure Port nếu cần.");
        return null;
    }

    // ------------------------------------------------------------ driver

    private sealed record DriverOutcome(bool Ok, string Message, string Source);

    private async Task<DriverOutcome> EnsureDriverAsync(ClientSetupRequest req, string ip, CancellationToken ct)
    {
        string name = req.DriverName;
        if (await PrinterOps.IsDriverInstalledAsync(name, ct).ConfigureAwait(false))
            return new DriverOutcome(true, $"Driver '{name}' đã có sẵn trên máy này.", "máy này");

        // (a) thư viện offline
        _log.Info("Tìm driver trong thư viện offline...");
        if (await TryFromDirectoryAsync(AppPaths.DriversDirectory, name, ct).ConfigureAwait(false))
            return new DriverOutcome(true, $"Đã cài driver '{name}' từ thư viện offline.", "thư viện offline");

        // (b) drivers.json
        if (File.Exists(AppPaths.CatalogPath))
        {
            try
            {
                var catalog = DriverCatalog.Load(AppPaths.CatalogPath);
                var downloader = new DriverDownloader();
                foreach (var entry in catalog.FindByModel(name, MachineArch))
                {
                    ct.ThrowIfCancellationRequested();
                    _log.Info($"Mục catalog khớp: '{entry.Id}'");
                    string? dir = await downloader.DownloadAndExtractAsync(entry, ct).ConfigureAwait(false);
                    if (dir is not null && await TryFromDirectoryAsync(dir, name, ct).ConfigureAwait(false))
                        return new DriverOutcome(true, $"Đã cài driver '{name}' từ danh mục online.", "drivers.json");
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                _log.Error("Không dùng được drivers.json", ex);
            }
        }

        // (c) tải từ máy chủ — chỉ cùng kiến trúc
        string arch = ClientNaming.ArchToServerArch(MachineArch);
        if (arch.Length == 0)
        {
            _log.Warn($"Kiến trúc '{MachineArch}' chưa được hỗ trợ tải driver từ máy chủ.");
        }
        else
        {
            _log.Info($"Tải gói driver ({arch}) từ máy chủ {ip}...");
            string baseDir = Path.Combine(AppPaths.CacheDirectory, "server-" + DriverDownloader.SafeName(ip + "_" + name));
            try { if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true); }
            catch (IOException ex) { _log.Warn($"Không dọn cache cũ: {ex.Message}"); }
            string zip = Path.Combine(baseDir, "driver.zip");
            string dest = Path.Combine(baseDir, "extracted");
            if (await ServerClient.DownloadDriverAsync(ip, req.InfoPort, req.RemotePrinterName, arch, zip, ct).ConfigureAwait(false))
            {
                Directory.CreateDirectory(dest);
                if (DriverDownloader.ExtractZip(zip, dest) && await TryFromDirectoryAsync(dest, name, ct).ConfigureAwait(false))
                    return new DriverOutcome(true, $"Đã cài driver '{name}' tải từ máy chủ.", $"máy chủ {ip}");
            }
        }

        return new DriverOutcome(false,
            $"Không cài được driver '{name}'. Hãy bỏ driver này (thư mục .inf) vào 'Drivers' cạnh PrinterTool.exe, hoặc cài tay driver trên máy trạm rồi thử lại.", "");
    }

    /// <summary>Quét INF trong thư mục, tìm model trùng tên driver → pnputil /add-driver (chỉ stage) → Add-PrinterDriver.</summary>
    private async Task<bool> TryFromDirectoryAsync(string dir, string driverName, CancellationToken ct)
    {
        var models = await DriverLibrary.ScanAsync(dir, ct).ConfigureAwait(false);
        var matches = DriverLibrary.MatchByModelName(models, driverName, MachineArch);
        if (matches.Count == 0)
        {
            string n = DeviceQueueMatcher.Normalize(driverName);
            matches = models.Where(m => m.MatchesArchitecture(MachineArch) && DeviceQueueMatcher.Normalize(m.ModelName) == n)
                            .Select(m => new DriverMatch(m, MatchKind.ModelName, m.ModelName)).ToList();
        }
        if (matches.Count == 0) { _log.Info($"Không có INF nào có model '{driverName}' trong '{dir}'."); return false; }

        foreach (var m in matches.DistinctBy(x => x.Model.InfPath).Take(5))
        {
            ct.ThrowIfCancellationRequested();
            _log.Info($"Nạp INF (stage): {m.Model.InfPath} — model '{m.Model.ModelName}'");
            var st = await DriverInstaller.StageInfAsync(m.Model.InfPath, ct).ConfigureAwait(false);
            if (!st.Success) { _log.Warn(st.Message); continue; }
            var add = await PrinterOps.AddPrinterDriverAsync(m.Model.ModelName, ct).ConfigureAwait(false);
            if (!add.Success) continue;
            if (await PrinterOps.IsDriverInstalledAsync(driverName, ct).ConfigureAwait(false)) return true;
            _log.Warn($"Add-PrinterDriver xong nhưng chưa thấy driver '{driverName}' trong danh sách.");
        }
        return false;
    }
}
