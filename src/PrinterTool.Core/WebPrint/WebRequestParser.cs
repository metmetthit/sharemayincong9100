using System.Text;
using PrinterTool.Core.Server;

namespace PrinterTool.Core.WebPrint;

public enum WebRoute { Index, Status, Login, Upload }

/// <summary>Request đã kiểm tra hợp lệ. ContentLength = 0 với GET.</summary>
public sealed record WebRequest(
    WebRoute Route, string Method, string Path, string? Printer, int Copies, string? FileName,
    long ContentLength, bool ExpectContinue, string? SessionToken);

/// <summary>StatusCode 0 = hợp lệ; ngược lại là mã HTTP lỗi + thông báo tiếng Việt.</summary>
public sealed record WebParseResult(int StatusCode, string? Error, WebRequest? Request, string? Allow = null)
{
    public bool Ok => StatusCode == 0;
    public static WebParseResult Fail(int code, string error, string? allow = null) => new(code, error, null, allow);
}

/// <summary>
/// Parser HTTP/1.0-1.1 tối giản và nghiêm ngặt cho cổng In qua QR (D30). Thuần — không I/O, test được.
/// Route: GET /, GET /status, POST /login, POST /upload?printer=..&amp;copies=..
/// </summary>
public static class WebRequestParser
{
    public const int MaxHeadBytes = 16 * 1024;
    public const long MaxUploadBytes = 30L * 1024 * 1024;
    public const int MaxLoginBodyBytes = 1024;
    public const int MinCopies = 1, MaxCopies = 20;
    public const string SessionCookieName = "pt_session";
    public const int MaxHeaderLines = 100;

    public static WebParseResult Parse(string head)
    {
        if (head.Length > MaxHeadBytes) return WebParseResult.Fail(431, "Request quá lớn.");
        foreach (char c in head)
            if (c == '\0' || (c < 0x20 && c is not ('\r' or '\n' or '\t')) || c == 0x7F)
                return WebParseResult.Fail(400, "Ký tự điều khiển không hợp lệ.");

        // Cắt tới hết phần header (trước dòng trống).
        int end = head.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        string block = end >= 0 ? head[..end] : head.TrimEnd('\r', '\n');
        string[] lines = block.Split("\r\n");
        string line = lines[0];
        if (line.Length == 0) return WebParseResult.Fail(400, "Dòng yêu cầu rỗng.");
        // CR/LF lẻ (không thành cặp CRLF) trong bất kỳ dòng nào = nguy cơ request smuggling.
        if (lines.Any(l => l.Contains('\n') || l.Contains('\r'))) return WebParseResult.Fail(400, "Dòng yêu cầu sai định dạng.");

        string[] parts = line.Split(' ');
        if (parts.Length != 3 || parts.Any(p => p.Length == 0)) return WebParseResult.Fail(400, "Dòng yêu cầu sai định dạng.");
        string method = parts[0], target = parts[1], version = parts[2];
        if (version is not ("HTTP/1.0" or "HTTP/1.1")) return WebParseResult.Fail(505, "Phiên bản HTTP không được hỗ trợ.");
        if (method is not ("GET" or "POST")) return WebParseResult.Fail(405, "Chỉ hỗ trợ GET và POST.", "GET, POST");

        if (target.Length > 2048 || !target.StartsWith('/') || target.StartsWith("//", StringComparison.Ordinal))
            return WebParseResult.Fail(400, "Đường dẫn không hợp lệ.");
        if (target.Contains('\\') || target.Contains('#')) return WebParseResult.Fail(400, "Đường dẫn không hợp lệ.");

        string rawPath = target, rawQuery = "";
        int q = target.IndexOf('?');
        if (q >= 0) { rawPath = target[..q]; rawQuery = target[(q + 1)..]; }

        string? path = Decode(rawPath, plusIsSpace: false);
        if (path is null || !IsSafePath(path)) return WebParseResult.Fail(400, "Đường dẫn không hợp lệ.");

        WebRoute route;
        string allowed;
        switch (path)
        {
            case "/": route = WebRoute.Index; allowed = "GET"; break;
            case "/status": route = WebRoute.Status; allowed = "GET"; break;
            case "/login": route = WebRoute.Login; allowed = "POST"; break;
            case "/upload": route = WebRoute.Upload; allowed = "POST"; break;
            default: return WebParseResult.Fail(404, "Không tìm thấy.");
        }
        if (method != allowed) return WebParseResult.Fail(405, $"Đường dẫn này chỉ nhận {allowed}.", allowed);

        // ---- query
        string? printer = null;
        int copies = MinCopies;
        if (route == WebRoute.Upload)
        {
            var qs = ParseQuery(rawQuery, out string? qerr);
            if (qs is null) return WebParseResult.Fail(400, qerr!);
            foreach (string k in qs.Keys)
                if (k is not ("printer" or "copies")) return WebParseResult.Fail(400, $"Tham số lạ: {k}.");
            if (!qs.TryGetValue("printer", out printer) || string.IsNullOrWhiteSpace(printer))
                return WebParseResult.Fail(400, "Thiếu tên máy in.");
            if (!HttpRequestParser.IsSafePrinterName(printer)) return WebParseResult.Fail(400, "Tên máy in không hợp lệ.");
            if (qs.TryGetValue("copies", out string? cs))
            {
                if (!int.TryParse(cs, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out copies) || copies is < MinCopies or > MaxCopies)
                    return WebParseResult.Fail(400, $"Số bản phải từ {MinCopies} đến {MaxCopies}.");
            }
        }
        else if (rawQuery.Length > 0) return WebParseResult.Fail(400, "Đường dẫn này không nhận tham số.");

        // ---- header
        if (lines.Length - 1 > MaxHeaderLines) return WebParseResult.Fail(431, "Quá nhiều header.");
        var h = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 1; i < lines.Length; i++)
        {
            string l = lines[i];
            if (l.Length == 0) continue;
            if (l[0] is ' ' or '\t') return WebParseResult.Fail(400, "Header gập dòng không được hỗ trợ.");
            int colon = l.IndexOf(':');
            if (colon <= 0) return WebParseResult.Fail(400, "Header sai định dạng.");
            string name = l[..colon];
            if (!IsToken(name)) return WebParseResult.Fail(400, "Tên header không hợp lệ.");
            string value = l[(colon + 1)..].Trim(' ', '\t');
            string key = name.ToLowerInvariant();
            if (h.TryGetValue(key, out string? prev))
            {
                if (key == "cookie") { h[key] = prev + "; " + value; continue; }
                if (key is "content-length" or "transfer-encoding" or "x-file-name" or "host" or "expect" && prev != value)
                    return WebParseResult.Fail(400, $"Header {name} bị lặp và khác nhau.");
                continue;
            }
            h[key] = value;
        }

        // ---- body / Content-Length
        long contentLength = 0;
        bool expect = h.TryGetValue("expect", out string? ex) && ex.Equals("100-continue", StringComparison.OrdinalIgnoreCase);
        if (method == "GET")
        {
            if (h.ContainsKey("transfer-encoding")) return WebParseResult.Fail(400, "GET không được có body.");
            if (h.TryGetValue("content-length", out string? gcl) && gcl != "0") return WebParseResult.Fail(400, "GET không được có body.");
        }
        else
        {
            if (h.ContainsKey("transfer-encoding"))
                return WebParseResult.Fail(411, "Cần Content-Length (không hỗ trợ gửi theo từng khúc / chunked).");
            if (!h.TryGetValue("content-length", out string? cl) || cl.Length == 0)
                return WebParseResult.Fail(411, "Thiếu Content-Length.");
            if (cl.Length > 18 || !cl.All(char.IsAsciiDigit) || !long.TryParse(cl, out contentLength))
                return WebParseResult.Fail(400, "Content-Length không hợp lệ.");
            long max = route == WebRoute.Upload ? MaxUploadBytes : MaxLoginBodyBytes;
            if (contentLength > max)
                return WebParseResult.Fail(413, route == WebRoute.Upload
                    ? $"File quá lớn (tối đa {MaxUploadBytes / (1024 * 1024)} MB)." : "Dữ liệu quá lớn.");
            if (route == WebRoute.Upload && contentLength == 0) return WebParseResult.Fail(400, "File rỗng.");
        }

        // ---- X-File-Name (bắt buộc với upload: cũng là chốt chặn CSRF vì form chéo trang không đặt được header tuỳ ý)
        string? fileName = null;
        if (route == WebRoute.Upload)
        {
            if (!h.TryGetValue("x-file-name", out string? rawName) || rawName.Length == 0)
                return WebParseResult.Fail(400, "Thiếu header X-File-Name.");
            string? dec = Decode(rawName, plusIsSpace: false);
            if (dec is null) return WebParseResult.Fail(400, "X-File-Name mã hoá sai.");
            fileName = SanitizeFileName(dec);
        }

        string? token = null;
        if (h.TryGetValue("cookie", out string? cookie)) token = FindCookie(cookie, SessionCookieName);
        if (token is not null && !SessionStore.IsWellFormed(token)) token = null;

        return new WebParseResult(0, null, new WebRequest(route, method, path, printer, copies, fileName, contentLength, expect, token));
    }

    // ------------------------------------------------------------------ tiện ích

    private static bool IsToken(string s)
    {
        foreach (char c in s)
        {
            bool ok = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.' or '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '^' or '`' or '|' or '~';
            if (!ok) return false;
        }
        return s.Length > 0;
    }

    /// <summary>Giải mã %xx (UTF-8); null nếu %xx sai/không phải UTF-8 hợp lệ.</summary>
    internal static string? Decode(string s, bool plusIsSpace)
    {
        var bytes = new List<byte>(s.Length);
        var utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        try
        {
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '%')
                {
                    if (i + 2 >= s.Length || !Uri.IsHexDigit(s[i + 1]) || !Uri.IsHexDigit(s[i + 2])) return null;
                    bytes.Add(Convert.ToByte(s.Substring(i + 1, 2), 16));
                    i += 2;
                }
                else if (c == '+' && plusIsSpace) bytes.Add((byte)' ');
                else if (c < 0x80) bytes.Add((byte)c);
                else
                {
                    // Ký tự không-ASCII gõ thẳng (cặp surrogate giữ nguyên cặp).
                    int len = char.IsHighSurrogate(c) && i + 1 < s.Length ? 2 : 1;
                    bytes.AddRange(utf8.GetBytes(s.Substring(i, len)));
                    i += len - 1;
                }
            }
            return utf8.GetString(bytes.ToArray());
        }
        catch (ArgumentException) { return null; } // không phải UTF-8 hợp lệ
    }

    /// <summary>Đường dẫn sau giải mã: không "..", "." đứng riêng, không \\, không ký tự điều khiển.</summary>
    private static bool IsSafePath(string path)
    {
        if (path.Length == 0 || path[0] != '/') return false;
        foreach (char c in path) if (c < 0x20 || c == 0x7F || c == '\\') return false;
        foreach (string seg in path.Split('/'))
            if (seg is ".." or ".") return false;
        return true;
    }

    private static Dictionary<string, string>? ParseQuery(string raw, out string? error)
    {
        error = null;
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (raw.Length == 0) return d;
        foreach (string pair in raw.Split('&'))
        {
            if (pair.Length == 0) continue;
            int eq = pair.IndexOf('=');
            string k = eq < 0 ? pair : pair[..eq];
            string v = eq < 0 ? "" : pair[(eq + 1)..];
            string? dk = Decode(k, true), dv = Decode(v, true);
            if (dk is null || dv is null) { error = "Tham số mã hoá sai."; return null; }
            if (!d.TryAdd(dk, dv)) { error = $"Tham số {dk} bị lặp."; return null; }
        }
        return d;
    }

    private static string? FindCookie(string header, string name)
    {
        foreach (string part in header.Split(';'))
        {
            string p = part.Trim();
            if (p.StartsWith(name + "=", StringComparison.Ordinal)) return p[(name.Length + 1)..];
        }
        return null;
    }

    /// <summary>Tên file hiển thị/log: bỏ ký tự điều khiển, dấu phân cách đường dẫn và ký tự cấm; tối đa 100 ký tự; rỗng → "tai-lieu".</summary>
    public static string SanitizeFileName(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (c < 0x20 || c == 0x7F || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '�') continue;
            sb.Append(c);
        }
        string s = sb.ToString().Trim().Trim('.').Trim();
        if (s.Length > 100)
        {
            string ext = Path.GetExtension(s);
            if (ext.Length > 10) ext = "";
            s = s[..(100 - ext.Length)] + ext;
        }
        return s.Length == 0 ? "tai-lieu" : s;
    }
}
