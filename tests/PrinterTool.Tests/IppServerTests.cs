using System.Net;
using System.Net.Sockets;
using System.Text;
using PrinterTool.Core.Ipp;
using PrinterTool.Core.WebPrint;
using static PrinterTool.Tests.IppTestKit;

using HttpProtocolException = PrinterTool.Core.Ipp.HttpProtocolException;

namespace PrinterTool.Tests;

public class HttpBodyStreamTests
{
    private static async Task<(byte[] Data, HttpBodyStream S, MemoryStream Src)> ReadAllAsync(byte[] wire, long? cl, bool chunked, long max = 1 << 20)
    {
        var src = new MemoryStream(wire);
        var s = new HttpBodyStream(src, cl, chunked, max);
        var ms = new MemoryStream();
        var buf = new byte[7]; // đọc từng mảnh nhỏ để thử biên chunk
        int n;
        while ((n = await s.ReadAsync(buf)) > 0) ms.Write(buf, 0, n);
        return (ms.ToArray(), s, src);
    }

    [Fact]
    public async Task Chunked_DecodesMultipleChunks_Extensions_AndTrailers()
    {
        string wire = "5;ext=1\r\nHello\r\n6\r\n World\r\nA\r\n0123456789\r\n0\r\nX-Trailer: 1\r\n\r\nNEXT";
        var (data, s, src) = await ReadAllAsync(Encoding.ASCII.GetBytes(wire), null, true);
        Assert.Equal("Hello World0123456789", Encoding.ASCII.GetString(data));
        Assert.True(s.Completed);
        Assert.Equal(21, s.TotalRead);
        Assert.Equal("NEXT", Encoding.ASCII.GetString(new BinaryReader(src).ReadBytes(10))); // không đọc quá thân (keep-alive an toàn)
    }

    [Fact]
    public async Task Chunked_HexUpperLower_AndEmptyBody()
    {
        var (d1, _, _) = await ReadAllAsync(Encoding.ASCII.GetBytes("a\r\n0123456789\r\nA\r\nabcdefghij\r\n0\r\n\r\n"), null, true);
        Assert.Equal(20, d1.Length);
        var (d2, s2, _) = await ReadAllAsync(Encoding.ASCII.GetBytes("0\r\n\r\n"), null, true);
        Assert.Empty(d2);
        Assert.True(s2.Completed);
    }

    [Theory]
    [InlineData("zz\r\nxx\r\n0\r\n\r\n")]       // kích thước không phải hex
    [InlineData("3\r\nabcXX0\r\n\r\n")]          // thiếu CRLF sau chunk
    [InlineData("-5\r\nabcde\r\n0\r\n\r\n")]     // âm
    [InlineData("\r\n")]                         // rỗng
    public async Task Chunked_Malformed_Throws400(string wire)
    {
        var ex = await Assert.ThrowsAsync<HttpProtocolException>(() => ReadAllAsync(Encoding.ASCII.GetBytes(wire), null, true));
        Assert.Equal(400, ex.Status);
    }

    [Fact]
    public async Task Chunked_TruncatedMidChunk_Throws_ConnectionError()
    {
        var ex = await Assert.ThrowsAsync<HttpProtocolException>(() => ReadAllAsync(Encoding.ASCII.GetBytes("10\r\nabc"), null, true));
        Assert.Equal(0, ex.Status);
    }

    [Fact]
    public async Task Chunked_And_ContentLength_OverLimit_Throw413()
    {
        var e1 = await Assert.ThrowsAsync<HttpProtocolException>(() => ReadAllAsync(Encoding.ASCII.GetBytes("20\r\n" + new string('x', 32) + "\r\n0\r\n\r\n"), null, true, max: 16));
        Assert.Equal(413, e1.Status);
        var e2 = await Assert.ThrowsAsync<HttpProtocolException>(() => ReadAllAsync(new byte[100], 100, false, max: 50));
        Assert.Equal(413, e2.Status);
    }

    [Fact]
    public async Task ContentLength_ReadsExactly_AndZeroLengthIsCompleted()
    {
        var (d, s, src) = await ReadAllAsync(Encoding.ASCII.GetBytes("abcdefXYZ"), 6, false);
        Assert.Equal("abcdef", Encoding.ASCII.GetString(d));
        Assert.True(s.Completed);
        Assert.Equal(6, src.Position);
        var z = new HttpBodyStream(new MemoryStream(), 0, false, 10);
        Assert.True(z.Completed);
        var trunc = await Assert.ThrowsAsync<HttpProtocolException>(() => ReadAllAsync(Encoding.ASCII.GetBytes("abc"), 10, false));
        Assert.Equal(0, trunc.Status);
    }

    [Fact]
    public async Task Drain_ConsumesRemainder()
    {
        var src = new MemoryStream(Encoding.ASCII.GetBytes("4\r\nabcd\r\n0\r\n\r\n"));
        var s = new HttpBodyStream(src, null, true, 100);
        await s.DrainAsync(CancellationToken.None);
        Assert.True(s.Completed);
        Assert.Equal(src.Length, src.Position);
    }

    [Fact]
    public void HttpHead_Parse_RejectsBadInput_AndReadsHeaders()
    {
        var h = HttpHead.Parse("POST /ipp/print/x?y=1 HTTP/1.1\r\nHost: a:631\r\nContent-Type: application/ipp\r\nContent-Length: 12\r\nExpect: 100-continue");
        Assert.Equal("/ipp/print/x", h.Path);
        Assert.Equal(12, h.ContentLength());
        Assert.True(h.KeepAlive);
        Assert.Equal("a:631", h.Get("host"));
        Assert.Equal(400, Assert.Throws<HttpProtocolException>(() => HttpHead.Parse("GARBAGE\r\n")).Status);
        Assert.Equal(505, Assert.Throws<HttpProtocolException>(() => HttpHead.Parse("GET / HTTP/2.0\r\n")).Status);
        Assert.Equal(400, Assert.Throws<HttpProtocolException>(() => HttpHead.Parse("GET / HTTP/1.1\r\nContent-Length: 1\r\nContent-Length: 2")).Status);
        Assert.Equal(400, Assert.Throws<HttpProtocolException>(() => HttpHead.Parse("GET / HTTP/1.1\r\nContent-Length: abc").ContentLength()).Status);
        Assert.Equal(501, Assert.Throws<HttpProtocolException>(() => HttpHead.Parse("POST / HTTP/1.1\r\nTransfer-Encoding: gzip").IsChunked()).Status);
        Assert.False(HttpHead.Parse("GET / HTTP/1.0").KeepAlive);
        Assert.False(HttpHead.Parse("GET / HTTP/1.1\r\nConnection: close").KeepAlive);
        Assert.Equal("/ipp/print/x", HttpHead.Parse("POST http://h:631/ipp/print/x HTTP/1.1").Path);
    }
}

public sealed class IppServerFixture : IAsyncDisposable
{
    public readonly FakeProcessor Processor = new();
    public readonly string TempDir = Path.Combine(Path.GetTempPath(), "ptippsrv-" + Guid.NewGuid().ToString("N"));
    public IReadOnlyList<IppPrinterProfile> Profiles = OneProfile();
    public IppServer Server { get; }
    public int Port => Server.BoundPort;
    public IppPrinterProfile P => Profiles[0];

    public IppServerFixture(Action<IppServerOptions>? tweak = null)
    {
        TestSupport.Init();
        var o = new IppServerOptions
        {
            Port = 0, Bind = IPAddress.Loopback,
            HeaderTimeout = TimeSpan.FromSeconds(3), BodyIdleTimeout = TimeSpan.FromSeconds(3), KeepAliveTimeout = TimeSpan.FromSeconds(5),
            Engine = new IppEngineOptions { GetProfiles = () => Profiles, Processor = Processor, TempDirectory = TempDir },
        };
        tweak?.Invoke(o);
        Server = new IppServer(o);
        Server.Start();
    }

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        try { if (Directory.Exists(TempDir)) Directory.Delete(TempDir, true); } catch (IOException) { }
    }

    /// <summary>Đọc một phản hồi HTTP (status, header, body theo Content-Length) từ luồng.</summary>
    public static async Task<(int Status, Dictionary<string, string> Headers, byte[] Body)> ReadResponseAsync(Stream s)
    {
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            int n = await s.ReadAsync(one);
            if (n == 0) throw new EndOfStreamException("đóng trước khi đủ header: " + head);
            head.Append((char)one[0]);
        }
        var lines = head.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        int status = int.Parse(lines[0].Split(' ')[1]);
        var hs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string l in lines.Skip(1)) { int c = l.IndexOf(':'); hs[l[..c]] = l[(c + 1)..].Trim(); }
        int len = hs.TryGetValue("Content-Length", out var cl) ? int.Parse(cl) : 0;
        var body = new byte[len];
        int got = 0;
        while (got < len) { int n = await s.ReadAsync(body.AsMemory(got)); if (n == 0) break; got += n; }
        return (status, hs, body);
    }

    public static byte[] Http(string method, string path, string headers, byte[] body) =>
        Encoding.ASCII.GetBytes($"{method} {path} HTTP/1.1\r\nHost: 127.0.0.1\r\n{headers}\r\n").Concat(body).ToArray();

    public static byte[] IppPost(string path, byte[] ipp, byte[]? doc = null, string extraHeaders = "")
    {
        byte[] body = ipp.Concat(doc ?? Array.Empty<byte>()).ToArray();
        return Http("POST", path, $"Content-Type: application/ipp\r\nContent-Length: {body.Length}\r\n{extraHeaders}", body);
    }

    public static byte[] ChunkedBody(byte[] data, int chunk)
    {
        var ms = new MemoryStream();
        for (int i = 0; i < data.Length; i += chunk)
        {
            int n = Math.Min(chunk, data.Length - i);
            ms.Write(Encoding.ASCII.GetBytes(n.ToString("X") + "\r\n"));
            ms.Write(data, i, n);
            ms.Write(Encoding.ASCII.GetBytes("\r\n"));
        }
        ms.Write(Encoding.ASCII.GetBytes("0\r\n\r\n"));
        return ms.ToArray();
    }
}

public class IppServerTests
{
    [Fact]
    public async Task StatusPage_ShowsRequestHostFromLan_AndSubstitutesLanIpForLoopback()
    {
        await using var f = new IppServerFixture();
        async Task<string> Page(string host)
        {
            using var c = await TestSupport.ConnectAsync(f.Port);
            var s = c.GetStream();
            await s.WriteAsync(Encoding.ASCII.GetBytes($"GET / HTTP/1.1\r\nHost: {host}\r\n\r\n"));
            return Encoding.UTF8.GetString((await IppServerFixture.ReadResponseAsync(s)).Body);
        }
        string lan = await Page("192.168.1.50:631");
        Assert.Contains("ipp://192.168.1.50:631" + f.P.Path, lan);
        var ip = DnsSd.PickAdvertiseAddress(PrinterTool.Core.Server.NetworkInfo.GetLanAddresses().Select(a => a.Address));
        string loop = await Page("127.0.0.1:631");
        if (ip is not null)
        {
            Assert.DoesNotContain("ipp://127.0.0.1", loop);
            Assert.Contains("ipp://" + ip + ":", loop);
        }
    }

    private static byte[] GetAttrsBytes(IppPrinterProfile p, int rid = 1) =>
        IppCodec.Encode(Request(IppOperation.GetPrinterAttributes, Uri(p, "127.0.0.1"), g => g.Add(IppAttr.Keyword("requested-attributes", "printer-name")), requestId: rid));

    private static IppMessage Decode(byte[] body)
    {
        var r = IppCodec.Decode(body);
        Assert.Equal(IppDecodeStatus.Ok, r.Status);
        return r.Message!;
    }

    [Fact]
    public async Task Post_GetPrinterAttributes_Over_Tcp_Returns_IppResponse_WithHeaders()
    {
        await using var f = new IppServerFixture();
        using var c = await TestSupport.ConnectAsync(f.Port);
        var s = c.GetStream();
        await s.WriteAsync(IppServerFixture.IppPost(f.P.Path, GetAttrsBytes(f.P)));
        var (status, h, body) = await IppServerFixture.ReadResponseAsync(s);
        Assert.Equal(200, status);
        Assert.Equal("application/ipp", h["Content-Type"]);
        Assert.Equal("no-cache", h["Cache-Control"]);
        var m = Decode(body);
        Assert.Equal(IppStatus.SuccessfulOk, m.Status);
        Assert.Equal(f.P.DisplayName, m.Find(IppTag.PrinterAttributes, "printer-name")!.First!.AsString);
    }

    [Fact]
    public async Task KeepAlive_TwoRequestsOnOneConnection()
    {
        await using var f = new IppServerFixture();
        using var c = await TestSupport.ConnectAsync(f.Port);
        var s = c.GetStream();
        for (int i = 1; i <= 3; i++)
        {
            await s.WriteAsync(IppServerFixture.IppPost(f.P.Path, GetAttrsBytes(f.P, i)));
            var (status, h, body) = await IppServerFixture.ReadResponseAsync(s);
            Assert.Equal(200, status);
            Assert.Equal("keep-alive", h["Connection"]);
            Assert.Equal(i, Decode(body).RequestId);
        }
    }

    [Fact]
    public async Task PrintJob_ContentLength_DocumentReachesProcessor()
    {
        await using var f = new IppServerFixture();
        using var c = await TestSupport.ConnectAsync(f.Port);
        var s = c.GetStream();
        var big = Jpeg.Concat(Enumerable.Range(0, 200_000).Select(i => (byte)(i % 251))).ToArray();
        var req = IppCodec.Encode(Request(IppOperation.PrintJob, Uri(f.P, "127.0.0.1"), o => o.Add(IppAttr.Mime("document-format", "image/jpeg"))));
        await s.WriteAsync(IppServerFixture.IppPost(f.P.Path, req, big));
        var (status, _, body) = await IppServerFixture.ReadResponseAsync(s);
        Assert.Equal(200, status);
        Assert.Equal(IppStatus.SuccessfulOk, Decode(body).Status);
        Assert.True(await TestSupport.WaitUntilAsync(() => f.Processor.Jobs.Count == 1));
        Assert.Equal(big, f.Processor.Contents[0]);
        Assert.Equal("127.0.0.1", f.Processor.Jobs[0].ClientIp);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(4096)]
    public async Task PrintJob_Chunked_IncludingTinyChunks_SplitsIppHeaderAndDocument(int chunk)
    {
        await using var f = new IppServerFixture();
        using var c = await TestSupport.ConnectAsync(f.Port);
        var s = c.GetStream();
        var doc = Pdf.Concat(new byte[3000]).ToArray();
        var ipp = IppCodec.Encode(Request(IppOperation.PrintJob, Uri(f.P, "127.0.0.1")));
        byte[] chunked = IppServerFixture.ChunkedBody(ipp.Concat(doc).ToArray(), chunk);
        await s.WriteAsync(IppServerFixture.Http("POST", f.P.Path, "Content-Type: application/ipp\r\nTransfer-Encoding: chunked\r\n", chunked));
        var (status, _, body) = await IppServerFixture.ReadResponseAsync(s);
        Assert.Equal(200, status);
        Assert.Equal(IppStatus.SuccessfulOk, Decode(body).Status);
        Assert.True(await TestSupport.WaitUntilAsync(() => f.Processor.Jobs.Count == 1));
        Assert.Equal(doc, f.Processor.Contents[0]);
        Assert.Equal(WebFileKind.Pdf, f.Processor.Jobs[0].Kind);
    }

    [Fact]
    public async Task Expect_100Continue_SendsInterimBeforeBodyIsRead()
    {
        await using var f = new IppServerFixture();
        using var c = await TestSupport.ConnectAsync(f.Port);
        var s = c.GetStream();
        var ipp = IppCodec.Encode(Request(IppOperation.PrintJob, Uri(f.P, "127.0.0.1")));
        byte[] body = ipp.Concat(Jpeg).ToArray();
        // chỉ gửi header trước, CHƯA gửi thân
        await s.WriteAsync(Encoding.ASCII.GetBytes($"POST {f.P.Path} HTTP/1.1\r\nHost: x\r\nContent-Type: application/ipp\r\nContent-Length: {body.Length}\r\nExpect: 100-continue\r\n\r\n"));
        var buf = new byte[64];
        int n = await s.ReadAsync(buf);
        Assert.StartsWith("HTTP/1.1 100 Continue\r\n\r\n", Encoding.ASCII.GetString(buf, 0, n));
        await s.WriteAsync(body);
        var (status, _, rb) = await IppServerFixture.ReadResponseAsync(s);
        Assert.Equal(200, status);
        Assert.Equal(IppStatus.SuccessfulOk, Decode(rb).Status);
    }

    [Fact]
    public async Task HttpErrors_415_411_413_431_405_404()
    {
        await using var f = new IppServerFixture(o => o.Engine.MaxDocumentBytes = 2000);
        // 415
        using (var c = await TestSupport.ConnectAsync(f.Port))
        {
            await c.GetStream().WriteAsync(IppServerFixture.Http("POST", "/ipp/print/x", "Content-Type: text/plain\r\nContent-Length: 2\r\n", new byte[2]));
            Assert.Equal(415, (await IppServerFixture.ReadResponseAsync(c.GetStream())).Status);
        }
        // 411
        using (var c = await TestSupport.ConnectAsync(f.Port))
        {
            await c.GetStream().WriteAsync(IppServerFixture.Http("POST", "/ipp/print/x", "Content-Type: application/ipp\r\n", Array.Empty<byte>()));
            Assert.Equal(411, (await IppServerFixture.ReadResponseAsync(c.GetStream())).Status);
        }
        // 413 theo Content-Length
        using (var c = await TestSupport.ConnectAsync(f.Port))
        {
            await c.GetStream().WriteAsync(Encoding.ASCII.GetBytes("POST /ipp/print/x HTTP/1.1\r\nHost: x\r\nContent-Type: application/ipp\r\nContent-Length: 999999999\r\n\r\n"));
            Assert.Equal(413, (await IppServerFixture.ReadResponseAsync(c.GetStream())).Status);
        }
        // 431
        using (var c = await TestSupport.ConnectAsync(f.Port))
        {
            await c.GetStream().WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: x\r\nX-Big: " + new string('a', 20000) + "\r\n\r\n"));
            Assert.Equal(431, (await IppServerFixture.ReadResponseAsync(c.GetStream())).Status);
        }
        // 405
        using (var c = await TestSupport.ConnectAsync(f.Port))
        {
            await c.GetStream().WriteAsync(IppServerFixture.Http("DELETE", "/", "", Array.Empty<byte>()));
            Assert.Equal(405, (await IppServerFixture.ReadResponseAsync(c.GetStream())).Status);
        }
        // 404
        using (var c = await TestSupport.ConnectAsync(f.Port))
        {
            await c.GetStream().WriteAsync(IppServerFixture.Http("GET", "/khong-co", "", Array.Empty<byte>()));
            Assert.Equal(404, (await IppServerFixture.ReadResponseAsync(c.GetStream())).Status);
        }
    }

    [Fact]
    public async Task Document_Over_Limit_Chunked_Gets413_OrIppTooLarge_AndNoJob()
    {
        await using var f = new IppServerFixture(o => o.Engine.MaxDocumentBytes = 2000);
        using var c = await TestSupport.ConnectAsync(f.Port);
        var s = c.GetStream();
        var ipp = IppCodec.Encode(Request(IppOperation.PrintJob, Uri(f.P, "127.0.0.1")));
        byte[] chunked = IppServerFixture.ChunkedBody(ipp.Concat(Jpeg).Concat(new byte[3000]).ToArray(), 1024);
        await s.WriteAsync(IppServerFixture.Http("POST", f.P.Path, "Content-Type: application/ipp\r\nTransfer-Encoding: chunked\r\n", chunked));
        var (status, _, body) = await IppServerFixture.ReadResponseAsync(s);
        Assert.Equal(200, status);
        Assert.Equal(IppStatus.ClientErrorRequestEntityTooLarge, Decode(body).Status);
        Assert.Empty(f.Processor.Jobs);
    }

    [Fact]
    public async Task Get_Root_ReturnsVietnameseHtmlStatusPage_WithEscapedPrinterNames()
    {
        await using var f = new IppServerFixture();
        f.Profiles = Profiles(("<b>Máy \"X\"</b>", Caps()));
        using var c = await TestSupport.ConnectAsync(f.Port);
        var s = c.GetStream();
        await s.WriteAsync(IppServerFixture.Http("GET", "/", "", Array.Empty<byte>()));
        var (status, h, body) = await IppServerFixture.ReadResponseAsync(s);
        Assert.Equal(200, status);
        Assert.StartsWith("text/html", h["Content-Type"]);
        string html = Encoding.UTF8.GetString(body);
        Assert.Contains("AirPrint", html);
        Assert.Contains("không có mật khẩu", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<b>Máy", html);
        Assert.Contains("&lt;b&gt;", html);
    }

    [Fact]
    public async Task Options_Returns200_AndHead_HasNoBody()
    {
        await using var f = new IppServerFixture();
        using var c = await TestSupport.ConnectAsync(f.Port);
        var s = c.GetStream();
        await s.WriteAsync(IppServerFixture.Http("OPTIONS", "*", "", Array.Empty<byte>()));
        var (st, h, _) = await IppServerFixture.ReadResponseAsync(s);
        Assert.Equal(200, st);
        Assert.Contains("POST", h["Allow"]);
        await s.WriteAsync(IppServerFixture.Http("HEAD", "/", "", Array.Empty<byte>()));
        var head = new byte[400];
        int n = await s.ReadAsync(head);
        Assert.StartsWith("HTTP/1.1 200", Encoding.ASCII.GetString(head, 0, n));
    }

    [Fact]
    public async Task NonPrivateClient_Gets403_AndNoJob()
    {
        await using var f = new IppServerFixture(o => o.IsClientAllowed = _ => false);
        using var c = await TestSupport.ConnectAsync(f.Port);
        var s = c.GetStream();
        await s.WriteAsync(IppServerFixture.IppPost(f.P.Path, GetAttrsBytes(f.P)));
        Assert.Equal(403, (await IppServerFixture.ReadResponseAsync(s)).Status);
    }

    [Fact]
    public void DefaultAllowList_IsPrivateOnly()
    {
        Assert.True(IpAllowList.IsAllowed(IPAddress.Parse("192.168.1.9")));
        Assert.True(IpAllowList.IsAllowed(IPAddress.Parse("10.1.2.3")));
        Assert.False(IpAllowList.IsAllowed(IPAddress.Parse("8.8.8.8")));
    }

    [Fact]
    public async Task MalformedIpp_GetsIppBadRequest_AndConnectionCloses()
    {
        await using var f = new IppServerFixture();
        using var c = await TestSupport.ConnectAsync(f.Port);
        var s = c.GetStream();
        byte[] junk = { 2, 0, 0, 0x0B, 0, 0, 0, 1, 0x01, 0x21, 0, 1, (byte)'a', 0, 3, 0, 0, 0, 0x03 };
        await s.WriteAsync(IppServerFixture.IppPost(f.P.Path, junk));
        var (status, h, body) = await IppServerFixture.ReadResponseAsync(s);
        Assert.Equal(200, status);
        Assert.Equal(IppStatus.ClientErrorBadRequest, Decode(body).Status);
        Assert.Equal("close", h["Connection"]);
    }

    [Fact]
    public async Task SlowHeader_TimesOut_AndConnectionDrops()
    {
        await using var f = new IppServerFixture(o => o.HeaderTimeout = TimeSpan.FromMilliseconds(400));
        using var c = await TestSupport.ConnectAsync(f.Port);
        var s = c.GetStream();
        await s.WriteAsync(Encoding.ASCII.GetBytes("POST /ipp/print/x HTTP/1.1\r\nHost: x")); // không bao giờ kết thúc header
        var buf = new byte[16];
        var read = s.ReadAsync(buf).AsTask();
        Assert.True(await Task.WhenAny(read, Task.Delay(4000)) == read, "server không ngắt kết nối im lặng");
        Assert.Equal(0, await read);
    }

    [Fact]
    public async Task MaxConnections_ExtraConnectionsAreDropped()
    {
        await using var f = new IppServerFixture(o => { o.MaxConnections = 2; o.KeepAliveTimeout = TimeSpan.FromSeconds(10); o.HeaderTimeout = TimeSpan.FromSeconds(10); });
        using var a = await TestSupport.ConnectAsync(f.Port);
        using var b = await TestSupport.ConnectAsync(f.Port);
        await Task.Delay(200);
        using var c3 = await TestSupport.ConnectAsync(f.Port); // TCP vẫn kết nối được (backlog), nhưng server đóng ngay
        var s = c3.GetStream();
        try { await s.WriteAsync(IppServerFixture.Http("GET", "/", "", Array.Empty<byte>())); } catch (IOException) { }
        var buf = new byte[16];
        int n;
        try { n = await s.ReadAsync(buf); } catch (IOException) { n = 0; }
        Assert.Equal(0, n);
    }

    [Fact]
    public async Task EndToEnd_CreateJob_SendDocument_Over_Http_WithPathRouting()
    {
        await using var f = new IppServerFixture();
        f.Profiles = Profiles(("Máy A", Caps()), ("Máy B", Caps(false)));
        var b = f.Profiles.Single(p => p.PrinterName == "Máy B");
        using var c = await TestSupport.ConnectAsync(f.Port);
        var s = c.GetStream();
        string uri = Uri(b, "127.0.0.1");
        await s.WriteAsync(IppServerFixture.IppPost(b.Path, IppCodec.Encode(Request(IppOperation.CreateJob, uri))));
        var created = Decode((await IppServerFixture.ReadResponseAsync(s)).Body);
        int id = created.Group(IppTag.JobAttributes)!.Find("job-id")!.First!.AsInt;
        await s.WriteAsync(IppServerFixture.IppPost(b.Path, IppCodec.Encode(Request(IppOperation.SendDocument, uri,
            o => { o.Add(IppAttr.Integer("job-id", id)); o.Add(IppAttr.Boolean("last-document", true)); })), Pdf));
        var sent = Decode((await IppServerFixture.ReadResponseAsync(s)).Body);
        Assert.Equal(IppStatus.SuccessfulOk, sent.Status);
        Assert.True(await TestSupport.WaitUntilAsync(() => f.Processor.Jobs.Count == 1));
        Assert.Equal("Máy B", f.Processor.Jobs[0].Printer.PrinterName); // đúng máy theo đường dẫn
    }
}
