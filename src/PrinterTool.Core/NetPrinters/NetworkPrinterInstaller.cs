using PrinterTool.Core.Drivers;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Printing;

namespace PrinterTool.Core.NetPrinters;

public sealed record NetPrinterInstallRequest(
    string Ip, IReadOnlyList<int> Ports, string Model, string DriverName, string? InfPath, bool SetA4, bool PrintTestPage);

public sealed record NetPrinterInstallResult(bool Success, string Message, string? PrinterName, string? PortName);

public static class NetPrinterNaming
{
    /// <summary>"IP_&lt;ip&gt;"; trùng tên nhưng khác host → "IP_&lt;ip&gt;_2"...; cùng host → dùng lại.</summary>
    public static string PickPortName(string ip, IReadOnlyDictionary<string, string> existingPortHosts)
    {
        string name = $"IP_{ip}";
        for (int i = 2; ; i++)
        {
            if (!existingPortHosts.TryGetValue(name, out var host)) return name;
            if (string.Equals(host, ip, StringComparison.OrdinalIgnoreCase)) return name;
            name = $"IP_{ip}_{i}";
        }
    }

    public static string PickPrinterName(string? model, string ip, IEnumerable<string> existingNames)
    {
        string baseName = string.IsNullOrWhiteSpace(model) ? $"Máy in {ip}" : Clean(model!);
        if (baseName.Length > 200) baseName = baseName[..200].TrimEnd();
        var set = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);
        string name = baseName;
        for (int i = 2; set.Contains(name); i++) name = $"{baseName} ({i})";
        return name;
    }

    private static string Clean(string s)
    {
        var sb = new System.Text.StringBuilder();
        foreach (char c in s) sb.Append(c < 0x20 || c is '\\' or ',' or '"' ? ' ' : c);
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    /// <summary>9100 → RAW; 515 → LPR; chỉ 631 (hoặc không có) → không hỗ trợ.</summary>
    public static string? Protocol(IReadOnlyList<int> ports) =>
        ports.Contains(9100) ? "RAW" : ports.Contains(515) ? "LPR" : null;
}

/// <summary>Cài máy in mạng LAN/WiFi: cổng Standard TCP/IP → driver → máy in → A4 → trang thử.</summary>
public static class NetworkPrinterInstaller
{
    /// <summary>Ứng viên driver theo model: đã cài → thư mục Drivers (INF) → catalog, xếp hạng.</summary>
    public static async Task<List<DriverCandidate>> FindCandidatesAsync(string model, CancellationToken ct = default)
    {
        var pool = new List<DriverCandidate>();
        foreach (string n in await PrinterOps.ListInstalledDriverNamesAsync(ct).ConfigureAwait(false))
            pool.Add(new DriverCandidate(n, CandidateSource.Installed, null, 0));
        try
        {
            foreach (var m in await DriverLibrary.ScanAsync(AppPaths.DriversDirectory, ct).ConfigureAwait(false))
                if (m.MatchesArchitecture(InfParser.MachineArchitecture))
                    pool.Add(new DriverCandidate(m.ModelName, CandidateSource.Library, m.InfPath, 0));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Instance.Warn("Không quét được thư mục Drivers: " + ex.Message); }
        try
        {
            if (File.Exists(AppPaths.CatalogPath))
                foreach (var e in DriverCatalog.Load(AppPaths.CatalogPath).Entries)
                    foreach (string m in e.Models) pool.Add(new DriverCandidate(m, CandidateSource.Catalog, null, 0));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException) { Logger.Instance.Warn("Không đọc drivers.json: " + ex.Message); }
        return string.IsNullOrWhiteSpace(model) ? new() : DriverRanking.Rank(model, pool);
    }

    public static async Task<NetPrinterInstallResult> InstallAsync(NetPrinterInstallRequest req, CancellationToken ct = default)
    {
        var log = Logger.Instance;
        string? proto = NetPrinterNaming.Protocol(req.Ports);
        if (proto is null)
            return new(false, "Máy in này chỉ hỗ trợ IPP (cổng 631). Hãy thêm bằng Settings > Printers & scanners > Add device.", null, null);
        if (string.IsNullOrWhiteSpace(req.DriverName) && req.InfPath is null)
            return new(false, "Chưa chọn driver.", null, null);

        // Driver
        string driver = req.DriverName;
        if (req.InfPath is not null)
        {
            var inst = await DriverInstaller.InstallInfAsync(req.InfPath, ct).ConfigureAwait(false);
            if (!inst.Success) return new(false, "Không nạp được INF: " + inst.Message, null, null);
            log.Info(inst.Message);
        }
        if (!await PrinterOps.IsDriverInstalledAsync(driver, ct).ConfigureAwait(false))
        {
            var add = await PrinterOps.AddPrinterDriverAsync(driver, ct).ConfigureAwait(false);
            if (!add.Success) return new(false, $"Không thêm được driver '{driver}': {ProcessRunner.Truncate(add.Combined, 300)}", null, null);
        }

        // Cổng
        var printers = await PrinterOps.ListPrintersAsync(ct, includeInternal: true).ConfigureAwait(false);
        var portHosts = await ReadPortHostsAsync(ct).ConfigureAwait(false);
        string port = NetPrinterNaming.PickPortName(req.Ip, portHosts);
        if (!portHosts.ContainsKey(port))
        {
            var pr = proto == "RAW" ? await PrinterOps.AddTcpPortAsync(port, req.Ip, 9100, ct).ConfigureAwait(false)
                                    : await PrinterOps.AddLprPortAsync(port, req.Ip, "lp", ct).ConfigureAwait(false);
            if (!pr.Success) return new(false, $"Không tạo được cổng '{port}': {ProcessRunner.Truncate(pr.Combined, 300)}", null, null);
        }
        else log.Info($"Dùng lại cổng '{port}'.");

        // Máy in
        string name = NetPrinterNaming.PickPrinterName(req.Model, req.Ip, printers.Select(p => p.Name));
        var ap = await PrinterOps.AddPrinterAsync(name, driver, port, ct).ConfigureAwait(false);
        if (!ap.Success) return new(false, $"Không tạo được máy in '{name}': {ProcessRunner.Truncate(ap.Combined, 300)}", null, port);
        log.Info($"Đã tạo máy in '{name}' → cổng {port} (driver '{driver}').");
        var notes = new List<string>();
        if (req.SetA4)
        {
            var paper = await PrinterOps.SetA4Async(name, driver, ct).ConfigureAwait(false);
            notes.Add(paper.Message);
        }
        if (req.PrintTestPage)
        {
            var t = await PrinterOps.PrintTestPageAsync(name, ct).ConfigureAwait(false);
            notes.Add(t.Message);
        }
        return new(true, $"Đã cài máy in '{name}' (cổng {port}, driver '{driver}'). " + string.Join(" ", notes), name, port);
    }

    private static Task<Dictionary<string, string>> ReadPortHostsAsync(CancellationToken ct) =>
        Task.Run(() =>
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var s = new System.Management.ManagementObjectSearcher("SELECT Name, HostAddress FROM Win32_TCPIPPrinterPort");
            using var res = s.Get();
            foreach (System.Management.ManagementBaseObject mo in res)
                using (mo) d[mo["Name"] as string ?? ""] = mo["HostAddress"] as string ?? "";
            return d;
        }, ct);
}
