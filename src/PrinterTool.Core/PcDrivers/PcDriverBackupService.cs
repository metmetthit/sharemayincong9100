using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.PcDrivers;

public sealed record BackupResult(bool Success, string Method, int InfCount, int DriverFolders, long Bytes, int ExitCode, string Message, string RawOutput);
public sealed record RestoreResult(bool Success, bool RebootRequired, int InfCount, int Added, int Failed, int ExitCode, string Message, string RawOutput);

/// <summary>Sao lưu / khôi phục driver bên thứ ba bằng pnputil (dự phòng dism). Chỉ THÊM driver; không gỡ gì.</summary>
public sealed class PcDriverBackupService
{
    public delegate Task<ProcessResult> Runner(string file, string arguments, TimeSpan timeout, CancellationToken ct);

    private readonly Runner _run;
    private readonly Logger _log = Logger.Instance;

    public TimeSpan ExportTimeout { get; set; } = TimeSpan.FromMinutes(30);
    public TimeSpan RestoreTimeout { get; set; } = TimeSpan.FromMinutes(60);
    public TimeSpan ProgressInterval { get; set; } = TimeSpan.FromSeconds(1);

    public PcDriverBackupService(Runner? runner = null) =>
        _run = runner ?? ((f, a, t, ct) => ProcessRunner.RunAsync(f, a, t, ct));

    private static string Quote(string path) => "\"" + path.TrimEnd('\\', '/') + "\"";

    /// <summary>Đếm INF, thư mục gói và dung lượng trong thư mục sao lưu.</summary>
    public static (int Inf, int Folders, long Bytes) Measure(string folder)
    {
        if (!Directory.Exists(folder)) return (0, 0, 0);
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        int inf = 0; long bytes = 0;
        foreach (string f in Directory.EnumerateFiles(folder, "*", opts))
        {
            try
            {
                bytes += new FileInfo(f).Length;
                if (f.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)) inf++;
            }
            catch (IOException) { }
        }
        int folders = Directory.EnumerateDirectories(folder, "*", SearchOption.TopDirectoryOnly).Count();
        return (inf, folders, bytes);
    }

    public static string FormatBytes(long b) =>
        b >= 1L << 30 ? $"{b / (double)(1L << 30):0.##} GB" : b >= 1L << 20 ? $"{b / (double)(1L << 20):0.#} MB" : $"{b / 1024.0:0} KB";

    public async Task<BackupResult> ExportAsync(string folder, Action<string>? progress = null, CancellationToken ct = default)
    {
        folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(folder);
        int before = Measure(folder).Inf;
        _log.Info($"Sao lưu driver -> {folder}");

        using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ticker = Task.Run(async () =>
        {
            try
            {
                while (!poll.IsCancellationRequested)
                {
                    await Task.Delay(ProgressInterval, poll.Token).ConfigureAwait(false);
                    progress?.Invoke($"Đang sao lưu... đã xuất {Directory.EnumerateDirectories(folder).Count()} gói driver.");
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }, CancellationToken.None);

        ProcessResult r1;
        ProcessResult? r2 = null;
        string method = "pnputil /export-driver";
        string raw;
        try
        {
            progress?.Invoke("Đang sao lưu bằng pnputil /export-driver * ...");
            r1 = await _run("pnputil.exe", $"/export-driver * {Quote(folder)}", ExportTimeout, ct).ConfigureAwait(false);
            raw = r1.Combined;
            int inf = Measure(folder).Inf;
            bool pnpOk = r1.Success && inf > 0;
            if (!pnpOk && inf == before)
            {
                _log.Warn($"pnputil /export-driver không xuất được (exit {r1.ExitCode}) — thử dism /online /export-driver.");
                progress?.Invoke("pnputil không dùng được, chuyển sang dism /export-driver ...");
                method = "dism /online /export-driver";
                r2 = await _run("dism.exe", $"/online /export-driver /destination:{Quote(folder)}", ExportTimeout, ct).ConfigureAwait(false);
                raw = r1.Combined + Environment.NewLine + "--- dism ---" + Environment.NewLine + r2.Combined;
            }
        }
        finally
        {
            poll.Cancel();
            await ticker.ConfigureAwait(false);
        }

        var (infCount, folders, bytes) = Measure(folder);
        var last = r2 ?? r1;
        int exit = last.ExitCode;
        bool ok = infCount > 0;
        string msg;
        if (!ok)
            msg = $"Không xuất được driver nào (exit {exit}). Kiểm tra quyền Administrator và dung lượng ổ đĩa. Xem log.";
        else
        {
            msg = $"Đã sao lưu {folders} gói driver ({infCount} file INF), {FormatBytes(bytes)} vào '{folder}' (phương thức: {method}).";
            if (last.TimedOut) msg += " CẢNH BÁO: quá thời gian chờ, có thể chưa đủ.";
            else if (exit != 0) msg += $" Lưu ý: lệnh trả mã {exit} — có thể một số gói không xuất được (xem log).";
        }
        _log.Info(msg);
        return new BackupResult(ok, method, infCount, folders, bytes, exit, msg, raw);
    }

    public async Task<RestoreResult> RestoreAsync(string folder, Action<string>? progress = null, CancellationToken ct = default)
    {
        folder = Path.GetFullPath(folder);
        if (!Directory.Exists(folder))
            return new RestoreResult(false, false, 0, 0, 0, -1, $"Thư mục '{folder}' không tồn tại.", "");
        int infCount = Measure(folder).Inf;
        if (infCount == 0)
            return new RestoreResult(false, false, 0, 0, 0, -1, "Thư mục này không có file .inf nào — không phải bản sao lưu driver.", "");

        progress?.Invoke($"Đang nạp {infCount} file INF (có thể vài phút)...");
        _log.Info($"Khôi phục driver từ {folder} ({infCount} INF).");
        string pattern = Path.Combine(folder.TrimEnd('\\', '/'), "*.inf");
        var r = await _run("pnputil.exe", $"/add-driver {Quote(pattern)} /subdirs /install", RestoreTimeout, ct).ConfigureAwait(false);
        var sum = PnputilOutput.Parse(r.Combined);
        bool exitOk = !r.TimedOut && PnputilOutput.IsSuccessExit(r.ExitCode);
        bool reboot = r.ExitCode == 3010;
        // Thành công khi không gói nào lỗi và (exit code hợp lệ hoặc ít nhất 1 gói được nạp).
        bool ok = !r.TimedOut && sum.Failed == 0 && (exitOk || sum.Succeeded > 0);
        string msg = r.TimedOut ? "Quá thời gian chờ pnputil."
            : $"Khôi phục xong: nạp thành công {sum.Succeeded}, lỗi {sum.Failed}" +
              (sum.Attempted > 0 ? $" (tổng {sum.Attempted} gói)" : "") +
              (reboot ? ". CẦN KHỞI ĐỘNG LẠI Windows." : "") + $" [exit {r.ExitCode}]";
        _log.Info(msg);
        return new RestoreResult(ok, reboot, infCount, sum.Succeeded, sum.Failed, r.ExitCode, msg, r.Combined);
    }
}
