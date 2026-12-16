using System.Net;
using System.Net.Sockets;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Server;
using PrinterTool.Core.WebPrint;

namespace PrinterTool.Core.Ipp;

/// <summary>
/// Vòng đời AirPrint / Mopria (D31) trong service: chỉ mở TCP 631 + quảng bá mDNS khi airprint.json có enabled=true.
/// Theo dõi file (poll 2 s) nên bật/tắt có hiệu lực KHÔNG cần cài lại hay khởi động lại service.
/// Quảng bá lại khi IP LAN hoặc danh sách máy in thay đổi (poll ~10 s). Lỗi mDNS chỉ ghi log + trạng thái, KHÔNG làm sập máy chủ IPP.
/// </summary>
public sealed class AirPrintService : IAsyncDisposable
{
    private readonly string _configPath;
    private readonly string _statusPath;
    private readonly Func<IReadOnlyList<ServerEntry>> _getPrinters;
    private readonly Func<string, PrinterCaps?> _readCaps;
    private readonly Func<string?> _getAdvertiseIp;
    private readonly Func<IMdnsPublisher> _publisherFactory;
    private readonly IWebPrintProcessor _processor;
    private readonly int _port;
    private readonly string _tempDir;
    private readonly string _machine;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _retryInterval;
    private readonly TimeSpan _advertisePoll;
    private readonly IPAddress _bind;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    private IppServer? _server;
    private IMdnsPublisher? _publisher;
    private int _advertisedCount;
    private AirPrintConfig _current = new();
    private IReadOnlyList<IppPrinterProfile> _profiles = Array.Empty<IppPrinterProfile>();
    private Task _loop = Task.CompletedTask;
    private string? _lastStamp, _lastErrorStamp, _lastSignature;
    private DateTime _nextBindRetry = DateTime.MinValue;
    private DateTime _nextAdvertise = DateTime.MinValue;
    private string? _bindError;

    public AirPrintService(Func<IReadOnlyList<ServerEntry>>? getPrinters = null, IWebPrintProcessor? processor = null,
        string? configPath = null, string? statusPath = null, int? port = null, string? tempDir = null,
        TimeSpan? pollInterval = null, TimeSpan? retryInterval = null, TimeSpan? advertisePoll = null, IPAddress? bind = null,
        Func<IMdnsPublisher>? publisherFactory = null, Func<string, PrinterCaps?>? readCaps = null, Func<string?>? getAdvertiseIp = null,
        string? machineName = null)
    {
        _getPrinters = getPrinters ?? SafeLoadPrinters;
        _processor = processor ?? new GdiPrintProcessor();
        _configPath = configPath ?? AppPaths.AirPrintConfigPath;
        _statusPath = statusPath ?? AppPaths.AirPrintStatusPath;
        _port = port ?? ServerConstants.IppPort;
        _tempDir = tempDir ?? AppPaths.AirPrintTempDirectory;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(2);
        _retryInterval = retryInterval ?? TimeSpan.FromSeconds(30);
        _advertisePoll = advertisePoll ?? TimeSpan.FromSeconds(10);
        _bind = bind ?? IPAddress.Any;
        _publisherFactory = publisherFactory ?? (() => new MdnsResponder(new UdpMdnsTransport()));
        _readCaps = readCaps ?? PrinterCapsReader.ReadCached;
        _getAdvertiseIp = getAdvertiseIp ?? DefaultAdvertiseIp;
        _machine = machineName ?? Environment.MachineName;
    }

    public bool IsListening { get { lock (_gate) return _server is not null; } }
    public int BoundPort { get { lock (_gate) return _server?.BoundPort ?? 0; } }
    private int EffPort { get { int b = _server?.BoundPort ?? 0; return b > 0 ? b : _port; } }
    public IReadOnlyList<IppPrinterProfile> Profiles { get { lock (_gate) return _profiles; } }
    public int RegisteredCount { get { lock (_gate) return _advertisedCount; } }

    private static string? DefaultAdvertiseIp() =>
        DnsSd.PickAdvertiseAddress(NetworkInfo.GetLanAddresses().Select(a => a.Address))?.ToString();

    private static IReadOnlyList<ServerEntry> SafeLoadPrinters()
    {
        try { return ServerConfig.Load(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Logger.Instance.Warn($"AirPrint: không đọc được server.json: {ex.Message}");
            return Array.Empty<ServerEntry>();
        }
    }

    public void Start()
    {
        WebPrintServer.CleanTempDirectory(_tempDir);
        Apply();
        _loop = Task.Run(async () =>
        {
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(_pollInterval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                try { Apply(); }
                catch (Exception ex) { Logger.Instance.Error("AirPrint: lỗi khi áp dụng airprint.json", ex); }
            }
        });
    }

    /// <summary>Đọc airprint.json (nếu đổi), đưa máy chủ IPP + mDNS về đúng trạng thái. Public để test gọi trực tiếp.</summary>
    public void Apply()
    {
        string stamp = StampOf(_configPath);
        if (stamp != _lastStamp)
        {
            AirPrintConfig? cfg = null;
            try
            {
                cfg = AirPrintConfigStore.Load(_configPath);
                _lastErrorStamp = null;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                if (_lastErrorStamp != stamp) Logger.Instance.Warn($"AirPrint: airprint.json lỗi — giữ cấu hình cũ. {ex.Message}");
                _lastErrorStamp = stamp;
                if (ex is not IOException) _lastStamp = stamp;
            }
            if (cfg is not null)
            {
                _lastStamp = stamp;
                bool subtypesChanged;
                lock (_gate) { subtypesChanged = _current.Subtypes != cfg.Subtypes; _current = cfg; }
                Logger.Instance.Info($"AirPrint: airprint.json — {(cfg.Enabled ? "BẬT" : "TẮT")}.");
                _nextBindRetry = DateTime.MinValue;
                _nextAdvertise = DateTime.MinValue;
                if (subtypesChanged) _lastSignature = null;
            }
        }

        bool want;
        lock (_gate) want = _current.Enabled;

        if (!want)
        {
            StopAll();
            return;
        }

        if (_server is null && DateTime.UtcNow >= _nextBindRetry) TryStartServer();
        if (DateTime.UtcNow >= _nextAdvertise)
        {
            _nextAdvertise = DateTime.UtcNow + _advertisePoll;
            RefreshAdvertising();
        }
    }

    private void StopAll()
    {
        IppServer? s;
        bool had;
        lock (_gate) { s = _server; _server = null; had = s is not null || _advertisedCount > 0 || _profiles.Count > 0; }
        WithdrawAll();
        _lastSignature = null;
        if (s is not null)
        {
            Logger.Instance.Info("AirPrint: tắt máy chủ IPP (cổng 631).");
            s.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        lock (_gate) _profiles = Array.Empty<IppPrinterProfile>();
        _bindError = null;
        if (had || File.Exists(_statusPath)) AirPrintStatusStore.Delete(_statusPath);
    }

    private void TryStartServer()
    {
        var server = new IppServer(new IppServerOptions
        {
            Port = _port,
            Bind = _bind,
            Engine = new IppEngineOptions
            {
                GetProfiles = () => { lock (_gate) return _profiles; },
                Processor = _processor,
                TempDirectory = _tempDir,
                AdvertisedPort = _port,
            },
        });
        try
        {
            server.Start();
            lock (_gate) _server = server;
            _bindError = null;
            _nextAdvertise = DateTime.MinValue;
        }
        catch (SocketException ex)
        {
            _bindError = $"Không mở được cổng TCP {_port} (đã có chương trình khác dùng, vd dịch vụ in của Windows?): {ex.Message}";
            Logger.Instance.Error($"AirPrint: {_bindError} Thử lại sau {_retryInterval.TotalSeconds:0} giây.", ex);
            _nextBindRetry = DateTime.UtcNow + _retryInterval;
            server.DisposeAsync().AsTask().GetAwaiter().GetResult();
            WriteStatus(null, 0, 0, new List<string>(), null);
        }
    }

    // ------------------------------------------------------------------ quảng bá

    private void RefreshAdvertising()
    {
        IReadOnlyList<ServerEntry> entries;
        try { entries = _getPrinters(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Logger.Instance.Warn("AirPrint: lỗi đọc danh sách máy in: " + ex.Message); return; }

        var profiles = IppProfileBuilder.Build(entries, _readCaps, _machine);
        string? ip = _getAdvertiseIp();
        bool subtypes;
        lock (_gate) subtypes = _current.Subtypes;
        string sig = string.Join("|", profiles.Select(p =>
            $"{p.Slug}:{p.PrinterName}:{p.Color}:{p.Duplex}:{p.DefaultMedia.Name}:{p.Media.Count}")) + $"@{ip}@{subtypes}@{_server is not null}";
        lock (_gate) _profiles = profiles;
        if (sig == _lastSignature) return;
        _lastSignature = sig;

        string host = DnsSd.OwnHostName(_machine);
        var instances = new List<string>();
        string? error = null;
        int advertised = 0;

        if (_server is null)
        {
            WithdrawAll();
            error = _bindError;
        }
        else if (profiles.Count == 0)
        {
            WithdrawAll(); // đang chạy nhưng chưa có máy in nào chia sẻ: không phải lỗi
        }
        else if (ip is null)
        {
            WithdrawAll();
            error = "Không tìm thấy địa chỉ IPv4 mạng LAN để quảng bá (cáp mạng/Wi-Fi chưa kết nối?).";
            Logger.Instance.Warn("AirPrint: " + error);
        }
        else
        {
            var entries2 = profiles.Select(p => new MdnsPrinterEntry(p.DisplayName, (ushort)EffPort, DnsSd.BuildTxt(p, _machine, host, EffPort), p.Location)).ToList();
            var pub = new MdnsPublication(host, IPAddress.Parse(ip), entries2, subtypes);
            MdnsPublishResult res;
            try { res = EnsurePublisher().Publish(pub); }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                res = new MdnsPublishResult(false, "Lỗi mDNS: " + ex.Message, host, Array.Empty<string>());
            }
            if (res.Ok)
            {
                advertised = res.Instances.Count;
                instances.AddRange(res.Instances);
                lock (_gate) _advertisedCount = advertised;
                Logger.Instance.Info($"AirPrint: đang quảng bá {advertised}/{profiles.Count} máy in (mDNS tự quảng bá) tại {ip}:{EffPort} (host {res.Host}); " +
                                     (subtypes ? "PTR _ipp._tcp + _universal._sub + _print._sub." : "PTR _ipp._tcp (không subtype)."));
            }
            else
            {
                error = res.Error;
                lock (_gate) _advertisedCount = 0;
                Logger.Instance.Error("AirPrint: không quảng bá được mDNS: " + res.Error);
            }
        }
        WriteStatus(ip, profiles.Count, advertised, instances, error);
    }

    private IMdnsPublisher EnsurePublisher()
    {
        lock (_gate) return _publisher ??= _publisherFactory();
    }

    private void WithdrawAll()
    {
        IMdnsPublisher? r;
        int n;
        lock (_gate) { r = _publisher; n = _advertisedCount; _advertisedCount = 0; }
        if (r is null) return;
        try { r.Withdraw(); }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { Logger.Instance.Warn($"AirPrint: lỗi gửi goodbye mDNS: {ex.Message}"); }
        if (n > 0) Logger.Instance.Info("AirPrint: đã gửi goodbye mDNS.");
    }

    private void WriteStatus(string? ip, int printers, int advertised, List<string> instances, string? error)
    {
        AirPrintStatusStore.Save(new AirPrintStatus
        {
            UpdatedUtc = DateTime.UtcNow,
            IppListening = IsListening,
            Printers = printers,
            Advertised = advertised,
            Address = ip,
            Port = EffPort,
            Instances = instances,
            Error = error ?? (IsListening ? null : _bindError),
        }, _statusPath);
    }

    private static string StampOf(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? $"{fi.LastWriteTimeUtc.Ticks}:{fi.Length}" : "absent";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "error"; }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        StopAll(); // goodbye mDNS + dừng máy chủ
        IMdnsPublisher? r;
        lock (_gate) { r = _publisher; _publisher = null; }
        r?.Dispose();
        _cts.Dispose();
    }
}
