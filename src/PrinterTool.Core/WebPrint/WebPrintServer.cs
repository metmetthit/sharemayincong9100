using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Server;

namespace PrinterTool.Core.WebPrint;

public sealed class WebPrintServerOptions
{
    public int Port { get; set; } = ServerConstants.WebPrintPort;
    public IPAddress Bind { get; set; } = IPAddress.Any;
    /// <summary>Cấu hình hiện hành (PIN). Gọi mỗi request nên phải rẻ và không ném.</summary>
    public Func<WebPrintConfig> GetConfig { get; set; } = () => new WebPrintConfig();
    /// <summary>Các mục server.json (chỉ mục Enabled được dùng).</summary>
    public Func<IReadOnlyList<ServerEntry>> GetPrinters { get; set; } = () => Array.Empty<ServerEntry>();
    public IWebPrintProcessor Processor { get; set; } = null!;
    public string TempDirectory { get; set; } = AppPaths.WebPrintTempDirectory;
    public Func<DateTime>? Clock { get; set; }
    /// <summary>Mặc định <see cref="IpAllowList.IsAllowed"/>; test ghi đè để thử 403.</summary>
    public Func<IPAddress, bool>? IsClientAllowed { get; set; }

    public TimeSpan HeaderTimeout { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>Tối đa giữa hai lần nhận được dữ liệu của body (mạng Wi-Fi yếu).</summary>
    public TimeSpan BodyIdleTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan UploadTotalTimeout { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>Chờ máy in nhận xong lệnh tối đa bao lâu trước khi báo "chậm" cho điện thoại.</summary>
    public TimeSpan JobWaitTimeout { get; set; } = TimeSpan.FromMinutes(3);
    public int MaxConcurrentUploads { get; set; } = 3;
    public int MaxConnections { get; set; } = 64;
    public int MaxPdfPages { get; set; } = 50;
}

/// <summary>
/// Cổng web "In qua QR" (D30): TcpListener + parser tự viết (như InfoHttp, không HttpListener/Kestrel).
/// Routes: GET / | GET /status | POST /login | POST /upload.
/// </summary>
public sealed class WebPrintServer : IAsyncDisposable
{
    private readonly WebPrintServerOptions _o;
    private readonly PinLockout _lock;
    private readonly SessionStore _sessions;
    private readonly WebPrintQueue _queue;
    private readonly SemaphoreSlim _uploadGate;
    private readonly SemaphoreSlim _connGate;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly HashSet<Task> _conns = new();
    private readonly Dictionary<string, DateTime> _deniedLogged = new();
    private readonly Func<IPAddress, bool> _allowed;
    private readonly Func<DateTime> _clock;
    private static readonly byte[] IndexBytes = Encoding.UTF8.GetBytes(WebPrintPage.Html);
    private TcpListener? _tcp;
    private Task _loop = Task.CompletedTask;
    private string? _lastPin;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public WebPrintServer(WebPrintServerOptions options)
    {
        _o = options;
        if (_o.Processor is null) throw new ArgumentException("Thiếu Processor.", nameof(options));
        _clock = _o.Clock ?? (() => DateTime.UtcNow);
        _lock = new PinLockout(_clock);
        _sessions = new SessionStore(_clock);
        _queue = new WebPrintQueue(_o.Processor);
        _uploadGate = new SemaphoreSlim(_o.MaxConcurrentUploads, _o.MaxConcurrentUploads);
        _connGate = new SemaphoreSlim(_o.MaxConnections, _o.MaxConnections);
        _allowed = _o.IsClientAllowed ?? IpAllowList.IsAllowed;
    }

    public int BoundPort => _tcp is null ? 0 : ((IPEndPoint)_tcp.LocalEndpoint).Port;
    public int PendingJobs => _queue.Pending;
    public int SessionCount => _sessions.Count;

    public void Start()
    {
        CleanTempDirectory(_o.TempDirectory);
        _tcp = new TcpListener(_o.Bind, _o.Port);
        _tcp.Start();
        Logger.Instance.Info($"In qua QR: đang nghe TCP {BoundPort}.");
        _loop = Task.Run(AcceptLoopAsync);
    }

    /// <summary>Xoá sạch (và tạo lại) thư mục tạm — file mồ côi do service chết giữa chừng.</summary>
    public static void CleanTempDirectory(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            foreach (string f in Directory.EnumerateFiles(dir))
            {
                try { File.Delete(f); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Instance.Warn($"In QR: không xoá được file tạm '{f}': {ex.Message}"); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Instance.Warn($"In QR: không dọn được thư mục tạm '{dir}': {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ vòng nhận kết nối

    private async Task AcceptLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _tcp!.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                Logger.Instance.Warn($"In QR accept lỗi: {ex.Message}");
                try { await Task.Delay(200, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }
            if (!_connGate.Wait(0)) { c.Dispose(); continue; } // quá nhiều kết nối: bỏ
            Task? t = null;
            t = Task.Run(async () =>
            {
                try { await HandleAsync(c, ct).ConfigureAwait(false); }
                finally { _connGate.Release(); lock (_gate) _conns.Remove(t!); }
            });
            lock (_gate) { if (!t.IsCompleted) _conns.Add(t); }
        }
    }

    /// <summary>Đóng gọn sau khi từ chối: tránh RST làm client mất phản hồi khi request chưa đọc hết.</summary>
    private static async Task LingerAsync(TcpClient client, NetworkStream stream)
    {
        try
        {
            client.Client.Shutdown(SocketShutdown.Send);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            var buf = new byte[4096];
            int total = 0;
            while (total < 64 * 1024)
            {
                int n = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                if (n <= 0) break;
                total += n;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken serverCt)
    {
        using var _ = client;
        IPAddress? addr = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
        string remote = addr is null ? "?" : IpAllowList.Normalize(addr);
        try
        {
            using var stream = client.GetStream();
            if (addr is null || !_allowed(addr))
            {
                LogDenied(remote);
                await WriteJsonAsync(stream, 403, new { ok = false, message = "Chỉ máy trong mạng nội bộ mới dùng được." }, serverCt).ConfigureAwait(false);
                await LingerAsync(client, stream).ConfigureAwait(false);
                return;
            }

            (string? head, byte[] leftover, bool tooLarge) h;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt))
            {
                readCts.CancelAfter(_o.HeaderTimeout);
                try { h = await ReadHeadAsync(stream, readCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!serverCt.IsCancellationRequested)
                {
                    Logger.Instance.Warn($"In QR {remote}: quá {_o.HeaderTimeout.TotalSeconds:0.#}s chưa gửi đủ request.");
                    await WriteJsonAsync(stream, 408, new { ok = false, message = "Hết thời gian chờ." }, serverCt).ConfigureAwait(false);
                    return;
                }
            }
            if (h.tooLarge)
            {
                await WriteJsonAsync(stream, 431, new { ok = false, message = "Request quá lớn." }, serverCt).ConfigureAwait(false);
                await DrainShortAsync(client, stream, serverCt).ConfigureAwait(false);
                return;
            }
            if (h.head is null) return; // client đóng sớm

            var parsed = WebRequestParser.Parse(h.head);
            if (!parsed.Ok)
            {
                Logger.Instance.Warn($"In QR {remote}: từ chối ({parsed.StatusCode}) {parsed.Error}");
                await WriteJsonAsync(stream, parsed.StatusCode, new { ok = false, message = parsed.Error }, serverCt,
                    parsed.Allow is null ? "" : $"Allow: {parsed.Allow}\r\n").ConfigureAwait(false);
                await DrainShortAsync(client, stream, serverCt).ConfigureAwait(false);
                return;
            }

            var req = parsed.Request!;
            var body = new BodyReader(stream, h.leftover, req.ContentLength);
            switch (req.Route)
            {
                case WebRoute.Index:
                    await WriteRawAsync(stream, 200, "text/html; charset=utf-8", IndexBytes, serverCt,
                        "Content-Security-Policy: default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'\r\nX-Frame-Options: DENY\r\n").ConfigureAwait(false);
                    break;
                case WebRoute.Status:
                    await HandleStatusAsync(stream, req, serverCt).ConfigureAwait(false);
                    break;
                case WebRoute.Login:
                    await HandleLoginAsync(stream, body, remote, serverCt).ConfigureAwait(false);
                    break;
                case WebRoute.Upload:
                    await HandleUploadAsync(client, stream, body, req, remote, serverCt).ConfigureAwait(false);
                    break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            Logger.Instance.Warn($"In QR {remote}: kết nối lỗi: {ex.Message}");
        }
        catch (Exception ex)
        {
            Logger.Instance.Error($"In QR {remote}: lỗi không mong đợi", ex);
        }
    }

    // ------------------------------------------------------------------ route

    private WebPrintConfig Config()
    {
        WebPrintConfig cfg;
        try { cfg = _o.GetConfig(); } catch (Exception) { cfg = new WebPrintConfig(); }
        // Đổi PIN → mọi phiên cũ mất hiệu lực.
        string pin = cfg.Pin;
        lock (_gate)
        {
            if (_lastPin is not null && _lastPin != pin) { _sessions.Clear(); Logger.Instance.Info("In QR: PIN đã đổi — các phiên đăng nhập cũ bị huỷ."); }
            _lastPin = pin;
        }
        return cfg;
    }

    private List<string> EnabledPrinterNames()
    {
        try { return _o.GetPrinters().Where(e => e.Enabled).Select(e => e.PrinterName).Distinct(StringComparer.Ordinal).ToList(); }
        catch (Exception ex)
        {
            Logger.Instance.Warn($"In QR: không đọc được danh sách máy in: {ex.Message}");
            return new List<string>();
        }
    }

    private async Task HandleStatusAsync(Stream stream, WebRequest req, CancellationToken ct)
    {
        Config();
        if (!_sessions.IsValid(req.SessionToken))
        {
            await WriteJsonAsync(stream, 401, new { ok = false, message = "Cần nhập mã PIN." }, ct).ConfigureAwait(false);
            return;
        }
        await WriteJsonAsync(stream, 200, new
        {
            ok = true,
            printers = EnabledPrinterNames(),
            maxCopies = WebRequestParser.MaxCopies,
            maxFileMB = WebRequestParser.MaxUploadBytes / (1024 * 1024),
            maxPages = _o.MaxPdfPages,
            pending = _queue.Pending,
            version = AppInfo.Current,
        }, ct).ConfigureAwait(false);
    }

    private async Task HandleLoginAsync(Stream stream, BodyReader body, string remote, CancellationToken ct)
    {
        string text;
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(_o.BodyIdleTimeout);
            text = await ReadSmallBodyAsync(body, cts.Token).ConfigureAwait(false);
        }
        var cfg = Config();

        if (_lock.IsLocked(remote, out var remaining))
        {
            await WriteLockedAsync(stream, remaining, ct).ConfigureAwait(false);
            return;
        }

        string pin = ExtractPin(text);
        bool valid = WebPrintConfigStore.IsValidPin(cfg.Pin);
        bool match = PinCompare.Matches(pin, cfg.Pin) && valid; // luôn tính cả hai vế (thời gian không đổi)
        if (match)
        {
            _lock.RecordSuccess(remote);
            string token = _sessions.Create();
            Logger.Instance.Info($"In QR {remote}: đăng nhập thành công.");
            await WriteJsonAsync(stream, 200, new { ok = true }, ct,
                $"Set-Cookie: {WebRequestParser.SessionCookieName}={token}; Path=/; Max-Age={(int)_sessions.Lifetime.TotalSeconds}; HttpOnly; SameSite=Strict\r\n").ConfigureAwait(false);
            return;
        }

        bool lockedNow = _lock.RecordFailure(remote);
        Logger.Instance.Warn($"In QR {remote}: sai PIN{(lockedNow ? " — khoá IP này " + (int)_lock.LockDuration.TotalMinutes + " phút" : "")}.");
        if (_lock.IsLocked(remote, out remaining))
        {
            await WriteLockedAsync(stream, remaining, ct).ConfigureAwait(false);
            return;
        }
        int left = _lock.RemainingAttempts(remote);
        await WriteJsonAsync(stream, 401, new { ok = false, message = $"Sai mã PIN. Còn {left} lần thử." }, ct).ConfigureAwait(false);
    }

    private Task WriteLockedAsync(Stream stream, TimeSpan remaining, CancellationToken ct)
    {
        int mins = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
        return WriteJsonAsync(stream, 429, new { ok = false, message = $"Đã nhập sai PIN quá {_lock.MaxFailures} lần. Thiết bị này bị khoá, thử lại sau {mins} phút." }, ct,
            $"Retry-After: {Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds))}\r\n");
    }

    /// <summary>Body login: "pin=123456" (form) hoặc chỉ "123456".</summary>
    public static string ExtractPin(string body)
    {
        string t = body.Trim();
        if (t.StartsWith("pin=", StringComparison.OrdinalIgnoreCase)) t = t[4..];
        int amp = t.IndexOf('&');
        if (amp >= 0) t = t[..amp];
        return WebRequestParser.Decode(t, plusIsSpace: true)?.Trim() ?? "";
    }

    private static async Task<string> ReadSmallBodyAsync(BodyReader body, CancellationToken ct)
    {
        var buf = new byte[WebRequestParser.MaxLoginBodyBytes];
        int total = 0;
        while (body.Remaining > 0 && total < buf.Length)
        {
            int n = await body.ReadAsync(buf.AsMemory(total), ct).ConfigureAwait(false);
            if (n <= 0) break;
            total += n;
        }
        return Encoding.UTF8.GetString(buf, 0, total);
    }

    private async Task HandleUploadAsync(TcpClient client, Stream stream, BodyReader body, WebRequest req, string remote, CancellationToken ct)
    {
        // Sau khi trả lỗi sớm phải đọc bỏ phần body còn lại, nếu không TCP gửi RST làm điện thoại mất thông báo lỗi.
        async Task RejectAsync(int code, string message, string extra = "")
        {
            await WriteJsonAsync(stream, code, new { ok = false, message }, ct, extra).ConfigureAwait(false);
            if (!req.ExpectContinue) await DrainBodyAsync(body, ct).ConfigureAwait(false);
        }

        Config();
        if (!_sessions.IsValid(req.SessionToken)) { await RejectAsync(401, "Cần nhập mã PIN.").ConfigureAwait(false); return; }

        // Chỉ in vào máy in có trong server.json (khớp chính xác tên) — không bao giờ vào hàng đợi tuỳ ý.
        ServerEntry? entry;
        try { entry = _o.GetPrinters().FirstOrDefault(e => e.Enabled && string.Equals(e.PrinterName, req.Printer, StringComparison.Ordinal)); }
        catch (Exception ex)
        {
            Logger.Instance.Warn($"In QR: không đọc được danh sách máy in: {ex.Message}");
            entry = null;
        }
        if (entry is null)
        {
            Logger.Instance.Warn($"In QR {remote}: từ chối máy in không có trong danh sách chia sẻ: '{req.Printer}'.");
            await RejectAsync(404, "Máy in này không có trong danh sách chia sẻ.").ConfigureAwait(false);
            return;
        }

        if (!_uploadGate.Wait(0))
        {
            await RejectAsync(503, $"Máy chủ đang nhận {_o.MaxConcurrentUploads} file cùng lúc. Thử lại sau vài giây.", "Retry-After: 5\r\n").ConfigureAwait(false);
            return;
        }
        string tmp = Path.Combine(_o.TempDirectory, Guid.NewGuid().ToString("N") + ".upload");
        bool handedToQueue = false;
        int gateHeld = 1;
        void ReleaseGate() { if (Interlocked.Exchange(ref gateHeld, 0) == 1) _uploadGate.Release(); }
        try
        {
            if (_queue.Pending >= WebPrintQueue.Capacity)
            {
                await RejectAsync(503, "Hàng đợi in đang đầy. Thử lại sau ít phút.", "Retry-After: 30\r\n").ConfigureAwait(false);
                return;
            }
            if (req.ExpectContinue)
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"), ct).ConfigureAwait(false);

            Directory.CreateDirectory(_o.TempDirectory);
            long recv0 = PrintTimings.Now();
            var (kind, reject) = await ReceiveBodyToFileAsync(body, req.ContentLength, tmp, ct).ConfigureAwait(false);
            var receiveTime = PrintTimings.ToSpan(PrintTimings.Now() - recv0);
            ReleaseGate(); // giới hạn 3 là số file ĐANG TẢI LÊN; chờ máy in không chiếm chỗ
            if (kind == WebFileKind.Unknown && reject is null && body.Remaining > 0)
            {
                // Mất kết nối / quá hạn giữa chừng.
                Logger.Instance.Warn($"In QR {remote}: tải '{req.FileName}' dở dang ({req.ContentLength - body.Remaining}/{req.ContentLength} byte).");
                return;
            }
            if (reject is not null)
            {
                Logger.Instance.Warn($"In QR {remote}: '{req.FileName}' bị từ chối: {reject}");
                await WriteJsonAsync(stream, kind == WebFileKind.Unknown || kind == WebFileKind.Heic ? 415 : 400, new { ok = false, message = reject }, ct).ConfigureAwait(false);
                return;
            }

            var job = new WebPrintJob(tmp, kind, entry, req.Copies, req.FileName ?? "tai-lieu", remote) { ReceiveTime = receiveTime };
            if (!_queue.TryEnqueue(job, out var task))
            {
                await WriteJsonAsync(stream, 503, new { ok = false, message = "Hàng đợi in đang đầy. Thử lại sau ít phút." }, ct, "Retry-After: 30\r\n").ConfigureAwait(false);
                return;
            }
            handedToQueue = true; // từ đây worker chịu trách nhiệm xoá file tạm

            WebPrintResult result;
            try { result = await task.WaitAsync(_o.JobWaitTimeout, ct).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                result = new WebPrintResult(false, 0, "Máy in phản hồi quá chậm; lệnh vẫn nằm trong hàng đợi trên máy chủ. Hãy kiểm tra máy in (giấy, nguồn, cáp).", 504);
            }
            Logger.Instance.Write(result.Ok ? LogLevel.Info : LogLevel.Warn,
                $"In QR {remote}: '{job.FileName}' ({kind}) → '{entry.PrinterName}' x{req.Copies} bản: {(result.Ok ? $"OK {result.Pages} trang" : "LỖI " + result.Message)}" +
                (result.Timings is { } tm ? $" [{tm.Describe()}]" : ""));
            await WriteJsonAsync(stream, result.Ok ? 200 : result.HttpStatus, new { ok = result.Ok, pages = result.Pages, message = result.Message }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Logger.Instance.Warn($"In QR {remote}: quá {_o.BodyIdleTimeout.TotalSeconds:0}s không nhận thêm dữ liệu — huỷ tải '{req.FileName}'.");
            await TryWriteAsync(stream, 408, new { ok = false, message = "Quá lâu không nhận được dữ liệu. Kiểm tra Wi-Fi và thử lại." }, ct).ConfigureAwait(false);
        }
        finally
        {
            ReleaseGate();
            if (!handedToQueue) WebPrintQueue.TryDelete(tmp);
        }
    }

    /// <summary>
    /// Đọc body vào file tạm. Nhận dạng loại theo byte đầu; loại không in được thì KHÔNG ghi đĩa (vẫn đọc hết để trả lời được).
    /// Trả (kind, reject): reject != null = bị từ chối. Nếu kết nối đứt giữa chừng: (Unknown, null) và body.Remaining &gt; 0.
    /// </summary>
    private async Task<(WebFileKind Kind, string? Reject)> ReceiveBodyToFileAsync(BodyReader body, long contentLength, string tmpPath, CancellationToken ct)
    {
        var buf = new byte[81920];
        var head = new byte[FileSniffer.HeaderBytes];
        int headLen = 0;
        bool decided = false;
        WebFileKind kind = WebFileKind.Unknown;
        string? reject = null;
        FileStream? fs = null;
        var started = _clock();
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (body.Remaining > 0)
            {
                idle.CancelAfter(_o.BodyIdleTimeout);
                int n = await body.ReadAsync(buf.AsMemory(), idle.Token).ConfigureAwait(false);
                if (n <= 0) return (WebFileKind.Unknown, null); // đứt giữa chừng
                if (_clock() - started > _o.UploadTotalTimeout) throw new OperationCanceledException("Quá thời gian tải lên.");

                int offset = 0;
                if (!decided)
                {
                    int take = Math.Min(n, FileSniffer.HeaderBytes - headLen);
                    Buffer.BlockCopy(buf, 0, head, headLen, take);
                    headLen += take;
                    offset = take;
                    if (headLen >= Math.Min(FileSniffer.HeaderBytes, contentLength))
                    {
                        decided = true;
                        kind = FileSniffer.Detect(head.AsSpan(0, headLen));
                        reject = FileSniffer.RejectMessage(kind);
                        if (reject is null)
                        {
                            fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.None);
                            await fs.WriteAsync(head.AsMemory(0, headLen), ct).ConfigureAwait(false);
                        }
                    }
                    else continue;
                }
                if (fs is not null && n - offset > 0)
                    await fs.WriteAsync(buf.AsMemory(offset, n - offset), ct).ConfigureAwait(false);
            }
            return (kind, reject);
        }
        catch
        {
            if (fs is not null) { await fs.DisposeAsync().ConfigureAwait(false); fs = null; WebPrintQueue.TryDelete(tmpPath); }
            throw;
        }
        finally
        {
            if (fs is not null) await fs.DisposeAsync().ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ I/O

    private sealed class BodyReader
    {
        private readonly Stream _s;
        private readonly byte[] _left;
        private int _leftPos;
        public long Remaining { get; private set; }

        public BodyReader(Stream s, byte[] leftover, long contentLength) { _s = s; _left = leftover; Remaining = contentLength; }

        public async ValueTask<int> ReadAsync(Memory<byte> dest, CancellationToken ct)
        {
            if (Remaining <= 0) return 0;
            int want = (int)Math.Min(dest.Length, Remaining);
            int n;
            if (_leftPos < _left.Length)
            {
                n = Math.Min(want, _left.Length - _leftPos);
                _left.AsMemory(_leftPos, n).CopyTo(dest);
                _leftPos += n;
            }
            else n = await _s.ReadAsync(dest[..want], ct).ConfigureAwait(false);
            if (n > 0) Remaining -= n;
            return n;
        }
    }

    /// <summary>Đọc bỏ phần body còn lại (tối đa 60 s, mỗi lần chờ ≤ 10 s).</summary>
    private static async Task DrainBodyAsync(BodyReader body, CancellationToken ct)
    {
        try
        {
            using var total = CancellationTokenSource.CreateLinkedTokenSource(ct);
            total.CancelAfter(TimeSpan.FromSeconds(60));
            var buf = new byte[81920];
            while (body.Remaining > 0)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
                idle.CancelAfter(TimeSpan.FromSeconds(10));
                if (await body.ReadAsync(buf, idle.Token).ConfigureAwait(false) <= 0) break;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
    }

    /// <summary>Request lỗi từ chối sớm: đóng chiều gửi, đọc bỏ tối đa 1 s để không RST mất phản hồi.</summary>
    private static async Task DrainShortAsync(TcpClient client, Stream stream, CancellationToken ct)
    {
        try
        {
            client.Client.Shutdown(SocketShutdown.Send);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(1));
            var buf = new byte[4096];
            while (await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false) > 0) { }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
    }

    /// <summary>Đọc tới hết "\r\n\r\n" (≤ 16 KB). Byte dư sau header (đầu body) trả riêng. Head null + tooLarge=false: client đóng sớm.</summary>
    internal static async Task<(string? Head, byte[] Leftover, bool TooLarge)> ReadHeadAsync(Stream stream, CancellationToken ct)
    {
        var buf = new byte[WebRequestParser.MaxHeadBytes + 8192];
        int len = 0;
        while (true)
        {
            int n = await stream.ReadAsync(buf.AsMemory(len, buf.Length - len), ct).ConfigureAwait(false);
            if (n == 0) return (null, Array.Empty<byte>(), false);
            len += n;
            int idx = IndexOfHeaderEnd(buf, len);
            if (idx >= 0)
            {
                int headLen = idx + 4;
                if (headLen > WebRequestParser.MaxHeadBytes) return (null, Array.Empty<byte>(), true);
                return (Encoding.Latin1.GetString(buf, 0, headLen), buf.AsSpan(headLen, len - headLen).ToArray(), false);
            }
            if (len > WebRequestParser.MaxHeadBytes) return (null, Array.Empty<byte>(), true);
        }
    }

    private static int IndexOfHeaderEnd(byte[] b, int len)
    {
        for (int i = 0; i + 3 < len; i++)
            if (b[i] == '\r' && b[i + 1] == '\n' && b[i + 2] == '\r' && b[i + 3] == '\n') return i;
        return -1;
    }

    public static string ReasonPhrase(int code) => code switch
    {
        200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed",
        408 => "Request Timeout", 411 => "Length Required", 413 => "Payload Too Large", 415 => "Unsupported Media Type",
        429 => "Too Many Requests", 431 => "Request Header Fields Too Large", 500 => "Internal Server Error",
        503 => "Service Unavailable", 504 => "Gateway Timeout", 505 => "HTTP Version Not Supported", _ => "Error",
    };

    private static Task WriteJsonAsync(Stream s, int code, object body, CancellationToken ct, string extraHeaders = "") =>
        WriteRawAsync(s, code, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(body, JsonOpts), ct, extraHeaders);

    private static async Task TryWriteAsync(Stream s, int code, object body, CancellationToken ct)
    {
        try { await WriteJsonAsync(s, code, body, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
    }

    private static async Task WriteRawAsync(Stream s, int code, string contentType, byte[] body, CancellationToken ct, string extraHeaders = "")
    {
        try
        {
            string h = $"HTTP/1.1 {code} {ReasonPhrase(code)}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\n" +
                       $"Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n{extraHeaders}Connection: close\r\n\r\n";
            await s.WriteAsync(Encoding.ASCII.GetBytes(h), ct).ConfigureAwait(false);
            await s.WriteAsync(body, ct).ConfigureAwait(false);
            await s.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            Logger.Instance.Warn($"In QR: không ghi được phản hồi: {ex.Message}");
        }
    }

    private void LogDenied(string ip)
    {
        lock (_gate)
        {
            var now = _clock();
            if (_deniedLogged.TryGetValue(ip, out var last) && now - last < TimeSpan.FromMinutes(5)) return;
            if (_deniedLogged.Count > 500) _deniedLogged.Clear();
            _deniedLogged[ip] = now;
        }
        Logger.Instance.Warn($"In QR: từ chối (403) máy ngoài mạng nội bộ {ip}.");
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _tcp?.Stop(); } catch (SocketException) { }
        await _loop.ConfigureAwait(false);
        Task[] c;
        lock (_gate) c = _conns.ToArray();
        await Task.WhenAll(c).ConfigureAwait(false);
        await _queue.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
