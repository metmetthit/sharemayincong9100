using System.IO.Compression;
using System.Management;
using System.Net.NetworkInformation;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using PrinterTool.Core.Devices;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Network;
using PrinterTool.Core.Server;

namespace PrinterTool.Core.Diagnostics;

/// <summary>Một file trong gói báo cáo (đường dẫn trong zip + nội dung văn bản).</summary>
public sealed record ReportEntry(string Path, string Text);

/// <summary>Bộ thu thập độc lập: lỗi của một bộ không làm hỏng cả báo cáo.</summary>
public sealed record ReportCollector(string Name, Func<CancellationToken, Task<IReadOnlyList<ReportEntry>>> Collect);

public sealed record SharedPrinterLine(string Name, int Port, string Mode, string Decision);

/// <summary>Dữ liệu cho summary.txt (tách riêng để test định dạng).</summary>
public sealed record SummaryData(
    DateTime GeneratedAt, string ToolVersion, string MachineName, string WindowsInfo, bool IsAdmin, string ServiceState,
    IReadOnlyList<SharedPrinterLine> SharedPrinters, IReadOnlyList<string> PortOwners, AdapterInfo? Adapter,
    IReadOnlyList<string> RecentIssues, IReadOnlyList<string> CollectorErrors, string NetworkCategory = "không xác định", string Power = "không xác định", IReadOnlyList<string>? PrinterHealth = null, int PendingJobs = 0, string WebPrint = "không xác định", string AirPrint = "không xác định", string AppLock = "không xác định");

public static class SummaryFormatter
{
    public static string Format(SummaryData d)
    {
        var sb = new StringBuilder();
        sb.AppendLine("BÁO CÁO LỖI PRINTERTOOL");
        sb.AppendLine($"Thời điểm tạo : {d.GeneratedAt:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Phiên bản tool: PrinterTool {d.ToolVersion}");
        sb.AppendLine($"Tên máy       : {d.MachineName}");
        sb.AppendLine($"Windows       : {d.WindowsInfo}");
        sb.AppendLine($"Quyền Admin   : {(d.IsAdmin ? "có" : "KHÔNG")}");
        sb.AppendLine($"Service       : {d.ServiceState}");
        sb.AppendLine();
        sb.AppendLine("== Máy in đang phát (server.json) ==");
        if (d.SharedPrinters.Count == 0) sb.AppendLine("(không có)");
        foreach (var p in d.SharedPrinters)
            sb.AppendLine($"- {p.Name} | cổng RAW {p.Port} | chế độ {p.Mode} | {p.Decision}");
        sb.AppendLine();
        sb.AppendLine("== Cổng đang lắng nghe (9100–9120, 9180, 9190, 631, UDP 9181, UDP 161, UDP 5353) ==");
        if (d.PortOwners.Count == 0) sb.AppendLine("(không có / không đọc được)");
        foreach (string l in d.PortOwners) sb.AppendLine("- " + l);
        sb.AppendLine();
        sb.AppendLine("== Card mạng chính ==");
        sb.AppendLine($"Loại mạng Windows: {d.NetworkCategory}");
        sb.AppendLine($"Nguồn điện: {d.Power}");
        sb.AppendLine($"Lệnh in đang chờ: {d.PendingJobs}");
        sb.AppendLine($"In qua QR (điện thoại): {d.WebPrint}");
        sb.AppendLine($"AirPrint / Mopria (nút In của điện thoại): {d.AirPrint}");
        sb.AppendLine($"Khoá mật khẩu: {d.AppLock}");
        if (d.PrinterHealth is { Count: > 0 }) { sb.AppendLine("Tình trạng máy in:"); foreach (string h in d.PrinterHealth) sb.AppendLine("- " + h); }
        if (d.Adapter is null) sb.AppendLine("(không đọc được)");
        else
        {
            var a = d.Adapter;
            sb.AppendLine($"- {a.Alias} | MAC {a.Mac} | IP {a.Ip}/{a.Mask} | gateway {a.Gateway} | DNS {string.Join(", ", a.DnsServers)} | {(a.DhcpEnabled ? "DHCP" : "IP tĩnh")}");
        }
        sb.AppendLine();
        sb.AppendLine("== 30 dòng ERROR/WARN gần nhất trong log ==");
        if (d.RecentIssues.Count == 0) sb.AppendLine("(không có)");
        foreach (string l in d.RecentIssues) sb.AppendLine(l);
        if (d.CollectorErrors.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("== Mục thu thập bị lỗi (xem file *.error.txt) ==");
            foreach (string e in d.CollectorErrors) sb.AppendLine("- " + e);
        }
        sb.AppendLine();
        sb.AppendLine("Chi tiết: logs\\, printers.json, drivers.json, ports.json, usb_devices.json, server.json, network.json, listeners.txt, firewall.txt, events_printservice.txt");
        return sb.ToString();
    }
}

/// <summary>Chia sẻ kết quả truy vấn nặng (WMI) giữa các bộ thu thập.</summary>
public sealed class ReportContext
{
    private readonly Dictionary<string, Lazy<Task<object>>> _cache = new();
    public Task<T> GetAsync<T>(string key, Func<Task<T>> factory) where T : notnull
    {
        Lazy<Task<object>> l;
        lock (_cache)
        {
            if (!_cache.TryGetValue(key, out l!))
                _cache[key] = l = new Lazy<Task<object>>(async () => (await factory().ConfigureAwait(false))!);
        }
        return l.Value.ContinueWith(t => (T)t.Result, TaskContinuationOptions.ExecuteSynchronously);
    }
}

/// <summary>Gói báo cáo lỗi (D19): zip trên Desktop gồm log, thông tin máy in/driver/cổng/mạng/firewall/sự kiện PrintService.</summary>
public sealed class ReportBuilder
{
    public TimeSpan CollectorTimeout { get; set; } = TimeSpan.FromSeconds(60);
    public IReadOnlyList<ReportCollector> Collectors { get; }

    public ReportBuilder(IReadOnlyList<ReportCollector>? collectors = null) =>
        Collectors = collectors ?? StandardCollectors.Create(new ReportContext());

    public static string BuildFileName(string machineName, DateTime now)
    {
        var sb = new StringBuilder();
        foreach (char c in machineName) sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        return $"PrinterTool_BaoCao_{(sb.Length == 0 ? "PC" : sb.ToString())}_{now:yyyyMMdd_HHmm}.zip";
    }

    /// <summary>Desktop của user; không có thì %ProgramData%\PrinterTool\reports.</summary>
    public static string ResolveOutputDirectory(string? desktop = null, string? fallbackRoot = null)
    {
        desktop ??= Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrEmpty(desktop) && Directory.Exists(desktop)) return desktop;
        return Path.Combine(fallbackRoot ?? AppPaths.DataDirectory, "reports");
    }

    /// <summary>Chạy một bộ thu thập với timeout; lỗi/timeout → file "&lt;tên&gt;.error.txt".</summary>
    public async Task<(IReadOnlyList<ReportEntry> Entries, string? Error)> RunCollectorAsync(ReportCollector c, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(CollectorTimeout);
            var task = Task.Run(() => c.Collect(cts.Token), CancellationToken.None);
            var done = await Task.WhenAny(task, Task.Delay(CollectorTimeout, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (done != task)
            {
                cts.Cancel();
                string msg = $"Quá thời gian ({CollectorTimeout.TotalSeconds:0}s).";
                Logger.Instance.Warn($"Báo cáo: '{c.Name}' {msg}");
                return (new[] { new ReportEntry(c.Name + ".error.txt", msg) }, msg);
            }
            return (await task.ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Logger.Instance.Warn($"Báo cáo: '{c.Name}' lỗi: {ex.Message}");
            return (new[] { new ReportEntry(c.Name + ".error.txt", ex.ToString()) }, ex.Message);
        }
    }

    /// <summary>Tạo zip trong <paramref name="outputDir"/> (null = Desktop/fallback); trả đường dẫn.</summary>
    public async Task<string> BuildAsync(string? outputDir = null, CancellationToken ct = default, DateTime? now = null)
    {
        var results = await Task.WhenAll(Collectors.Select(c => RunCollectorAsync(c, ct))).ConfigureAwait(false);
        outputDir ??= ResolveOutputDirectory();
        Directory.CreateDirectory(outputDir);
        string path = Path.Combine(outputDir, BuildFileName(Environment.MachineName, now ?? DateTime.Now));
        string tmp = path + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in results.SelectMany(r => r.Entries))
                {
                    string name = e.Path.Replace('\\', '/').TrimStart('/');
                    if (!used.Add(name)) continue;
                    var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                    using var w = new StreamWriter(entry.Open(), new UTF8Encoding(true));
                    w.Write(e.Text);
                }
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally { try { File.Delete(tmp); } catch (IOException) { } }
        Logger.Instance.Info($"Đã tạo báo cáo: {path}");
        return path;
    }
}

/// <summary>Các bộ thu thập chuẩn. Không bao giờ đọc nội dung tài liệu in, spool, mật khẩu hay file người dùng.</summary>
public static class StandardCollectors
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string ToJson(object o) => JsonSerializer.Serialize(o, Json);

    public static object? Norm(object? v) => v switch
    {
        null => null,
        string or bool or int or long or uint or ulong or short or ushort or byte or double or float => v,
        Array arr => arr.Cast<object?>().Select(Norm).ToList(),
        _ => v.ToString(),
    };

    /// <summary>Truy vấn WMI → danh sách từ điển (chỉ các thuộc tính yêu cầu).</summary>
    public static List<Dictionary<string, object?>> Wmi(string? scope, string query, params string[] props)
    {
        var list = new List<Dictionary<string, object?>>();
        using var s = scope is null ? new ManagementObjectSearcher(query)
                                    : new ManagementObjectSearcher(new ManagementScope(scope), new ObjectQuery(query));
        using var res = s.Get();
        foreach (ManagementBaseObject mo in res)
        {
            using (mo)
            {
                var d = new Dictionary<string, object?>();
                foreach (string p in props)
                {
                    try { d[p] = Norm(mo[p]); } catch (ManagementException) { d[p] = null; }
                }
                list.Add(d);
            }
        }
        return list;
    }

    private static IReadOnlyList<ReportEntry> One(string path, string text) => new[] { new ReportEntry(path, text) };

    public static string WindowsInfo()
    {
        string product = "", disp = "", build = "";
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            product = k?.GetValue("ProductName") as string ?? "";
            disp = k?.GetValue("DisplayVersion") as string ?? k?.GetValue("ReleaseId") as string ?? "";
            build = $"{k?.GetValue("CurrentBuild")}.{k?.GetValue("UBR")}";
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException) { }
        return $"{product} {disp} (build {build}), {(Environment.Is64BitOperatingSystem ? "64" : "32")}-bit OS, tiến trình {(Environment.Is64BitProcess ? "64" : "32")}-bit, {Environment.OSVersion.VersionString}";
    }

    public static bool IsAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Đọc các dòng ERROR/WARN mới nhất (tối đa <paramref name="max"/>) từ các log gần nhất. Pure trên danh sách dòng.</summary>
    public static List<string> LastIssues(IEnumerable<string> lines, int max = 30) =>
        lines.Where(l => l.Contains("[ERROR]") || l.Contains("[WARN ]") || l.Contains("[WARN]")).TakeLast(max).ToList();

    private static string ReadSharedText(string path, int maxBytes = 5 * 1024 * 1024)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long start = Math.Max(0, fs.Length - maxBytes);
        fs.Seek(start, SeekOrigin.Begin);
        using var r = new StreamReader(fs, Encoding.UTF8);
        return (start > 0 ? "(... bị cắt bớt phần đầu ...)\n" : "") + r.ReadToEnd();
    }

    private static List<string> RecentLogLines()
    {
        var lines = new List<string>();
        if (!Directory.Exists(AppPaths.LogDirectory)) return lines;
        foreach (string f in Directory.GetFiles(AppPaths.LogDirectory, "*.log").OrderBy(f => f).TakeLast(3))
        {
            try { lines.AddRange(ReadSharedText(f, 1024 * 1024).Split('\n').Select(l => l.TrimEnd('\r'))); }
            catch (IOException) { }
        }
        return lines;
    }

    private static async Task<string> PsAsync(string script, CancellationToken ct)
    {
        var r = await PowerShellRunner.RunAsync(script, TimeSpan.FromSeconds(55), ct).ConfigureAwait(false);
        return r.Combined + (r.Success ? "" : $"\n(exit {r.ExitCode})");
    }

    private const string ListenersScript =
        "$o = @();" +
        "Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue | Where-Object { ($_.LocalPort -ge 9100 -and $_.LocalPort -le 9120) -or $_.LocalPort -eq 9180 -or $_.LocalPort -eq 9190 -or $_.LocalPort -eq 631 } | ForEach-Object { $p = Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue; $o += ('TCP {0}:{1} PID {2} {3}' -f $_.LocalAddress,$_.LocalPort,$_.OwningProcess,$p.ProcessName) };" +
        "Get-NetUDPEndpoint -ErrorAction SilentlyContinue | Where-Object { $_.LocalPort -eq 9181 -or $_.LocalPort -eq 161 -or $_.LocalPort -eq 5353 } | ForEach-Object { $p = Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue; $o += ('UDP {0}:{1} PID {2} {3}' -f $_.LocalAddress,$_.LocalPort,$_.OwningProcess,$p.ProcessName) };" +
        "if ($o.Count -eq 0) { '(không có cổng nào trong dải được lắng nghe)' } else { $o }";

    private const string FirewallScript =
        "$r = @(Get-NetFirewallRule -DisplayName 'PrinterTool*' -ErrorAction SilentlyContinue);" +
        "if ($r.Count -eq 0) { '(không có rule firewall PrinterTool*)' } else { foreach ($x in $r) {" +
        "$pf = $x | Get-NetFirewallPortFilter; $af = $x | Get-NetFirewallApplicationFilter;" +
        "('{0} | enabled={1} | {2} {3} | profile={4} | proto={5} port={6} | program={7}' -f $x.DisplayName,$x.Enabled,$x.Direction,$x.Action,$x.Profile,$pf.Protocol,$pf.LocalPort,$af.Program) } }";

    private const string EventsScript =
        "foreach ($log in 'Microsoft-Windows-PrintService/Admin','Microsoft-Windows-PrintService/Operational') {" +
        "'=== ' + $log + ' ===';" +
        "try { $ev = @(Get-WinEvent -LogName $log -MaxEvents 200 -ErrorAction Stop); if ($ev.Count -eq 0) { '(không có sự kiện)' } else {" +
        "foreach ($e in $ev) { $m = ($e.Message -replace '\\s+',' '); if ($m.Length -gt 400) { $m = $m.Substring(0,400) }; ('{0:yyyy-MM-dd HH:mm:ss} [{1}] id={2} {3}' -f $e.TimeCreated,$e.LevelDisplayName,$e.Id,$m) } } }" +
        "catch { '(không đọc được: ' + $_.Exception.Message + ')' } }";

    public static IReadOnlyList<ReportCollector> Create(ReportContext ctx)
    {
        Task<string> Listeners(CancellationToken ct) => ctx.GetAsync("listeners", () => PsAsync(ListenersScript, ct));
        Task<Dictionary<string, Passthrough.DriverTraits>> Traits() =>
            ctx.GetAsync("traits", () => Task.Run(PassthroughManager.QueryAllTraits));

        return new List<ReportCollector>
        {
            new("summary.txt", async ct =>
            {
                var shared = new List<SharedPrinterLine>();
                try
                {
                    var cfg = ServerConfig.Load();
                    Dictionary<string, Passthrough.DriverTraits>? traits = null;
                    try { traits = await Traits().ConfigureAwait(false); } catch (Exception) { }
                    foreach (var e in cfg)
                    {
                        string driver = PrinterQueueInfoSafe(e.PrinterName);
                        var t = traits is not null && traits.TryGetValue(driver, out var tt) ? tt : null;
                        var (mode, why) = Passthrough.Decide(e.Mode, t);
                        shared.Add(new SharedPrinterLine(e.PrinterName + (e.Enabled ? "" : " (tắt)"), e.Port, e.Mode.ToString(), $"{mode}: {why}"));
                    }
                }
                catch (Exception ex) { shared.Add(new SharedPrinterLine("(không đọc được server.json)", 0, "", ex.Message)); }

                string listeners = "";
                try { listeners = await Listeners(ct).ConfigureAwait(false); } catch (Exception) { }
                AdapterInfo? ad = null;
                try { ad = StaticIpManager.GetPrimaryAdapter(); } catch (Exception) { }
                string svc;
                try { svc = ServiceManager.DescribeStatus(ServiceManager.GetStatus()); } catch (Exception ex) { svc = "không đọc được: " + ex.Message; }

                var data = new SummaryData(DateTime.Now, AppInfo.Current, Environment.MachineName, WindowsInfo(), IsAdmin(), svc, shared,
                    listeners.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList(), ad, LastIssues(RecentLogLines()), Array.Empty<string>(), await NetDescribeAsync(ad, ct), await PowerDescribeAsync(ct), await HealthLinesAsync(), await JobCountAsync(), WebPrintDescribe(listeners), AirPrintDescribe(listeners), Security.AppLockEmbedded.Describe());
                return One("summary.txt", SummaryFormatter.Format(data));
            }),

            new("logs", ct =>
            {
                var list = new List<ReportEntry>();
                if (Directory.Exists(AppPaths.LogDirectory))
                    foreach (string f in Directory.GetFiles(AppPaths.LogDirectory, "*.log"))
                    {
                        if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-7)) continue;
                        try { list.Add(new ReportEntry("logs/" + Path.GetFileName(f), ReadSharedText(f))); }
                        catch (IOException ex) { list.Add(new ReportEntry("logs/" + Path.GetFileName(f) + ".error.txt", ex.Message)); }
                    }
                return Task.FromResult<IReadOnlyList<ReportEntry>>(list);
            }),

            new("printers.json", async ct => One("printers.json", ToJson(await Task.Run(() => Wmi(null,
                "SELECT Name, DriverName, PortName, PrintProcessor, PrintJobDataType, Attributes, EnableBIDI, PrinterStatus, WorkOffline, Shared, Default FROM Win32_Printer",
                "Name", "DriverName", "PortName", "PrintProcessor", "PrintJobDataType", "Attributes", "EnableBIDI", "PrinterStatus", "WorkOffline", "Shared", "Default"), ct)))),

            new("drivers.json", async ct => One("drivers.json", ToJson(await Task.Run(() =>
            {
                var win32 = Wmi(null, "SELECT Name, Version, MonitorName, InfName, ConfigFile, DependentFiles, SupportedPlatform FROM Win32_PrinterDriver",
                    "Name", "Version", "MonitorName", "InfName", "ConfigFile", "DependentFiles", "SupportedPlatform");
                foreach (var d in win32)
                {
                    var files = d["DependentFiles"] as List<object?> ?? new();
                    d["HasPipelineConfig"] = files.OfType<string>().Any(Passthrough.IsPipelineConfigFile);
                    d["DependentFiles"] = files.Count; // chỉ số lượng, không liệt kê
                }
                object msft;
                try
                {
                    msft = Wmi(@"\\.\root\StandardCimv2", "SELECT Name, InfPath, PrinterEnvironment FROM MSFT_PrinterDriver", "Name", "InfPath", "PrinterEnvironment");
                }
                catch (Exception ex) { msft = "lỗi: " + ex.Message; }
                return new { Win32_PrinterDriver = win32, MSFT_PrinterDriver = msft };
            }, ct)))),

            new("ports.json", async ct => One("ports.json", ToJson(await Task.Run(() =>
            {
                var tcp = Wmi(null, "SELECT Name, HostAddress, PortNumber, Protocol, SNMPEnabled, Queue, Type FROM Win32_TCPIPPrinterPort",
                    "Name", "HostAddress", "PortNumber", "Protocol", "SNMPEnabled", "Queue", "Type");
                object all;
                try { all = Wmi(@"\\.\root\StandardCimv2", "SELECT Name, Description, PortMonitor, PrinterHostAddress, PortNumber FROM MSFT_PrinterPort", "Name", "Description", "PortMonitor", "PrinterHostAddress", "PortNumber"); }
                catch (Exception ex) { all = "lỗi: " + ex.Message; }
                return new { Win32_TCPIPPrinterPort = tcp, MSFT_PrinterPort = all };
            }, ct)))),

            new("usb_devices.json", async ct =>
            {
                var devs = await UsbPrinterWatcher.ScanAsync(ct).ConfigureAwait(false);
                return One("usb_devices.json", ToJson(devs.Select(d => new
                {
                    d.Name, d.PnpDeviceId, d.HardwareIds, d.CompatibleIds, d.ConfigManagerErrorCode, d.Present, d.PnpClass,
                })));
            }),

            new("server.json", ct =>
                Task.FromResult<IReadOnlyList<ReportEntry>>(One("server.json",
                    File.Exists(AppPaths.ServerConfigPath) ? File.ReadAllText(AppPaths.ServerConfigPath) : "(chưa có server.json)"))),

            new("network.json", async ct => One("network.json", ToJson(new
            {
                Primary = StaticIpManager.GetPrimaryAdapter(),
                NetworkCategory = await NetCategoryAsync(ct),
                LanAddresses = NetworkInfo.GetLanAddresses(),
                Adapters = NetworkInterface.GetAllNetworkInterfaces().Select(n => new { n.Name, n.Description, Status = n.OperationalStatus.ToString(), Type = n.NetworkInterfaceType.ToString() }),
            }))),

            new("power.json", async ct =>
            {
                var st = await Power.PowerOptimizer.ReadAsync(ct).ConfigureAwait(false);
                return One("power.json", ToJson(new { st.IsOptimized, Summary = Power.PowerOptimizer.Summary(st), st.Items }));
            }),
            new("jobs.json", async ct =>
            {
                var jobs = await Troubleshoot.PrintQueueService.ListJobsAsync(ct).ConfigureAwait(false);
                var health = await Troubleshoot.PrintQueueService.ListPrinterHealthAsync(ct).ConfigureAwait(false);
                return One("jobs.json", ToJson(new { PrinterHealth = health, Jobs = jobs.Select(j => new { j.PrinterName, j.JobId, j.Sender, j.Status, j.SizeBytes, j.TotalPages, j.PagesPrinted, j.Submitted }) }));
            }),
            new("listeners.txt", async ct => One("listeners.txt", await Listeners(ct).ConfigureAwait(false))),
            new("firewall.txt", async ct => One("firewall.txt", await PsAsync(FirewallScript, ct).ConfigureAwait(false))),
            new("events_printservice.txt", async ct => One("events_printservice.txt", await PsAsync(EventsScript, ct).ConfigureAwait(false))),
        };
    }

    /// <summary>"BẬT/TẮT, cổng 9190 đang lắng nghe/không" — KHÔNG bao giờ in PIN.</summary>
    public static string WebPrintDescribe(string listenersText, WebPrint.WebPrintConfig? cfg = null)
    {
        try
        {
            cfg ??= WebPrint.WebPrintConfigStore.Load();
            bool listening = listenersText.Split('\n').Any(l => l.Contains($":{ServerConstants.WebPrintPort} ") && l.TrimStart().StartsWith("TCP", StringComparison.Ordinal));
            return $"{(cfg.Enabled ? "BẬT" : "TẮT")}; cổng TCP {ServerConstants.WebPrintPort} {(listening ? "đang lắng nghe" : "KHÔNG lắng nghe")}";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return "không đọc được webprint.json: " + ex.Message;
        }
    }

    /// <summary>
    /// D31: "BẬT/TẮT; cổng TCP 631 đang lắng nghe/không; mDNS: đang quảng bá N/M máy in | lỗi …". Không có bí mật nào để lộ.
    /// </summary>
    public static string AirPrintDescribe(string listenersText, Ipp.AirPrintConfig? cfg = null, Ipp.AirPrintStatus? status = null, bool loadStatus = true)
    {
        try
        {
            cfg ??= Ipp.AirPrintConfigStore.Load();
            if (status is null && loadStatus) status = Ipp.AirPrintStatusStore.Load();
            bool listening = listenersText.Split('\n').Any(l => l.Contains($":{ServerConstants.IppPort} ") && l.TrimStart().StartsWith("TCP", StringComparison.Ordinal));
            string state = $"{(cfg.Enabled ? "BẬT" : "TẮT")}; cổng TCP {ServerConstants.IppPort} {(listening ? "đang lắng nghe" : "KHÔNG lắng nghe")}";
            if (!cfg.Enabled) return state;
            string mdns = status is null ? "mDNS: chưa có trạng thái (service chưa quảng bá)"
                : status.Error is not null ? "mDNS: LỖI — " + status.Error
                : $"mDNS (tự quảng bá): đang quảng bá {status.Advertised}/{status.Printers} máy in" + (status.Address is null ? "" : $" tại {status.Address}");
            return state + "; " + mdns;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return "không đọc được airprint.json: " + ex.Message;
        }
    }

    private static async Task<string> NetCategoryAsync(CancellationToken ct)
    {
        try
        {
            var ad = StaticIpManager.GetPrimaryAdapter();
            return ad is null ? "Unknown" : (await NetworkProfile.GetAsync(ad.Index, ct).ConfigureAwait(false)).ToString();
        }
        catch (Exception) { return "Unknown"; }
    }

    private static async Task<string> NetDescribeAsync(AdapterInfo? ad, CancellationToken ct)
    {
        try { return ad is null ? "không xác định" : NetworkProfile.Describe(await NetworkProfile.GetAsync(ad.Index, ct).ConfigureAwait(false)); }
        catch (Exception) { return "không xác định"; }
    }

    private static async Task<string> PowerDescribeAsync(CancellationToken ct)
    {
        try { return Power.PowerOptimizer.Summary(await ctxPower(ct).ConfigureAwait(false)); }
        catch (Exception) { return "không xác định"; }
    }

    private static Task<Power.PowerState> ctxPower(CancellationToken ct) => Power.PowerOptimizer.ReadAsync(ct);

    private static async Task<IReadOnlyList<string>?> HealthLinesAsync()
    {
        try { return (await Troubleshoot.PrintQueueService.ListPrinterHealthAsync()).Select(p => $"{p.Name}: {p.Status}").ToList(); }
        catch (Exception) { return null; }
    }

    private static async Task<int> JobCountAsync()
    {
        try { return (await Troubleshoot.PrintQueueService.ListJobsAsync()).Count; }
        catch (Exception) { return 0; }
    }

    private static string PrinterQueueInfoSafe(string printerName)
    {
        try { return Printing.PrinterQueueInfo.Read(printerName)?.DriverName ?? ""; }
        catch (Exception) { return ""; }
    }
}
