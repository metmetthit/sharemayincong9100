using System.Net;
using System.Net.Sockets;
using System.Text;
using PrinterTool.Core.Client;
using PrinterTool.Core.Server;

namespace PrinterTool.Tests;

public class HttpRequestParserTests
{
    private static HttpParseResult P(string requestLine, string extra = "") =>
        HttpRequestParser.Parse(requestLine + "\r\n" + extra + "\r\n");

    [Fact]
    public void Printers_Valid()
    {
        var r = P("GET /printers HTTP/1.1", "Host: x\r\n");
        Assert.True(r.Ok);
        Assert.Equal(InfoRoute.Printers, r.Route);
    }

    [Fact]
    public void Http10_IsAccepted() => Assert.True(P("GET /printers HTTP/1.0").Ok);

    [Fact]
    public void Driver_DecodesName_AndArch()
    {
        var r = P("GET /driver/Canon%20LBP2900%20(m%C3%A1y%20ch%E1%BB%A7)?arch=x86 HTTP/1.1");
        Assert.True(r.Ok);
        Assert.Equal(InfoRoute.Driver, r.Route);
        Assert.Equal("Canon LBP2900 (máy chủ)", r.PrinterName);
        Assert.Equal("x86", r.Arch);
    }

    [Fact]
    public void Driver_DefaultsToX64() => Assert.Equal("x64", P("GET /driver/HP HTTP/1.1").Arch);

    [Theory]
    [InlineData("POST /printers HTTP/1.1", 405)]
    [InlineData("PUT /driver/x HTTP/1.1", 405)]
    [InlineData("DELETE /printers HTTP/1.1", 405)]
    [InlineData("get /printers HTTP/1.1", 405)]
    [InlineData("GET /printers HTTP/2.0", 505)]
    [InlineData("GET /printers", 400)]
    [InlineData("GET  /printers HTTP/1.1", 400)]
    [InlineData("GET /printers HTTP/1.1 extra", 400)]
    [InlineData("", 400)]
    [InlineData("GET printers HTTP/1.1", 400)]
    [InlineData("GET //printers HTTP/1.1", 400)]
    [InlineData("GET /printers?x=1 HTTP/1.1", 400)]
    [InlineData("GET /other HTTP/1.1", 404)]
    [InlineData("GET /printers/ HTTP/1.1", 404)]
    [InlineData("GET /../printers HTTP/1.1", 404)]
    [InlineData("GET /driver/ HTTP/1.1", 400)]
    public void Rejects_BadRequests(string line, int status)
    {
        var r = P(line);
        Assert.False(r.Ok);
        Assert.Equal(status, r.StatusCode);
    }

    [Theory]
    [InlineData("/driver/..%2F..%2Fwindows%2Fsystem32")]  // %2F → '/'
    [InlineData("/driver/..%5C..%5Cwindows")]             // %5C → '\'
    [InlineData("/driver/%2e%2e")]
    [InlineData("/driver/..")]
    [InlineData("/driver/.")]
    [InlineData("/driver/a%00b")]                          // NUL
    [InlineData("/driver/a%0d%0ab")]                       // CRLF injection
    [InlineData("/driver/a\\b")]
    [InlineData("/driver/a/b")]
    [InlineData("/driver/%")]
    [InlineData("/driver/%zz")]
    [InlineData("/driver/%20")]                            // chỉ khoảng trắng
    [InlineData("/driver/x?arch=arm64")]
    [InlineData("/driver/x?arch=x64&foo=bar")]
    [InlineData("/driver/x?foo=bar")]
    [InlineData("/driver/x?arch=")]
    [InlineData("/driver/x#frag")]
    public void Rejects_TraversalAndBadNames(string target) => Assert.False(P($"GET {target} HTTP/1.1").Ok);

    [Fact]
    public void Rejects_ControlCharsInHead() => Assert.False(HttpRequestParser.Parse("GET /printers HTTP/1.1\r\nX: a\u0001b\r\n\r\n").Ok);

    [Fact]
    public void Oversized_Is431()
    {
        string big = "GET /printers HTTP/1.1\r\nX: " + new string('a', 9000) + "\r\n\r\n";
        Assert.Equal(431, HttpRequestParser.Parse(big).StatusCode);
    }

    [Theory]
    [InlineData("Canon LBP2900", true)]
    [InlineData("EPSON L120 Series (Tầng 2)", true)]
    [InlineData("", false)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    public void IsSafePrinterName(string n, bool ok) => Assert.Equal(ok, HttpRequestParser.IsSafePrinterName(n));

    [Fact]
    public async Task ReadHead_StopsAtBlankLine_AndRejectsOver8KB()
    {
        using var ok = new MemoryStream(Encoding.ASCII.GetBytes("GET /printers HTTP/1.1\r\n\r\n"));
        Assert.StartsWith("GET /printers", await InfoHttpServer.ReadHeadAsync(ok, default));

        using var big = new MemoryStream(new byte[HttpRequestParser.MaxRequestBytes + 100]);
        Assert.Null(await InfoHttpServer.ReadHeadAsync(big, default));
    }
}

public class InfoHttpServerTests
{
    public InfoHttpServerTests() => TestSupport.Init();

    private sealed class FakeProvider : IInfoProvider
    {
        public string? ZipPath;
        public List<(string Name, string Arch)> Requests = new();
        public Task<IReadOnlyList<SharedPrinterInfo>> GetPrintersAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SharedPrinterInfo>>(new[]
            {
                new SharedPrinterInfo("Canon LBP2900", "Canon LBP2900", 9100, false),
                new SharedPrinterInfo("XP-80C bill", "XP-80C", 9101, true),
            });
        public Task<(string Path, bool DeleteAfter)?> GetDriverZipAsync(string printerName, string arch, CancellationToken ct)
        {
            Requests.Add((printerName, arch));
            return Task.FromResult<(string, bool)?>(ZipPath is not null && printerName == "Canon LBP2900" ? (ZipPath, false) : null);
        }
    }

    private static InfoHttpServer Start(IInfoProvider p, TimeSpan? readTimeout = null)
    {
        var s = new InfoHttpServer(p, 0, IPAddress.Loopback);
        if (readTimeout is not null) s.ReadTimeout = readTimeout.Value;
        s.Start();
        return s;
    }

    private static async Task<(string Head, byte[] Body)> RawAsync(int port, string request)
    {
        using var c = await TestSupport.ConnectAsync(port);
        var ns = c.GetStream();
        await ns.WriteAsync(Encoding.ASCII.GetBytes(request));
        var ms = new MemoryStream();
        await ns.CopyToAsync(ms);
        byte[] all = ms.ToArray();
        int i = Encoding.Latin1.GetString(all).IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return (Encoding.Latin1.GetString(all, 0, i), all[(i + 4)..]);
    }

    [Fact]
    public async Task Printers_ReturnsJson_ThatClientCanParse()
    {
        await using var s = Start(new FakeProvider());
        var (head, body) = await RawAsync(s.BoundPort, "GET /printers HTTP/1.1\r\nHost: x\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", head);
        Assert.Contains("application/json", head);
        string json = Encoding.UTF8.GetString(body);
        Assert.Contains("\"printerName\":\"Canon LBP2900\"", json);
        Assert.Contains("\"isReceipt\":true", json);
        var list = ServerClient.ParsePrinters(json);
        Assert.Equal(2, list.Count);
        Assert.Equal(9101, list[1].Port);

        // và qua HttpClient thật của máy trạm
        var viaClient = await ServerClient.GetPrintersAsync("127.0.0.1", s.BoundPort, default);
        Assert.Equal(2, viaClient.Count);
    }

    [Theory]
    [InlineData("POST /printers HTTP/1.1\r\n\r\n", "HTTP/1.1 405", "Allow: GET")]
    [InlineData("GET /nope HTTP/1.1\r\n\r\n", "HTTP/1.1 404", "")]
    [InlineData("GET /driver/..%2Fx HTTP/1.1\r\n\r\n", "HTTP/1.1 400", "")]
    [InlineData("GET /printers HTTP/3 \r\n\r\n", "HTTP/1.1 400", "")]
    public async Task BadRequests_GetErrorStatus(string req, string status, string header)
    {
        var fake = new FakeProvider();
        await using var s = Start(fake);
        var (head, _) = await RawAsync(s.BoundPort, req);
        Assert.StartsWith(status, head);
        if (header.Length > 0) Assert.Contains(header, head);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task Oversized_Request_Gets431()
    {
        await using var s = Start(new FakeProvider());
        var (head, _) = await RawAsync(s.BoundPort, "GET /printers HTTP/1.1\r\nX: " + new string('a', 20000) + "\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 431", head);
    }

    [Fact]
    public async Task SlowClient_Gets408_AfterReadTimeout()
    {
        await using var s = Start(new FakeProvider(), TimeSpan.FromMilliseconds(300));
        using var c = await TestSupport.ConnectAsync(s.BoundPort);
        var ns = c.GetStream();
        await ns.WriteAsync(Encoding.ASCII.GetBytes("GET /printers HT")); // không bao giờ gửi xong
        var ms = new MemoryStream();
        await ns.CopyToAsync(ms);
        Assert.StartsWith("HTTP/1.1 408", Encoding.ASCII.GetString(ms.ToArray()));
    }

    [Fact]
    public async Task Driver_StreamsZip_ByteExact_AndClientDownloads()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ptool-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string zip = Path.Combine(dir, "d.zip");
            var data = new byte[300_000]; new Random(7).NextBytes(data);
            File.WriteAllBytes(zip, data);
            var fake = new FakeProvider { ZipPath = zip };
            await using var s = Start(fake);

            string target = "/driver/" + Uri.EscapeDataString("Canon LBP2900") + "?arch=x64";
            var (head, body) = await RawAsync(s.BoundPort, $"GET {target} HTTP/1.1\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 200", head);
            Assert.Contains("application/zip", head);
            Assert.Equal(data, body);
            Assert.Equal(("Canon LBP2900", "x64"), fake.Requests[0]);

            string dest = Path.Combine(dir, "out", "got.zip");
            Assert.True(await ServerClient.DownloadDriverAsync("127.0.0.1", s.BoundPort, "Canon LBP2900", "x64", dest, default));
            Assert.Equal(data, File.ReadAllBytes(dest));

            // máy in không có driver → 404 → client trả false
            Assert.False(await ServerClient.DownloadDriverAsync("127.0.0.1", s.BoundPort, "Khong co", "x64", Path.Combine(dir, "x.zip"), default));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
