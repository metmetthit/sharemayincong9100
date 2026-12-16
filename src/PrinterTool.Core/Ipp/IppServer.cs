using System.Net;
using System.Net.Sockets;
using System.Text;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.WebPrint;

namespace PrinterTool.Core.Ipp;

public sealed class IppServerOptions
{
    public int Port { get; set; } = IppConstants.Port;
    public IPAddress Bind { get; set; } = IPAddress.Any;
    public IppEngineOptions Engine { get; set; } = new();
    /// <summary>Mặc định <see cref="IpAllowList.IsAllowed"/> (chỉ mạng nội bộ); test ghi đè để thử 403.</summary>
    public Func<IPAddress, bool>? IsClientAllowed { get; set; }

    public const int MaxHeadBytes = 16 * 1024;
    /// <summary>Phần đầu IPP (thuộc tính) tối đa — tài liệu nằm sau đó.</summary>
    public const int MaxIppHeadBytes = 1024 * 1024;

    public TimeSpan HeaderTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan KeepAliveTimeout { get; set; } = TimeSpan.FromSeconds(30);
    /// <summary>Tối đa giữa hai lần nhận dữ liệu của thân (Wi-Fi yếu).</summary>
    public TimeSpan BodyIdleTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan UploadTotalTimeout { get; set; } = TimeSpan.FromMinutes(10);
    public int MaxConnections { get; set; } = 32;
    public int MaxConcurrentUploads { get; set; } = 3;
    public int MaxRequestsPerConnection { get; set; } = 100;
    /// <summary>Thân HTTP tối đa = tài liệu tối đa + phần thuộc tính IPP.</summary>
    public long MaxBodyBytes => Engine.MaxDocumentBytes + MaxIppHeadBytes;
    public string ServerName { get; set; } = "PrinterTool";
}

/// <summary>
/// Máy chủ IPP (D31): TcpListener + HTTP/1.1 tự viết (không HttpListener/Kestrel, giống InfoHttp/WebPrintServer).
/// POST application/ipp (Content-Length hoặc chunked, Expect: 100-continue, keep-alive), GET / → trang trạng thái.
/// Chỉ nhận máy khách trong mạng nội bộ.
/// </summary>
public sealed class IppServer : IAsyncDisposable
{
    private readonly IppServerOptions _o;
    private readonly IppEngine _engine;
    private readonly SemaphoreSlim _uploadGate;
    private readonly SemaphoreSlim _connGate;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private readonly HashSet<Task> _conns = new();
    private readonly Dictionary<string, DateTime> _deniedLogged = new();
    private readonly Func<IPAddress, bool> _allowed;
    private TcpListener? _tcp;
    private Task _loop = Task.CompletedTask;

    public IppServer(IppServerOptions options)
    {
        _o = options;
        _engine = new IppEngine(_o.Engine);
        _uploadGate = new SemaphoreSlim(_o.MaxConcurrentUploads, _o.MaxConcurrentUploads);
        _connGate = new SemaphoreSlim(_o.MaxConnections, _o.MaxConnections);
        _allowed = _o.IsClientAllowed ?? IpAllowList.IsAllowed;
    }

    public IppEngine Engine => _engine;
    public int BoundPort => _tcp is null ? 0 : ((IPEndPoint)_tcp.LocalEndpoint).Port;

    public void Start()
    {
        _tcp = new TcpListener(_o.Bind, _o.Port);
        _tcp.Start();
        Logger.Instance.Info($"AirPrint: IPP đang nghe TCP {BoundPort}.");
        _loop = Task.Run(AcceptLoopAsync);
    }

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
                Logger.Instance.Warn($"AirPrint accept lỗi: {ex.Message}");
                try { await Task.Delay(200, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }
            if (!_connGate.Wait(0)) { c.Dispose(); continue; } // quá nhiều kết nối: bỏ
            Task? t = null;
            t = Task.Run(async () =>
            {
                try { await HandleConnectionAsync(c, ct).ConfigureAwait(false); }
                finally { _connGate.Release(); lock (_gate) _conns.Remove(t!); }
            });
            lock (_gate) { if (!t.IsCompleted) _conns.Add(t); }
        }
    }

    // ------------------------------------------------------------------ một kết nối

    private async Task HandleConnectionAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            IPAddress remote = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
            IPAddress? local = (client.Client.LocalEndPoint as IPEndPoint)?.Address;
            client.NoDelay = true;
            var net = client.GetStream();
            try
            {
                if (!_allowed(remote))
                {
                    LogDenied(remote);
                    await WriteSimpleAsync(net, 403, "Forbidden", "text/plain; charset=utf-8", "Chi cho phep may trong mang noi bo.", false, ct).ConfigureAwait(false);
                    await LingerAsync(client, net).ConfigureAwait(false);
                    return;
                }
                var conn = new HttpConnection(net, _o.BodyIdleTimeout);
                string clientIp = IpAllowList.Normalize(remote);
                for (int n = 0; n < _o.MaxRequestsPerConnection && !ct.IsCancellationRequested; n++)
                {
                    bool keep = await HandleRequestAsync(conn, net, clientIp, local, first: n == 0, ct).ConfigureAwait(false);
                    if (!keep) break;
                }
            }
            catch (OperationCanceledException) { }
            catch (TimeoutException) { /* máy khách im lặng: đóng */ }
            catch (HttpProtocolException ex)
            {
                if (ex.Status != 0)
                {
                    try { await WriteSimpleAsync(net, ex.Status, Reason(ex.Status), "text/plain; charset=utf-8", ex.Message, false, ct).ConfigureAwait(false); } catch (IOException) { }
                    await LingerAsync(client, net).ConfigureAwait(false);
                }
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                Logger.Instance.Error("AirPrint: lỗi không mong đợi khi xử lý kết nối", ex);
            }
        }
    }

    private void LogDenied(IPAddress remote)
    {
        string key = IpAllowList.Normalize(remote);
        lock (_gate)
        {
            if (_deniedLogged.TryGetValue(key, out var t) && DateTime.UtcNow - t < TimeSpan.FromMinutes(1)) return;
            if (_deniedLogged.Count > 1000) _deniedLogged.Clear();
            _deniedLogged[key] = DateTime.UtcNow;
        }
        Logger.Instance.Warn($"AirPrint: từ chối kết nối từ {key} (không thuộc mạng nội bộ).");
    }

    /// <summary>Xử lý MỘT yêu cầu; trả true nếu có thể đọc yêu cầu tiếp trên cùng kết nối.</summary>
    private async Task<bool> HandleRequestAsync(HttpConnection conn, NetworkStream net, string clientIp, IPAddress? local, bool first, CancellationToken ct)
    {
        string? headText = await conn.ReadHeadAsync(IppServerOptions.MaxHeadBytes, first ? _o.HeaderTimeout : _o.KeepAliveTimeout, _o.HeaderTimeout, ct).ConfigureAwait(false);
        if (headText is null) return false;
        var head = HttpHead.Parse(headText);
        bool keep = head.KeepAlive;
        string host = head.Get("Host") ?? "";

        switch (head.Method)
        {
            case "OPTIONS":
                await WriteResponseAsync(net, 200, "OK", null, Array.Empty<byte>(), keep, ct, extra: "Allow: GET, HEAD, POST, OPTIONS\r\n").ConfigureAwait(false);
                return keep;

            case "GET":
            case "HEAD":
            {
                // Có thể kèm thân (hiếm): bỏ qua theo Content-Length để giữ đồng bộ kết nối.
                long? cl = head.ContentLength();
                if (head.IsChunked() || (cl ?? 0) > 0) keep = false;
                string path = HttpEngineLike(head.Path);
                if (path == "/" || path.StartsWith(IppConstants.PathPrefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                {
                    byte[] page = Encoding.UTF8.GetBytes(StatusPage(PageHost(host, local)));
                    await WriteResponseAsync(net, 200, "OK", "text/html; charset=utf-8", head.Method == "HEAD" ? Array.Empty<byte>() : page, keep, ct,
                        contentLengthOverride: page.Length).ConfigureAwait(false);
                }
                else
                {
                    byte[] nf = Encoding.UTF8.GetBytes("Khong tim thay.");
                    await WriteResponseAsync(net, 404, "Not Found", "text/plain; charset=utf-8", head.Method == "HEAD" ? Array.Empty<byte>() : nf, keep, ct,
                        contentLengthOverride: nf.Length).ConfigureAwait(false);
                }
                return keep;
            }

            case "POST":
                return await HandlePostAsync(conn, net, head, clientIp, local, host, ct).ConfigureAwait(false);

            default:
                await WriteSimpleAsync(net, 405, "Method Not Allowed", "text/plain; charset=utf-8", "Method Not Allowed", false, ct, "Allow: GET, HEAD, POST, OPTIONS\r\n").ConfigureAwait(false);
                return false;
        }
    }

    private static string HttpEngineLike(string p) => IppEngine.NormalizePath(p);

    private async Task<bool> HandlePostAsync(HttpConnection conn, NetworkStream net, HttpHead head, string clientIp, IPAddress? local, string host, CancellationToken ct)
    {
        string ctype = (head.Get("Content-Type") ?? "").Split(';')[0].Trim();
        bool chunked = head.IsChunked();
        long? cl = chunked ? null : head.ContentLength();
        bool keep = head.KeepAlive;

        if (!ctype.Equals("application/ipp", StringComparison.OrdinalIgnoreCase))
        {
            await WriteSimpleAsync(net, 415, "Unsupported Media Type", "text/plain; charset=utf-8", "Content-Type phai la application/ipp", false, ct).ConfigureAwait(false);
            return false;
        }
        if (!chunked && cl is null)
        {
            await WriteSimpleAsync(net, 411, "Length Required", "text/plain; charset=utf-8", "Can Content-Length hoac chunked", false, ct).ConfigureAwait(false);
            return false;
        }
        if (cl is not null && cl > _o.MaxBodyBytes)
        {
            await WriteSimpleAsync(net, 413, "Payload Too Large", "text/plain; charset=utf-8", "Tai lieu qua lon (toi da 100 MB)", false, ct).ConfigureAwait(false);
            return false;
        }
        if (!await _uploadGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            await WriteSimpleAsync(net, 503, "Service Unavailable", "text/plain; charset=utf-8", "May in dang ban, thu lai sau", false, ct, "Retry-After: 5\r\n").ConfigureAwait(false);
            return false;
        }
        try
        {
            string? expect = head.Get("Expect");
            if (expect is not null)
            {
                if (!expect.Trim().Equals("100-continue", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteSimpleAsync(net, 417, "Expectation Failed", "text/plain; charset=utf-8", "Expectation Failed", false, ct).ConfigureAwait(false);
                    return false;
                }
                await net.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"), ct).ConfigureAwait(false);
                await net.FlushAsync(ct).ConfigureAwait(false);
            }

            using var total = CancellationTokenSource.CreateLinkedTokenSource(ct);
            total.CancelAfter(_o.UploadTotalTimeout);
            var body = new HttpBodyStream(conn, cl, chunked, _o.MaxBodyBytes);

            // 1) đọc phần thuộc tính IPP
            var (req, leftover, decodeError) = await ReadIppHeadAsync(body, total.Token).ConfigureAwait(false);
            IppMessage resp;
            if (req is null)
            {
                Logger.Instance.Warn($"AirPrint: yêu cầu IPP sai từ {clientIp}: {decodeError}");
                resp = new IppMessage { Major = 2, Minor = 0, Code = (ushort)IppStatus.ClientErrorBadRequest, RequestId = 1 };
                var g = resp.AddGroup(IppTag.OperationAttributes);
                g.Add(IppAttr.Charset("attributes-charset", "utf-8"));
                g.Add(IppAttr.Language("attributes-natural-language", "en"));
                g.Add(IppAttr.Text("status-message", "Malformed IPP request"));
                keep = false; // không chắc thân còn đồng bộ
            }
            else
            {
                var info = new IppRequestInfo(clientIp, host, local, head.Path);
                Stream docStream = new PrefixedStream(leftover, body);
                try { resp = await _engine.HandleAsync(req, docStream, info, total.Token).ConfigureAwait(false); }
                catch (HttpProtocolException) { throw; }
                catch (OperationCanceledException) { throw; }
                catch (IOException) { throw; }
                catch (Exception ex)
                {
                    Logger.Instance.Error($"AirPrint: lỗi nội bộ khi xử lý thao tác 0x{req.Code:X4} từ {clientIp}", ex);
                    resp = new IppMessage { Major = 2, Minor = 0, Code = (ushort)IppStatus.ServerErrorInternalError, RequestId = req.RequestId };
                    var g = resp.AddGroup(IppTag.OperationAttributes);
                    g.Add(IppAttr.Charset("attributes-charset", "utf-8"));
                    g.Add(IppAttr.Language("attributes-natural-language", "en"));
                    g.Add(IppAttr.Text("status-message", "Internal error"));
                }
            }

            // 2) đọc nốt thân (khi engine từ chối sớm) để kết nối còn dùng được / máy khách không bị RST
            if (!body.Completed)
            {
                try { await body.DrainAsync(total.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException) { keep = false; }
            }

            byte[] payload = IppCodec.Encode(resp);
            await WriteResponseAsync(net, 200, "OK", "application/ipp", payload, keep, ct, extra: "Cache-Control: no-cache\r\n").ConfigureAwait(false);
            return keep;
        }
        finally { _uploadGate.Release(); }
    }

    /// <summary>Đọc dần thân HTTP cho tới khi giải mã xong phần thuộc tính IPP; trả phần dữ liệu tài liệu đã đọc thừa.</summary>
    private static async Task<(IppMessage? Msg, byte[] Leftover, string? Error)> ReadIppHeadAsync(HttpBodyStream body, CancellationToken ct)
    {
        byte[] buf = new byte[8192];
        int len = 0;
        while (true)
        {
            if (len == buf.Length)
            {
                if (buf.Length >= IppServerOptions.MaxIppHeadBytes) return (null, Array.Empty<byte>(), "Phần thuộc tính IPP quá lớn.");
                Array.Resize(ref buf, Math.Min(buf.Length * 2, IppServerOptions.MaxIppHeadBytes));
            }
            int n = await body.ReadAsync(buf.AsMemory(len), ct).ConfigureAwait(false);
            if (n == 0)
            {
                var last = IppCodec.Decode(buf, len);
                return last.Status == IppDecodeStatus.Ok ? Done(buf, len, last) : (null, Array.Empty<byte>(), last.Error ?? "Thân IPP bị cắt cụt.");
            }
            len += n;
            var r = IppCodec.Decode(buf, len);
            if (r.Status == IppDecodeStatus.Ok) return Done(buf, len, r);
            if (r.Status == IppDecodeStatus.Malformed) return (null, Array.Empty<byte>(), r.Error);
        }
    }

    private static (IppMessage?, byte[], string?) Done(byte[] buf, int len, IppDecodeResult r)
    {
        byte[] left = new byte[len - r.Consumed];
        Buffer.BlockCopy(buf, r.Consumed, left, 0, left.Length);
        return (r.Message, left, null);
    }

    // ------------------------------------------------------------------ HTTP ra

    private static string Reason(int code) => code switch
    {
        200 => "OK", 400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed", 411 => "Length Required",
        413 => "Payload Too Large", 415 => "Unsupported Media Type", 417 => "Expectation Failed", 431 => "Request Header Fields Too Large",
        501 => "Not Implemented", 503 => "Service Unavailable", 505 => "HTTP Version Not Supported", _ => "Error",
    };

    private async Task WriteSimpleAsync(Stream net, int status, string reason, string contentType, string text, bool keep, CancellationToken ct, string extra = "")
    {
        byte[] body = Encoding.UTF8.GetBytes(text);
        await WriteResponseAsync(net, status, reason, contentType, body, keep, ct, extra).ConfigureAwait(false);
    }

    private async Task WriteResponseAsync(Stream net, int status, string reason, string? contentType, byte[] body, bool keep, CancellationToken ct,
        string extra = "", int? contentLengthOverride = null)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
        sb.Append("Server: ").Append(_o.ServerName).Append("\r\n");
        sb.Append("Date: ").Append(DateTime.UtcNow.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append("\r\n");
        if (contentType is not null) sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(contentLengthOverride ?? body.Length).Append("\r\n");
        sb.Append(extra);
        sb.Append("Connection: ").Append(keep ? "keep-alive" : "close").Append("\r\n\r\n");
        await net.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct).ConfigureAwait(false);
        if (body.Length > 0) await net.WriteAsync(body, ct).ConfigureAwait(false);
        await net.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Đóng gọn sau khi từ chối: tránh RST làm máy khách mất phản hồi khi yêu cầu chưa đọc hết.</summary>
    private static async Task LingerAsync(TcpClient client, NetworkStream stream)
    {
        try
        {
            client.Client.Shutdown(SocketShutdown.Send);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var buf = new byte[4096];
            long total = 0;
            while (total < 1024 * 1024)
            {
                int n = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                if (n <= 0) break;
                total += n;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    // ------------------------------------------------------------------ trang trạng thái

    /// <summary>
    /// Địa chỉ hiển thị trên trang trạng thái: Host header; nếu là loopback/localhost hoặc trống thì dùng địa chỉ cục bộ của kết nối
    /// (nếu cũng là loopback thì dùng IP LAN của máy) — để người dùng chép đúng "ipp://&lt;IP LAN&gt;:631/...".
    /// </summary>
    internal string PageHost(string host, IPAddress? local)
    {
        string h = (host ?? "").Trim();
        string bare = h.StartsWith('[') ? h : (h.Contains(':') ? h[..h.LastIndexOf(':')] : h);
        bool loop = h.Length == 0 || bare.Equals("localhost", StringComparison.OrdinalIgnoreCase) || bare.StartsWith("127.", StringComparison.Ordinal) || bare == "[::1]";
        if (!loop) return h;
        IPAddress? ip = local;
        if (ip is not null && ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip is null || IPAddress.IsLoopback(ip) || IPAddress.Any.Equals(ip) || IPAddress.IPv6Any.Equals(ip))
        {
            try { ip = DnsSd.PickAdvertiseAddress(PrinterTool.Core.Server.NetworkInfo.GetLanAddresses().Select(a => a.Address)); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { ip = null; }
        }
        if (ip is null) return h;
        int port = _o.Engine.AdvertisedPort > 0 ? _o.Engine.AdvertisedPort : BoundPort;
        return (ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString()) + ":" + port;
    }

    private string StatusPage(string host)
    {
        var profiles = _o.Engine.GetProfiles();
        string h = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(host) ? "" : host);
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"vi\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.Append("<title>PrinterTool - In bằng nút In của điện thoại</title>");
        sb.Append("<style>body{font-family:Segoe UI,Arial,sans-serif;max-width:640px;margin:2em auto;padding:0 1em;color:#222}code{background:#eee;padding:2px 5px;border-radius:3px}</style></head><body>");
        sb.Append("<h2>PrinterTool - AirPrint / Mopria</h2>");
        sb.Append("<p>Máy chủ in này đang bật. Trên iPhone: <b>Chia sẻ &gt; In</b>; trên Android: bật <i>Dịch vụ in mặc định</i> rồi chọn <b>In</b>.</p>");
        if (profiles.Count == 0)
            sb.Append("<p><b>Chưa có máy in nào đang chia sẻ.</b> Hãy bật chia sẻ máy in trong PrinterTool trên máy chủ.</p>");
        else
        {
            sb.Append("<p>Máy in có thể dùng:</p><ul>");
            foreach (var p in profiles)
                sb.Append("<li>").Append(WebUtility.HtmlEncode(p.DisplayName)).Append("<br><code>ipp://").Append(h).Append(WebUtility.HtmlEncode(p.Path)).Append("</code></li>");
            sb.Append("</ul>");
        }
        sb.Append("<p style=\"color:#a60\">Lưu ý: không có mật khẩu/PIN - mọi thiết bị trong cùng mạng đều in được.</p>");
        sb.Append("</body></html>");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ dừng

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _tcp?.Stop(); } catch (SocketException) { }
        try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        Task[] conns;
        lock (_gate) conns = _conns.ToArray();
        try { await Task.WhenAny(Task.WhenAll(conns), Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false); } catch { }
        await _engine.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
