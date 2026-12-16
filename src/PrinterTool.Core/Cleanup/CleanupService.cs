using System.Diagnostics;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Cleanup;

/// <summary>Dừng dịch vụ → chạy việc → bật lại CHỈ những dịch vụ đã dừng (kể cả khi lỗi/huỷ). Lỗi khôi phục được ghi vào <paramref name="problems"/>.</summary>
public static class ServiceGuard
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static async Task WithStoppedAsync(ICleanupHost host, IReadOnlyList<string> services, List<string> problems, Func<Task> body)
    {
        var stopped = new List<string>();
        try
        {
            foreach (string s in services)
            {
                if (host.GetServiceState(s) != CleanupServiceState.Running) continue; // chỉ đụng dịch vụ đang chạy
                stopped.Add(s); // ghi TRƯỚC khi dừng: nếu StopService ném giữa chừng vẫn khôi phục
                host.StopService(s, Timeout);
            }
            await body();
        }
        finally
        {
            for (int i = stopped.Count - 1; i >= 0; i--)
            {
                try { host.StartService(stopped[i], Timeout); }
                catch (Exception ex)
                {
                    problems.Add($"Không bật lại được dịch vụ '{stopped[i]}': {ex.Message}");
                    Logger.Instance.Error($"Khôi phục dịch vụ {stopped[i]} lỗi", ex);
                }
            }
        }
    }
}

public sealed class CleanupService
{
    private readonly ICleanupHost _host;
    public CleanupService(ICleanupHost? host = null) => _host = host ?? new SystemCleanupHost();

    public IReadOnlyList<CleanupCategory> BuildCategories() => CleanupCategories.Build(_host);

    private IReadOnlyList<string> ProtectedDirs()
    {
        var l = new List<string> { _host.WindowsDir, _host.ProgramData };
        l.AddRange(_host.GetUserProfileDirs());
        foreach (string p in _host.GetUserProfileDirs())
            if (Path.GetDirectoryName(p) is { } up) l.Add(up);
        return l;
    }

    /// <summary>Quét song song theo danh mục; <paramref name="onEach"/> gọi ngay khi từng danh mục xong (từ thread nền).</summary>
    public async Task<IReadOnlyList<CleanupScanResult>> ScanAsync(IReadOnlyList<CleanupCategory> categories, Action<CleanupScanResult>? onEach, CancellationToken ct)
    {
        var prot = ProtectedDirs();
        var tasks = categories.Select(cat => Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            CleanupScanResult res;
            try
            {
                (long f, long b) = cat.Kind switch
                {
                    CleanupKind.RecycleBin => ToCount(_host.QueryRecycleBin()),
                    _ => CleanupEngine.Scan(cat.Targets, prot, _host.UtcNow, ct),
                };
                res = new CleanupScanResult(cat, f, b, cat.Note, null, sw.Elapsed);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Logger.Instance.Warn($"Quét '{cat.Name}' lỗi: {ex.Message}");
                res = new CleanupScanResult(cat, 0, 0, cat.Note, ex.Message, sw.Elapsed);
            }
            onEach?.Invoke(res);
            return res;
        }, ct)).ToList();
        var all = await Task.WhenAll(tasks);
        return all.OrderByDescending(r => r.Bytes).ToList();
    }

    private static (long, long) ToCount((long Items, long Bytes) q) => (q.Items, q.Bytes);

    /// <summary>Dọn các danh mục đã quét. Tuần tự từng danh mục; huỷ → dừng giữa các file và báo phần đã làm.</summary>
    public async Task<CleanupRunReport> RunAsync(IEnumerable<CleanupScanResult> selected, IProgress<CleanupProgress>? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        long? before = _host.GetSystemDriveFreeBytes();
        var results = new List<CleanupCategoryResult>();
        var prot = ProtectedDirs();
        bool cancelled = false;
        foreach (var scan in selected)
        {
            if (ct.IsCancellationRequested) { cancelled = true; break; }
            var r = await RunCategoryAsync(scan.Category, prot, progress, ct);
            results.Add(r);
            if (r.Cancelled) { cancelled = true; break; }
        }
        long? after = _host.GetSystemDriveFreeBytes();
        return new CleanupRunReport(results, results.Sum(r => r.FreedBytes), results.Sum(r => r.SkippedFiles), before, after, cancelled, sw.Elapsed);
    }

    private async Task<CleanupCategoryResult> RunCategoryAsync(CleanupCategory cat, IReadOnlyList<string> prot, IProgress<CleanupProgress>? progress, CancellationToken ct)
    {
        var counters = new CleanupCounters();
        var problems = new List<string>();
        string? error = null;
        var throttle = Stopwatch.StartNew();
        void Report(bool force)
        {
            if (progress is null || (!force && throttle.ElapsedMilliseconds < 100)) return;
            throttle.Restart();
            progress.Report(new CleanupProgress(cat.Id, cat.Name, counters.Deleted, counters.Freed, counters.Skipped));
        }
        Logger.Instance.Info($"Dọn: {cat.Name}...");
        try
        {
            switch (cat.Kind)
            {
                case CleanupKind.RecycleBin:
                {
                    var before = _host.QueryRecycleBin();
                    if (before.Items > 0) await Task.Run(_host.EmptyRecycleBin, CancellationToken.None);
                    var after = _host.QueryRecycleBin();
                    counters.SetMeasured(Math.Max(0, before.Items - after.Items), Math.Max(0, before.Bytes - after.Bytes));
                    break;
                }
                case CleanupKind.DeliveryOptimization:
                {
                    long b0 = await Task.Run(() => CleanupEngine.Scan(cat.Targets, prot, _host.UtcNow, ct).Bytes, ct);
                    bool ok = await _host.TryDeleteDeliveryOptimizationCacheAsync(ct);
                    if (!ok && !ct.IsCancellationRequested)
                        await Task.Run(() => CleanupEngine.Delete(cat.Targets, prot, _host.UtcNow, counters, () => Report(false), ct), CancellationToken.None);
                    long b1 = await Task.Run(() => CleanupEngine.Scan(cat.Targets, prot, _host.UtcNow, CancellationToken.None).Bytes, CancellationToken.None);
                    counters.SetMeasured(counters.Deleted, Math.Max(0, b0 - b1));
                    if (ct.IsCancellationRequested) counters.Cancelled = true;
                    break;
                }
                default:
                {
                    Task Work() => Task.Run(() => CleanupEngine.Delete(cat.Targets, prot, _host.UtcNow, counters, () => Report(false), ct), CancellationToken.None);
                    if (cat.StopServices.Count > 0) await ServiceGuard.WithStoppedAsync(_host, cat.StopServices, problems, Work);
                    else await Work();
                    break;
                }
            }
        }
        catch (OperationCanceledException) { counters.Cancelled = true; }
        catch (Exception ex)
        {
            error = ex.Message;
            Logger.Instance.Error($"Dọn '{cat.Name}' lỗi", ex);
        }
        if (problems.Count > 0) error = string.Join(" ", new[] { error }.Concat(problems).Where(s => !string.IsNullOrEmpty(s)));
        Report(true);
        return new CleanupCategoryResult(cat.Id, cat.Name, counters.Deleted, counters.Freed, counters.Skipped, counters.Cancelled, error, cat.Note);
    }
}
