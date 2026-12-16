using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Server;

public enum InfoRoute { None, Printers, Driver }

/// <summary>Kết quả parse đầu request: StatusCode 0 = hợp lệ.</summary>
public sealed record HttpParseResult(int StatusCode, string? Error, InfoRoute Route, string? PrinterName, string? Arch)
{
    public bool Ok => StatusCode == 0;
    public static HttpParseResult Fail(int code, string error) => new(code, error, InfoRoute.None, null, null);
}

/// <summary>
/// Parser HTTP/1.0-1.1 tối giản, nghiêm ngặt: chỉ GET /printers và GET /driver/&lt;urlencoded name&gt;?arch=x64|x86.
/// Pure — không I/O, test được.
/// </summary>
public static class HttpRequestParser
{
    public const int MaxRequestBytes = 8 * 1024;
    public const string DriverPrefix = "/driver/";
    public static readonly string[] AllowedArch = { "x64", "x86" };

    /// <summary>Phân tích toàn bộ phần đầu request (đến hết dòng trống). Chỉ đọc dòng yêu cầu; header bị bỏ qua nhưng phải hợp lệ về mặt ký tự.</summary>
    public static HttpParseResult Parse(string head)
    {
        if (head.Length > MaxRequestBytes) return HttpParseResult.Fail(431, "Request quá lớn.");
        int eol = head.IndexOf("\r\n", StringComparison.Ordinal);
        string line = eol < 0 ? head : head[..eol];
        if (line.Length == 0) return HttpParseResult.Fail(400, "Dòng yêu cầu rỗng.");
        foreach (char c in head)
            if (c == '\0' || (c < 0x20 && c is not ('\r' or '\n' or '\t')) || c == 0x7F)
                return HttpParseResult.Fail(400, "Ký tự điều khiển không hợp lệ.");

        string[] parts = line.Split(' ');
        if (parts.Length != 3 || parts.Any(p => p.Length == 0)) return HttpParseResult.Fail(400, "Dòng yêu cầu sai định dạng.");
        string method = parts[0], target = parts[1], version = parts[2];

        if (version is not ("HTTP/1.0" or "HTTP/1.1")) return HttpParseResult.Fail(505, "Phiên bản HTTP không được hỗ trợ.");
        if (method != "GET") return HttpParseResult.Fail(405, "Chỉ hỗ trợ GET.");
        if (target.Length > 2048 || !target.StartsWith('/') || target.StartsWith("//", StringComparison.Ordinal))
            return HttpParseResult.Fail(400, "Đường dẫn không hợp lệ.");
        if (target.Contains('\\') || target.Contains('#'))
            return HttpParseResult.Fail(400, "Đường dẫn không hợp lệ.");

        string path = target, query = "";
        int q = target.IndexOf('?');
        if (q >= 0) { path = target[..q]; query = target[(q + 1)..]; }

        if (path == "/printers")
            return query.Length == 0 ? new HttpParseResult(0, null, InfoRoute.Printers, null, null)
                                     : HttpParseResult.Fail(400, "/printers không nhận tham số.");

        if (path.StartsWith(DriverPrefix, StringComparison.Ordinal))
        {
            string encoded = path[DriverPrefix.Length..];
            if (encoded.Length == 0) return HttpParseResult.Fail(400, "Thiếu tên máy in.");
            string? name = TryDecode(encoded);
            if (name is null) return HttpParseResult.Fail(400, "Tên máy in mã hoá sai.");
            if (!IsSafePrinterName(name)) return HttpParseResult.Fail(400, "Tên máy in không hợp lệ.");

            string arch = "x64";
            if (query.Length > 0)
            {
                // Chỉ chấp nhận đúng một tham số arch=...
                var kv = query.Split('&');
                if (kv.Length != 1 || !kv[0].StartsWith("arch=", StringComparison.Ordinal))
                    return HttpParseResult.Fail(400, "Chỉ nhận tham số arch.");
                arch = kv[0]["arch=".Length..];
            }
            if (!AllowedArch.Contains(arch)) return HttpParseResult.Fail(400, "arch phải là x64 hoặc x86.");
            return new HttpParseResult(0, null, InfoRoute.Driver, name, arch);
        }
        return HttpParseResult.Fail(404, "Không tìm thấy.");
    }

    private static string? TryDecode(string s)
    {
        try
        {
            // Uri.UnescapeDataString không ném với %xx sai (giữ nguyên), nên tự kiểm tra '%' hợp lệ trước.
            for (int i = 0; i < s.Length; i++)
                if (s[i] == '%' && (i + 2 >= s.Length || !Uri.IsHexDigit(s[i + 1]) || !Uri.IsHexDigit(s[i + 2]))) return null;
            return Uri.UnescapeDataString(s);
        }
        catch (UriFormatException) { return null; }
    }

    /// <summary>Tên máy in sau giải mã: không rỗng, ≤ 260, không ký tự điều khiển, không / \\, không phải "." hoặc "..".</summary>
    public static bool IsSafePrinterName(string name)
    {
        if (name.Length is 0 or > 260) return false;
        if (name is "." or "..") return false;
        if (name.Trim().Length == 0) return false;
        foreach (char c in name)
            if (c < 0x20 || c == 0x7F || c is '/' or '\\' or '\0') return false;
        return true;
    }
}

public sealed record SharedPrinterInfo(string PrinterName, string DriverName, int Port, bool IsReceipt);

/// <summary>Nguồn dữ liệu cho cổng thông tin — tách ra để test dùng bản giả.</summary>
public interface IInfoProvider
{
    Task<IReadOnlyList<SharedPrinterInfo>> GetPrintersAsync(CancellationToken ct);
    /// <summary>Đường dẫn file zip gói driver (server tự xoá sau khi gửi nếu deleteAfter=true); null nếu không có.</summary>
    Task<(string Path, bool DeleteAfter)?> GetDriverZipAsync(string printerName, string arch, CancellationToken ct);
}

/// <summary>Cổng thông tin HTTP (TcpListener + parser tự viết, không dùng HttpListener vì cần URL ACL). Chỉ GET, chỉ đọc.</summary>
public sealed class InfoHttpServer : IAsyncDisposable
{
    public TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(10);

    private readonly IInfoProvider _provider;
    private readonly IPAddress _bind;
    private readonly int _port;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _exportGate;
    private readonly object _gate = new();
    private readonly HashSet<Task> _conns = new();
    private TcpListener? _tcp;
    private Task _loop = Task.CompletedTask;

    public InfoHttpServer(IInfoProvider provider, int port = ServerConstants.InfoPort, IPAddress? bind = null)
    {
        _provider = provider;
        _port = port;
        _bind = bind ?? IPAddress.Any;
        _exportGate = new SemaphoreSlim(2, 2);
    }

    public int BoundPort => _tcp is null ? 0 : ((IPEndPoint)_tcp.LocalEndpoint).Port;

    public void Start()
    {
        _tcp = new TcpListener(_bind, _port);
        _tcp.Start();
        Logger.Instance.Info($"Cổng thông tin HTTP đang nghe TCP {BoundPort}.");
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
                Logger.Instance.Warn($"HTTP accept lỗi: {ex.Message}");
                try { await Task.Delay(200, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }
            Task? t = null;
            t = Task.Run(async () =>
            {
                try { await HandleAsync(c, ct).ConfigureAwait(false); }
                finally { lock (_gate) _conns.Remove(t!); }
            });
            lock (_gate) { if (!t.IsCompleted) _conns.Add(t); }
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken serverCt)
    {
        using var _ = client;
        string remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
        try
        {
            using var stream = client.GetStream();
            string? head;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt))
            {
                readCts.CancelAfter(ReadTimeout);
                try { head = await ReadHeadAsync(stream, readCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!serverCt.IsCancellationRequested)
                {
                    Logger.Instance.Warn($"HTTP {remote}: quá {ReadTimeout.TotalSeconds:0.#}s chưa gửi đủ request.");
                    await TryWriteAsync(stream, 408, "Request Timeout", "Request Timeout", serverCt).ConfigureAwait(false);
                    return;
                }
            }
            if (head is null)
            {
                await TryWriteAsync(stream, 431, "Request Header Fields Too Large", "Request quá lớn.", serverCt).ConfigureAwait(false);
                await DrainAsync(client, stream, serverCt).ConfigureAwait(false);
                return;
            }

            var req = HttpRequestParser.Parse(head);
            if (!req.Ok)
            {
                Logger.Instance.Warn($"HTTP {remote}: từ chối ({req.StatusCode}) {req.Error}");
                await TryWriteAsync(stream, req.StatusCode, ReasonPhrase(req.StatusCode), req.Error ?? "", serverCt, req.StatusCode == 405 ? "Allow: GET\r\n" : "").ConfigureAwait(false);
                return;
            }

            if (req.Route == InfoRoute.Printers)
            {
                var list = await _provider.GetPrintersAsync(serverCt).ConfigureAwait(false);
                string json = JsonSerializer.Serialize(list, JsonOpts);
                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), serverCt).ConfigureAwait(false);
                Logger.Instance.Info($"HTTP {remote}: GET /printers -> {list.Count} máy in.");
                return;
            }

            // /driver
            Logger.Instance.Info($"HTTP {remote}: GET /driver/{req.PrinterName}?arch={req.Arch}");
            await _exportGate.WaitAsync(serverCt).ConfigureAwait(false);
            (string Path, bool DeleteAfter)? zip;
            try { zip = await _provider.GetDriverZipAsync(req.PrinterName!, req.Arch!, serverCt).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Logger.Instance.Error($"HTTP {remote}: xuất driver '{req.PrinterName}' lỗi", ex);
                await TryWriteAsync(stream, 500, "Internal Server Error", "Không xuất được driver.", serverCt).ConfigureAwait(false);
                return;
            }
            finally { _exportGate.Release(); }

            if (zip is null)
            {
                await TryWriteAsync(stream, 404, "Not Found", "Không có driver cho máy in/kiến trúc này.", serverCt).ConfigureAwait(false);
                return;
            }
            try
            {
                await using var fs = new FileStream(zip.Value.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                string h = $"HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nContent-Length: {fs.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(h), serverCt).ConfigureAwait(false);
                await fs.CopyToAsync(stream, 81920, serverCt).ConfigureAwait(false);
                Logger.Instance.Info($"HTTP {remote}: đã gửi gói driver {fs.Length / 1024} KB.");
            }
            finally
            {
                if (zip.Value.DeleteAfter)
                    try { File.Delete(zip.Value.Path); } catch (IOException ex) { Logger.Instance.Warn($"Không xoá được zip tạm: {ex.Message}"); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            Logger.Instance.Warn($"HTTP {remote}: kết nối lỗi: {ex.Message}");
        }
        catch (Exception ex)
        {
            Logger.Instance.Error($"HTTP {remote}: lỗi không mong đợi", ex);
        }
    }

    /// <summary>
    /// Sau khi từ chối request quá lớn: đóng chiều gửi và đọc bỏ phần còn lại (tối đa 1 s) để TCP không gửi RST
    /// làm client mất phản hồi lỗi.
    /// </summary>
    private static async Task DrainAsync(TcpClient client, Stream stream, CancellationToken ct)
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

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Đọc tới hết "\r\n\r\n"; null nếu vượt 8 KB. Ném OperationCanceled khi hết giờ.</summary>
    public static async Task<string?> ReadHeadAsync(Stream stream, CancellationToken ct)
    {
        var buf = new byte[HttpRequestParser.MaxRequestBytes + 1];
        int len = 0;
        while (true)
        {
            int n = await stream.ReadAsync(buf.AsMemory(len, buf.Length - len), ct).ConfigureAwait(false);
            if (n == 0) return Encoding.Latin1.GetString(buf, 0, len); // client đóng sớm: parser sẽ quyết định
            len += n;
            if (len > HttpRequestParser.MaxRequestBytes) return null;
            if (IndexOfHeaderEnd(buf, len) >= 0) return Encoding.Latin1.GetString(buf, 0, len);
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
        400 => "Bad Request", 404 => "Not Found", 405 => "Method Not Allowed", 408 => "Request Timeout",
        431 => "Request Header Fields Too Large", 505 => "HTTP Version Not Supported", _ => "Error",
    };

    private static Task TryWriteAsync(Stream s, int code, string reason, string body, CancellationToken ct, string extraHeaders = "") =>
        WriteResponseAsync(s, code, reason, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(body), ct, extraHeaders);

    private static async Task WriteResponseAsync(Stream s, int code, string reason, string contentType, byte[] body, CancellationToken ct, string extraHeaders = "")
    {
        try
        {
            string h = $"HTTP/1.1 {code} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\n{extraHeaders}Connection: close\r\n\r\n";
            await s.WriteAsync(Encoding.ASCII.GetBytes(h), ct).ConfigureAwait(false);
            await s.WriteAsync(body, ct).ConfigureAwait(false);
            await s.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            Logger.Instance.Warn($"Không ghi được phản hồi HTTP: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _tcp?.Stop(); } catch (SocketException) { }
        await _loop.ConfigureAwait(false);
        Task[] c;
        lock (_gate) c = _conns.ToArray();
        await Task.WhenAll(c).ConfigureAwait(false);
        _cts.Dispose();
        _exportGate.Dispose();
    }
}
