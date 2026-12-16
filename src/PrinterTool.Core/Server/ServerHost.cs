using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Printing;

namespace PrinterTool.Core.Server;

/// <summary>Nguồn dữ liệu thật cho cổng thông tin: máy in trong server.json × Win32_Printer.</summary>
public sealed class ServerInfoProvider : IInfoProvider
{
    private readonly Func<IReadOnlyList<ServerEntry>> _loadConfig;
    public ServerInfoProvider(Func<IReadOnlyList<ServerEntry>>? loadConfig = null) =>
        _loadConfig = loadConfig ?? (() => ServerConfig.Load());

    private volatile IReadOnlyList<SharedPrinterInfo>? _cache;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private Task _bg = Task.CompletedTask;
    private CancellationTokenSource? _bgCts;

    /// <summary>Làm nóng cache ngay rồi tự làm mới nền mỗi <paramref name="interval"/> (WMI Win32_Printer chậm 6-13 s).</summary>
    public void StartBackgroundRefresh(TimeSpan? interval = null)
    {
        var iv = interval ?? TimeSpan.FromSeconds(30);
        _bgCts = new CancellationTokenSource();
        var ct = _bgCts.Token;
        _bg = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try { await RefreshAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { Logger.Instance.Warn($"Làm mới danh sách máy in lỗi: {ex.Message}"); }
                try { await Task.Delay(iv, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            }
        });
    }

    public async Task StopBackgroundRefreshAsync()
    {
        _bgCts?.Cancel();
        await _bg.ConfigureAwait(false);
        _bgCts?.Dispose();
        _bgCts = null;
    }

    /// <summary>Trả từ cache ngay; chưa có cache (chưa kịp làm nóng) thì tính một lần.</summary>
    public async Task<IReadOnlyList<SharedPrinterInfo>> GetPrintersAsync(CancellationToken ct) =>
        _cache ?? await RefreshAsync(ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<SharedPrinterInfo>> RefreshAsync(CancellationToken ct)
    {
        await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = await ComputeAsync(ct).ConfigureAwait(false);
            _cache = list;
            return list;
        }
        finally { _refreshGate.Release(); }
    }

    private async Task<IReadOnlyList<SharedPrinterInfo>> ComputeAsync(CancellationToken ct)
    {
        var entries = _loadConfig().Where(e => e.Enabled).ToList();
        var local = await PrinterOps.ListPrintersAsync(ct).ConfigureAwait(false);
        var result = new List<SharedPrinterInfo>();
        foreach (var e in entries)
        {
            var p = local.FirstOrDefault(x => string.Equals(x.Name, e.PrinterName, StringComparison.OrdinalIgnoreCase));
            if (p is null) { Logger.Instance.Warn($"Máy in '{e.PrinterName}' trong server.json không còn trên máy — bỏ qua."); continue; }
            var sizes = await PrinterOps.GetPaperSizesAsync(p.Name, ct).ConfigureAwait(false);
            result.Add(new SharedPrinterInfo(p.Name, p.DriverName, e.Port, PaperPolicy.IsReceiptOrLabel(p.Name, p.DriverName, sizes)));
        }
        return result;
    }

    public async Task<(string Path, bool DeleteAfter)?> GetDriverZipAsync(string printerName, string arch, CancellationToken ct)
    {
        var shared = await GetPrintersAsync(ct).ConfigureAwait(false);
        var p = shared.FirstOrDefault(x => string.Equals(x.PrinterName, printerName, StringComparison.OrdinalIgnoreCase));
        if (p is null) return null; // chỉ phục vụ máy in đang được chia sẻ
        string? zip = await DriverExporter.ExportZipAsync(p.DriverName, arch, ct).ConfigureAwait(false);
        return zip is null ? null : (zip, true);
    }
}

/// <summary>Gói toàn bộ thành phần máy chủ: RAW listeners + cổng thông tin 9180 + discovery UDP 9181.</summary>
public sealed class ServerHost : IAsyncDisposable
{
    private RawPrintServer? _raw;
    private InfoHttpServer? _info;
    private DiscoveryResponder? _disc;
    private SnmpResponder? _snmp;
    private ServerInfoProvider? _provider;
    private WebPrint.WebPrintService? _web;
    private Ipp.AirPrintService? _air;

    public async Task StartAsync(IReadOnlyList<ServerEntry> entries)
    {
        DriverExporter.CleanupStale(TimeSpan.FromHours(1));

        // D16: chọn đích ghi cho từng máy in (hàng đợi gốc hoặc hàng đợi trung chuyển).
        var mgr = new PassthroughManager();
        var sinks = new Dictionary<string, IPrintJobSink>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries.Where(e => e.Enabled))
        {
            IPrintJobSink sink = new WinspoolPrintJobSink(e.PrinterName);
            try
            {
                if (await mgr.ResolveAsync(e).ConfigureAwait(false) == EffectiveMode.Passthrough)
                {
                    var r = await mgr.EnsureAsync(e.PrinterName).ConfigureAwait(false);
                    if (r.Ok) { Logger.Instance.Info($"'{e.PrinterName}': dùng hàng đợi trung chuyển. {r.Message}"); sink = new PassthroughPrintJobSink(mgr, e.PrinterName); }
                    else Logger.Instance.Error($"'{e.PrinterName}': {r.Message} — dùng hàng đợi gốc.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Instance.Error($"'{e.PrinterName}': lỗi chọn chế độ, dùng hàng đợi gốc", ex);
            }
            sinks[e.PrinterName] = sink;
        }

        _raw = new RawPrintServer(entries, name => sinks.TryGetValue(name, out var s) ? s : new WinspoolPrintJobSink(name));
        _raw.Start();
        foreach (var (entry, _) in _raw.Failed)
        {
            var owner = await PortOwner.FindOwnerAsync(entry.Port).ConfigureAwait(false);
            int sug = PortOwner.SuggestFreePort(entries.Select(x => x.Port));
            Logger.Instance.Error(PortOwner.BuildConflictMessage(entry.PrinterName, entry.Port, owner, sug));
        }
        if (_raw.Failed.Count > 0)
            Logger.Instance.Warn($"{_raw.Failed.Count} cổng RAW chưa mở được — service vẫn chạy (cổng thông tin/discovery hoạt động) và thử lại mỗi 30 giây.");

        _provider = new ServerInfoProvider(() => entries);
        _provider.StartBackgroundRefresh();
        try { _info = new InfoHttpServer(_provider); _info.Start(); }
        catch (Exception ex) { Logger.Instance.Error($"Không mở được cổng thông tin {ServerConstants.InfoPort}", ex); _info = null; }
        try { _snmp = new SnmpResponder(); _snmp.Start(); }
        catch (SocketException ex)
        {
            Logger.Instance.Info($"Cổng {ServerConstants.SnmpPort} đã có dịch vụ SNMP khác — để nó trả lời ({ex.Message}).");
            _snmp = null;
        }
        try { _disc = new DiscoveryResponder(); _disc.Start(); }
        catch (Exception ex) { Logger.Instance.Error($"Không mở được UDP {ServerConstants.DiscoveryPort}", ex); _disc = null; }

        // D30: In qua QR (TCP 9190) — chỉ mở khi webprint.json có enabled=true; tự theo dõi file nên bật/tắt không cần cài lại.
        try { _web = new WebPrint.WebPrintService(); _web.Start(); }
        catch (Exception ex) { Logger.Instance.Error("Không khởi động được In qua QR (service vẫn chạy bình thường)", ex); _web = null; }

        // D31: AirPrint/Mopria (IPP TCP 631 + mDNS) — chỉ mở khi airprint.json có enabled=true.
        try { _air = new Ipp.AirPrintService(); _air.Start(); }
        catch (Exception ex) { Logger.Instance.Error("Không khởi động được AirPrint (service vẫn chạy bình thường)", ex); _air = null; }
    }

    public async ValueTask DisposeAsync()
    {
        if (_air is not null) await _air.DisposeAsync().ConfigureAwait(false);
        if (_web is not null) await _web.DisposeAsync().ConfigureAwait(false);
        if (_snmp is not null) await _snmp.DisposeAsync().ConfigureAwait(false);
        if (_disc is not null) await _disc.DisposeAsync().ConfigureAwait(false);
        if (_info is not null) await _info.DisposeAsync().ConfigureAwait(false);
        if (_provider is not null) await _provider.StopBackgroundRefreshAsync().ConfigureAwait(false);
        if (_raw is not null) await _raw.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>Chạy ServerHost dưới dạng Windows Service (--service).</summary>
public sealed class RawServerService : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Logger.Instance.Info("=== PrinterToolRawServer khởi động ===");
        try
        {
            var entries = ServerConfig.Load();
            Logger.Instance.Info($"server.json: {entries.Count} máy in ({entries.Count(e => e.Enabled)} đang bật).");
            await using var host = new ServerHost();
            await host.StartAsync(entries).ConfigureAwait(false);
            try { await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        catch (Exception ex)
        {
            Logger.Instance.Error("PrinterToolRawServer lỗi, service sẽ dừng", ex);
            throw;
        }
        Logger.Instance.Info("=== PrinterToolRawServer dừng ===");
    }
}
