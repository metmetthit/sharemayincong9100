using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace PrinterTool.Core.WebPrint;

/// <summary>
/// Khoá theo khoá (IP máy khách): sai PIN <see cref="MaxFailures"/> lần → khoá <see cref="LockDuration"/>.
/// Lớp thuần (đồng hồ truyền vào được) và an toàn đa luồng.
/// </summary>
public sealed class PinLockout
{
    public int MaxFailures { get; }
    public TimeSpan LockDuration { get; }
    /// <summary>Số lần sai tính trong cửa sổ này; im lặng quá lâu thì bộ đếm về 0.</summary>
    public TimeSpan FailureWindow { get; }

    private readonly Func<DateTime> _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _map = new(StringComparer.Ordinal);
    private const int MaxTracked = 4096;

    private sealed class Entry
    {
        public int Failures;
        public DateTime LastFailure;
        public DateTime LockedUntil = DateTime.MinValue;
    }

    public PinLockout(Func<DateTime>? clock = null, int maxFailures = 5, TimeSpan? lockDuration = null, TimeSpan? failureWindow = null)
    {
        _clock = clock ?? (() => DateTime.UtcNow);
        MaxFailures = maxFailures;
        LockDuration = lockDuration ?? TimeSpan.FromMinutes(10);
        FailureWindow = failureWindow ?? TimeSpan.FromMinutes(30);
    }

    /// <summary>Đang bị khoá? <paramref name="remaining"/> = thời gian còn lại.</summary>
    public bool IsLocked(string key, out TimeSpan remaining)
    {
        lock (_gate)
        {
            remaining = TimeSpan.Zero;
            if (!_map.TryGetValue(key, out var e)) return false;
            var now = _clock();
            if (e.LockedUntil > now) { remaining = e.LockedUntil - now; return true; }
            return false;
        }
    }

    /// <summary>Ghi nhận một lần sai. Trả true nếu lần này làm bị khoá. Số lần còn lại xem <see cref="RemainingAttempts"/>.</summary>
    public bool RecordFailure(string key)
    {
        lock (_gate)
        {
            var now = _clock();
            if (_map.Count >= MaxTracked) Prune(now);
            if (!_map.TryGetValue(key, out var e)) _map[key] = e = new Entry();
            if (e.LockedUntil > now) return true; // đang khoá: không gia hạn
            if (e.Failures > 0 && now - e.LastFailure > FailureWindow) e.Failures = 0;
            e.Failures++;
            e.LastFailure = now;
            if (e.Failures >= MaxFailures)
            {
                e.Failures = 0;
                e.LockedUntil = now + LockDuration;
                return true;
            }
            return false;
        }
    }

    /// <summary>Số lần thử sai còn được phép trước khi bị khoá.</summary>
    public int RemainingAttempts(string key)
    {
        lock (_gate)
        {
            if (!_map.TryGetValue(key, out var e)) return MaxFailures;
            if (e.Failures > 0 && _clock() - e.LastFailure > FailureWindow) return MaxFailures;
            return Math.Max(0, MaxFailures - e.Failures);
        }
    }

    /// <summary>Đúng PIN → xoá bộ đếm của IP này.</summary>
    public void RecordSuccess(string key)
    {
        lock (_gate) _map.Remove(key);
    }

    private void Prune(DateTime now)
    {
        foreach (var k in _map.Where(kv => kv.Value.LockedUntil <= now && now - kv.Value.LastFailure > FailureWindow).Select(kv => kv.Key).ToList())
            _map.Remove(k);
        if (_map.Count >= MaxTracked) _map.Clear(); // bị tấn công bằng vô số IP giả: thà quên còn hơn tràn bộ nhớ
    }
}

/// <summary>Phiên đăng nhập (cookie token ngẫu nhiên 128-bit, giữ trong bộ nhớ, mặc định 12 giờ).</summary>
public sealed class SessionStore
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(12);
    public TimeSpan Lifetime { get; }

    private readonly Func<DateTime> _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTime> _tokens = new(StringComparer.Ordinal);
    private const int MaxTokens = 1000;

    public SessionStore(Func<DateTime>? clock = null, TimeSpan? lifetime = null)
    {
        _clock = clock ?? (() => DateTime.UtcNow);
        Lifetime = lifetime ?? DefaultLifetime;
    }

    public int Count { get { lock (_gate) return _tokens.Count; } }

    /// <summary>Tạo token mới: 16 byte ngẫu nhiên → 32 ký tự hex thường.</summary>
    public string Create()
    {
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        lock (_gate)
        {
            var now = _clock();
            if (_tokens.Count >= MaxTokens)
            {
                foreach (var k in _tokens.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) _tokens.Remove(k);
                if (_tokens.Count >= MaxTokens)
                    _tokens.Remove(_tokens.OrderBy(kv => kv.Value).First().Key); // bỏ phiên cũ nhất
            }
            _tokens[token] = now + Lifetime;
        }
        return token;
    }

    public bool IsValid(string? token)
    {
        if (string.IsNullOrEmpty(token) || !IsWellFormed(token)) return false;
        lock (_gate)
        {
            if (!_tokens.TryGetValue(token, out var exp)) return false;
            if (exp > _clock()) return true;
            _tokens.Remove(token);
            return false;
        }
    }

    /// <summary>Xoá mọi phiên (khi đổi PIN).</summary>
    public void Clear() { lock (_gate) _tokens.Clear(); }

    public static bool IsWellFormed(string token)
    {
        if (token.Length != 32) return false;
        foreach (char c in token) if (!(c is >= '0' and <= '9' || c is >= 'a' and <= 'f')) return false;
        return true;
    }
}

/// <summary>Chỉ cho máy trong mạng nội bộ: RFC1918, 169.254/16, loopback, IPv6 link-local fe80::/10 và ULA fc00::/7.</summary>
public static class IpAllowList
{
    public static bool IsAllowed(IPAddress? ip)
    {
        if (ip is null) return false;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            else
            {
                if (IPAddress.IsLoopback(ip)) return true;
                byte[] b6 = ip.GetAddressBytes();
                if (b6[0] == 0xFE && (b6[1] & 0xC0) == 0x80) return true; // fe80::/10 link-local
                if ((b6[0] & 0xFE) == 0xFC) return true;                  // fc00::/7 ULA
                return false;
            }
        }
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        byte[] b = ip.GetAddressBytes();
        if (b[0] == 127) return true;                          // loopback 127/8
        if (b[0] == 10) return true;                           // 10/8
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true; // 172.16/12
        if (b[0] == 192 && b[1] == 168) return true;           // 192.168/16
        if (b[0] == 169 && b[1] == 254) return true;           // link-local
        return false;
    }

    /// <summary>Chuẩn hoá địa chỉ để làm khoá khoá-IP (IPv4-mapped → IPv4).</summary>
    public static string Normalize(IPAddress ip) =>
        (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
}

public static class PinCompare
{
    /// <summary>So sánh PIN thời gian-không-đổi (băm SHA-256 hai vế rồi FixedTimeEquals để không lộ độ dài).</summary>
    public static bool Matches(string? supplied, string? expected)
    {
        byte[] a = SHA256.HashData(Encoding.UTF8.GetBytes(supplied ?? ""));
        byte[] b = SHA256.HashData(Encoding.UTF8.GetBytes(expected ?? ""));
        bool same = CryptographicOperations.FixedTimeEquals(a, b);
        return same && !string.IsNullOrEmpty(expected);
    }
}
