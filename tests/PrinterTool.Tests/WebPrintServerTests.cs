using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PrinterTool.Core.Server;
using PrinterTool.Core.WebPrint;

namespace PrinterTool.Tests;

public sealed class FakeProcessor : IWebPrintProcessor
{
    public readonly List<WebPrintJob> Jobs = new();
    public readonly List<byte[]> Contents = new();
    public Func<WebPrintJob, Task<WebPrintResult>>? Handler;
    public int Concurrent, MaxConcurrent;

    public async Task<WebPrintResult> PrintAsync(WebPrintJob job, CancellationToken ct)
    {
        int c = Interlocked.Increment(ref Concurrent);
        int m;
        while (c > (m = Volatile.Read(ref MaxConcurrent))) Interlocked.CompareExchange(ref MaxConcurrent, c, m);
        try
        {
            lock (Jobs) { Jobs.Add(job); Contents.Add(File.ReadAllBytes(job.TempPath)); }
            if (Handler is not null) return await Handler(job);
            await Task.Delay(30, ct);
            return WebPrintResult.Success(1, job.Copies);
        }
        finally { Interlocked.Decrement(ref Concurrent); }
    }
}

public sealed class WebPrintServerFixture : IAsyncDisposable
{
    public readonly FakeProcessor Processor = new();
    public readonly WebPrintConfig Config = new() { Enabled = true, Pin = "246810" };
    public readonly List<ServerEntry> Printers = new()
    {
        new() { PrinterName = "HP LaserJet M15w", Port = 9100, Enabled = true },
        new() { PrinterName = "Brother DCP", Port = 9101, Enabled = true },
        new() { PrinterName = "Tắt rồi", Port = 9102, Enabled = false },
    };
    public readonly string TempDir = Path.Combine(Path.GetTempPath(), "ptwps-" + Guid.NewGuid().ToString("N"));
    public WebPrintServer Server { get; }
    public int Port => Server.BoundPort;

    public WebPrintServerFixture(Action<WebPrintServerOptions>? tweak = null)
    {
        TestSupport.Init();
        var o = new WebPrintServerOptions
        {
            Port = 0, Bind = IPAddress.Loopback, Processor = Processor, TempDirectory = TempDir,
            GetConfig = () => Config, GetPrinters = () => Printers,
            HeaderTimeout = TimeSpan.FromSeconds(3), BodyIdleTimeout = TimeSpan.FromSeconds(3),
        };
        tweak?.Invoke(o);
        Server = new WebPrintServer(o);
        Server.Start();
    }

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        try { Directory.Delete(TempDir, true); } catch (IOException) { }
    }

    // ---------------------------------------------------------------- HTTP thô

    public sealed record Resp(int Status, Dictionary<string, string> Headers, string Body, byte[] BodyBytes)
    {
        public JsonElement Json => JsonDocument.Parse(Body).RootElement;
    }

    public static Resp ParseResponse(byte[] all)
    {
        int idx = -1;
        for (int i = 0; i + 3 < all.Length; i++)
            if (all[i] == '\r' && all[i + 1] == '\n' && all[i + 2] == '\r' && all[i + 3] == '\n') { idx = i; break; }
        Assert.True(idx > 0, "Không có header phản hồi: " + Encoding.UTF8.GetString(all));
        string[] lines = Encoding.Latin1.GetString(all, 0, idx).Split("\r\n");
        int status = int.Parse(lines[0].Split(' ')[1]);
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string l in lines.Skip(1)) { int c = l.IndexOf(':'); h[l[..c]] = l[(c + 1)..].Trim(); }
        var body = all[(idx + 4)..];
        return new Resp(status, h, Encoding.UTF8.GetString(body), body);
    }

    public async Task<Resp> SendAsync(string head, byte[]? body = null, int readTimeoutMs = 10000)
    {
        using var c = new TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, Port);
        var s = c.GetStream();
        await s.WriteAsync(Encoding.Latin1.GetBytes(head));
        if (body is not null) await s.WriteAsync(body);
        using var cts = new CancellationTokenSource(readTimeoutMs);
        var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await s.ReadAsync(buf, cts.Token)) > 0) ms.Write(buf, 0, n);
        return ParseResponse(ms.ToArray());
    }

    public Task<Resp> GetAsync(string path, string? cookie = null) =>
        SendAsync($"GET {path} HTTP/1.1\r\nHost: x\r\n{(cookie is null ? "" : "Cookie: pt_session=" + cookie + "\r\n")}\r\n");

    public Task<Resp> LoginAsync(string pin) =>
        SendAsync($"POST /login HTTP/1.1\r\nHost: x\r\nContent-Length: {("pin=" + pin).Length}\r\n\r\n", Encoding.ASCII.GetBytes("pin=" + pin));

    public async Task<string> LoginTokenAsync()
    {
        var r = await LoginAsync(Config.Pin);
        Assert.Equal(200, r.Status);
        string sc = r.Headers["Set-Cookie"];
        return sc.Split(';')[0].Split('=')[1];
    }

    public static byte[] JpegBytes(int size = 5000)
    {
        var b = new byte[size];
        b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF; b[3] = 0xE0;
        new Random(5).NextBytes(b.AsSpan(4));
        return b;
    }

    public Task<Resp> UploadAsync(string token, byte[] body, string printer = "HP LaserJet M15w", int copies = 1, string fileName = "anh.jpg", string extraHeaders = "")
    {
        string head = $"POST /upload?printer={Uri.EscapeDataString(printer)}&copies={copies} HTTP/1.1\r\nHost: x\r\nCookie: pt_session={token}\r\n" +
                      $"Content-Length: {body.Length}\r\nX-File-Name: {Uri.EscapeDataString(fileName)}\r\n{extraHeaders}\r\n";
        return SendAsync(head, body);
    }
}

public class WebPrintServerTests
{
    [Fact]
    public async Task Index_ServesSelfContainedVietnamesePage()
    {
        await using var f = new WebPrintServerFixture();
        var r = await f.GetAsync("/");
        Assert.Equal(200, r.Status);
        Assert.StartsWith("text/html", r.Headers["Content-Type"]);
        Assert.Contains("utf-8", r.Headers["Content-Type"]);
        Assert.Equal("no-store", r.Headers["Cache-Control"]);
        Assert.Equal("nosniff", r.Headers["X-Content-Type-Options"]);
        Assert.Contains("frame-ancestors 'none'", r.Headers["Content-Security-Policy"]);
        Assert.Equal(r.BodyBytes.Length.ToString(), r.Headers["Content-Length"]);
        Assert.Contains("In từ điện thoại", r.Body);
        Assert.Contains("inputmode=\"numeric\"", r.Body);
        Assert.Contains("accept=\"image/*,application/pdf\"", r.Body);
        Assert.Contains("multiple", r.Body);
        Assert.Contains("In ngay", r.Body);
        Assert.Contains("X-File-Name", r.Body);
        Assert.Contains("/upload?printer=", r.Body);
        Assert.Contains("viewport", r.Body);
        Assert.DoesNotContain("http://", r.Body);   // không CDN / tài nguyên ngoài
        Assert.DoesNotContain("https://", r.Body);
        Assert.DoesNotContain("<script src", r.Body);
        Assert.DoesNotContain("<link ", r.Body);
    }

    [Fact]
    public void Page_DoesNotUseInnerHtml_ForUserData() => Assert.DoesNotContain("innerHTML", WebPrintPage.Html);

    [Fact]
    public async Task Status_RequiresLogin()
    {
        await using var f = new WebPrintServerFixture();
        var r = await f.GetAsync("/status");
        Assert.Equal(401, r.Status);
        Assert.False(r.Json.GetProperty("ok").GetBoolean());
        r = await f.GetAsync("/status", "0123456789abcdef0123456789abcdef");
        Assert.Equal(401, r.Status);
    }

    [Fact]
    public async Task Login_Success_SetsHardenedCookie_AndStatusListsOnlyEnabledPrinters()
    {
        await using var f = new WebPrintServerFixture();
        var r = await f.LoginAsync("246810");
        Assert.Equal(200, r.Status);
        Assert.True(r.Json.GetProperty("ok").GetBoolean());
        string sc = r.Headers["Set-Cookie"];
        Assert.Matches("^pt_session=[0-9a-f]{32}; ", sc);
        Assert.Contains("HttpOnly", sc);
        Assert.Contains("SameSite=Strict", sc);
        Assert.Contains("Max-Age=43200", sc);
        Assert.Contains("Path=/", sc);

        string token = sc.Split(';')[0].Split('=')[1];
        var st = await f.GetAsync("/status", token);
        Assert.Equal(200, st.Status);
        var names = st.Json.GetProperty("printers").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(new[] { "HP LaserJet M15w", "Brother DCP" }, names);   // mục enabled=false không có
        Assert.Equal(20, st.Json.GetProperty("maxCopies").GetInt32());
        Assert.Equal(30, st.Json.GetProperty("maxFileMB").GetInt32());
        Assert.Equal(50, st.Json.GetProperty("maxPages").GetInt32());
    }

    [Fact]
    public async Task Login_AcceptsRawDigitsBody_AndFormEncoded()
    {
        await using var f = new WebPrintServerFixture();
        var raw = await f.SendAsync("POST /login HTTP/1.1\r\nContent-Length: 6\r\n\r\n", Encoding.ASCII.GetBytes("246810"));
        Assert.Equal(200, raw.Status);
        var form = await f.SendAsync("POST /login HTTP/1.1\r\nContent-Length: 14\r\nContent-Type: application/x-www-form-urlencoded\r\n\r\n", Encoding.ASCII.GetBytes("pin=246810&x=1"));
        Assert.Equal(200, form.Status);
    }

    [Fact]
    public async Task Login_WrongPin_401_WithRemainingAttempts_ThenLocks429AfterFive()
    {
        await using var f = new WebPrintServerFixture();
        for (int i = 1; i <= 4; i++)
        {
            var r = await f.LoginAsync("000000");
            Assert.Equal(401, r.Status);
            Assert.Contains($"Còn {5 - i} lần", r.Json.GetProperty("message").GetString());
        }
        var fifth = await f.LoginAsync("000000");
        Assert.Equal(429, fifth.Status);
        Assert.Contains("khoá", fifth.Json.GetProperty("message").GetString());
        Assert.Contains("10 phút", fifth.Json.GetProperty("message").GetString());
        Assert.True(int.Parse(fifth.Headers["Retry-After"]) >= 590);

        // Đúng PIN trong lúc bị khoá vẫn bị từ chối.
        var good = await f.LoginAsync("246810");
        Assert.Equal(429, good.Status);
        Assert.False(good.Headers.ContainsKey("Set-Cookie"));
    }

    [Fact]
    public async Task Login_Lock_ExpiresWithClock()
    {
        var now = new DateTime(2026, 12, 16, 9, 0, 0, DateTimeKind.Utc);
        await using var f = new WebPrintServerFixture(o => o.Clock = () => now);
        for (int i = 0; i < 5; i++) await f.LoginAsync("111111");
        Assert.Equal(429, (await f.LoginAsync("246810")).Status);
        now += TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1);
        Assert.Equal(200, (await f.LoginAsync("246810")).Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("2468100")]
    [InlineData("abcdef")]
    public async Task Login_MalformedPin_IsRejectedAndCounted(string pin)
    {
        await using var f = new WebPrintServerFixture();
        var r = await f.LoginAsync(pin);
        Assert.Equal(401, r.Status);
        Assert.False(r.Headers.ContainsKey("Set-Cookie"));
    }

    [Fact]
    public async Task Login_ConfigWithoutValidPin_NeverLogsIn()
    {
        await using var f = new WebPrintServerFixture();
        f.Config.Pin = "";
        Assert.Equal(401, (await f.LoginAsync("")).Status);
        f.Config.Pin = "12";
        Assert.Equal(401, (await f.LoginAsync("12")).Status);
    }

    [Fact]
    public async Task ChangingPin_InvalidatesExistingSessions()
    {
        await using var f = new WebPrintServerFixture();
        string token = await f.LoginTokenAsync();
        Assert.Equal(200, (await f.GetAsync("/status", token)).Status);
        f.Config.Pin = "135790";
        Assert.Equal(401, (await f.GetAsync("/status", token)).Status);
        Assert.Equal(401, (await f.LoginAsync("246810")).Status);
        Assert.Equal(200, (await f.LoginAsync("135790")).Status);
    }

    [Fact]
    public async Task Upload_Jpeg_PrintsOnce_WithRightJob_AndDeletesTempFile()
    {
        await using var f = new WebPrintServerFixture();
        string token = await f.LoginTokenAsync();
        var body = WebPrintServerFixture.JpegBytes(300_000);
        var r = await f.UploadAsync(token, body, printer: "Brother DCP", copies: 3, fileName: "Ảnh đẹp 1.jpg");
        Assert.Equal(200, r.Status);
        Assert.True(r.Json.GetProperty("ok").GetBoolean());
        Assert.Equal("Đã gửi máy in: 1 trang × 3 bản", r.Json.GetProperty("message").GetString());

        var job = Assert.Single(f.Processor.Jobs);
        Assert.Equal(WebFileKind.Jpeg, job.Kind);
        Assert.Equal("Brother DCP", job.Printer.PrinterName);
        Assert.Equal(9101, job.Printer.Port);
        Assert.Equal(3, job.Copies);
        Assert.Equal("Ảnh đẹp 1.jpg", job.FileName);
        Assert.Equal("127.0.0.1", job.ClientIp);
        Assert.Equal(body, f.Processor.Contents[0]);                 // nhận đủ từng byte
        Assert.True(await TestSupport.WaitUntilAsync(() => !File.Exists(job.TempPath)), "file tạm phải bị xoá");
        Assert.Empty(Directory.GetFiles(f.TempDir));
    }

    [Fact]
    public async Task Upload_Pdf_And_Png_AreRecognised()
    {
        await using var f = new WebPrintServerFixture();
        string token = await f.LoginTokenAsync();
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n" + new string('x', 3000));
        var png = new byte[2000]; new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(png, 0);
        Assert.Equal(200, (await f.UploadAsync(token, pdf, fileName: "a.pdf")).Status);
        Assert.Equal(200, (await f.UploadAsync(token, png, fileName: "a.png")).Status);
        Assert.Equal(new[] { WebFileKind.Pdf, WebFileKind.Png }, f.Processor.Jobs.Select(j => j.Kind).ToArray());
    }

    [Fact]
    public async Task Upload_TinyFile_SmallerThanHeaderWindow_IsAccepted()
    {
        await using var f = new WebPrintServerFixture();
        string token = await f.LoginTokenAsync();
        var tiny = new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 };
        Assert.Equal(200, (await f.UploadAsync(token, tiny)).Status);
        Assert.Equal(tiny, f.Processor.Contents[0]);
    }

    [Fact]
    public async Task Upload_Heic_Rejected415_WithRequiredMessage_NothingPrinted()
    {
        await using var f = new WebPrintServerFixture();
        string token = await f.LoginTokenAsync();
        var heic = new byte[4000];
        heic[3] = 0x18; "ftypheic"u8.CopyTo(heic.AsSpan(4));
        var r = await f.UploadAsync(token, heic, fileName: "IMG_0001.HEIC");
        Assert.Equal(415, r.Status);
        Assert.Equal(FileSniffer.HeicMessage, r.Json.GetProperty("message").GetString());
        Assert.Empty(f.Processor.Jobs);
        Assert.Empty(Directory.GetFiles(f.TempDir));
    }

    [Fact]
    public async Task Upload_UnknownType_Rejected_EvenWithImageExtension()
    {
        await using var f = new WebPrintServerFixture();
        string token = await f.LoginTokenAsync();
        var exe = new byte[3000]; exe[0] = (byte)'M'; exe[1] = (byte)'Z';
        var r = await f.UploadAsync(token, exe, fileName: "virus.jpg", extraHeaders: "Content-Type: image/jpeg\r\n");
        Assert.Equal(415, r.Status);
        Assert.Equal(FileSniffer.UnsupportedMessage, r.Json.GetProperty("message").GetString());
        Assert.Empty(f.Processor.Jobs);
    }

    [Fact]
    public async Task Upload_PrinterNotInServerJson_IsRefused_AndNothingPrinted()
    {
        await using var f = new WebPrintServerFixture();
        string token = await f.LoginTokenAsync();
        foreach (string bad in new[] { "Microsoft Print to PDF", "hp laserjet m15w", "HP LaserJet M15w ", "Tắt rồi", "PrinterTool RAW - HP LaserJet M15w" })
        {
            var r = await f.UploadAsync(token, WebPrintServerFixture.JpegBytes(), printer: bad);
            Assert.Equal(404, r.Status);
            Assert.False(r.Json.GetProperty("ok").GetBoolean());
        }
        Assert.Empty(f.Processor.Jobs);
    }

    [Fact]
    public async Task Upload_WithoutOrWithBadSession_Is401_AndBodyDrained()
    {
        await using var f = new WebPrintServerFixture();
        var big = WebPrintServerFixture.JpegBytes(2_000_000);
        var r = await f.UploadAsync("0123456789abcdef0123456789abcdef", big);
        Assert.Equal(401, r.Status);
        var r2 = await f.SendAsync($"POST /upload?printer=x HTTP/1.1\r\nContent-Length: {big.Length}\r\nX-File-Name: a.jpg\r\n\r\n", big);
        Assert.Equal(401, r2.Status);
        Assert.Empty(f.Processor.Jobs);
    }

    [Fact]
    public async Task Upload_TooLarge_413()
    {
        await using var f = new WebPrintServerFixture();
        string token = await f.LoginTokenAsync();
        var r = await f.SendAsync($"POST /upload?printer=HP%20LaserJet%20M15w HTTP/1.1\r\nCookie: pt_session={token}\r\nContent-Length: {30L * 1024 * 1024 + 1}\r\nX-File-Name: a.jpg\r\n\r\n");
        Assert.Equal(413, r.Status);
        Assert.Contains("30 MB", r.Json.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Upload_Chunked_411_And_NoContentLength_411()
    {
        await using var f = new WebPrintServerFixture();
        string token = await f.LoginTokenAsync();
        var r = await f.SendAsync($"POST /upload?printer=HP%20LaserJet%20M15w HTTP/1.1\r\nCookie: pt_session={token}\r\nTransfer-Encoding: chunked\r\nX-File-Name: a.jpg\r\n\r\n5\r\nhello\r\n0\r\n\r\n");
        Assert.Equal(411, r.Status);
        var r2 = await f.SendAsync($"POST /upload?printer=HP%20LaserJet%20M15w HTTP/1.1\r\nCookie: pt_session={token}\r\nX-File-Name: a.jpg\r\n\r\n");
        Assert.Equal(411, r2.Status);
        Assert.Empty(f.Processor.Jobs);
    }

    [Fact]
    public async Task Upload_MissingFileNameHeader_400_ActsAsCsrfGuard()
    {
        await using var f = new WebPrintServerFixture();
        string token = await f.LoginTokenAsync();
        var body = WebPrintServerFixture.JpegBytes();
        var r = await f.SendAsync($"POST /upload?printer=HP%20LaserJet%20M15w HTTP/1.1\r\nCookie: pt_session={token}\r\nContent-Length: {body.Length}\r\n\r\n", body);
        Assert.Equal(400, r.Status);
    }

    [Fact]
    public async Task Upload_Expect100Continue_IsHonoured()
    {
        await using var f = new WebPrintServerFixture();
        string token = await f.LoginTokenAsync();
        var body = WebPrintServerFixture.JpegBytes(3000);
        using var c = new TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, f.Port);
        var s = c.GetStream();
        string head = $"POST /upload?printer=HP%20LaserJet%20M15w HTTP/1.1\r\nCookie: pt_session={token}\r\nContent-Length: {body.Length}\r\nX-File-Name: a.jpg\r\nExpect: 100-continue\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(head));
        var buf = new byte[64];
        using var cts = new CancellationTokenSource(5000);
        int n = await s.ReadAsync(buf, cts.Token);
        Assert.StartsWith("HTTP/1.1 100 Continue", Encoding.ASCII.GetString(buf, 0, n));
        await s.WriteAsync(body);
        var ms = new MemoryStream();
        while ((n = await s.ReadAsync(buf, cts.Token)) > 0) ms.Write(buf, 0, n);
        Assert.Equal(200, WebPrintServerFixture.ParseResponse(ms.ToArray()).Status);
    }

    [Fact]
    public async Task Upload_ConnectionDropsMidBody_CleansUpTempFile_AndNothingPrinted()
    {
        await using var f = new WebPrintServerFixture();
        string token = await f.LoginTokenAsync();
        var body = WebPrintServerFixture.JpegBytes(200_000);
        using (var c = new TcpClient())
        {
            await c.ConnectAsync(IPAddress.Loopback, f.Port);
            var s = c.GetStream();
            await s.WriteAsync(Encoding.ASCII.GetBytes($"POST /upload?printer=HP%20LaserJet%20M15w HTTP/1.1\r\nCookie: pt_session={token}\r\nContent-Length: {body.Length}\r\nX-File-Name: a.jpg\r\n\r\n"));
            await s.WriteAsync(body.AsMemory(0, 100_000));
            await s.FlushAsync();
        } // đóng giữa chừng
        Assert.True(await TestSupport.WaitUntilAsync(() => Directory.Exists(f.TempDir) && Directory.GetFiles(f.TempDir).Length == 0, 5000));
        Assert.Empty(f.Processor.Jobs);
    }

    [Fact]
    public async Task Upload_IdleBody_TimesOutAndCleansUp()
    {
        await using var f = new WebPrintServerFixture(o => o.BodyIdleTimeout = TimeSpan.FromMilliseconds(600));
        string token = await f.LoginTokenAsync();
        using var c = new TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, f.Port);
        var s = c.GetStream();
        var body = WebPrintServerFixture.JpegBytes(10_000);
        await s.WriteAsync(Encoding.ASCII.GetBytes($"POST /upload?printer=HP%20LaserJet%20M15w HTTP/1.1\r\nCookie: pt_session={token}\r\nContent-Length: {body.Length}\r\nX-File-Name: a.jpg\r\n\r\n"));
        await s.WriteAsync(body.AsMemory(0, 2000));  // rồi im lặng
        var ms = new MemoryStream();
        var buf = new byte[1024];
        using var cts = new CancellationTokenSource(8000);
        int n;
        while ((n = await s.ReadAsync(buf, cts.Token)) > 0) ms.Write(buf, 0, n);
        Assert.Equal(408, WebPrintServerFixture.ParseResponse(ms.ToArray()).Status);
        Assert.Empty(f.Processor.Jobs);
        Assert.Empty(Directory.GetFiles(f.TempDir));
    }

    [Fact]
    public async Task ClientOutsideLan_Gets403_BeforeAnythingElse()
    {
        await using var f = new WebPrintServerFixture(o => o.IsClientAllowed = _ => false);
        var r = await f.GetAsync("/");
        Assert.Equal(403, r.Status);
        Assert.Contains("mạng nội bộ", r.Json.GetProperty("message").GetString());
        Assert.Equal(403, (await f.LoginAsync("246810")).Status);
    }

    [Fact]
    public async Task MaxThreeConcurrentUploads_FourthGets503()
    {
        await using var f = new WebPrintServerFixture(o => o.BodyIdleTimeout = TimeSpan.FromSeconds(8));
        string token = await f.LoginTokenAsync();
        var held = new List<TcpClient>();
        try
        {
            for (int i = 0; i < 3; i++)
            {
                var c = new TcpClient();
                await c.ConnectAsync(IPAddress.Loopback, f.Port);
                held.Add(c);
                await c.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"POST /upload?printer=HP%20LaserJet%20M15w HTTP/1.1\r\nCookie: pt_session={token}\r\nContent-Length: 100000\r\nX-File-Name: slow{i}.jpg\r\n\r\n"));
            }
            await Task.Delay(500); // để server nhận header và chiếm chỗ
            var r = await f.UploadAsync(token, WebPrintServerFixture.JpegBytes(), fileName: "fourth.jpg");
            Assert.Equal(503, r.Status);
            Assert.Contains("3 file", r.Json.GetProperty("message").GetString());
            Assert.Empty(f.Processor.Jobs);
        }
        finally { foreach (var c in held) c.Dispose(); }

        // Khi các kết nối kia đóng thì lại nhận được.
        Assert.True(await TestSupport.WaitUntilAsync(() => true, 1));
        for (int i = 0; i < 40; i++)
        {
            var again = await f.UploadAsync(token, WebPrintServerFixture.JpegBytes(), fileName: "later.jpg");
            if (again.Status == 200) return;
            await Task.Delay(200);
        }
        Assert.Fail("Sau khi giải phóng, upload vẫn bị 503.");
    }

    [Fact]
    public async Task PrintingWaitDoesNotHoldAnUploadSlot()
    {
        var release = new TaskCompletionSource();
        await using var f = new WebPrintServerFixture();
        f.Processor.Handler = async _ => { await release.Task; return WebPrintResult.Success(1, 1); };
        string token = await f.LoginTokenAsync();
        var tasks = new List<Task<WebPrintServerFixture.Resp>>();
        for (int i = 0; i < 5; i++)
        {
            tasks.Add(f.UploadAsync(token, WebPrintServerFixture.JpegBytes(), fileName: $"p{i}.jpg"));
            await Task.Delay(150);   // mỗi file tải xong (nhả chỗ) rồi file sau mới tới
        }
        Assert.True(await TestSupport.WaitUntilAsync(() => f.Server.PendingJobs == 5, 5000), "cả 5 file phải vào hàng đợi (chờ in không chiếm chỗ tải lên)");
        release.SetResult();
        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.Equal(200, r.Status));
    }

    [Fact]
    public async Task Jobs_AreProcessedStrictlyOneAtATime_InArrivalOrder()
    {
        await using var f = new WebPrintServerFixture();
        f.Processor.Handler = async j => { await Task.Delay(80); return WebPrintResult.Success(1, j.Copies); };
        string token = await f.LoginTokenAsync();
        var tasks = new List<Task<WebPrintServerFixture.Resp>>();
        for (int i = 0; i < 4; i++)
        {
            tasks.Add(f.UploadAsync(token, WebPrintServerFixture.JpegBytes(), fileName: $"f{i}.jpg"));
            await Task.Delay(100); // giữ thứ tự đến
        }
        await Task.WhenAll(tasks);
        Assert.Equal(1, f.Processor.MaxConcurrent);
        Assert.Equal(new[] { "f0.jpg", "f1.jpg", "f2.jpg", "f3.jpg" }, f.Processor.Jobs.Select(j => j.FileName).ToArray());
    }

    [Fact]
    public async Task ProcessorFailure_BecomesJsonError_WithStatus()
    {
        await using var f = new WebPrintServerFixture();
        f.Processor.Handler = _ => Task.FromResult(WebPrintResult.BadFile("PDF có 80 trang, quá giới hạn 50 trang."));
        string token = await f.LoginTokenAsync();
        var r = await f.UploadAsync(token, WebPrintServerFixture.JpegBytes());
        Assert.Equal(400, r.Status);
        Assert.False(r.Json.GetProperty("ok").GetBoolean());
        Assert.Contains("50 trang", r.Json.GetProperty("message").GetString());

        f.Processor.Handler = _ => throw new InvalidOperationException("boom");
        var r2 = await f.UploadAsync(token, WebPrintServerFixture.JpegBytes());
        Assert.Equal(500, r2.Status);
        Assert.Contains("boom", r2.Json.GetProperty("message").GetString());
        Assert.True(await TestSupport.WaitUntilAsync(() => Directory.GetFiles(f.TempDir).Length == 0));
    }

    [Fact]
    public async Task SlowPrinter_ReturnsGatewayTimeout_ButJobStaysQueued()
    {
        var release = new TaskCompletionSource();
        await using var f = new WebPrintServerFixture(o => o.JobWaitTimeout = TimeSpan.FromMilliseconds(300));
        f.Processor.Handler = async _ => { await release.Task; return WebPrintResult.Success(1, 1); };
        string token = await f.LoginTokenAsync();
        var r = await f.UploadAsync(token, WebPrintServerFixture.JpegBytes());
        Assert.Equal(504, r.Status);
        Assert.Contains("hàng đợi", r.Json.GetProperty("message").GetString());
        release.SetResult();
    }

    [Fact]
    public async Task OversizedHeader_431_AndGarbage_400()
    {
        await using var f = new WebPrintServerFixture();
        var r = await f.SendAsync("GET / HTTP/1.1\r\nX-Pad: " + new string('a', 20_000) + "\r\n\r\n");
        Assert.Equal(431, r.Status);
        var r2 = await f.SendAsync("\u0001\u0002garbage\r\n\r\n");
        Assert.Equal(400, r2.Status);
        var r3 = await f.SendAsync("GET /../../etc/passwd HTTP/1.1\r\n\r\n");
        Assert.Equal(400, r3.Status);
        var r4 = await f.SendAsync("GET /nope HTTP/1.1\r\n\r\n");
        Assert.Equal(404, r4.Status);
        var r5 = await f.SendAsync("PUT / HTTP/1.1\r\n\r\n");
        Assert.Equal(405, r5.Status);
        Assert.Equal("GET, POST", r5.Headers["Allow"]);
    }

    [Fact]
    public async Task SlowlorisHeader_TimesOut408()
    {
        await using var f = new WebPrintServerFixture(o => o.HeaderTimeout = TimeSpan.FromMilliseconds(400));
        using var c = new TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, f.Port);
        var s = c.GetStream();
        await s.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nX-Slow: "));
        var ms = new MemoryStream();
        var buf = new byte[512];
        using var cts = new CancellationTokenSource(6000);
        int n;
        while ((n = await s.ReadAsync(buf, cts.Token)) > 0) ms.Write(buf, 0, n);
        Assert.Equal(408, WebPrintServerFixture.ParseResponse(ms.ToArray()).Status);
    }

    [Fact]
    public async Task Start_CleansLeftoverTempFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ptwps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "old1.upload"), "x");
        File.WriteAllText(Path.Combine(dir, "old2.upload"), "x");
        await using var f = new WebPrintServerFixture(o => o.TempDirectory = dir);
        Assert.Empty(Directory.GetFiles(dir));
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    [Fact]
    public void ExtractPin_Variants()
    {
        Assert.Equal("123456", WebPrintServer.ExtractPin("pin=123456"));
        Assert.Equal("123456", WebPrintServer.ExtractPin("123456"));
        Assert.Equal("123456", WebPrintServer.ExtractPin(" PIN=123456&x=1 "));
        Assert.Equal("", WebPrintServer.ExtractPin(""));
        Assert.Equal("12 34", WebPrintServer.ExtractPin("pin=12+34"));
    }
}

public class WebPrintServiceTests
{
    private static async Task<(WebPrintService Svc, string Cfg, string Dir)> Make(FakeProcessor? p = null)
    {
        TestSupport.Init();
        string dir = Path.Combine(Path.GetTempPath(), "ptwpsvc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string cfg = Path.Combine(dir, "webprint.json");
        var svc = new WebPrintService(() => new[] { new ServerEntry { PrinterName = "HP", Port = 9100 } }, p ?? new FakeProcessor(), cfg, port: 0,
            tempDir: Path.Combine(dir, "tmp"), pollInterval: TimeSpan.FromMilliseconds(100), retryInterval: TimeSpan.FromMilliseconds(200), bind: IPAddress.Loopback);
        await Task.CompletedTask;
        return (svc, cfg, dir);
    }

    private static void Cleanup(string dir) { try { Directory.Delete(dir, true); } catch (IOException) { } }

    [Fact]
    public async Task DefaultOff_NoFile_NothingListens()
    {
        var (svc, _, dir) = await Make();
        await using (svc) { svc.Start(); await Task.Delay(300); Assert.False(svc.IsListening); }
        Cleanup(dir);
    }

    [Fact]
    public async Task TogglingFile_StartsAndStopsListener_WithoutRestart()
    {
        var (svc, cfg, dir) = await Make();
        await using (svc)
        {
            svc.Start();
            Assert.False(svc.IsListening);

            WebPrintConfigStore.Save(new WebPrintConfig { Enabled = true, Pin = "123456" }, cfg);
            Assert.True(await TestSupport.WaitUntilAsync(() => svc.IsListening, 5000), "bật trong file → phải nghe");
            int port = svc.BoundPort;
            Assert.True(port > 0);
            Assert.True(await WebPrintAdmin.IsListeningAsync(port));

            WebPrintConfigStore.Save(new WebPrintConfig { Enabled = false, Pin = "123456" }, cfg);
            Assert.True(await TestSupport.WaitUntilAsync(() => !svc.IsListening, 5000), "tắt trong file → phải ngừng nghe");
            Assert.False(await WebPrintAdmin.IsListeningAsync(port));

            File.Delete(cfg);                         // không có file = tắt
            WebPrintConfigStore.Save(new WebPrintConfig { Enabled = true, Pin = "654321" }, cfg);
            Assert.True(await TestSupport.WaitUntilAsync(() => svc.IsListening, 5000));
            File.Delete(cfg);
            Assert.True(await TestSupport.WaitUntilAsync(() => !svc.IsListening, 5000));
        }
        Cleanup(dir);
    }

    [Fact]
    public async Task EnabledAtStart_Listens_AndPinChangeTakesEffectLive()
    {
        var (svc, cfg, dir) = await Make();
        WebPrintConfigStore.Save(new WebPrintConfig { Enabled = true, Pin = "111111" }, cfg);
        await using (svc)
        {
            svc.Start();
            Assert.True(svc.IsListening);
            var f = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{svc.BoundPort}/") };
            Assert.Equal(HttpStatusCode.OK, (await f.PostAsync("login", new StringContent("pin=111111"))).StatusCode);

            WebPrintConfigStore.Save(new WebPrintConfig { Enabled = true, Pin = "222222" }, cfg);
            await Task.Delay(500);
            Assert.Equal(HttpStatusCode.Unauthorized, (await f.PostAsync("login", new StringContent("pin=111111"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await f.PostAsync("login", new StringContent("pin=222222"))).StatusCode);
            f.Dispose();
        }
        Cleanup(dir);
    }

    [Fact]
    public async Task BrokenOrUnsafeFile_KeepsPreviousState_AndNeverStartsWithBadPin()
    {
        var (svc, cfg, dir) = await Make();
        await using (svc)
        {
            svc.Start();
            File.WriteAllText(cfg, """{"enabled":true,"pin":""}""");   // bật mà không có PIN → không được mở
            await Task.Delay(500);
            Assert.False(svc.IsListening);
            File.WriteAllText(cfg, "{ not json");
            await Task.Delay(400);
            Assert.False(svc.IsListening);

            WebPrintConfigStore.Save(new WebPrintConfig { Enabled = true, Pin = "123456" }, cfg);
            Assert.True(await TestSupport.WaitUntilAsync(() => svc.IsListening, 5000));
            File.WriteAllText(cfg, "{ not json");                       // hỏng giữa chừng → giữ nguyên đang chạy
            await Task.Delay(500);
            Assert.True(svc.IsListening);
        }
        Cleanup(dir);
    }

    [Fact]
    public async Task PortBusy_RetriesLater()
    {
        TestSupport.Init();
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        int port = ((IPEndPoint)blocker.LocalEndpoint).Port;
        string dir = Path.Combine(Path.GetTempPath(), "ptwpsvc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string cfg = Path.Combine(dir, "webprint.json");
        WebPrintConfigStore.Save(new WebPrintConfig { Enabled = true, Pin = "123456" }, cfg);
        await using (var svc = new WebPrintService(() => Array.Empty<ServerEntry>(), new FakeProcessor(), cfg, port, Path.Combine(dir, "tmp"),
                         TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), IPAddress.Loopback))
        {
            svc.Start();
            Assert.False(svc.IsListening);      // cổng bị chiếm: service vẫn sống, không ném
            blocker.Stop();
            Assert.True(await TestSupport.WaitUntilAsync(() => svc.IsListening, 6000), "phải tự thử lại khi cổng trống");
        }
        Cleanup(dir);
    }

    [Fact]
    public async Task Start_CleansTempDir()
    {
        var (svc, _, dir) = await Make();
        string tmp = Path.Combine(dir, "tmp");
        Directory.CreateDirectory(tmp);
        File.WriteAllText(Path.Combine(tmp, "leftover.upload"), "x");
        await using (svc) { svc.Start(); Assert.Empty(Directory.GetFiles(tmp)); }
        Cleanup(dir);
    }
}
