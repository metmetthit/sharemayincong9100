using System.ServiceProcess;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Server;

/// <summary>Chuỗi lệnh sc.exe (thuần, test được) + phiên dịch exit code.</summary>
public static class ScCommands
{
    public const int ErrorServiceExists = 1073;
    public const int ErrorServiceNotActive = 1062;
    public const int ErrorServiceAlreadyRunning = 1056;
    public const int ErrorServiceDoesNotExist = 1060;
    public const int ErrorServiceMarkedForDelete = 1072;

    /// <summary>binPath: "\"C:\...\PrinterTool.exe\" --service" (dấu nháy trong được escape bằng \").</summary>
    public static string BuildBinPath(string exePath) => $"\\\"{exePath}\\\" {ServerConstants.ServiceArgument}";

    private static string Common(string exePath) =>
        $"{ServerConstants.ServiceName} binPath= \"{BuildBinPath(exePath)}\" start= auto DisplayName= \"{ServerConstants.ServiceDisplayName}\"";

    public static string BuildCreateArgs(string exePath) => "create " + Common(exePath);
    public static string BuildConfigArgs(string exePath) => "config " + Common(exePath);
    public static string BuildFailureArgs() =>
        $"failure {ServerConstants.ServiceName} reset= 86400 actions= restart/5000/restart/5000/restart/5000";
    /// <summary>Tắt recovery (không tự khởi động lại) trước khi dừng/ghi đè exe.</summary>
    public static string BuildFailureResetArgs() => $"failure {ServerConstants.ServiceName} reset= 0 actions= \"\"";
    public static string BuildDescriptionArgs() => $"description {ServerConstants.ServiceName} \"{ServerConstants.ServiceDescription}\"";
    public static string BuildStartArgs() => $"start {ServerConstants.ServiceName}";
    public static string BuildStopArgs() => $"stop {ServerConstants.ServiceName}";
    public static string BuildDeleteArgs() => $"delete {ServerConstants.ServiceName}";

    public enum Op { Create, Config, Failure, Description, Start, Stop, Delete }

    /// <summary>(ok, benign): ok = coi như thành công; benign = thành công nhưng là trường hợp đặc biệt đáng log.</summary>
    public static (bool Ok, string Note) Interpret(Op op, int exitCode)
    {
        if (exitCode == 0) return (true, "");
        return (op, exitCode) switch
        {
            (Op.Start, ErrorServiceAlreadyRunning) => (true, "service đã chạy sẵn (1056)"),
            (Op.Stop, ErrorServiceNotActive) => (true, "service chưa chạy (1062)"),
            (Op.Delete, ErrorServiceDoesNotExist) => (true, "service không tồn tại (1060)"),
            (Op.Delete, ErrorServiceMarkedForDelete) => (true, "service đã được đánh dấu xoá (1072), sẽ biến mất khi đóng hết cửa sổ Services/khởi động lại"),
            _ => (false, $"exit {exitCode}"),
        };
    }
}

public sealed record ServiceOpResult(bool Success, string Message);

/// <summary>Cài/gỡ/khởi động service PrinterToolRawServer (D5, D15).</summary>
public sealed class ServiceManager
{
    public string InstallDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), ServerConstants.InstallFolderName);

    public string InstalledExePath => Path.Combine(InstallDirectory, ServerConstants.InstalledExeName);
    public TimeSpan StateTimeout { get; set; } = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan ScTimeout = TimeSpan.FromSeconds(60);
    private readonly Logger _log = Logger.Instance;

    /// <summary>Trạng thái service; null nếu chưa cài.</summary>
    public static ServiceControllerStatus? GetStatus()
    {
        try
        {
            using var sc = new ServiceController(ServerConstants.ServiceName);
            return sc.Status; // ném InvalidOperationException nếu không tồn tại
        }
        catch (InvalidOperationException) { return null; }
    }

    public static Task<ServiceControllerStatus?> GetStatusAsync(CancellationToken ct = default) =>
        Task.Run<ServiceControllerStatus?>(() => GetStatus(), ct);

    public static string DescribeStatus(ServiceControllerStatus? s) => s switch
    {
        null => "Chưa cài service",
        ServiceControllerStatus.Running => "Đang chạy",
        ServiceControllerStatus.Stopped => "Đã dừng",
        ServiceControllerStatus.StartPending => "Đang khởi động...",
        ServiceControllerStatus.StopPending => "Đang dừng...",
        ServiceControllerStatus other => other.ToString(),
    };

    private async Task<(bool Ok, string Note, int ExitCode)> ScAsync(ScCommands.Op op, string args, CancellationToken ct,
        bool quiet = false)
    {
        var r = await ProcessRunner.RunAsync("sc.exe", args, ScTimeout, ct).ConfigureAwait(false);
        var (ok, note) = r.TimedOut ? (false, "quá thời gian") : ScCommands.Interpret(op, r.ExitCode);
        if (ok && note.Length > 0) _log.Info($"sc {op}: {note}");
        if (!ok && !quiet) _log.Error($"sc {op} lỗi ({note}): {ProcessRunner.Truncate(r.Combined, 400)}");
        return (ok, ok ? note : $"sc {op} lỗi ({note}): {ProcessRunner.Truncate(r.Combined, 200)}", r.ExitCode);
    }

    private async Task<bool> WaitForAsync(ServiceControllerStatus target, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + StateTimeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var s = await GetStatusAsync(ct).ConfigureAwait(false);
            if (s == target) return true;
            if (target == ServiceControllerStatus.Stopped && s is null) return true;
            // Đang chờ Running mà service rơi về Stopped = crash lúc khởi động.
            if (target == ServiceControllerStatus.Running && s == ServiceControllerStatus.Stopped
                && DateTime.UtcNow - (deadline - StateTimeout) > TimeSpan.FromSeconds(3)) return false;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        return false;
    }

    public async Task<ServiceOpResult> StopAsync(CancellationToken ct = default)
    {
        var st = await GetStatusAsync(ct).ConfigureAwait(false);
        if (st is null) return new ServiceOpResult(true, "Service chưa được cài.");
        if (st == ServiceControllerStatus.Stopped) return new ServiceOpResult(true, "Service đã dừng.");
        var (ok, note, _) = await ScAsync(ScCommands.Op.Stop, ScCommands.BuildStopArgs(), ct).ConfigureAwait(false);
        if (!ok) return new ServiceOpResult(false, note);
        if (!await WaitForAsync(ServiceControllerStatus.Stopped, ct).ConfigureAwait(false))
            return new ServiceOpResult(false, $"Service không dừng được sau {StateTimeout.TotalSeconds:0}s.");
        return new ServiceOpResult(true, "Đã dừng service.");
    }

    public async Task<ServiceOpResult> StartAsync(CancellationToken ct = default)
    {
        var (ok, note, _) = await ScAsync(ScCommands.Op.Start, ScCommands.BuildStartArgs(), ct).ConfigureAwait(false);
        if (!ok) return new ServiceOpResult(false, note);
        if (!await WaitForAsync(ServiceControllerStatus.Running, ct).ConfigureAwait(false))
            return new ServiceOpResult(false,
                $"Service không ở trạng thái Running sau {StateTimeout.TotalSeconds:0}s (đã tự thoát?). Xem log trong {AppPaths.LogDirectory} và Event Viewer.");
        return new ServiceOpResult(true, "Service đang chạy.");
    }

    public async Task<ServiceOpResult> RestartAsync(CancellationToken ct = default)
    {
        var s = await StopAsync(ct).ConfigureAwait(false);
        if (!s.Success) return s;
        return await StartAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Cài/cập nhật: (nếu service đã có) tắt recovery → dừng → đợi Stopped + không còn tiến trình giữ exe → copy (thử lại 5 lần)
    /// → create/config → bật lại recovery → start.
    /// </summary>
    public async Task<ServiceOpResult> InstallAsync(CancellationToken ct = default)
    {
        var st = await GetStatusAsync(ct).ConfigureAwait(false);
        bool existed = st is not null;
        if (existed)
        {
            _log.Info("Service đã tồn tại — tắt recovery để không bị tự khởi động lại trong lúc cập nhật.");
            var (rok, rnote, _) = await ScAsync(ScCommands.Op.Failure, ScCommands.BuildFailureResetArgs(), ct).ConfigureAwait(false);
            if (!rok) _log.Warn($"Không tắt được recovery ({rnote}) — vẫn tiếp tục.");

            if (st != ServiceControllerStatus.Stopped)
            {
                _log.Info("Dừng service...");
                var stop = await StopAsync(ct).ConfigureAwait(false);
                if (!stop.Success) { await RestoreFailureAsync(ct).ConfigureAwait(false); return stop; }
            }
            _log.Info("Service đã dừng. Đợi tiến trình giữ exe thoát...");
            if (!await WaitForExeReleasedAsync(ct).ConfigureAwait(false))
            {
                await RestoreFailureAsync(ct).ConfigureAwait(false);
                return new ServiceOpResult(false, $"Vẫn còn tiến trình giữ '{InstalledExePath}' sau {StateTimeout.TotalSeconds:0}s.");
            }
        }

        try { await CopyWithRetriesAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.Error("Không copy được exe vào thư mục cài đặt", ex);
            if (existed) await RestoreFailureAsync(ct).ConfigureAwait(false);
            return new ServiceOpResult(false, $"Không copy được vào '{InstallDirectory}': {ex.Message}");
        }

        string exe = InstalledExePath;
        var (ok, note, code) = await ScAsync(ScCommands.Op.Create, ScCommands.BuildCreateArgs(exe), ct, quiet: true).ConfigureAwait(false);
        if (!ok && code == ScCommands.ErrorServiceExists)
        {
            _log.Info("Service đã tồn tại (1073) — cập nhật cấu hình bằng sc config.");
            (ok, note, _) = await ScAsync(ScCommands.Op.Config, ScCommands.BuildConfigArgs(exe), ct).ConfigureAwait(false);
        }
        else if (!ok) _log.Error(note);
        if (!ok) return new ServiceOpResult(false, note);

        string warn = "";
        var (fok, fnote, _) = await ScAsync(ScCommands.Op.Failure, ScCommands.BuildFailureArgs(), ct).ConfigureAwait(false);
        if (!fok) warn += $" Cảnh báo: không đặt được tự khởi động lại khi lỗi ({fnote}).";
        else _log.Info("Đã bật lại recovery (restart sau 5 s).");
        await ScAsync(ScCommands.Op.Description, ScCommands.BuildDescriptionArgs(), ct).ConfigureAwait(false);

        var start = await StartAsync(ct).ConfigureAwait(false);
        return new ServiceOpResult(start.Success, start.Message + warn);
    }

    private async Task RestoreFailureAsync(CancellationToken ct)
    {
        var (ok, note, _) = await ScAsync(ScCommands.Op.Failure, ScCommands.BuildFailureArgs(), ct).ConfigureAwait(false);
        if (!ok) _log.Warn($"Không khôi phục được recovery: {note}");
    }

    /// <summary>Đợi tới khi không còn tiến trình nào chạy đúng exe đã cài (kill những tiến trình đó, trừ chính mình).</summary>
    private async Task<bool> WaitForExeReleasedAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + StateTimeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var procs = FindProcessesByExePath(InstalledExePath);
            if (procs.Count == 0) return true;
            foreach (var p in procs)
            {
                using (p)
                {
                    try
                    {
                        _log.Warn($"Tiến trình PID {p.Id} vẫn chạy '{InstalledExePath}' — kết thúc.");
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(3000);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        _log.Warn($"Không kill được PID {p.Id}: {ex.Message}");
                    }
                }
            }
            if (DateTime.UtcNow >= deadline) return FindProcessesByExePath(InstalledExePath).Count == 0;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Tiến trình (không phải chính mình) có ExecutablePath đúng bằng <paramref name="exePath"/>.</summary>
    public static List<System.Diagnostics.Process> FindProcessesByExePath(string exePath)
    {
        var result = new List<System.Diagnostics.Process>();
        string full = Path.GetFullPath(exePath);
        foreach (var p in System.Diagnostics.Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exePath)))
        {
            bool keep = false;
            try
            {
                keep = p.Id != Environment.ProcessId &&
                       string.Equals(p.MainModule?.FileName, full, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            if (keep) result.Add(p); else p.Dispose();
        }
        return result;
    }

    private async Task CopyWithRetriesAsync(CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { await Task.Run(CopyApplication, ct).ConfigureAwait(false); return; }
            catch (IOException ex) when (attempt < 5)
            {
                _log.Warn($"Copy exe lần {attempt}/5 lỗi ({ex.Message}) — thử lại sau 1 s.");
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Dừng + xoá service (giữ nguyên file trong Program Files).</summary>
    public async Task<ServiceOpResult> UninstallAsync(CancellationToken ct = default)
    {
        var stop = await StopAsync(ct).ConfigureAwait(false);
        if (!stop.Success) return stop;
        var (ok, note, _) = await ScAsync(ScCommands.Op.Delete, ScCommands.BuildDeleteArgs(), ct).ConfigureAwait(false);
        return ok ? new ServiceOpResult(true, "Đã gỡ service.") : new ServiceOpResult(false, note);
    }

    private void CopyApplication()
    {
        string? src = Environment.ProcessPath;
        if (string.IsNullOrEmpty(src)) throw new InvalidOperationException("Không xác định được đường dẫn exe đang chạy.");
        Directory.CreateDirectory(InstallDirectory);

        bool singleFile = string.IsNullOrEmpty(typeof(ServiceManager).Assembly.Location);
        if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(InstalledExePath), StringComparison.OrdinalIgnoreCase))
        {
            _log.Info("Đang chạy chính exe trong thư mục cài đặt — bỏ qua bước copy.");
            return;
        }
        if (singleFile)
        {
            File.Copy(src, InstalledExePath, overwrite: true);
            _log.Info($"Đã copy '{src}' → '{InstalledExePath}'.");
        }
        else
        {
            // Bản build thường (không single-file, vd khi dev/test): exe chỉ là apphost, cần cả thư mục.
            string srcDir = Path.GetDirectoryName(src)!;
            int n = CopyDirectory(srcDir, InstallDirectory);
            File.Copy(src, InstalledExePath, overwrite: true);
            _log.Info($"Bản không single-file: đã copy {n} file từ '{srcDir}' → '{InstallDirectory}'.");
        }
    }

    private static int CopyDirectory(string from, string to)
    {
        int n = 0;
        foreach (string f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(from, f);
            string dest = Path.Combine(to, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(f, dest, overwrite: true);
            n++;
        }
        return n;
    }
}
