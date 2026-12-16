using System.Net.Sockets;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Server;

namespace PrinterTool.Core.WebPrint;

/// <summary>
/// Vòng đời của cổng In qua QR bên trong service: chỉ mở TCP 9190 khi webprint.json có enabled=true.
/// Theo dõi file (poll 2 s) nên bật/tắt/đổi PIN có hiệu lực KHÔNG cần cài lại hay khởi động lại service.
/// </summary>
public sealed class WebPrintService : IAsyncDisposable
{
    private readonly string _configPath;
    private readonly Func<IReadOnlyList<ServerEntry>> _getPrinters;
    private readonly IWebPrintProcessor _processor;
    private readonly int _port;
    private readonly string _tempDir;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _retryInterval;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private WebPrintServer? _server;
    private WebPrintConfig _current = new();
    private Task _loop = Task.CompletedTask;
    private string? _lastStamp;
    private string? _lastErrorStamp;
    private DateTime _nextBindRetry = DateTime.MinValue;
    private readonly System.Net.IPAddress _bind; // test: Loopback (tránh hộp thoại tường lửa)

    public WebPrintService(Func<IReadOnlyList<ServerEntry>>? getPrinters = null, IWebPrintProcessor? processor = null,
        string? configPath = null, int? port = null, string? tempDir = null, TimeSpan? pollInterval = null, TimeSpan? retryInterval = null,
        System.Net.IPAddress? bind = null)
    {
        _getPrinters = getPrinters ?? SafeLoadPrinters;
        _processor = processor ?? new GdiPrintProcessor();
        _configPath = configPath ?? AppPaths.WebPrintConfigPath;
        _port = port ?? ServerConstants.WebPrintPort;
        _tempDir = tempDir ?? AppPaths.WebPrintTempDirectory;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(2);
        _retryInterval = retryInterval ?? TimeSpan.FromSeconds(30);
        _bind = bind ?? System.Net.IPAddress.Any;
    }

    public bool IsListening { get { lock (_gate) return _server is not null; } }
    public int BoundPort { get { lock (_gate) return _server?.BoundPort ?? 0; } }

    private static IReadOnlyList<ServerEntry> SafeLoadPrinters()
    {
        try { return ServerConfig.Load(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Logger.Instance.Warn($"In QR: không đọc được server.json: {ex.Message}");
            return Array.Empty<ServerEntry>();
        }
    }

    /// <summary>Dọn thư mục tạm, đọc cấu hình lần đầu rồi chạy vòng theo dõi nền.</summary>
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
                catch (Exception ex) { Logger.Instance.Error("In QR: lỗi khi áp dụng webprint.json", ex); }
            }
        });
    }

    /// <summary>Đọc webprint.json (nếu đổi) và đưa cổng về đúng trạng thái. Public để test gọi trực tiếp.</summary>
    public void Apply()
    {
        string stamp = StampOf(_configPath);
        bool changed = stamp != _lastStamp;
        if (changed)
        {
            WebPrintConfig? cfg = null;
            try
            {
                cfg = WebPrintConfigStore.Load(_configPath);
                _lastErrorStamp = null;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                // File đang bị ghi dở hoặc sai: giữ nguyên trạng thái cũ, chỉ cảnh báo một lần cho mỗi phiên bản file.
                if (_lastErrorStamp != stamp) Logger.Instance.Warn($"In QR: webprint.json lỗi — giữ cấu hình cũ. {ex.Message}");
                _lastErrorStamp = stamp;
                if (ex is not IOException) _lastStamp = stamp;
            }
            if (cfg is not null)
            {
                _lastStamp = stamp;
                lock (_gate) _current = cfg;
                Logger.Instance.Info($"In QR: webprint.json — {(cfg.Enabled ? "BẬT" : "TẮT")} (PIN không ghi log).");
                _nextBindRetry = DateTime.MinValue;
            }
        }

        bool want;
        lock (_gate) want = _current.Enabled;
        WebPrintServer? toStop = null;
        lock (_gate)
        {
            if (!want && _server is not null) { toStop = _server; _server = null; }
        }
        if (toStop is not null)
        {
            Logger.Instance.Info("In QR: tắt cổng 9190.");
            toStop.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        if (want && _server is null && DateTime.UtcNow >= _nextBindRetry) TryStartServer();
    }

    private void TryStartServer()
    {
        var server = new WebPrintServer(new WebPrintServerOptions
        {
            Port = _port,
            Bind = _bind,
            GetConfig = () => { lock (_gate) return _current.Clone(); },
            GetPrinters = _getPrinters,
            Processor = _processor,
            TempDirectory = _tempDir,
        });
        try
        {
            server.Start();
            lock (_gate) _server = server;
        }
        catch (SocketException ex)
        {
            Logger.Instance.Error($"In QR: không mở được cổng TCP {_port} (đã có chương trình khác dùng?). Thử lại sau {_retryInterval.TotalSeconds:0} giây.", ex);
            _nextBindRetry = DateTime.UtcNow + _retryInterval;
            server.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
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
        WebPrintServer? s;
        lock (_gate) { s = _server; _server = null; }
        if (s is not null) await s.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
