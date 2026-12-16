using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PrinterTool.Core.Ipp;

/// <summary>Một bản ghi DNS đã giải mã (chỉ các kiểu mDNS/DNS-SD cần dùng).</summary>
public sealed record DnsRecord(string Name, int Type, int Ttl, string? Target, int Port, IReadOnlyList<string> Txt, string? Address);

/// <summary>Dựng câu hỏi và giải mã phản hồi DNS/mDNS (RFC 1035 + 6762) — thuần, không dùng mạng, để test được.</summary>
public static class DnsWire
{
    public const int TypeA = 1, TypePtr = 12, TypeTxt = 16, TypeAaaa = 28, TypeSrv = 33;

    public static byte[] BuildQuery(IEnumerable<(string Name, int Type)> questions)
    {
        var qs = questions.ToList();
        using var ms = new MemoryStream();
        Span<byte> h = stackalloc byte[12];
        h.Clear();
        BinaryPrimitives.WriteUInt16BigEndian(h[4..], (ushort)qs.Count);
        ms.Write(h);
        foreach (var (name, type) in qs)
        {
            foreach (string label in name.TrimEnd('.').Split('.'))
            {
                byte[] b = Encoding.UTF8.GetBytes(label);
                if (b.Length is 0 or > 63) throw new ArgumentException($"Nhãn DNS sai: '{label}'.");
                ms.WriteByte((byte)b.Length);
                ms.Write(b);
            }
            ms.WriteByte(0);
            var t = new byte[4];
            BinaryPrimitives.WriteUInt16BigEndian(t, (ushort)type);
            BinaryPrimitives.WriteUInt16BigEndian(t.AsSpan(2), 1); // IN
            ms.Write(t);
        }
        return ms.ToArray();
    }

    /// <summary>Giải mã các bản ghi trả lời/bổ sung của một gói. Gói hỏng → danh sách tới chỗ đọc được (không ném).</summary>
    public static List<DnsRecord> ParseRecords(byte[] p, int length)
    {
        var result = new List<DnsRecord>();
        try
        {
            if (length < 12) return result;
            int qd = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(4, 2));
            int an = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(6, 2));
            int ns = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(8, 2));
            int ar = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(10, 2));
            int pos = 12;
            for (int i = 0; i < qd; i++) { ReadName(p, length, ref pos); pos += 4; }
            for (int i = 0; i < an + ns + ar; i++)
            {
                if (pos >= length) break;
                string name = ReadName(p, length, ref pos);
                if (pos + 10 > length) break;
                int type = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(pos, 2));
                int ttl = (int)BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(pos + 4, 4));
                int rdlen = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(pos + 8, 2));
                pos += 10;
                int end = pos + rdlen;
                if (end > length) break;
                int rp = pos;
                switch (type)
                {
                    case TypePtr:
                        result.Add(new DnsRecord(name, type, ttl, ReadName(p, length, ref rp), 0, Array.Empty<string>(), null));
                        break;
                    case TypeSrv:
                    {
                        int port = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(rp + 4, 2));
                        rp += 6;
                        result.Add(new DnsRecord(name, type, ttl, ReadName(p, length, ref rp), port, Array.Empty<string>(), null));
                        break;
                    }
                    case TypeTxt:
                    {
                        var strs = new List<string>();
                        while (rp < end)
                        {
                            int l = p[rp++];
                            if (rp + l > end) break;
                            strs.Add(Encoding.UTF8.GetString(p, rp, l));
                            rp += l;
                        }
                        result.Add(new DnsRecord(name, type, ttl, null, 0, strs, null));
                        break;
                    }
                    case TypeA when rdlen == 4:
                        result.Add(new DnsRecord(name, type, ttl, null, 0, Array.Empty<string>(), new IPAddress(p.AsSpan(rp, 4)).ToString()));
                        break;
                    case TypeAaaa when rdlen == 16:
                        result.Add(new DnsRecord(name, type, ttl, null, 0, Array.Empty<string>(), new IPAddress(p.AsSpan(rp, 16)).ToString()));
                        break;
                }
                pos = end;
            }
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or InvalidDataException) { }
        return result;
    }

    /// <summary>Đọc tên có nén con trỏ (0xC0); chống vòng lặp.</summary>
    internal static string ReadName(byte[] p, int length, ref int pos)
    {
        var sb = new StringBuilder();
        int cur = pos;
        bool jumped = false;
        int hops = 0;
        while (true)
        {
            if (cur >= length) throw new InvalidDataException("Tên DNS vượt gói.");
            int l = p[cur];
            if (l == 0) { cur++; break; }
            if ((l & 0xC0) == 0xC0)
            {
                if (cur + 1 >= length) throw new InvalidDataException("Con trỏ nén hỏng.");
                int ptr = ((l & 0x3F) << 8) | p[cur + 1];
                if (!jumped) pos = cur + 2;
                jumped = true;
                if (++hops > 32 || ptr >= length) throw new InvalidDataException("Nén tên lặp.");
                cur = ptr;
                continue;
            }
            if ((l & 0xC0) != 0 || cur + 1 + l > length) throw new InvalidDataException("Nhãn DNS sai.");
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.UTF8.GetString(p, cur + 1, l));
            cur += 1 + l;
        }
        if (!jumped) pos = cur;
        return sb.ToString();
    }
}

/// <summary>Một dịch vụ tìm thấy qua mDNS (kết quả gộp PTR + SRV + TXT + A).</summary>
public sealed record MdnsServiceFound(string QueryName, string Instance, string? Host, int Port, IReadOnlyList<string> Txt, IReadOnlyList<string> Addresses);

/// <summary>
/// Chẩn đoán: gửi câu hỏi mDNS (đa hướng 224.0.0.251:5353, nguồn là cổng tạm → máy khác trả lời unicast) và liệt kê các dịch vụ IPP đang được quảng bá.
/// Dùng cho CLI "airprint-list" để kiểm chứng PTR (kể cả subtype) trên mạng thật. Không đăng ký gì.
/// </summary>
public static class MdnsProbe
{
    public static readonly string[] QueryNames =
    {
        "_ipp._tcp.local", "_universal._sub._ipp._tcp.local", "_print._sub._ipp._tcp.local", "_printer._tcp.local",
    };

    public static async Task<List<MdnsServiceFound>> ProbeAsync(TimeSpan listen, CancellationToken ct = default, IPAddress? lanInterface = null)
    {
        var records = new List<DnsRecord>();
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        if (lanInterface is not null)
        {
            // Gửi qua đúng giao diện LAN: mới nhận được trả lời từ bộ trả lời mDNS của chính máy này (loopback đa hướng) và từ máy khác.
            try { udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, lanInterface.GetAddressBytes()); }
            catch (SocketException) { }
        }
        var group = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
        byte[] q1 = DnsWire.BuildQuery(QueryNames.Select(n => (n, DnsWire.TypePtr)));
        await udp.SendAsync(q1, q1.Length, group).ConfigureAwait(false);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(listen);
        bool askedDetails = false;
        try
        {
            while (!cts.IsCancellationRequested)
            {
                var r = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                records.AddRange(DnsWire.ParseRecords(r.Buffer, r.Buffer.Length));
                if (!askedDetails && records.Any(x => x.Type == DnsWire.TypePtr))
                {
                    // Hỏi thêm SRV/TXT cho từng instance đã thấy (một số bộ trả lời không gửi kèm bản ghi bổ sung).
                    var ask = records.Where(x => x.Type == DnsWire.TypePtr && x.Target is not null)
                        .SelectMany(x => new[] { (x.Target!, DnsWire.TypeSrv), (x.Target!, DnsWire.TypeTxt) }).Distinct().ToList();
                    if (ask.Count > 0)
                    {
                        askedDetails = true;
                        try { byte[] q2 = DnsWire.BuildQuery(ask); await udp.SendAsync(q2, q2.Length, group).ConfigureAwait(false); }
                        catch (ArgumentException) { }
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        return Summarize(records);
    }

    public static List<MdnsServiceFound> Summarize(IReadOnlyList<DnsRecord> records)
    {
        var list = new List<MdnsServiceFound>();
        foreach (var ptr in records.Where(r => r.Type == DnsWire.TypePtr && r.Target is not null))
        {
            string inst = ptr.Target!;
            var srv = records.FirstOrDefault(r => r.Type == DnsWire.TypeSrv && string.Equals(r.Name, inst, StringComparison.OrdinalIgnoreCase));
            var txt = records.FirstOrDefault(r => r.Type == DnsWire.TypeTxt && string.Equals(r.Name, inst, StringComparison.OrdinalIgnoreCase));
            var addrs = srv?.Target is null
                ? new List<string>()
                : records.Where(r => (r.Type == DnsWire.TypeA || r.Type == DnsWire.TypeAaaa) && string.Equals(r.Name, srv.Target, StringComparison.OrdinalIgnoreCase))
                    .Select(r => r.Address!).Distinct().ToList();
            list.Add(new MdnsServiceFound(ptr.Name, inst, srv?.Target, srv?.Port ?? 0, txt?.Txt ?? Array.Empty<string>(), addrs));
        }
        return list.DistinctBy(s => (s.QueryName.ToLowerInvariant(), s.Instance.ToLowerInvariant())).ToList();
    }
}
