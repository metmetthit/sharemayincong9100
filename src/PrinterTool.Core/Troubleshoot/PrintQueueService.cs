using System.Management;
using System.Text.RegularExpressions;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Printing;
using PrinterTool.Core.Server;

namespace PrinterTool.Core.Troubleshoot;

public sealed record PrintJobInfo(
    string PrinterName, int JobId, string Document, string Owner, string Host, string Sender,
    string Status, long SizeBytes, int TotalPages, int PagesPrinted, DateTime? Submitted);

public sealed record PrinterHealth(string Name, string Status, HealthLevel Level, bool WorkOffline, bool Paused);

public enum HealthLevel { Ok, Busy, Warn, Bad }

public sealed record RepairResult(bool Ok, IReadOnlyList<string> Steps);

public static class PrintQueueLogic
{
    /// <summary>"HP LaserJet P1006, 61" → ("HP LaserJet P1006", 61). Tên máy in có thể chứa dấu phẩy: tách ở dấu phẩy CUỐI.</summary>
    public static (string Printer, int JobId)? ParseJobName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        int i = name.LastIndexOf(',');
        if (i <= 0) return null;
        return int.TryParse(name[(i + 1)..].Trim(), out int id) ? (name[..i].Trim(), id) : null;
    }

    private static readonly Regex NetDoc = new(@"^Mạng - (?<ip>[^ ]+?)(:\d+)? - \d{2}:\d{2}:\d{2}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Job do server của ta tạo ("Mạng - &lt;ip&gt; - hh:mm:ss") → IP máy gửi; không phải thì null.</summary>
    public static string? ClientIpFromDocument(string? doc)
    {
        if (doc is null) return null;
        var m = NetDoc.Match(doc.Trim());
        return m.Success ? m.Groups["ip"].Value : null;
    }

    public static string Sender(string? doc, string? host, string? owner)
    {
        string? ip = ClientIpFromDocument(doc);
        if (ip is not null) return ip;
        string h = (host ?? "").Trim().TrimStart('\\');
        return h.Length > 0 ? h : (owner ?? "").Trim();
    }

    /// <summary>Văn bản trạng thái tiếng Việt từ Win32_Printer. Ưu tiên: tạm dừng / offline / lỗi phần cứng / đang in / sẵn sàng.</summary>
    public static (string Text, HealthLevel Level) StatusText(uint printerStatus, uint detectedError, bool workOffline, bool paused)
    {
        if (detectedError == 8) return ("Kẹt giấy", HealthLevel.Bad);
        if (detectedError == 4) return ("Hết giấy", HealthLevel.Bad);
        if (detectedError == 7) return ("Mở nắp máy in", HealthLevel.Bad);
        if (detectedError == 6) return ("Hết mực/toner", HealthLevel.Bad);
        if (detectedError == 11) return ("Khay ra đầy", HealthLevel.Bad);
        if (detectedError == 10) return ("Cần bảo trì", HealthLevel.Bad);
        if (paused) return ("Tạm dừng", HealthLevel.Warn);
        if (workOffline) return ("Offline (Use Printer Offline)", HealthLevel.Warn);
        if (detectedError == 9 || printerStatus == 7) return ("Offline", HealthLevel.Warn);
        if (detectedError == 3) return ("Sắp hết giấy", HealthLevel.Warn);
        if (detectedError == 5) return ("Sắp hết mực/toner", HealthLevel.Warn);
        return printerStatus switch
        {
            3 => ("Sẵn sàng", HealthLevel.Ok),
            4 => ("Đang in", HealthLevel.Busy),
            5 => ("Đang khởi động", HealthLevel.Busy),
            6 => ("Ngừng in", HealthLevel.Warn),
            1 or 2 => ("Không rõ", HealthLevel.Warn),
            _ => ("Lỗi", HealthLevel.Bad),
        };
    }
}

public static class PrintQueueService
{

    private static DateTime? ParseWmiTime(object? v)
    {
        if (v is not string s || s.Length < 14) return null;
        try { return ManagementDateTimeConverter.ToDateTime(s); } catch (ArgumentOutOfRangeException) { return null; }
    }

    public static Task<IReadOnlyList<PrintJobInfo>> ListJobsAsync(CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<PrintJobInfo>>(() =>
        {
            var list = new List<PrintJobInfo>();
            using var s = new ManagementObjectSearcher("SELECT Name, JobId, Document, Owner, HostPrintQueue, JobStatus, Size, TotalPages, PagesPrinted, TimeSubmitted FROM Win32_PrintJob");
            using var res = s.Get();
            foreach (ManagementBaseObject mo in res)
            {
                ct.ThrowIfCancellationRequested();
                using (mo)
                {
                    var parsed = PrintQueueLogic.ParseJobName(mo["Name"] as string);
                    if (parsed is null) continue;
                    string doc = mo["Document"] as string ?? "";
                    string owner = mo["Owner"] as string ?? "";
                    string host = mo["HostPrintQueue"] as string ?? "";
                    list.Add(new PrintJobInfo(parsed.Value.Printer, mo["JobId"] is null ? parsed.Value.JobId : Convert.ToInt32(mo["JobId"]), doc, owner, host,
                        PrintQueueLogic.Sender(doc, host, owner), mo["JobStatus"] as string ?? "",
                        mo["Size"] is null ? 0 : Convert.ToInt64(mo["Size"]),
                        mo["TotalPages"] is null ? 0 : Convert.ToInt32(mo["TotalPages"]),
                        mo["PagesPrinted"] is null ? 0 : Convert.ToInt32(mo["PagesPrinted"]),
                        ParseWmiTime(mo["TimeSubmitted"])));
                }
            }
            return list.OrderBy(j => j.PrinterName).ThenBy(j => j.JobId).ToList();
        }, ct);

    public static async Task<ExecOutcome> DeleteJobAsync(string printer, int jobId, CancellationToken ct = default)
    {
        var r = await PowerShellRunner.RunAsync($"Remove-PrintJob -PrinterName {PowerShellRunner.Quote(printer)} -ID {jobId}", TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        return new(r.ExitCode == 0, r.ExitCode == 0 ? "Đã xoá lệnh in." : r.Combined.Trim());
    }

    public static async Task<ExecOutcome> ClearPrinterAsync(string printer, CancellationToken ct = default)
    {
        var r = await PowerShellRunner.RunAsync($"Get-PrintJob -PrinterName {PowerShellRunner.Quote(printer)} | Remove-PrintJob", TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
        return new(r.ExitCode == 0, r.ExitCode == 0 ? "Đã xoá hết lệnh của máy in." : r.Combined.Trim());
    }

    public static Task<IReadOnlyList<PrinterHealth>> ListPrinterHealthAsync(CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<PrinterHealth>>(() =>
        {
            var list = new List<PrinterHealth>();
            using var s = new ManagementObjectSearcher("SELECT Name, DriverName, PortName, PrinterStatus, DetectedErrorState, WorkOffline, PrinterState FROM Win32_Printer");
            using var res = s.Get();
            foreach (ManagementBaseObject mo in res)
            {
                ct.ThrowIfCancellationRequested();
                using (mo)
                {
                    string name = mo["Name"] as string ?? "";
                    if (PrinterFilter.IsVirtual(name, mo["DriverName"] as string, mo["PortName"] as string) || Passthrough.IsPassthroughName(name)) continue;
                    uint status = mo["PrinterStatus"] is null ? 2u : Convert.ToUInt32(mo["PrinterStatus"]);
                    uint err = mo["DetectedErrorState"] is null ? 0u : Convert.ToUInt32(mo["DetectedErrorState"]);
                    bool offline = mo["WorkOffline"] is true;
                    bool paused = mo["PrinterState"] is not null && (Convert.ToUInt32(mo["PrinterState"]) & 1) == 1;
                    var (text, level) = PrintQueueLogic.StatusText(status, err, offline, paused);
                    list.Add(new PrinterHealth(name, text, level, offline, paused));
                }
            }
            return list.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }, ct);

    /// <summary>Bỏ "Use Printer Offline" và tiếp tục in (Win32_Printer.Resume) cho một máy in.</summary>
    public static Task<ExecOutcome> SetOnlineAsync(string printer, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            string safe = printer.Replace("\\", "\\\\").Replace("'", "\\'");
            using var s = new ManagementObjectSearcher($"SELECT * FROM Win32_Printer WHERE Name = '{safe}'");
            using var res = s.Get();
            foreach (ManagementObject mo in res.Cast<ManagementObject>())
            {
                using (mo)
                {
                    var notes = new List<string>();
                    if (mo["WorkOffline"] is true)
                    {
                        mo["WorkOffline"] = false;
                        mo.Put();
                        notes.Add("đã bỏ Offline");
                    }
                    if (mo["PrinterState"] is not null && (Convert.ToUInt32(mo["PrinterState"]) & 1) == 1)
                    {
                        var rc = mo.InvokeMethod("Resume", null);
                        notes.Add($"Resume={rc}");
                    }
                    return new ExecOutcome(true, notes.Count == 0 ? "Máy in không offline / không tạm dừng." : string.Join("; ", notes));
                }
            }
            return new ExecOutcome(false, $"Không thấy máy in '{printer}'.");
        }, ct);

    // ------------------------------------------------------------ sửa nhanh (cần quyền admin)

    private static async Task<bool> WaitStatusAsync(string service, string wanted, TimeSpan timeout, CancellationToken ct)
    {
        var end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            var r = await PowerShellRunner.RunAsync($"(Get-Service -Name {service}).Status", TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            if (r.ExitCode == 0 && r.StdOut.Trim().Equals(wanted, StringComparison.OrdinalIgnoreCase)) return true;
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
        return false;
    }

    private static async Task EnsureRawServerAsync(List<string> steps, CancellationToken ct)
    {
        var st = await ServiceManager.GetStatusAsync(ct).ConfigureAwait(false);
        if (st is null) { steps.Add("Service PrinterToolRawServer chưa cài — bỏ qua."); return; }
        if (st == System.ServiceProcess.ServiceControllerStatus.Running) { steps.Add("OK PrinterToolRawServer đang chạy."); return; }
        var r = await new ServiceManager().StartAsync(ct).ConfigureAwait(false);
        steps.Add($"{(r.Success ? "OK" : "LỖI")} khởi động PrinterToolRawServer: {r.Message}");
    }

    public static async Task<RepairResult> RestartSpoolerAsync(CancellationToken ct = default)
    {
        var steps = new List<string>();
        var r = await PowerShellRunner.RunAsync("Restart-Service -Name Spooler -Force", TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
        steps.Add($"{(r.ExitCode == 0 ? "OK" : "LỖI")} Restart-Service Spooler {(r.ExitCode == 0 ? "" : r.Combined.Trim())}");
        bool running = await WaitStatusAsync("Spooler", "Running", TimeSpan.FromSeconds(30), CancellationToken.None).ConfigureAwait(false);
        steps.Add(running ? "OK Spooler đang chạy." : "LỖI Spooler chưa chạy sau 30 giây.");
        await EnsureRawServerAsync(steps, CancellationToken.None).ConfigureAwait(false);
        return new RepairResult(running && !steps.Any(s => s.StartsWith("LỖI")), steps);
    }

    public static string SpoolDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "spool", "PRINTERS");

    public static async Task<RepairResult> ClearSpoolAsync(CancellationToken ct = default)
    {
        var steps = new List<string>();
        bool stopped = false;
        try
        {
            var r = await PowerShellRunner.RunAsync("Stop-Service -Name Spooler -Force", TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
            steps.Add($"{(r.ExitCode == 0 ? "OK" : "LỖI")} dừng Spooler {(r.ExitCode == 0 ? "" : r.Combined.Trim())}");
            stopped = await WaitStatusAsync("Spooler", "Stopped", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            if (!stopped) steps.Add("LỖI Spooler chưa dừng — không xoá file spool.");
            else
            {
                int deleted = 0, failed = 0;
                if (Directory.Exists(SpoolDirectory))
                    foreach (string f in Directory.GetFiles(SpoolDirectory))
                    {
                        try { File.Delete(f); deleted++; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed++; }
                    }
                steps.Add($"{(failed == 0 ? "OK" : "LỖI")} xoá {deleted} file spool{(failed > 0 ? $", {failed} file không xoá được" : "")}.");
            }
        }
        finally
        {
            var r = await PowerShellRunner.RunAsync("Start-Service -Name Spooler", TimeSpan.FromSeconds(60), CancellationToken.None).ConfigureAwait(false);
            bool running = r.ExitCode == 0 && await WaitStatusAsync("Spooler", "Running", TimeSpan.FromSeconds(30), CancellationToken.None).ConfigureAwait(false);
            steps.Add($"{(running ? "OK" : "LỖI")} chạy lại Spooler.");
            await EnsureRawServerAsync(steps, CancellationToken.None).ConfigureAwait(false);
        }
        foreach (string s in steps) Logger.Instance.Info("Sửa lỗi in: " + s);
        return new RepairResult(stopped && !steps.Any(s => s.StartsWith("LỖI")), steps);
    }
}

public sealed record ExecOutcome(bool Ok, string Message);

/// <summary>Bảo vệ timer tự làm mới: không chạy chồng và dừng được.</summary>
public sealed class RefreshGuard
{
    private int _busy;
    private volatile bool _stopped;
    public bool Stopped => _stopped;
    public void Stop() => _stopped = true;
    public void Start() => _stopped = false;
    /// <summary>true nếu được phép chạy (và đã đánh dấu bận); gọi <see cref="Release"/> khi xong.</summary>
    public bool TryEnter() => !_stopped && Interlocked.Exchange(ref _busy, 1) == 0;
    public void Release() => Interlocked.Exchange(ref _busy, 0);
}
