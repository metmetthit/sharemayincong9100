namespace PrinterTool.Core.Infrastructure;

/// <summary>
/// Bộ nhớ đệm nhỏ có hạn dùng: giá trị tính một lần rồi dùng lại tới khi hết <c>ttl</c>. Dùng cho thông số máy in
/// (hỏi driver mỗi lần tốn 0,1–0,5 s) và thuộc tính IPP. An toàn đa luồng; hàm tạo giá trị chạy NGOÀI khoá
/// (hai luồng cùng lúc có thể cùng tính — chấp nhận được, kết quả cuối cùng thắng).
/// </summary>
public sealed class TtlCache<TKey, TValue> where TKey : notnull
{
    private readonly object _gate = new();
    private readonly Dictionary<TKey, (TValue Value, DateTimeOffset Expires)> _map = new();
    private readonly TimeSpan _ttl;
    private readonly Func<DateTimeOffset> _clock;
    private readonly int _maxEntries;

    public TtlCache(TimeSpan ttl, Func<DateTimeOffset>? clock = null, int maxEntries = 64)
    {
        if (ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(ttl));
        _ttl = ttl;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _maxEntries = Math.Max(1, maxEntries);
    }

    public int Count { get { lock (_gate) return _map.Count; } }

    /// <param name="cacheIf">Chỉ nhớ giá trị khi điều kiện đúng (vd không nhớ kết quả null do lỗi tạm thời → lần sau thử lại ngay).</param>
    public TValue GetOrAdd(TKey key, Func<TKey, TValue> factory, Func<TValue, bool>? cacheIf = null)
    {
        var now = _clock();
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var e) && e.Expires > now) return e.Value;
        }
        TValue value = factory(key);
        if (cacheIf is not null && !cacheIf(value)) return value;
        lock (_gate)
        {
            if (_map.Count >= _maxEntries && !_map.ContainsKey(key))
            {
                // Bỏ các mục đã hết hạn; nếu vẫn đầy thì bỏ mục sắp hết hạn nhất.
                foreach (var k in _map.Where(kv => kv.Value.Expires <= now).Select(kv => kv.Key).ToList()) _map.Remove(k);
                if (_map.Count >= _maxEntries) _map.Remove(_map.OrderBy(kv => kv.Value.Expires).First().Key);
            }
            _map[key] = (value, _clock() + _ttl);
        }
        return value;
    }

    public void Invalidate(TKey key) { lock (_gate) _map.Remove(key); }

    public void Clear() { lock (_gate) _map.Clear(); }
}
