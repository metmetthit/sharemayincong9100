using System.Diagnostics;
using System.Management;
using System.Text.Json;
using System.Text.RegularExpressions;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Power;
using PrinterTool.Core.Printing;
using PrinterTool.Core.Server;

namespace PrinterTool.Core.Setup;

/// <summary>Một máy in do 1-Click tạo ra (ghi vào client.json).</summary>
public sealed record ClientPrinterEntry(string PrinterName, string PortName, string Server, int Port, DateTime Created);

/// <summary>client.json: danh sách máy in 1-Click đã tạo trên máy này (để gỡ cài đặt biết chính xác cái nào).</summary>
public static class ClientRegistry
{
    public static string DefaultPath => Path.Combine(AppPaths.DataDirectory, "client.json");

    public static List<ClientPrinterEntry> Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (!File.Exists(path)) return new();
            return JsonSerializer.Deserialize<List<ClientPrinterEntry>>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Logger.Instance.Warn("Không đọc được client.json: " + ex.Message);
            return new();
        }
    }

    /// <summary>Thêm/cập nhật (theo tên máy in, không phân biệt hoa thường). Lỗi ghi file chỉ log, không làm hỏng 1-Click.</summary>
    public static void Record(ClientPrinterEntry entry, string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            var list = Load(path);
            list.RemoveAll(e => string.Equals(e.PrinterName, entry.PrinterName, StringComparison.OrdinalIgnoreCase));
            list.Add(entry);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Instance.Warn("Không ghi được client.json: " + ex.Message);
        }
    }
}

public sealed record PrinterRow(string Name, string Port, string Comment);

public static class ClientDetection
{
    public const string Marker = "Tạo bởi PrinterTool";
    private static readonly Regex PortPattern = new(@"^IP_\d{1,3}(\.\d{1,3}){3}_\d{1,5}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Hợp của: client.json (còn tồn tại) + comment chứa Marker + cổng theo mẫu IP_a.b.c.d_port. Bỏ hàng đợi trung chuyển.</summary>
    public static List<PrinterRow> Select(IReadOnlyList<PrinterRow> all, IReadOnlyList<ClientPrinterEntry> registry)
    {
        var names = new HashSet<string>(registry.Select(r => r.PrinterName), StringComparer.OrdinalIgnoreCase);
        return all.Where(p => !Passthrough.IsPassthroughName(p.Name) &&
                (names.Contains(p.Name) ||
                 p.Comment.Contains(Marker, StringComparison.OrdinalIgnoreCase) ||
                 PortPattern.IsMatch(p.Port)))
            .ToList();
    }

    /// <summary>Cổng chỉ xoá khi KHÔNG còn máy in nào ngoài danh sách bị gỡ dùng nó.</summary>
    public static List<string> PortsToRemove(IReadOnlyList<PrinterRow> removing, IReadOnlyList<PrinterRow> all)
    {
        var gone = new HashSet<string>(removing.Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
        var stillUsed = new HashSet<string>(all.Where(p => !gone.Contains(p.Name)).Select(p => p.Port), StringComparer.OrdinalIgnoreCase);
        return removing.Select(r => r.Port).Where(p => p.Length > 0 && !stillUsed.Contains(p))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}

public sealed record UninstallDetection(
    bool ServiceInstalled,
    IReadOnlyList<string> FirewallRules,
    IReadOnlyList<string> PassthroughQueues,
    string InstallDir, bool InstallDirExists,
    IReadOnlyList<PrinterRow> ClientPrinters,
    IReadOnlyList<PrinterRow> AllPrinters,
    IReadOnlyList<string> PowerItemsChanged,
    string DataDir, bool DataDirExists, bool WebPrintFilesExist = false, bool AirPrintFilesExist = false)
{
    public bool HasServer => ServiceInstalled || FirewallRules.Count > 0 || PassthroughQueues.Count > 0 || InstallDirExists || WebPrintFilesExist || AirPrintFilesExist;
    public bool HasClient => ClientPrinters.Count > 0;
    public bool HasPower => PowerItemsChanged.Count > 0;

    /// <summary>Tên tiếng Việt của các mục nguồn điện (khoá nội bộ sleep/hibernate/usb/nic/lid).</summary>
    public string PowerItemsText => string.Join(", ", PowerItemsChanged.Select(k => k switch
    {
        "sleep" => "ngủ",
        "hibernate" => "ngủ đông",
        "usb" => "điện cổng USB",
        "nic" => "card mạng",
        "lid" => "gập nắp laptop",
        _ => k,
    }));
    public bool HasData => DataDirExists;
}

public sealed record UninstallOptions(bool Server, bool Client, bool Power, bool Data);

public sealed record StepResult(string Id, string Title, bool Ok, string Message);

public sealed record ExecResult(bool Ok, string Message);

/// <summary>Các thao tác thật trên hệ thống; tách ra để test thứ tự/logic mà không đụng máy.</summary>
public interface IUninstallExecutor
{
    Task<ExecResult> RestorePowerAsync(CancellationToken ct);
    Task<ExecResult> RemovePrinterAsync(string name, CancellationToken ct);
    Task<ExecResult> RemovePortAsync(string port, CancellationToken ct);
    Task<ExecResult> UninstallServiceAsync(CancellationToken ct);
    Task<ExecResult> RemoveFirewallRuleAsync(string ruleName, CancellationToken ct);
    Task<ExecResult> RemoveQueueAsync(string queueName, CancellationToken ct);
    Task<ExecResult> RemoveInstallDirAsync(string dir, CancellationToken ct);
    /// <summary>Tắt In qua QR: xoá webprint.json (PIN) và thư mục tạm webprint\ — để cài lại service không tự bật lại.</summary>
    Task<ExecResult> RemoveWebPrintAsync(CancellationToken ct);
    /// <summary>Tắt AirPrint/Mopria (D31): xoá airprint.json, airprint-status.json, thư mục tạm airprint\ và 2 rule tường lửa (TCP 631, UDP 5353).</summary>
    Task<ExecResult> RemoveAirPrintAsync(CancellationToken ct);
    Task<ExecResult> RemoveDataDirAsync(string dir, CancellationToken ct);
}

public static class Uninstaller
{
    /// <summary>Mặc định: tick "máy chủ" nếu có gì để gỡ; các ô khác không tick.</summary>
    public static UninstallOptions DefaultOptions(UninstallDetection d) => new(d.HasServer, false, false, false);

    /// <summary>Tùy chọn hiệu lực: bỏ ô không có gì để gỡ.</summary>
    public static UninstallOptions Effective(UninstallOptions o, UninstallDetection d) =>
        new(o.Server && d.HasServer, o.Client && d.HasClient, o.Power && d.HasPower, o.Data && d.HasData);

    /// <summary>Mô tả chính xác những gì sẽ làm, theo thứ tự thực hiện: nguồn điện → máy trạm → máy chủ → dữ liệu.</summary>
    public static List<string> DescribePlan(UninstallOptions o, UninstallDetection d)
    {
        o = Effective(o, d);
        var l = new List<string>();
        if (o.Power) l.Add("Trả nguồn điện về như cũ: " + d.PowerItemsText);
        if (o.Client)
        {
            foreach (var p in d.ClientPrinters) l.Add($"Xoá máy in 1-Click: {p.Name} (cổng {p.Port})");
            foreach (string port in ClientDetection.PortsToRemove(d.ClientPrinters, d.AllPrinters)) l.Add($"Xoá cổng TCP/IP: {port}");
        }
        if (o.Server)
        {
            if (d.ServiceInstalled) l.Add($"Dừng và xoá service {ServerConstants.ServiceName}");
            foreach (string r in d.FirewallRules) l.Add($"Xoá rule tường lửa: {r}");
            foreach (string q in d.PassthroughQueues) l.Add($"Xoá hàng đợi trung chuyển: {q}");
            if (d.WebPrintFilesExist) l.Add("Tắt In qua QR: xoá webprint.json (PIN) và thư mục tạm");
            if (d.AirPrintFilesExist) l.Add("Tắt AirPrint/Mopria: xoá airprint.json, thư mục tạm và rule tường lửa TCP 631 / UDP 5353");
            if (d.InstallDirExists) l.Add($"Xoá thư mục {d.InstallDir}");
        }
        if (o.Data && d.DataDirExists) l.Add($"Xoá cấu hình và log: {d.DataDir}");
        return l;
    }

    /// <summary>Chạy theo thứ tự power → client → server → data; mỗi bước độc lập (lỗi không dừng các bước sau).</summary>
    public static async Task<List<StepResult>> RunAsync(UninstallOptions o, UninstallDetection d, IUninstallExecutor ex,
        IProgress<StepResult>? progress = null, CancellationToken ct = default)
    {
        o = Effective(o, d);
        var results = new List<StepResult>();
        async Task Step(string id, string title, Func<Task<ExecResult>> run)
        {
            StepResult r;
            try { var e = await run().ConfigureAwait(false); r = new StepResult(id, title, e.Ok, e.Message); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { r = new StepResult(id, title, false, e.Message); }
            Logger.Instance.Write(r.Ok ? LogLevel.Info : LogLevel.Warn, $"Gỡ cài đặt [{id}] {title}: {(r.Ok ? "OK" : "LỖI")} {r.Message}");
            results.Add(r);
            progress?.Report(r);
        }

        if (o.Power) await Step("power", "Trả nguồn điện về như cũ", () => ex.RestorePowerAsync(ct)).ConfigureAwait(false);

        if (o.Client)
        {
            foreach (var p in d.ClientPrinters)
                await Step("client.printer", $"Xoá máy in '{p.Name}'", () => ex.RemovePrinterAsync(p.Name, ct)).ConfigureAwait(false);
            foreach (string port in ClientDetection.PortsToRemove(d.ClientPrinters, d.AllPrinters))
                await Step("client.port", $"Xoá cổng '{port}'", () => ex.RemovePortAsync(port, ct)).ConfigureAwait(false);
        }

        if (o.Server)
        {
            if (d.ServiceInstalled) await Step("server.service", "Gỡ service", () => ex.UninstallServiceAsync(ct)).ConfigureAwait(false);
            foreach (string r in d.FirewallRules)
                await Step("server.firewall", $"Xoá rule tường lửa '{r}'", () => ex.RemoveFirewallRuleAsync(r, ct)).ConfigureAwait(false);
            foreach (string q in d.PassthroughQueues)
                await Step("server.queue", $"Xoá hàng đợi '{q}'", () => ex.RemoveQueueAsync(q, ct)).ConfigureAwait(false);
            if (d.WebPrintFilesExist) await Step("server.webprint", "Tắt In qua QR (xoá webprint.json + thư mục tạm)", () => ex.RemoveWebPrintAsync(ct)).ConfigureAwait(false);
            if (d.AirPrintFilesExist) await Step("server.airprint", "Tắt AirPrint/Mopria (xoá airprint.json + thư mục tạm + rule 631/5353)", () => ex.RemoveAirPrintAsync(ct)).ConfigureAwait(false);
            if (d.InstallDirExists) await Step("server.dir", "Xoá thư mục cài đặt", () => ex.RemoveInstallDirAsync(d.InstallDir, ct)).ConfigureAwait(false);
        }

        if (o.Data) await Step("data", "Xoá cấu hình và log", () => ex.RemoveDataDirAsync(d.DataDir, ct)).ConfigureAwait(false);
        return results;
    }

    /// <summary>Chạy thật chỉ khi <paramref name="yes"/>; ngược lại chỉ trả danh sách dự kiến (dry-run), executor không bị gọi.</summary>
    public static async Task<List<StepResult>?> ExecuteAsync(UninstallOptions o, UninstallDetection d, IUninstallExecutor ex, bool yes,
        IProgress<StepResult>? progress = null, CancellationToken ct = default)
        => yes ? await RunAsync(o, d, ex, progress, ct).ConfigureAwait(false) : null;

    // ------------------------------------------------------------ phát hiện (chỉ đọc)

    public static async Task<UninstallDetection> DetectAsync(CancellationToken ct = default)
    {
        bool svc = false;
        try { svc = await ServiceManager.GetStatusAsync(ct).ConfigureAwait(false) is not null; } catch (Exception) { }

        var rules = new List<string>();
        try
        {
            var r = await PowerShellRunner.RunAsync("Get-NetFirewallRule -DisplayName 'PrinterTool*' -ErrorAction SilentlyContinue | ForEach-Object { $_.DisplayName }", TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            if (r.ExitCode == 0)
                rules = r.StdOut.Split('\n').Select(s => s.Trim()).Where(s => s.StartsWith("PrinterTool", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Logger.Instance.Warn("Không đọc được rule tường lửa: " + ex.Message); }

        var all = new List<PrinterRow>();
        try { all = await Task.Run(ReadPrinterRows, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Logger.Instance.Warn("Không đọc được danh sách máy in: " + ex.Message); }

        var queues = all.Where(p => Passthrough.IsPassthroughName(p.Name)).Select(p => p.Name).ToList();
        var visible = all.Where(p => !Passthrough.IsPassthroughName(p.Name)).ToList();
        var client = ClientDetection.Select(visible, ClientRegistry.Load());

        string installDir = new ServiceManager().InstallDirectory;
        var power = PowerBackupStore.Default().Load().Keys.OrderBy(k => k).ToList();
        string dataDir = AppPaths.DataDirectory;
        bool webFiles = File.Exists(AppPaths.WebPrintConfigPath) || Directory.Exists(Path.GetDirectoryName(AppPaths.WebPrintTempDirectory));
        bool airFiles = File.Exists(AppPaths.AirPrintConfigPath) || File.Exists(AppPaths.AirPrintStatusPath)
            || Directory.Exists(Path.GetDirectoryName(AppPaths.AirPrintTempDirectory));
        return new UninstallDetection(svc, rules, queues, installDir, Directory.Exists(installDir), client, visible, power, dataDir, Directory.Exists(dataDir), webFiles, airFiles);
    }

    private static List<PrinterRow> ReadPrinterRows()
    {
        var list = new List<PrinterRow>();
        using var s = new ManagementObjectSearcher("SELECT Name, PortName, Comment FROM Win32_Printer");
        using var res = s.Get();
        foreach (ManagementBaseObject mo in res)
            using (mo) list.Add(new PrinterRow(mo["Name"] as string ?? "", mo["PortName"] as string ?? "", mo["Comment"] as string ?? ""));
        return list;
    }
}

/// <summary>Executor thật. Không bao giờ đụng driver, máy in gốc, IP tĩnh, loại mạng.</summary>
public sealed class SystemUninstallExecutor : IUninstallExecutor
{
    public async Task<ExecResult> RestorePowerAsync(CancellationToken ct)
    {
        var r = await PowerOptimizer.RestoreAllAsync(ct).ConfigureAwait(false);
        return new(r.AllOk, r.Steps.Count == 0 ? "Không có mục nào cần khôi phục." : string.Join("; ", r.Steps));
    }

    public async Task<ExecResult> RemovePrinterAsync(string name, CancellationToken ct)
    {
        var r = await PrinterOps.RemovePrinterAsync(name, ct).ConfigureAwait(false);
        return new(r.Success, r.Success ? "Đã xoá." : r.Combined.Trim());
    }

    public async Task<ExecResult> RemovePortAsync(string port, CancellationToken ct)
    {
        var r = await PowerShellRunner.RunAsync($"Remove-PrinterPort -Name {PowerShellRunner.Quote(port)}", TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        return new(r.ExitCode == 0, r.ExitCode == 0 ? "Đã xoá." : r.Combined.Trim());
    }

    public async Task<ExecResult> UninstallServiceAsync(CancellationToken ct)
    {
        if (await ServiceManager.GetStatusAsync(ct).ConfigureAwait(false) is null) return new(true, "Service không tồn tại.");
        var r = await new ServiceManager().UninstallAsync(ct).ConfigureAwait(false);
        return new(r.Success, r.Message);
    }

    public async Task<ExecResult> RemoveFirewallRuleAsync(string ruleName, CancellationToken ct)
    {
        if (!ruleName.StartsWith("PrinterTool", StringComparison.OrdinalIgnoreCase)) return new(false, "Từ chối: không phải rule của PrinterTool.");
        var r = await Firewall.RemoveRuleAsync(ruleName, ct).ConfigureAwait(false);
        return new(r.Ok, r.Message);
    }

    public async Task<ExecResult> RemoveQueueAsync(string queueName, CancellationToken ct)
    {
        if (!Passthrough.IsPassthroughName(queueName)) return new(false, "Từ chối: không phải hàng đợi trung chuyển của PrinterTool.");
        return await RemovePrinterAsync(queueName, ct).ConfigureAwait(false);
    }

    public async Task<ExecResult> RemoveInstallDirAsync(string dir, CancellationToken ct)
    {
        string expected = new ServiceManager().InstallDirectory;
        if (!SamePath(dir, expected) || !Path.GetFileName(dir.TrimEnd('\\', '/')).Equals(ServerConstants.InstallFolderName, StringComparison.OrdinalIgnoreCase))
            return new(false, "Từ chối xoá thư mục lạ: " + dir);
        return await DeleteDirAsync(dir, ct).ConfigureAwait(false);
    }

    public Task<ExecResult> RemoveWebPrintAsync(CancellationToken ct)
    {
        try
        {
            var msgs = new List<string>();
            string cfg = AppPaths.WebPrintConfigPath;
            if (File.Exists(cfg)) { File.Delete(cfg); msgs.Add("đã xoá webprint.json"); }
            string? dir = Path.GetDirectoryName(AppPaths.WebPrintTempDirectory); // %ProgramData%\PrinterTool\webprint
            if (dir is not null && Directory.Exists(dir)
                && SamePath(Path.GetDirectoryName(dir)!, AppPaths.DataDirectory)
                && Path.GetFileName(dir).Equals("webprint", StringComparison.OrdinalIgnoreCase))
            {
                Directory.Delete(dir, recursive: true);
                msgs.Add("đã xoá thư mục webprint");
            }
            return Task.FromResult(new ExecResult(true, msgs.Count == 0 ? "Không còn gì để xoá." : string.Join(", ", msgs)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(new ExecResult(false, ex.Message));
        }
    }

    public async Task<ExecResult> RemoveAirPrintAsync(CancellationToken ct)
    {
        try
        {
            var msgs = new List<string>();
            // Rule tường lửa trước (dù file không còn): netsh trả "không có" cũng coi như đã xoá.
            await Firewall.RemoveAirPrintRulesAsync(ct).ConfigureAwait(false);
            msgs.Add("đã xoá rule 631/5353");
            foreach (string f in new[] { AppPaths.AirPrintConfigPath, AppPaths.AirPrintStatusPath })
                if (File.Exists(f)) { File.Delete(f); msgs.Add("đã xoá " + Path.GetFileName(f)); }
            string? dir = Path.GetDirectoryName(AppPaths.AirPrintTempDirectory); // %ProgramData%\PrinterTool\airprint
            if (dir is not null && Directory.Exists(dir)
                && SamePath(Path.GetDirectoryName(dir)!, AppPaths.DataDirectory)
                && Path.GetFileName(dir).Equals("airprint", StringComparison.OrdinalIgnoreCase))
            {
                Directory.Delete(dir, recursive: true);
                msgs.Add("đã xoá thư mục airprint");
            }
            return new ExecResult(true, string.Join(", ", msgs));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ExecResult(false, ex.Message);
        }
    }

    public async Task<ExecResult> RemoveDataDirAsync(string dir, CancellationToken ct)
    {
        if (!SamePath(dir, AppPaths.DataDirectory) || !Path.GetFileName(dir.TrimEnd('\\', '/')).Equals("PrinterTool", StringComparison.OrdinalIgnoreCase))
            return new(false, "Từ chối xoá thư mục lạ: " + dir);
        Logger.Instance.WriteToFile = false; // không để logger tạo lại thư mục sau khi xoá
        return await DeleteDirAsync(dir, ct).ConfigureAwait(false);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static async Task<ExecResult> DeleteDirAsync(string dir, CancellationToken ct)
    {
        if (!Directory.Exists(dir)) return new(true, "Không còn.");
        for (int i = 0; i < 4; i++)
        {
            try { Directory.Delete(dir, recursive: true); return new(true, "Đã xoá."); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
        // Xoá từng file được; còn lại (file bị khoá, hoặc chính exe đang chạy) → hẹn xoá sau khi tiến trình thoát.
        int left = 0;
        foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try { File.Delete(f); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { left++; }
        }
        if (!Directory.Exists(dir)) return new(true, "Đã xoá.");
        bool scheduled = ScheduleDelayedDelete(dir);
        return new(scheduled, scheduled ? $"Còn {left} file đang bị khoá — đã hẹn xoá thư mục sau vài giây (đóng ứng dụng nếu vẫn còn)." : $"Còn {left} file bị khoá, không hẹn được việc xoá.");
    }

    /// <summary>cmd /c ping 127.0.0.1 -n 4 &gt;nul &amp; rmdir /s /q "dir" — chạy tách rời.</summary>
    public static string BuildDelayedDeleteArgs(string dir) => $"/c ping 127.0.0.1 -n 4 >nul & rmdir /s /q \"{dir}\"";

    private static bool ScheduleDelayedDelete(string dir)
    {
        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", BuildDelayedDeleteArgs(dir)) { CreateNoWindow = true, UseShellExecute = false });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }
}
