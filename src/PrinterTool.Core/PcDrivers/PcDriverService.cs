using PrinterTool.Core.Drivers;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.PcDrivers;

/// <summary>Một dòng kế hoạch: thiết bị + driver tốt nhất tìm được (null = không tìm thấy) + lý do.</summary>
public sealed record PcDriverPlanItem(PcDevice Device, PcDriverCandidate? Candidate, string Note);

public sealed record PcDriverOutcome(PcDevice Device, PcDriverCandidate? Candidate, bool InstallOk, bool Fixed, bool RebootRequired, string Message);

/// <summary>Các thao tác chạm hệ thống/mạng — tách ra để test bằng đối tượng giả.</summary>
public interface IPcDriverOps
{
    Task<IReadOnlyList<PcDriverCandidate>> FindLocalAsync(PcDevice d, CancellationToken ct);
    Task<IReadOnlyList<PcDriverCandidate>> FindStoreAsync(PcDevice d, CancellationToken ct);
    Task<IReadOnlyList<PcDriverCandidate>> FindWindowsUpdateAsync(PcDevice d, CancellationToken ct);
    Task<IReadOnlyList<PcDriverCandidate>> FindCatalogAsync(PcDevice d, CancellationToken ct);
    Task<InstallResult> InstallInfAsync(string infPath, CancellationToken ct);
    Task<WuInstallResult> InstallWindowsUpdateAsync(WuDriverInfo wu, CancellationToken ct);
    /// <summary>Tải gói Update Catalog (chỉ *.windowsupdate.com) và trả các INF khớp thiết bị, tốt nhất trước.</summary>
    Task<IReadOnlyList<string>> ResolveCatalogInfsAsync(CatalogUpdate update, PcDevice d, CancellationToken ct);
    /// <summary>Yêu cầu Windows quét lại phần cứng rồi trả danh sách thiết bị còn lỗi.</summary>
    Task<IReadOnlyList<PcDevice>> RescanProblemsAsync(CancellationToken ct);
}

public sealed class PcDriverService
{
    private readonly IPcDriverOps _ops;
    private readonly Logger _log = Logger.Instance;

    public PcDriverService(IPcDriverOps? ops = null) => _ops = ops ?? new PcDriverOps();

    /// <summary>Thiết bị đáng tìm driver tự động: lỗi mà cài driver có thể sửa và có Hardware ID.</summary>
    public static List<PcDevice> DefaultTargets(IEnumerable<PcDevice> devices) =>
        devices.Where(d => d.HasProblem && PnpErrorCodes.IsDriverFixable(d.ErrorCode) && (d.HardwareIds.Count > 0 || d.CompatibleIds.Count > 0)).ToList();

    /// <summary>Tìm theo thứ tự: thư mục Drivers → Driver Store → Windows Update → Update Catalog; dừng ở nguồn đầu tiên có kết quả. CHỈ ĐỌC.</summary>
    public async Task<List<PcDriverPlanItem>> PlanAsync(IReadOnlyList<PcDevice> devices, Action<string>? status = null, CancellationToken ct = default)
    {
        var plan = new List<PcDriverPlanItem>();
        int i = 0;
        foreach (var d in devices)
        {
            ct.ThrowIfCancellationRequested();
            i++;
            status?.Invoke($"Tìm driver {i}/{devices.Count}: {d.Name}");
            _log.Info($"--- Tìm driver cho '{d.Name}' [{d.PnpDeviceId}] ({d.ErrorText}) — HWID: {string.Join(" | ", d.HardwareIds.Take(4))}");
            if (d.HardwareIds.Count == 0 && d.CompatibleIds.Count == 0)
            {
                plan.Add(new PcDriverPlanItem(d, null, "Thiết bị không có Hardware ID — không tìm được."));
                continue;
            }
            var found = await SearchOneAsync(d, ct).ConfigureAwait(false);
            plan.Add(found);
        }
        return plan;
    }

    private async Task<PcDriverPlanItem> SearchOneAsync(PcDevice d, CancellationToken ct)
    {
        var steps = new (string Name, Func<PcDevice, CancellationToken, Task<IReadOnlyList<PcDriverCandidate>>> Find)[]
        {
            ("thư mục Drivers", _ops.FindLocalAsync),
            ("Driver Store", _ops.FindStoreAsync),
            ("Windows Update", _ops.FindWindowsUpdateAsync),
            ("Microsoft Update Catalog", _ops.FindCatalogAsync),
        };
        foreach (var (name, find) in steps)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<PcDriverCandidate> list;
            try { list = await find(d, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.Warn($"  {name}: lỗi — {ex.Message}");
                continue;
            }
            var best = PcDriverChooser.Best(list);
            if (best is null) { _log.Info($"  {name}: không có."); continue; }
            _log.Info($"  {name}: {list.Count} ứng viên; chọn '{best.Title}' v{best.Version ?? "?"} ({best.Date:yyyy-MM-dd}), hạng khớp {best.MatchRank}.");
            return new PcDriverPlanItem(d, best, $"Tìm thấy ở {best.SourceText}.");
        }
        return new PcDriverPlanItem(d, null, "Không tìm thấy driver ở nguồn nào.");
    }

    /// <summary>Cài các mục đã được người dùng xác nhận. Mỗi gói chỉ cài một lần; sau cùng quét lại và báo từng thiết bị.</summary>
    public async Task<List<PcDriverOutcome>> InstallAsync(IReadOnlyList<PcDriverPlanItem> items, Action<string>? status = null, CancellationToken ct = default)
    {
        var todo = items.Where(p => p.Candidate is not null).ToList();
        var done = new Dictionary<string, (bool Ok, bool Reboot, string Msg)>();
        var results = new List<(PcDriverPlanItem Item, bool Ok, bool Reboot, string Msg)>();
        int i = 0;
        foreach (var p in todo)
        {
            ct.ThrowIfCancellationRequested();
            i++;
            var c = p.Candidate!;
            status?.Invoke($"Cài driver {i}/{todo.Count}: {p.Device.Name}");
            if (done.TryGetValue(c.DedupeKey, out var prev))
            {
                _log.Info($"'{p.Device.Name}': dùng lại gói đã cài ({c.Title}).");
                results.Add((p, prev.Ok, prev.Reboot, prev.Msg));
                continue;
            }
            var r = await InstallOneAsync(p.Device, c, ct).ConfigureAwait(false);
            done[c.DedupeKey] = r;
            _log.Info($"'{p.Device.Name}': {r.Msg}");
            results.Add((p, r.Ok, r.Reboot, r.Msg));
        }

        status?.Invoke("Quét lại thiết bị...");
        IReadOnlyList<PcDevice> still = Array.Empty<PcDevice>();
        if (results.Any(r => r.Ok))
        {
            try { still = await _ops.RescanProblemsAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _log.Warn("Quét lại lỗi: " + ex.Message); still = items.Select(x => x.Device).ToList(); }
        }
        var outcomes = new List<PcDriverOutcome>();
        foreach (var p in items)
        {
            var r = results.FirstOrDefault(x => ReferenceEquals(x.Item, p));
            if (p.Candidate is null || r.Item is null)
            {
                outcomes.Add(new PcDriverOutcome(p.Device, null, false, false, false, p.Note));
                continue;
            }
            bool stillBad = still.Any(s => string.Equals(s.PnpDeviceId, p.Device.PnpDeviceId, StringComparison.OrdinalIgnoreCase));
            bool fixedNow = r.Ok && !stillBad;
            string msg = !r.Ok ? r.Msg
                : fixedNow ? "Đã cài và thiết bị hoạt động bình thường." + (r.Reboot ? " Cần khởi động lại Windows." : "")
                : "Đã cài driver nhưng thiết bị vẫn báo lỗi" + (r.Reboot ? " — cần khởi động lại Windows rồi quét lại." : " — quét lại sau ít phút hoặc khởi động lại máy.");
            outcomes.Add(new PcDriverOutcome(p.Device, p.Candidate, r.Ok, fixedNow, r.Reboot, msg));
        }
        return outcomes;
    }

    private async Task<(bool Ok, bool Reboot, string Msg)> InstallOneAsync(PcDevice d, PcDriverCandidate c, CancellationToken ct)
    {
        try
        {
            switch (c.Source)
            {
                case PcDriverSource.LocalFolder:
                case PcDriverSource.DriverStore:
                {
                    var r = await _ops.InstallInfAsync(c.InfPath!, ct).ConfigureAwait(false);
                    return (r.Success, r.RebootRequired, r.Message);
                }
                case PcDriverSource.WindowsUpdate:
                {
                    var r = await _ops.InstallWindowsUpdateAsync(c.Wu!, ct).ConfigureAwait(false);
                    return (r.Success, r.RebootRequired, r.Message);
                }
                case PcDriverSource.UpdateCatalog:
                {
                    var infs = await _ops.ResolveCatalogInfsAsync(c.Catalog!, d, ct).ConfigureAwait(false);
                    if (infs.Count == 0) return (false, false, "Gói tải về không chứa INF khớp thiết bị.");
                    string last = "";
                    foreach (string inf in infs.Take(3))
                    {
                        var r = await _ops.InstallInfAsync(inf, ct).ConfigureAwait(false);
                        if (r.Success) return (true, r.RebootRequired, r.Message);
                        last = r.Message;
                    }
                    return (false, false, last);
                }
                default: return (false, false, "Nguồn driver không hỗ trợ.");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.Error("Cài driver lỗi", ex);
            return (false, false, "Lỗi: " + ex.Message);
        }
    }
}

/// <summary>Triển khai thật: dùng lại DriverLibrary/InfParser/WindowsUpdateDriverSource/UpdateCatalogDriverSource/DriverInstaller của phần máy in.</summary>
public sealed class PcDriverOps : IPcDriverOps
{
    private readonly Logger _log = Logger.Instance;
    private readonly string _arch = InfParser.MachineArchitecture;
    private Task<IReadOnlyList<InfModel>>? _local, _store;
    private Task<WuFindResult>? _wu;
    private readonly Dictionary<string, (DateTime? Date, string? Version)> _infVer = new(StringComparer.OrdinalIgnoreCase);

    public string LocalFolder { get; set; } = AppPaths.DriversDirectory;

    public static string DriverStoreInfDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");

    private (DateTime? Date, string? Version) VerOf(string inf)
    {
        lock (_infVer)
        {
            if (_infVer.TryGetValue(inf, out var v)) return v;
            try { v = PcDriverChooser.ParseInfDriverVer(InfParser.DecodeBytes(File.ReadAllBytes(inf))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { v = (null, null); }
            return _infVer[inf] = v;
        }
    }

    private IReadOnlyList<PcDriverCandidate> MatchInfs(IEnumerable<InfModel> models, PcDevice d, PcDriverSource src, bool allowCompat)
    {
        var best = new Dictionary<string, PcDriverCandidate>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in models)
        {
            if (!m.MatchesArchitecture(_arch)) continue;
            int? rank = PcDriverChooser.RankOf(m.HardwareIds, d, allowCompat);
            if (rank is null) continue;
            var (date, ver) = VerOf(m.InfPath);
            var cand = new PcDriverCandidate(src, $"{m.ModelName} ({Path.GetFileName(m.InfPath)})", ver, date, rank.Value, m.InfPath);
            if (!best.TryGetValue(m.InfPath, out var old) || cand.MatchRank < old.MatchRank) best[m.InfPath] = cand;
        }
        return best.Values.ToList();
    }

    public async Task<IReadOnlyList<PcDriverCandidate>> FindLocalAsync(PcDevice d, CancellationToken ct)
    {
        _local ??= DriverLibrary.ScanAsync(LocalFolder, ct);
        return MatchInfs(await _local.ConfigureAwait(false), d, PcDriverSource.LocalFolder, allowCompat: true);
    }

    public async Task<IReadOnlyList<PcDriverCandidate>> FindStoreAsync(PcDevice d, CancellationToken ct)
    {
        // Chỉ các gói bên thứ ba đã nạp (oem*.inf); driver có sẵn của Windows đã được Windows tự so khớp rồi.
        _store ??= Task.Run<IReadOnlyList<InfModel>>(() =>
        {
            var list = new List<InfModel>();
            if (!Directory.Exists(DriverStoreInfDir)) return list;
            foreach (string f in Directory.EnumerateFiles(DriverStoreInfDir, "oem*.inf"))
            {
                ct.ThrowIfCancellationRequested();
                list.AddRange(InfParser.TryParseFile(f));
            }
            _log.Info($"Driver Store: {list.Count} model trong gói bên thứ ba.");
            return list;
        }, ct);
        return MatchInfs(await _store.ConfigureAwait(false), d, PcDriverSource.DriverStore, allowCompat: false);
    }

    public async Task<IReadOnlyList<PcDriverCandidate>> FindWindowsUpdateAsync(PcDevice d, CancellationToken ct)
    {
        if (_wu is null)
        {
            string? blocked = WindowsUpdateDriverSource.DetectBlockedReason();
            if (blocked is not null)
            {
                _log.Info("Bỏ qua Windows Update: " + blocked + " (không sửa chính sách của máy).");
                _wu = Task.FromResult(new WuFindResult(false, Array.Empty<WuDriverInfo>(), blocked));
            }
            else
            {
                _log.Info("Tìm trên Windows Update (một lần cho mọi thiết bị, có thể mất 1–2 phút)...");
                _wu = WindowsUpdateDriverSource.SearchAllAsync(ct);
            }
        }
        var res = await _wu.ConfigureAwait(false);
        if (!res.Ok) return Array.Empty<PcDriverCandidate>();
        var all = d.HardwareIds.Concat(d.CompatibleIds).ToList();
        var list = new List<PcDriverCandidate>();
        foreach (var u in res.Updates)
        {
            if (string.IsNullOrWhiteSpace(u.HardwareId)) continue;
            int? rank = PcDriverChooser.RankOf(new[] { u.HardwareId }, d, allowCompatible: true);
            if (rank is null) continue;
            list.Add(new PcDriverCandidate(PcDriverSource.WindowsUpdate, u.Title, null, PcDriverChooser.ParseWuDate(u.VerDate), rank.Value, Wu: u));
        }
        return list;
    }

    public async Task<IReadOnlyList<PcDriverCandidate>> FindCatalogAsync(PcDevice d, CancellationToken ct)
    {
        var terms = UpdateCatalogDriverSource.SearchTerms(d.HardwareIds, d.CompatibleIds);
        for (int t = 0; t < terms.Count; t++)
        {
            ct.ThrowIfCancellationRequested();
            List<CatalogUpdate> rows;
            try { rows = await UpdateCatalogDriverSource.SearchAsync(terms[t], ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                _log.Warn($"Update Catalog '{terms[t]}': {ex.Message}");
                continue;
            }
            var ranked = PcDriverChooser.RankCatalog(rows, _arch, Environment.OSVersion.Version.Build);
            _log.Info($"Update Catalog '{terms[t]}': {rows.Count} kết quả, {ranked.Count} phù hợp.");
            if (ranked.Count == 0) continue;
            bool isHw = d.HardwareIds.Any(h => string.Equals(h, terms[t], StringComparison.OrdinalIgnoreCase));
            int rank = isHw ? d.HardwareIds.ToList().FindIndex(h => string.Equals(h, terms[t], StringComparison.OrdinalIgnoreCase)) : 100 + t;
            return ranked.Take(5).Select(u => new PcDriverCandidate(PcDriverSource.UpdateCatalog, u.Title,
                string.IsNullOrWhiteSpace(u.Version) ? null : u.Version, u.LastUpdated, rank, Catalog: u)).ToList();
        }
        return Array.Empty<PcDriverCandidate>();
    }

    public Task<InstallResult> InstallInfAsync(string infPath, CancellationToken ct) => DriverInstaller.InstallInfAsync(infPath, ct);

    public Task<WuInstallResult> InstallWindowsUpdateAsync(WuDriverInfo wu, CancellationToken ct) => WindowsUpdateDriverSource.InstallAsync(wu, ct);

    public async Task<IReadOnlyList<string>> ResolveCatalogInfsAsync(CatalogUpdate update, PcDevice d, CancellationToken ct)
    {
        string? dir = await UpdateCatalogDriverSource.DownloadAndExpandAsync(update, ct).ConfigureAwait(false);
        if (dir is null) return Array.Empty<string>();
        var models = await DriverLibrary.ScanAsync(dir, ct).ConfigureAwait(false);
        return MatchInfs(models, d, PcDriverSource.UpdateCatalog, allowCompat: true)
            .Select(c => PcDriverChooser.Best(new[] { c })!).OrderBy(c => c.MatchRank)
            .ThenByDescending(c => c.Date ?? DateTime.MinValue).Select(c => c.InfPath!).ToList();
    }

    public async Task<IReadOnlyList<PcDevice>> RescanProblemsAsync(CancellationToken ct)
    {
        await DriverInstaller.ScanDevicesAsync(ct).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        return await PcDeviceScanner.ScanAsync(all: false, ct).ConfigureAwait(false);
    }
}
