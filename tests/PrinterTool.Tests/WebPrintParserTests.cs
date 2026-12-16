using PrinterTool.Core.WebPrint;

namespace PrinterTool.Tests;

public class WebPrintParserTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";

    private static string Head(string requestLine, params string[] headers) =>
        requestLine + "\r\n" + string.Concat(headers.Select(h => h + "\r\n")) + "\r\n";

    private static WebRequest Ok(string head)
    {
        var r = WebRequestParser.Parse(head);
        Assert.True(r.Ok, $"{r.StatusCode} {r.Error}");
        return r.Request!;
    }

    private static int Code(string head) => WebRequestParser.Parse(head).StatusCode;

    // ------------------------------------------------------------ route

    [Fact]
    public void Get_Index_And_Status()
    {
        Assert.Equal(WebRoute.Index, Ok(Head("GET / HTTP/1.1", "Host: x")).Route);
        Assert.Equal(WebRoute.Status, Ok(Head("GET /status HTTP/1.1")).Route);
        Assert.Equal(WebRoute.Index, Ok(Head("GET / HTTP/1.0")).Route);
    }

    [Fact]
    public void Post_Login_RequiresContentLength()
    {
        var r = Ok(Head("POST /login HTTP/1.1", "Content-Length: 10"));
        Assert.Equal(WebRoute.Login, r.Route);
        Assert.Equal(10, r.ContentLength);
        Assert.Equal(411, Code(Head("POST /login HTTP/1.1")));
    }

    [Fact]
    public void Upload_Valid_ParsesPrinterCopiesFileName()
    {
        var r = Ok(Head("POST /upload?printer=HP%20LaserJet%20M15w&copies=3 HTTP/1.1", "Content-Length: 1234",
            "X-File-Name: " + Uri.EscapeDataString("Ảnh đẹp 1.jpg"), "Cookie: a=b; pt_session=" + Token));
        Assert.Equal(WebRoute.Upload, r.Route);
        Assert.Equal("HP LaserJet M15w", r.Printer);
        Assert.Equal(3, r.Copies);
        Assert.Equal(1234, r.ContentLength);
        Assert.Equal("Ảnh đẹp 1.jpg", r.FileName);
        Assert.Equal(Token, r.SessionToken);
    }

    [Fact]
    public void Upload_DefaultCopiesIsOne_PlusMeansSpace_PercentEncodedPlusIsPlus()
    {
        var r = Ok(Head("POST /upload?printer=A+B%2BC HTTP/1.1", "Content-Length: 5", "X-File-Name: a.png"));
        Assert.Equal("A B+C", r.Printer);
        Assert.Equal(1, r.Copies);
    }

    [Theory]
    [InlineData("GET /nope HTTP/1.1", 404)]
    [InlineData("GET /status/ HTTP/1.1", 404)]
    [InlineData("GET /index.html HTTP/1.1", 404)]
    [InlineData("POST / HTTP/1.1", 405)]
    [InlineData("GET /login HTTP/1.1", 405)]
    [InlineData("GET /upload HTTP/1.1", 405)]
    [InlineData("POST /status HTTP/1.1", 405)]
    [InlineData("PUT /upload HTTP/1.1", 405)]
    [InlineData("DELETE / HTTP/1.1", 405)]
    [InlineData("GET / HTTP/2.0", 505)]
    [InlineData("GET /", 400)]
    [InlineData("GET  / HTTP/1.1", 400)]
    public void RequestLine_Errors(string line, int expected) => Assert.Equal(expected, Code(Head(line)));

    [Fact]
    public void MethodNotAllowed_CarriesAllowHeaderValue()
    {
        Assert.Equal("POST", WebRequestParser.Parse(Head("GET /login HTTP/1.1")).Allow);
        Assert.Equal("GET", WebRequestParser.Parse(Head("POST / HTTP/1.1")).Allow);
    }

    // ------------------------------------------------------------ Content-Length / body

    [Fact]
    public void Upload_Chunked_Is411()
    {
        Assert.Equal(411, Code(Head("POST /upload?printer=A HTTP/1.1", "Transfer-Encoding: chunked", "X-File-Name: a.jpg")));
        Assert.Equal(411, Code(Head("POST /upload?printer=A HTTP/1.1", "Transfer-Encoding: chunked", "Content-Length: 10", "X-File-Name: a.jpg")));
    }

    [Fact]
    public void Upload_MissingContentLength_Is411() =>
        Assert.Equal(411, Code(Head("POST /upload?printer=A HTTP/1.1", "X-File-Name: a.jpg")));

    [Theory]
    [InlineData("abc")]
    [InlineData("-5")]
    [InlineData("1e3")]
    [InlineData("12 34")]
    [InlineData("99999999999999999999")]
    public void Upload_BadContentLength_Is400(string cl) =>
        Assert.Equal(400, Code(Head("POST /upload?printer=A HTTP/1.1", "Content-Length: " + cl, "X-File-Name: a.jpg")));

    [Fact]
    public void Upload_Size_Limits()
    {
        long max = 30L * 1024 * 1024;
        Assert.Equal(max, Ok(Head("POST /upload?printer=A HTTP/1.1", $"Content-Length: {max}", "X-File-Name: a.jpg")).ContentLength);
        Assert.Equal(413, Code(Head("POST /upload?printer=A HTTP/1.1", $"Content-Length: {max + 1}", "X-File-Name: a.jpg")));
        Assert.Equal(400, Code(Head("POST /upload?printer=A HTTP/1.1", "Content-Length: 0", "X-File-Name: a.jpg")));
    }

    [Fact]
    public void Login_BodyLimit() =>
        Assert.Equal(413, Code(Head("POST /login HTTP/1.1", "Content-Length: 1025")));

    [Fact]
    public void Get_WithBody_Is400()
    {
        Assert.Equal(400, Code(Head("GET / HTTP/1.1", "Content-Length: 5")));
        Assert.Equal(400, Code(Head("GET / HTTP/1.1", "Transfer-Encoding: chunked")));
        Assert.Equal(WebRoute.Index, Ok(Head("GET / HTTP/1.1", "Content-Length: 0")).Route);
    }

    [Fact]
    public void ExpectContinue_Flagged() =>
        Assert.True(Ok(Head("POST /upload?printer=A HTTP/1.1", "Content-Length: 9", "X-File-Name: a.jpg", "Expect: 100-continue")).ExpectContinue);

    // ------------------------------------------------------------ query / printer / copies

    [Theory]
    [InlineData("copies=0")]
    [InlineData("copies=21")]
    [InlineData("copies=-1")]
    [InlineData("copies=abc")]
    [InlineData("copies=")]
    [InlineData("copies=1&copies=2")]
    [InlineData("extra=1")]
    public void Upload_BadQuery_Is400(string extra) =>
        Assert.Equal(400, Code(Head($"POST /upload?printer=A&{extra} HTTP/1.1", "Content-Length: 5", "X-File-Name: a.jpg")));

    [Theory]
    [InlineData("")]
    [InlineData("?printer=")]
    [InlineData("?copies=2")]
    [InlineData("?printer=%00")]
    [InlineData("?printer=..")]
    [InlineData("?printer=a%2Fb")]
    [InlineData("?printer=a%5Cb")]
    [InlineData("?printer=%0d%0a")]
    [InlineData("?printer=%ZZ")]
    [InlineData("?printer=%FF%FE")]
    public void Upload_BadPrinter_Is400(string q) =>
        Assert.Equal(400, Code(Head($"POST /upload{q} HTTP/1.1", "Content-Length: 5", "X-File-Name: a.jpg")));

    [Fact]
    public void Copies_Boundaries()
    {
        Assert.Equal(1, Ok(Head("POST /upload?printer=A&copies=1 HTTP/1.1", "Content-Length: 5", "X-File-Name: a")).Copies);
        Assert.Equal(20, Ok(Head("POST /upload?printer=A&copies=20 HTTP/1.1", "Content-Length: 5", "X-File-Name: a")).Copies);
    }

    [Fact]
    public void QueryNotAllowedOnOtherRoutes()
    {
        Assert.Equal(400, Code(Head("GET /?a=1 HTTP/1.1")));
        Assert.Equal(400, Code(Head("POST /login?x=1 HTTP/1.1", "Content-Length: 3")));
    }

    // ------------------------------------------------------------ path traversal / syntax

    [Theory]
    [InlineData("GET /../etc/passwd HTTP/1.1")]
    [InlineData("GET /%2e%2e/secret HTTP/1.1")]
    [InlineData("GET /%2E%2E%2Fsecret HTTP/1.1")]
    [InlineData("GET /status/.. HTTP/1.1")]
    [InlineData("GET /./status HTTP/1.1")]
    [InlineData("GET //evil.com/ HTTP/1.1")]
    [InlineData("GET /status\\..\\x HTTP/1.1")]
    [InlineData("GET /a#b HTTP/1.1")]
    [InlineData("GET /%00 HTTP/1.1")]
    [InlineData("GET /%5c HTTP/1.1")]
    [InlineData("GET http://x/ HTTP/1.1")]
    [InlineData("GET * HTTP/1.1")]
    public void PathTraversalAndOddTargets_Are400(string line) => Assert.Equal(400, Code(Head(line)));

    [Fact]
    public void EncodedSlash_StillRoutesOnlyExactPaths() =>
        Assert.Equal(WebRoute.Status, Ok(Head("GET /%73tatus HTTP/1.1")).Route);

    [Fact]
    public void LongTarget_Is400() => Assert.Equal(400, Code(Head("GET /" + new string('a', 2100) + " HTTP/1.1")));

    // ------------------------------------------------------------ header hygiene

    [Fact]
    public void HeadTooLarge_Is431() =>
        Assert.Equal(431, Code(Head("GET / HTTP/1.1", "X-Pad: " + new string('a', 17 * 1024))));

    [Fact]
    public void HeadAtLimit_IsAccepted()
    {
        string pad = new('a', 16 * 1024 - 60);
        Assert.Equal(WebRoute.Index, Ok(Head("GET / HTTP/1.1", "X-Pad: " + pad)).Route);
    }

    [Theory]
    [InlineData("GET / HTTP/1.1\r\nX-A: b\u0001c\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nX-A: b\0c\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nX-A: b\nContent-Length: 5\r\n\r\n")]   // CR/LF lẻ
    [InlineData("GET / HTTP/1.1\r\n folded\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nNoColonHere\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nBad Name: x\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\nHost: x\n\n")]
    public void BadHeaders_Are400(string head) => Assert.Equal(400, Code(head));

    [Fact]
    public void ConflictingContentLength_Is400() =>
        Assert.Equal(400, Code(Head("POST /upload?printer=A HTTP/1.1", "Content-Length: 5", "Content-Length: 6", "X-File-Name: a")));

    [Fact]
    public void RepeatedSameContentLength_IsFine() =>
        Assert.Equal(5, Ok(Head("POST /upload?printer=A HTTP/1.1", "Content-Length: 5", "Content-Length: 5", "X-File-Name: a")).ContentLength);

    // ------------------------------------------------------------ X-File-Name (cũng là chốt CSRF)

    [Fact]
    public void Upload_RequiresFileNameHeader() =>
        Assert.Equal(400, Code(Head("POST /upload?printer=A HTTP/1.1", "Content-Length: 5")));

    [Fact]
    public void FileName_BadEncoding_Is400() =>
        Assert.Equal(400, Code(Head("POST /upload?printer=A HTTP/1.1", "Content-Length: 5", "X-File-Name: %E0%A4%A")));

    [Theory]
    [InlineData("..%2F..%2Fwindows%2Fsystem32%2Fx.jpg", "windowssystem32x.jpg")]
    [InlineData("a%5Cb%3Ac.png", "abc.png")]
    [InlineData("%2F", "tai-lieu")]
    [InlineData("...", "tai-lieu")]
    public void FileName_IsSanitized(string encoded, string expected) =>
        Assert.Equal(expected, Ok(Head("POST /upload?printer=A HTTP/1.1", "Content-Length: 5", "X-File-Name: " + encoded)).FileName);

    [Fact]
    public void FileName_LongIsTruncatedKeepingExtension()
    {
        string name = WebRequestParser.SanitizeFileName(new string('x', 300) + ".pdf");
        Assert.Equal(100, name.Length);
        Assert.EndsWith(".pdf", name);
    }

    // ------------------------------------------------------------ cookie

    [Theory]
    [InlineData("pt_session=short")]
    [InlineData("pt_session=ZZZZ456789abcdef0123456789abcdef")]
    [InlineData("other=0123456789abcdef0123456789abcdef")]
    [InlineData("pt_session=0123456789ABCDEF0123456789ABCDEF")]
    public void Cookie_Malformed_IsIgnored(string cookie) =>
        Assert.Null(Ok(Head("GET /status HTTP/1.1", "Cookie: " + cookie)).SessionToken);

    [Fact]
    public void Cookie_Found_AmongOthers() =>
        Assert.Equal(Token, Ok(Head("GET /status HTTP/1.1", "Cookie: x=1; pt_session=" + Token + "; y=2")).SessionToken);
}
