using System.Globalization;
using System.Text;

namespace PrinterTool.Core.Ipp;

/// <summary>Lỗi giao thức HTTP của máy khách (Status = mã HTTP nên trả; 0 = chỉ đóng kết nối).</summary>
public sealed class HttpProtocolException : IOException
{
    public int Status { get; }
    public HttpProtocolException(int status, string message) : base(message) { Status = status; }
}

/// <summary>Dòng yêu cầu + header đã phân tích.</summary>
public sealed class HttpHead
{
    public string Method { get; init; } = "";
    public string Target { get; init; } = "";
    public string Version { get; init; } = "HTTP/1.1";
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Get(string name) => Headers.TryGetValue(name, out var v) ? v : null;

    public bool IsHttp11 => Version == "HTTP/1.1";

    /// <summary>Đường dẫn của target (bỏ query và "http://host" nếu là dạng tuyệt đối).</summary>
    public string Path
    {
        get
        {
            string t = Target;
            if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                int s = t.IndexOf('/', t.IndexOf("://", StringComparison.Ordinal) + 3);
                t = s < 0 ? "/" : t[s..];
            }
            int q = t.IndexOfAny(new[] { '?', '#' });
            return q >= 0 ? t[..q] : t;
        }
    }

    /// <summary>Máy khách muốn giữ kết nối? (HTTP/1.1 mặc định có; 1.0 phải khai keep-alive.)</summary>
    public bool KeepAlive
    {
        get
        {
            string c = (Get("Connection") ?? "").ToLowerInvariant();
            if (c.Contains("close")) return false;
            return IsHttp11 || c.Contains("keep-alive");
        }
    }

    /// <summary>Phân tích phần đầu (đã cắt tại "\r\n\r\n"). Ném <see cref="HttpProtocolException"/> khi sai.</summary>
    public static HttpHead Parse(string text)
    {
        var lines = text.Split("\r\n");
        var rl = lines[0].Split(' ');
        if (rl.Length != 3 || rl[0].Length == 0 || rl[1].Length == 0) throw new HttpProtocolException(400, "Dòng yêu cầu sai.");
        if (!rl[2].StartsWith("HTTP/1.", StringComparison.Ordinal) || rl[2].Length != 8)
            throw new HttpProtocolException(505, "Chỉ hỗ trợ HTTP/1.0 và 1.1.");
        foreach (char c in rl[0]) if (c is < 'A' or > 'Z') throw new HttpProtocolException(400, "Phương thức sai.");
        var h = new HttpHead { Method = rl[0], Target = rl[1], Version = rl[2] };
        for (int i = 1; i < lines.Length; i++)
        {
            string l = lines[i];
            if (l.Length == 0) continue;
            if (l[0] is ' ' or '\t') throw new HttpProtocolException(400, "Header gập dòng không được hỗ trợ.");
            int c = l.IndexOf(':');
            if (c <= 0) throw new HttpProtocolException(400, "Header sai.");
            string name = l[..c], value = l[(c + 1)..].Trim();
            if (name.Any(ch => ch <= ' ' || ch >= 0x7F)) throw new HttpProtocolException(400, "Tên header sai.");
            if (h.Headers.TryGetValue(name, out var old))
            {
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && old != value)
                    throw new HttpProtocolException(400, "Content-Length mâu thuẫn.");
                h.Headers[name] = name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ? value : old + ", " + value;
            }
            else h.Headers[name] = value;
        }
        return h;
    }

    /// <summary>Content-Length đã kiểm tra: null nếu thiếu; ném 400 nếu không phải số không âm.</summary>
    public long? ContentLength()
    {
        string? v = Get("Content-Length");
        if (v is null) return null;
        if (!long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out long n)) throw new HttpProtocolException(400, "Content-Length sai.");
        return n;
    }

    /// <summary>Transfer-Encoding: chunked? Mã hoá khác → 501.</summary>
    public bool IsChunked()
    {
        string? te = Get("Transfer-Encoding");
        if (te is null) return false;
        if (te.Trim().Equals("chunked", StringComparison.OrdinalIgnoreCase)) return true;
        throw new HttpProtocolException(501, "Transfer-Encoding không hỗ trợ.");
    }
}

/// <summary>
/// Luồng kết nối có đệm: đọc socket có thời hạn "im lặng", giữ lại byte đọc thừa (đầu yêu cầu kế tiếp khi keep-alive).
/// Cũng là nơi tìm "\r\n\r\n" của phần đầu HTTP.
/// </summary>
public sealed class HttpConnection : Stream
{
    private readonly Stream _net;
    private readonly byte[] _buf = new byte[32 * 1024];
    private int _pos, _len;
    private readonly TimeSpan _idle;

    public HttpConnection(Stream net, TimeSpan idleTimeout) { _net = net; _idle = idleTimeout; }

    public int Buffered => _len - _pos;

    private async ValueTask<int> RawReadAsync(Memory<byte> dst, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { return await _net.ReadAsync(dst, cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("Máy khách im lặng quá lâu."); }
    }

    /// <summary>Đọc phần đầu HTTP. null = máy khách đóng kết nối sạch trước khi gửi gì. 431 nếu quá <paramref name="maxHead"/>.</summary>
    public async Task<string?> ReadHeadAsync(int maxHead, TimeSpan firstByteTimeout, TimeSpan headTimeout, CancellationToken ct)
    {
        DateTime? deadline = null;
        while (true)
        {
            // Bỏ CRLF thừa trước dòng yêu cầu (RFC 9112 2.2).
            while (_pos < _len && (_buf[_pos] == '\r' || _buf[_pos] == '\n')) _pos++;
            int idx = IndexOfTerminator();
            if (idx >= 0)
            {
                int headLen = idx - _pos;
                if (headLen > maxHead) throw new HttpProtocolException(431, "Header quá lớn.");
                string s = Encoding.Latin1.GetString(_buf, _pos, headLen);
                _pos = idx + 4;
                return s;
            }
            if (_len - _pos > maxHead) throw new HttpProtocolException(431, "Header quá lớn.");
            if (_pos > 0 && _len == _buf.Length) { Buffer.BlockCopy(_buf, _pos, _buf, 0, _len - _pos); _len -= _pos; _pos = 0; }
            if (_len == _buf.Length) throw new HttpProtocolException(431, "Header quá lớn.");
            if (_pos == _len) { _pos = _len = 0; }
            TimeSpan t = firstByteTimeout;
            if (_len - _pos > 0)
            {
                deadline ??= DateTime.UtcNow + headTimeout;
                t = deadline.Value - DateTime.UtcNow;
                if (t <= TimeSpan.Zero) throw new TimeoutException("Gửi header quá chậm.");
            }
            int n = await RawReadAsync(_buf.AsMemory(_len), t, ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (_len - _pos == 0) return null;
                throw new HttpProtocolException(0, "Kết nối đóng giữa phần đầu.");
            }
            _len += n;
        }
    }

    private int IndexOfTerminator()
    {
        for (int i = _pos; i + 3 < _len; i++)
            if (_buf[i] == '\r' && _buf[i + 1] == '\n' && _buf[i + 2] == '\r' && _buf[i + 3] == '\n') return i;
        return -1;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        if (destination.Length == 0) return 0;
        if (_pos < _len)
        {
            int n = Math.Min(destination.Length, _len - _pos);
            _buf.AsMemory(_pos, n).CopyTo(destination);
            _pos += n;
            return n;
        }
        _pos = _len = 0;
        if (destination.Length >= _buf.Length) return await RawReadAsync(destination, _idle, cancellationToken).ConfigureAwait(false);
        int got = await RawReadAsync(_buf, _idle, cancellationToken).ConfigureAwait(false);
        if (got == 0) return 0;
        _len = got;
        int m = Math.Min(destination.Length, got);
        _buf.AsMemory(0, m).CopyTo(destination);
        _pos = m;
        return m;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// Thân yêu cầu HTTP: Content-Length hoặc Transfer-Encoding: chunked (RFC 9112 7.1). Đọc tới hết thân thì trả 0 và <see cref="Completed"/> = true.
/// Quá <c>maxBytes</c> → HttpProtocolException(413). Đứt giữa chừng → HttpProtocolException(0).
/// </summary>
public sealed class HttpBodyStream : Stream
{
    private enum State { ChunkSize, ChunkData, ChunkEnd, Done }

    private readonly Stream _src;
    private readonly bool _chunked;
    private readonly long _max;
    private long _remaining;
    private long _chunkLeft;
    private State _state;
    private readonly byte[] _one = new byte[1];

    public bool Completed { get; private set; }
    public long TotalRead { get; private set; }

    public HttpBodyStream(Stream source, long? contentLength, bool chunked, long maxBytes)
    {
        _src = source;
        _chunked = chunked;
        _max = maxBytes;
        _remaining = contentLength ?? 0;
        _state = chunked ? State.ChunkSize : State.Done;
        if (!chunked && _remaining == 0) Completed = true;
    }

    private async ValueTask<int> ReadByteAsync(CancellationToken ct)
    {
        int n = await _src.ReadAsync(_one.AsMemory(0, 1), ct).ConfigureAwait(false);
        if (n == 0) throw new HttpProtocolException(0, "Kết nối đóng giữa thân yêu cầu.");
        return _one[0];
    }

    private async ValueTask<string> ReadLineAsync(CancellationToken ct)
    {
        var sb = new StringBuilder();
        while (true)
        {
            int b = await ReadByteAsync(ct).ConfigureAwait(false);
            if (b == '\n')
            {
                if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                return sb.ToString();
            }
            sb.Append((char)b);
            if (sb.Length > 1024) throw new HttpProtocolException(400, "Dòng chunk quá dài.");
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        if (Completed || destination.Length == 0) return 0;
        if (!_chunked)
        {
            int want = (int)Math.Min(destination.Length, _remaining);
            int n = await _src.ReadAsync(destination[..want], cancellationToken).ConfigureAwait(false);
            if (n == 0) throw new HttpProtocolException(0, "Kết nối đóng giữa thân yêu cầu.");
            _remaining -= n;
            Count(n);
            if (_remaining == 0) Completed = true;
            return n;
        }
        while (true)
        {
            switch (_state)
            {
                case State.ChunkSize:
                {
                    string line = await ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    int semi = line.IndexOf(';');
                    string hex = (semi >= 0 ? line[..semi] : line).Trim();
                    if (hex.Length == 0 || hex.Length > 15 || !long.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long size) || size < 0)
                        throw new HttpProtocolException(400, "Kích thước chunk sai.");
                    if (size == 0)
                    {
                        // Trailer: các dòng tới dòng trống.
                        int guard = 0;
                        while ((await ReadLineAsync(cancellationToken).ConfigureAwait(false)).Length > 0)
                            if (++guard > 100) throw new HttpProtocolException(400, "Trailer quá dài.");
                        _state = State.Done;
                        Completed = true;
                        return 0;
                    }
                    if (TotalRead + size > _max) throw new HttpProtocolException(413, "Thân yêu cầu quá lớn.");
                    _chunkLeft = size;
                    _state = State.ChunkData;
                    break;
                }
                case State.ChunkData:
                {
                    int want = (int)Math.Min(destination.Length, _chunkLeft);
                    int n = await _src.ReadAsync(destination[..want], cancellationToken).ConfigureAwait(false);
                    if (n == 0) throw new HttpProtocolException(0, "Kết nối đóng giữa chunk.");
                    _chunkLeft -= n;
                    Count(n);
                    if (_chunkLeft == 0) _state = State.ChunkEnd;
                    return n;
                }
                case State.ChunkEnd:
                {
                    int a = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
                    int b = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
                    if (a != '\r' || b != '\n') throw new HttpProtocolException(400, "Thiếu CRLF sau chunk.");
                    _state = State.ChunkSize;
                    break;
                }
                default:
                    Completed = true;
                    return 0;
            }
        }
    }

    private void Count(int n)
    {
        TotalRead += n;
        if (TotalRead > _max) throw new HttpProtocolException(413, "Thân yêu cầu quá lớn.");
    }

    /// <summary>Đọc bỏ phần còn lại (tối đa tới giới hạn tổng) để có thể dùng tiếp kết nối.</summary>
    public async Task DrainAsync(CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        while (!Completed && await ReadAsync(buf, ct).ConfigureAwait(false) > 0) { }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Luồng: các byte đã đọc thừa trước, rồi tới luồng gốc.</summary>
public sealed class PrefixedStream : Stream
{
    private readonly byte[] _prefix;
    private int _pos;
    private readonly Stream _rest;

    public PrefixedStream(byte[] prefix, Stream rest) { _prefix = prefix; _rest = rest; }

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        if (_pos < _prefix.Length)
        {
            int n = Math.Min(destination.Length, _prefix.Length - _pos);
            _prefix.AsMemory(_pos, n).CopyTo(destination);
            _pos += n;
            return n;
        }
        return await _rest.ReadAsync(destination, cancellationToken).ConfigureAwait(false);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
