using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Ipp;

public readonly record struct MdnsReceived(byte[] Data, IPEndPoint From);

/// <summary>Đường truyền UDP mDNS (thật hoặc giả trong test). Một giao diện LAN IPv4.</summary>
public interface IMdnsTransport : IDisposable
{
    /// <summary>Gắn vào nhóm 224.0.0.251 trên giao diện có địa chỉ này (tạo lại socket nếu đổi). Ném SocketException nếu không mở được cổng 5353.</summary>
    void UseInterface(IPAddress address);
    ValueTask SendAsync(byte[] data, IPEndPoint destination, CancellationToken ct);
    /// <summary>Nhận gói kế tiếp; null = đã đóng.</summary>
    ValueTask<MdnsReceived?> ReceiveAsync(CancellationToken ct);
}

/// <summary>Một máy in cần quảng bá: tên instance (đã ≤ 63 byte), cổng IPP, TXT (đã dựng bởi <see cref="DnsSd.BuildTxt"/>), ghi chú cho _printer._tcp.</summary>
public sealed record MdnsPrinterEntry(string Instance, ushort Port, IReadOnlyList<(string Key, string Value)> Txt, string Note);

/// <summary>Toàn bộ thứ cần quảng bá. <see cref="Host"/> là tên máy riêng "PrinterTool-&lt;MÁY&gt;.local" (KHÔNG dùng &lt;MÁY&gt;.local — Windows tự trả lời tên đó).</summary>
public sealed record MdnsPublication(string Host, IPAddress Address, IReadOnlyList<MdnsPrinterEntry> Printers, bool Subtypes = true);

/// <summary>Kết quả: tên cuối cùng (có thể đã đổi do xung đột).</summary>
public sealed record MdnsPublishResult(bool Ok, string? Error, string Host, IReadOnlyList<string> Instances);

public interface IMdnsPublisher : IDisposable
{
    /// <summary>Probe + announce đồng bộ (mất ~1–2 giây). Gọi lại với dữ liệu mới = cập nhật (goodbye phần bị bỏ, announce phần mới).</summary>
    MdnsPublishResult Publish(MdnsPublication publication);
    /// <summary>Gửi goodbye (TTL 0) cho mọi bản ghi và ngừng trả lời.</summary>
    void Withdraw();
}

public sealed class MdnsResponderOptions
{
    public int ProbeCount { get; init; } = 3;
    public TimeSpan ProbeInterval { get; init; } = TimeSpan.FromMilliseconds(250);
    public int AnnounceCount { get; init; } = 2;
    public TimeSpan AnnounceInterval { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>Tối đa 1 lần gửi đa hướng cho mỗi bản ghi trong khoảng này (RFC 6762 §6).</summary>
    public TimeSpan RateLimit { get; init; } = TimeSpan.FromSeconds(1);
    public int MaxRenames { get; init; } = 9;
    public int HostTtl { get; init; } = 120;
    public int OtherTtl { get; init; } = 4500;
    public Func<DateTime> Clock { get; init; } = () => DateTime.UtcNow;
}

/// <summary>Quy tắc đổi tên khi xung đột (RFC 6762 §9).</summary>
public static class MdnsNaming
{
    /// <summary>n ≤ 1 → giữ nguyên; n ≥ 2 → "Tên (n)", cắt phần tên để cả nhãn ≤ 63 byte UTF-8.</summary>
    public static string Instance(string baseLabel, int n)
    {
        if (n <= 1) return baseLabel;
        string suffix = $" ({n})";
        int room = 63 - Encoding.UTF8.GetByteCount(suffix);
        return IppText.Truncate(baseLabel, room).TrimEnd() + suffix;
    }

    /// <summary>"pc.local", n ≥ 2 → "pc-2.local".</summary>
    public static string Host(string hostWithLocal, int n)
    {
        string label = hostWithLocal.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ? hostWithLocal[..^6] : hostWithLocal;
        if (n > 1)
        {
            string suffix = "-" + n;
            if (label.Length + suffix.Length > 63) label = label[..(63 - suffix.Length)];
            label += suffix;
        }
        return label + ".local";
    }
}

/// <summary>
/// Bộ trả lời mDNS / DNS-SD tự viết (RFC 6762 + 6763) cho AirPrint (D31). Thay DnsServiceRegister của Windows
/// (API đó không đăng ký được subtype nên iPhone không thấy máy in).
/// Probe 3 lần, announce 2 lần, goodbye khi dừng, đổi tên khi xung đột, trả lời PTR/SRV/TXT/A/ANY (QM, QU, legacy unicast).
/// Toàn bộ mạng đi qua <see cref="IMdnsTransport"/> nên test được không cần socket thật.
/// </summary>
public sealed class MdnsResponder : IMdnsPublisher
{
    public static readonly IPEndPoint Group = new(IPAddress.Parse("224.0.0.251"), 5353);
    public const string ServicesEnum = "_services._dns-sd._udp.local";
    private const string HostKey = "host";

    private readonly IMdnsTransport _t;
    private readonly MdnsResponderOptions _o;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _pubLock = new(1, 1);
    private readonly object _gate = new();

    private IPAddress? _iface;
    private Task? _loop;
    private bool _disposed;

    private List<MdnsRecord> _records = new();
    private readonly HashSet<string> _owned = new();
    private readonly Dictionary<string, string> _nameKeys = new();   // tên chuẩn hoá → khoá logic (host / inst:<nhãn gốc>)
    private readonly Dictionary<string, int> _counters = new();     // khoá logic → số thứ tự đổi tên
    private readonly Dictionary<string, List<MdnsRecord>> _probing = new();
    private readonly HashSet<string> _conflicts = new();
    private readonly Dictionary<string, DateTime> _sentMulticast = new();
    private readonly Dictionary<string, DateTime> _recentSent = new();
    private MdnsPublication? _pub;
    private DateTime _lastAutoRepublish = DateTime.MinValue;
    private int _autoRenames;

    public MdnsResponder(IMdnsTransport transport, MdnsResponderOptions? options = null)
    {
        _t = transport;
        _o = options ?? new MdnsResponderOptions();
    }

    /// <summary>Bản sao các bản ghi đang quảng bá (cho test / chẩn đoán).</summary>
    public IReadOnlyList<MdnsRecord> Records { get { lock (_gate) return _records.ToList(); } }

    // ------------------------------------------------------------------ phát hành

    public MdnsPublishResult Publish(MdnsPublication publication) => PublishAsync(publication).GetAwaiter().GetResult();

    public async Task<MdnsPublishResult> PublishAsync(MdnsPublication pub, CancellationToken ct = default)
    {
        if (_disposed) return new MdnsPublishResult(false, "Bộ trả lời mDNS đã dừng.", pub.Host, Array.Empty<string>());
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        try
        {
            await _pubLock.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return new MdnsPublishResult(false, "Đã dừng.", pub.Host, Array.Empty<string>()); }
        try { return await PublishCoreAsync(pub, linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new MdnsPublishResult(false, "Đã dừng.", pub.Host, Array.Empty<string>()); }
        finally { _pubLock.Release(); }
    }

    private async Task<MdnsPublishResult> PublishCoreAsync(MdnsPublication pub, CancellationToken ct)
    {
        if (pub.Printers.Count == 0)
        {
            await WithdrawCoreAsync().ConfigureAwait(false);
            return new MdnsPublishResult(true, null, pub.Host, Array.Empty<string>());
        }

        try
        {
            if (_iface is null || !pub.Address.Equals(_iface))
            {
                _t.UseInterface(pub.Address);
                _iface = pub.Address;
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            return new MdnsPublishResult(false, $"Không mở được UDP 5353 / nhóm 224.0.0.251 trên {pub.Address} để quảng bá mDNS: {ex.Message}", pub.Host, Array.Empty<string>());
        }
        EnsureLoop();

        // ---- 1) chọn tên duy nhất (probe) ----
        string ip4 = pub.Address.ToString();
        var bases = pub.Printers.Select(p => p.Instance).ToList();
        string hostName = "";
        var labels = new List<string>();
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            hostName = MdnsNaming.Host(pub.Host, Counter(HostKey));
            labels.Clear();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var toProbe = new Dictionary<string, (string Name, List<MdnsRecord> Records)>();
            var keyOf = new Dictionary<string, string>();

            if (!IsOwned(hostName))
            {
                toProbe[MdnsNames.Norm(hostName)] = (hostName, new List<MdnsRecord> { MdnsRecord.A(hostName, pub.Address, _o.HostTtl) });
                keyOf[MdnsNames.Norm(hostName)] = HostKey;
            }
            for (int i = 0; i < pub.Printers.Count; i++)
            {
                var p = pub.Printers[i];
                string key = "inst:" + bases[i] + (bases.Take(i).Contains(bases[i]) ? "#" + i : "");
                string label;
                while (true)
                {
                    label = MdnsNaming.Instance(bases[i], Counter(key));
                    if (used.Add(label)) break;
                    Bump(key);
                }
                labels.Add(label);
                string fq = DnsSd.FullServiceName(label, DnsSd.IppType);
                string fq2 = DnsSd.FullServiceName(label, DnsSd.PrinterType);
                if (!IsOwned(fq))
                {
                    toProbe[MdnsNames.Norm(fq)] = (fq, new List<MdnsRecord>
                    {
                        MdnsRecord.Srv(fq, hostName, p.Port, _o.HostTtl), MdnsRecord.Txt(fq, p.Txt, _o.OtherTtl),
                    });
                    keyOf[MdnsNames.Norm(fq)] = key;
                }
                if (!IsOwned(fq2))
                {
                    toProbe[MdnsNames.Norm(fq2)] = (fq2, new List<MdnsRecord>
                    {
                        MdnsRecord.Srv(fq2, hostName, 0, _o.HostTtl), MdnsRecord.Txt(fq2, PrinterPlaceholderTxt(p), _o.OtherTtl),
                    });
                    keyOf[MdnsNames.Norm(fq2)] = key;
                }
            }
            if (toProbe.Count == 0) break;

            var conflicted = await ProbeAsync(toProbe, ct).ConfigureAwait(false);
            if (conflicted.Count == 0) break;
            foreach (string n in conflicted)
            {
                string k = keyOf[n];
                Bump(k);
                Logger.Instance.Warn($"mDNS: tên '{toProbe[n].Name}' đã có thiết bị khác dùng — đổi tên và thử lại.");
            }
            if (attempt >= _o.MaxRenames)
                return new MdnsPublishResult(false, "Không chọn được tên mDNS duy nhất sau nhiều lần đổi (mạng có thiết bị trùng tên?).", hostName, Array.Empty<string>());
        }

        // ---- 2) dựng bộ bản ghi cuối ----
        var recs = new List<MdnsRecord>
        {
            MdnsRecord.A(hostName, pub.Address, _o.HostTtl),
            MdnsRecord.Ptr(ServicesEnum, DnsSd.IppType + ".local", _o.OtherTtl),
            MdnsRecord.Ptr(ServicesEnum, DnsSd.PrinterType + ".local", _o.OtherTtl),
        };
        var nameKeys = new Dictionary<string, string> { [MdnsNames.Norm(hostName)] = HostKey };
        for (int i = 0; i < pub.Printers.Count; i++)
        {
            var p = pub.Printers[i];
            string label = labels[i];
            string fq = DnsSd.FullServiceName(label, DnsSd.IppType);
            string fq2 = DnsSd.FullServiceName(label, DnsSd.PrinterType);
            string key = "inst:" + bases[i] + (bases.Take(i).Contains(bases[i]) ? "#" + i : "");
            nameKeys[MdnsNames.Norm(fq)] = key;
            nameKeys[MdnsNames.Norm(fq2)] = key;
            recs.Add(MdnsRecord.Ptr(DnsSd.IppType + ".local", fq, _o.OtherTtl));
            if (pub.Subtypes)
            {
                recs.Add(MdnsRecord.Ptr(DnsSd.UniversalSubType + ".local", fq, _o.OtherTtl));
                recs.Add(MdnsRecord.Ptr(DnsSd.PrintSubType + ".local", fq, _o.OtherTtl));
            }
            recs.Add(MdnsRecord.Srv(fq, hostName, p.Port, _o.HostTtl));
            recs.Add(MdnsRecord.Txt(fq, p.Txt, _o.OtherTtl));
            recs.Add(MdnsRecord.Ptr(DnsSd.PrinterType + ".local", fq2, _o.OtherTtl));
            recs.Add(MdnsRecord.Srv(fq2, hostName, 0, _o.HostTtl));
            recs.Add(MdnsRecord.Txt(fq2, PrinterPlaceholderTxt(p), _o.OtherTtl));
        }

        // ---- 3) goodbye phần cũ không còn, rồi thay bộ bản ghi ----
        List<MdnsRecord> old;
        lock (_gate) old = _records;
        var gone = old.Where(o => !recs.Any(n => n.SameAs(o)) && !(o.IsUnique && recs.Any(n => n.Type == o.Type && n.SameName(o.Name)))).ToList();
        lock (_gate)
        {
            _records = recs;
            _owned.Clear();
            foreach (var kv in nameKeys) { _owned.Add(kv.Key); }
            _nameKeys.Clear();
            foreach (var kv in nameKeys) _nameKeys[kv.Key] = kv.Value;
            _pub = pub;
        }
        if (gone.Count > 0) await SendRecordsAsync(gone.Select(g => g.With(ttl: 0)).ToList(), ct).ConfigureAwait(false);

        // ---- 4) announce ----
        for (int i = 0; i < _o.AnnounceCount; i++)
        {
            if (i > 0) await Task.Delay(_o.AnnounceInterval, ct).ConfigureAwait(false);
            await SendRecordsAsync(recs, ct).ConfigureAwait(false);
        }
        Logger.Instance.Info($"mDNS: đã quảng bá {pub.Printers.Count} máy in tại {ip4} (host {hostName}).");
        return new MdnsPublishResult(true, null, hostName, labels.ToList());
    }

    private static List<(string, string)> PrinterPlaceholderTxt(MdnsPrinterEntry p) =>
        new() { ("txtvers", "1"), ("qtotal", "1"), ("note", p.Note ?? "") };

    private int Counter(string key) { lock (_gate) return _counters.TryGetValue(key, out int n) ? Math.Max(1, n) : 1; }
    private void Bump(string key) { lock (_gate) _counters[key] = (_counters.TryGetValue(key, out int n) ? Math.Max(1, n) : 1) + 1; }
    private bool IsOwned(string name) { lock (_gate) return _owned.Contains(MdnsNames.Norm(name)); }

    private async Task<HashSet<string>> ProbeAsync(Dictionary<string, (string Name, List<MdnsRecord> Records)> items, CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var kv in items) { _probing[kv.Key] = kv.Value.Records; _conflicts.Remove(kv.Key); }
        }
        try
        {
            int jitter = (int)Math.Min(250, Math.Max(0, _o.ProbeInterval.TotalMilliseconds));
            if (jitter > 0) await Task.Delay(Random.Shared.Next(0, jitter + 1), ct).ConfigureAwait(false);
            for (int i = 0; i < _o.ProbeCount; i++)
            {
                if (HasConflict(items.Keys)) break;
                foreach (var kv in items)
                    await SendPacketAsync(MdnsPacket.BuildProbe(new[] { kv.Value.Name }, kv.Value.Records), Group, ct).ConfigureAwait(false);
                await Task.Delay(_o.ProbeInterval, ct).ConfigureAwait(false);
            }
            lock (_gate) return items.Keys.Where(_conflicts.Contains).ToHashSet();
        }
        finally
        {
            lock (_gate) foreach (string k in items.Keys) { _probing.Remove(k); _conflicts.Remove(k); }
        }
    }

    private bool HasConflict(IEnumerable<string> names) { lock (_gate) return names.Any(_conflicts.Contains); }

    // ------------------------------------------------------------------ gửi

    private async Task SendRecordsAsync(IReadOnlyList<MdnsRecord> records, CancellationToken ct)
    {
        foreach (byte[] p in MdnsPacket.BuildResponses(0, records, Array.Empty<MdnsRecord>()))
            await SendPacketAsync(p, Group, ct).ConfigureAwait(false);
    }

    private async Task SendPacketAsync(byte[] data, IPEndPoint dest, CancellationToken ct)
    {
        if (Equals(dest, Group)) RememberSent(data);
        try { await _t.SendAsync(data, dest, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Instance.Warn($"mDNS: không gửi được gói tới {dest}: {ex.Message}");
        }
    }

    private void RememberSent(byte[] data)
    {
        string k = Convert.ToBase64String(SHA1.HashData(data));
        var now = _o.Clock();
        lock (_gate)
        {
            _recentSent[k] = now;
            if (_recentSent.Count > 64)
                foreach (string old in _recentSent.Where(e => now - e.Value > TimeSpan.FromSeconds(10)).Select(e => e.Key).ToList()) _recentSent.Remove(old);
        }
    }

    private bool IsOwnEcho(byte[] data)
    {
        string k = Convert.ToBase64String(SHA1.HashData(data));
        var now = _o.Clock();
        lock (_gate) return _recentSent.TryGetValue(k, out var t) && now - t < TimeSpan.FromSeconds(5);
    }

    // ------------------------------------------------------------------ nhận

    private void EnsureLoop()
    {
        lock (_gate) _loop ??= Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            MdnsReceived? r;
            try { r = await _t.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                Logger.Instance.Warn("mDNS: lỗi nhận: " + ex.Message);
                try { await Task.Delay(500, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }
            if (r is null) break;
            try { await HandlePacketAsync(r.Value, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger.Instance.Warn("mDNS: lỗi xử lý gói: " + ex.Message);
            }
        }
    }

    /// <summary>Xử lý một gói đến. Public để test bơm gói trực tiếp.</summary>
    public async Task HandlePacketAsync(MdnsReceived rx, CancellationToken ct = default)
    {
        var msg = MdnsPacket.Parse(rx.Data, rx.Data.Length);
        if (msg is null) return;
        if (IsOwnEcho(rx.Data)) return;
        if (msg.IsResponse)
        {
            if (rx.From.Port == 5353) HandleResponse(msg);
            return;
        }
        await HandleQueryAsync(msg, rx.From, ct).ConfigureAwait(false);
    }

    private void HandleResponse(MdnsMessage msg)
    {
        List<string>? established = null;
        foreach (var r in msg.Answers.Concat(msg.Additional))
        {
            if (!r.IsUnique || r.Ttl == 0) continue;
            string key = MdnsNames.Norm(r.Name);
            lock (_gate)
            {
                if (_probing.TryGetValue(key, out var proposed))
                {
                    if (proposed.Any(x => x.Type == r.Type) && !proposed.Any(x => x.SameData(r))) _conflicts.Add(key);
                }
                else if (_owned.Contains(key))
                {
                    var mine = _records.Where(x => x.Type == r.Type && x.SameName(r.Name)).ToList();
                    if (mine.Count > 0 && !mine.Any(x => x.SameData(r))) (established ??= new List<string>()).Add(key);
                }
            }
        }
        if (established is not null) TriggerRepublish(established);
    }

    /// <summary>Xung đột xuất hiện SAU khi đã quảng bá: đổi tên rồi probe/announce lại (RFC 6762 §9). Giới hạn tần suất để không lặp vô hạn.</summary>
    private void TriggerRepublish(List<string> names)
    {
        var now = _o.Clock();
        MdnsPublication? pub;
        lock (_gate)
        {
            pub = _pub;
            if (pub is null || _disposed || now - _lastAutoRepublish < TimeSpan.FromSeconds(2) || _autoRenames >= _o.MaxRenames) return;
            _lastAutoRepublish = now;
            _autoRenames++;
            foreach (string n in names.Distinct())
                if (_nameKeys.TryGetValue(n, out string? key)) _counters[key] = (_counters.TryGetValue(key, out int c) ? Math.Max(1, c) : 1) + 1;
            foreach (string n in names) _owned.Remove(n);
        }
        Logger.Instance.Warn("mDNS: phát hiện xung đột tên sau khi đã quảng bá — đổi tên và quảng bá lại.");
        _ = Task.Run(async () =>
        {
            try
            {
                await _pubLock.WaitAsync(_cts.Token).ConfigureAwait(false);
                try { await PublishCoreAsync(pub, _cts.Token).ConfigureAwait(false); }
                finally { _pubLock.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Logger.Instance.Warn("mDNS: lỗi quảng bá lại: " + ex.Message); }
        });
    }

    private async Task HandleQueryAsync(MdnsMessage msg, IPEndPoint from, CancellationToken ct)
    {
        // Hai máy cùng probe một tên: bên có RDATA nhỏ hơn thua (RFC 6762 §8.2, bản rút gọn).
        if (msg.Authority.Count > 0)
        {
            lock (_gate)
            {
                foreach (var a in msg.Authority)
                {
                    string key = MdnsNames.Norm(a.Name);
                    if (!_probing.TryGetValue(key, out var mine)) continue;
                    foreach (var m in mine.Where(x => x.Type == a.Type))
                        if (!m.SameData(a) && m.CompareData(a) < 0) _conflicts.Add(key);
                }
            }
        }
        if (msg.Questions.Count == 0) return;

        List<MdnsRecord> snap;
        lock (_gate) snap = _records;
        if (snap.Count == 0) return;

        bool legacy = from.Port != 5353;
        var uni = new List<MdnsRecord>();
        var multi = new List<MdnsRecord>();
        foreach (var q in msg.Questions)
        {
            if (q.Class != 1 && q.Class != 255) continue;
            foreach (var r in snap)
            {
                if (!r.SameName(q.Name) || !(q.Type == MdnsRecord.TypeAny || q.Type == r.Type)) continue;
                if (msg.Answers.Any(k => k.SameAs(r) && k.Ttl >= r.Ttl / 2)) continue; // known-answer suppression
                var list = q.UnicastResponse || legacy ? uni : multi;
                if (!list.Contains(r)) list.Add(r);
            }
        }

        if (uni.Count > 0)
        {
            var add = AdditionalFor(uni, snap);
            List<byte[]> packets;
            if (legacy)
            {
                // RFC 6762 §6.7: lặp ID + câu hỏi, TTL ≤ 10, không có bit cache-flush.
                var a = uni.Select(r => r.With(ttl: Math.Min(r.Ttl, 10), flush: false)).ToList();
                var d = add.Select(r => r.With(ttl: Math.Min(r.Ttl, 10), flush: false)).ToList();
                packets = MdnsPacket.BuildResponses(msg.Id, a, d, msg.Questions);
            }
            else packets = MdnsPacket.BuildResponses(0, uni, add);
            foreach (byte[] p in packets) await SendPacketAsync(p, from, ct).ConfigureAwait(false);
        }

        if (multi.Count > 0)
        {
            var now = _o.Clock();
            var keep = new List<MdnsRecord>();
            lock (_gate)
            {
                foreach (var r in multi)
                {
                    string k = RateKey(r);
                    if (_sentMulticast.TryGetValue(k, out var last) && now - last < _o.RateLimit) continue;
                    _sentMulticast[k] = now;
                    keep.Add(r);
                }
                if (_sentMulticast.Count > 512)
                    foreach (string old in _sentMulticast.Where(e => now - e.Value > TimeSpan.FromMinutes(1)).Select(e => e.Key).ToList()) _sentMulticast.Remove(old);
            }
            if (keep.Count > 0)
                foreach (byte[] p in MdnsPacket.BuildResponses(0, keep, AdditionalFor(keep, snap))) await SendPacketAsync(p, Group, ct).ConfigureAwait(false);
        }
    }

    private static string RateKey(MdnsRecord r) => $"{MdnsNames.Norm(r.Name)}|{r.Type}|{Convert.ToHexString(r.Data)}";

    /// <summary>Bản ghi bổ sung (RFC 6763 §12): PTR → SRV + TXT của instance; SRV → A của host.</summary>
    internal static List<MdnsRecord> AdditionalFor(IReadOnlyList<MdnsRecord> answers, IReadOnlyList<MdnsRecord> all)
    {
        var add = new List<MdnsRecord>();
        void Add(MdnsRecord r) { if (!answers.Contains(r) && !add.Contains(r)) add.Add(r); }
        foreach (var a in answers)
        {
            if (a.Type == DnsWire.TypePtr && a.PtrTarget is { } inst)
                foreach (var r in all.Where(r => r.SameName(inst) && r.Type is DnsWire.TypeSrv or DnsWire.TypeTxt)) Add(r);
        }
        foreach (var s in answers.Concat(add).Where(x => x.Type == DnsWire.TypeSrv).ToList())
            if (s.SrvTarget is { } host)
                foreach (var r in all.Where(r => r.SameName(host) && r.Type == DnsWire.TypeA)) Add(r);
        return add;
    }

    // ------------------------------------------------------------------ dừng

    public void Withdraw() => WithdrawAsync().GetAwaiter().GetResult();

    public async Task WithdrawAsync()
    {
        await _pubLock.WaitAsync().ConfigureAwait(false);
        try { await WithdrawCoreAsync().ConfigureAwait(false); }
        finally { _pubLock.Release(); }
    }

    private async Task WithdrawCoreAsync()
    {
        List<MdnsRecord> old;
        lock (_gate)
        {
            old = _records;
            _records = new List<MdnsRecord>();
            _owned.Clear();
            _nameKeys.Clear();
            _pub = null;
        }
        if (old.Count == 0) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendRecordsAsync(old.Select(r => r.With(ttl: 0)).ToList(), cts.Token).ConfigureAwait(false);
            Logger.Instance.Info($"mDNS: đã gửi goodbye cho {old.Count} bản ghi.");
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _cts.Cancel(); // dừng probe/announce đang chạy và vòng nhận
        try { Withdraw(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        _disposed = true;
        _t.Dispose();
        Task? l;
        lock (_gate) l = _loop;
        try { l?.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        _cts.Dispose();
    }
}
