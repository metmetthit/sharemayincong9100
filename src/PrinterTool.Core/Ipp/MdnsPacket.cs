using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace PrinterTool.Core.Ipp;

/// <summary>Một câu hỏi trong gói mDNS. <see cref="UnicastResponse"/> = bit QU (bit cao của QCLASS).</summary>
public sealed record MdnsQuestion(string Name, int Type, bool UnicastResponse = false, int Class = 1);

/// <summary>
/// Một bản ghi tài nguyên mDNS. <see cref="Data"/> là RDATA ở dạng chuẩn (tên bên trong PTR/SRV KHÔNG nén),
/// nên so sánh/ghi đơn giản; khi đọc gói có nén thì giải nén rồi mã hoá lại.
/// </summary>
public sealed record MdnsRecord(string Name, int Type, int Ttl, bool CacheFlush, byte[] Data)
{
    public const int TypeAny = 255;

    public static MdnsRecord Ptr(string name, string target, int ttl) => new(name, DnsWire.TypePtr, ttl, false, MdnsNames.Encode(target));

    public static MdnsRecord Srv(string name, string target, ushort port, int ttl, bool flush = true)
    {
        byte[] t = MdnsNames.Encode(target);
        var d = new byte[6 + t.Length];
        BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(4), port); // priority 0, weight 0
        t.CopyTo(d, 6);
        return new MdnsRecord(name, DnsWire.TypeSrv, ttl, flush, d);
    }

    /// <summary>TXT từ các cặp key=value. Chuỗi &gt; 255 byte bị bỏ (không thể mã hoá); danh sách rỗng → một chuỗi rỗng (RFC 6763 §6.1).</summary>
    public static MdnsRecord Txt(string name, IEnumerable<(string Key, string Value)> pairs, int ttl, bool flush = true)
    {
        using var ms = new MemoryStream();
        foreach (var (k, v) in pairs)
        {
            byte[] b = Encoding.UTF8.GetBytes(v is null ? k : k + "=" + v);
            if (b.Length is 0 or > 255) continue;
            ms.WriteByte((byte)b.Length);
            ms.Write(b);
        }
        if (ms.Length == 0) ms.WriteByte(0);
        return new MdnsRecord(name, DnsWire.TypeTxt, ttl, flush, ms.ToArray());
    }

    public static MdnsRecord A(string name, IPAddress ip, int ttl, bool flush = true) =>
        new(name, DnsWire.TypeA, ttl, flush, ip.GetAddressBytes());

    public bool IsUnique => Type is DnsWire.TypeSrv or DnsWire.TypeTxt or DnsWire.TypeA or DnsWire.TypeAaaa;

    public string? PtrTarget => Type == DnsWire.TypePtr ? MdnsNames.TryDecode(Data, 0) : null;
    public string? SrvTarget => Type == DnsWire.TypeSrv && Data.Length > 6 ? MdnsNames.TryDecode(Data, 6) : null;
    public int SrvPort => Type == DnsWire.TypeSrv && Data.Length >= 6 ? BinaryPrimitives.ReadUInt16BigEndian(Data.AsSpan(4)) : 0;
    public IPAddress? Address => Type == DnsWire.TypeA && Data.Length == 4 ? new IPAddress(Data) : null;

    public IReadOnlyList<string> TxtStrings
    {
        get
        {
            var l = new List<string>();
            if (Type != DnsWire.TypeTxt) return l;
            int i = 0;
            while (i < Data.Length)
            {
                int n = Data[i++];
                if (i + n > Data.Length) break;
                if (n > 0) l.Add(Encoding.UTF8.GetString(Data, i, n));
                i += n;
            }
            return l;
        }
    }

    public bool SameName(string other) => MdnsNames.Equal(Name, other);

    /// <summary>Cùng tên + loại + dữ liệu (tên trong PTR/SRV so không phân biệt hoa/thường).</summary>
    public bool SameAs(MdnsRecord o)
    {
        if (Type != o.Type || !SameName(o.Name)) return false;
        return SameData(o);
    }

    public bool SameData(MdnsRecord o)
    {
        if (Type != o.Type) return false;
        switch (Type)
        {
            case DnsWire.TypePtr:
                return MdnsNames.Equal(PtrTarget ?? "\u0001", o.PtrTarget ?? "\u0002");
            case DnsWire.TypeSrv:
                return SrvPort == o.SrvPort && MdnsNames.Equal(SrvTarget ?? "\u0001", o.SrvTarget ?? "\u0002");
            default:
                return Data.AsSpan().SequenceEqual(o.Data);
        }
    }

    /// <summary>So sánh từ điển theo RDATA — dùng phân xử khi hai máy cùng probe một tên (RFC 6762 §8.2).</summary>
    public int CompareData(MdnsRecord o) => Data.AsSpan().SequenceCompareTo(o.Data);

    public MdnsRecord With(int? ttl = null, bool? flush = null) => this with { Ttl = ttl ?? Ttl, CacheFlush = flush ?? CacheFlush };

    internal int WireSize => MdnsNames.Encode(Name).Length + 10 + Data.Length;
}

/// <summary>Gói mDNS đã giải mã.</summary>
public sealed record MdnsMessage(int Id, int Flags, IReadOnlyList<MdnsQuestion> Questions, IReadOnlyList<MdnsRecord> Answers,
    IReadOnlyList<MdnsRecord> Authority, IReadOnlyList<MdnsRecord> Additional)
{
    public bool IsResponse => (Flags & 0x8000) != 0;
}

public static class MdnsNames
{
    /// <summary>Chuẩn hoá để làm khoá: bỏ dấu chấm cuối, chữ thường.</summary>
    public static string Norm(string name) => name.TrimEnd('.').ToLowerInvariant();

    public static bool Equal(string a, string b) => string.Equals(a.TrimEnd('.'), b.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Mã hoá tên không nén. Nhãn rỗng hoặc &gt; 63 byte → ArgumentException.</summary>
    public static byte[] Encode(string name)
    {
        string n = name.TrimEnd('.');
        using var ms = new MemoryStream();
        if (n.Length > 0)
        {
            foreach (string label in n.Split('.'))
            {
                byte[] b = Encoding.UTF8.GetBytes(label);
                if (b.Length is 0 or > 63) throw new ArgumentException($"Nhãn DNS sai: '{label}'.");
                ms.WriteByte((byte)b.Length);
                ms.Write(b);
            }
        }
        ms.WriteByte(0);
        return ms.ToArray();
    }

    internal static string? TryDecode(byte[] data, int offset)
    {
        try
        {
            int pos = offset;
            return DnsWire.ReadName(data, data.Length, ref pos);
        }
        catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException or ArgumentException) { return null; }
    }
}

/// <summary>Dựng và đọc gói mDNS (RFC 1035 + 6762). Thuần túy, không dùng mạng.</summary>
public static class MdnsPacket
{
    /// <summary>Ngưỡng an toàn cho một datagram (RFC 6762 §17: tránh phân mảnh IP; MTU 1500 − IP/UDP).</summary>
    public const int MaxPacket = 1440;

    public const int FlagResponse = 0x8000;
    public const int FlagAuthoritative = 0x0400;
    public const int ResponseFlags = FlagResponse | FlagAuthoritative;

    public static byte[] Build(int id, int flags, IReadOnlyList<MdnsQuestion> questions, IReadOnlyList<MdnsRecord> answers,
        IReadOnlyList<MdnsRecord> authority, IReadOnlyList<MdnsRecord> additional)
    {
        using var ms = new MemoryStream();
        Span<byte> h = stackalloc byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(h, (ushort)id);
        BinaryPrimitives.WriteUInt16BigEndian(h[2..], (ushort)flags);
        BinaryPrimitives.WriteUInt16BigEndian(h[4..], (ushort)questions.Count);
        BinaryPrimitives.WriteUInt16BigEndian(h[6..], (ushort)answers.Count);
        BinaryPrimitives.WriteUInt16BigEndian(h[8..], (ushort)authority.Count);
        BinaryPrimitives.WriteUInt16BigEndian(h[10..], (ushort)additional.Count);
        ms.Write(h);
        foreach (var q in questions)
        {
            ms.Write(MdnsNames.Encode(q.Name));
            WriteU16(ms, q.Type);
            WriteU16(ms, (q.Class & 0x7FFF) | (q.UnicastResponse ? 0x8000 : 0));
        }
        foreach (var r in answers) WriteRecord(ms, r);
        foreach (var r in authority) WriteRecord(ms, r);
        foreach (var r in additional) WriteRecord(ms, r);
        return ms.ToArray();
    }

    /// <summary>Câu hỏi probe (RFC 6762 §8.1): hỏi ANY (QU) cho tên + các bản ghi đề xuất đặt trong mục authority.</summary>
    public static byte[] BuildProbe(IReadOnlyList<string> names, IReadOnlyList<MdnsRecord> proposed) =>
        Build(0, 0, names.Select(n => new MdnsQuestion(n, MdnsRecord.TypeAny, true)).ToList(), Array.Empty<MdnsRecord>(), proposed, Array.Empty<MdnsRecord>());

    /// <summary>
    /// Dựng một hoặc nhiều gói trả lời, mỗi gói ≤ <paramref name="maxSize"/> byte. Câu hỏi (nếu có, kiểu legacy unicast) chỉ lặp ở gói đầu.
    /// Bản ghi không bao giờ bị cắt đôi; một bản ghi lớn hơn giới hạn vẫn được gửi riêng một gói.
    /// </summary>
    public static List<byte[]> BuildResponses(int id, IReadOnlyList<MdnsRecord> answers, IReadOnlyList<MdnsRecord> additional,
        IReadOnlyList<MdnsQuestion>? echoQuestions = null, int maxSize = MaxPacket)
    {
        var packets = new List<byte[]>();
        var ans = new List<MdnsRecord>();
        var add = new List<MdnsRecord>();
        var qs = echoQuestions ?? Array.Empty<MdnsQuestion>();
        int size = 12 + qs.Sum(q => MdnsNames.Encode(q.Name).Length + 4);

        void Flush()
        {
            if (ans.Count + add.Count == 0 && packets.Count > 0) return;
            packets.Add(Build(id, ResponseFlags, qs, ans, Array.Empty<MdnsRecord>(), add));
            ans.Clear(); add.Clear();
            qs = Array.Empty<MdnsQuestion>();
            size = 12;
        }

        foreach (var r in answers)
        {
            int sz = r.WireSize;
            if (size + sz > maxSize && ans.Count + add.Count > 0) Flush();
            ans.Add(r); size += sz;
        }
        foreach (var r in additional)
        {
            int sz = r.WireSize;
            if (size + sz > maxSize && ans.Count + add.Count > 0) Flush();
            (ans.Count == 0 ? ans : add).Add(r); size += sz;
        }
        if (ans.Count + add.Count > 0 || packets.Count == 0) Flush();
        return packets;
    }

    private static void WriteRecord(MemoryStream ms, MdnsRecord r)
    {
        ms.Write(MdnsNames.Encode(r.Name));
        WriteU16(ms, r.Type);
        WriteU16(ms, 1 | (r.CacheFlush ? 0x8000 : 0));
        Span<byte> t = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(t, (uint)Math.Max(0, r.Ttl));
        ms.Write(t);
        WriteU16(ms, r.Data.Length);
        ms.Write(r.Data);
    }

    private static void WriteU16(MemoryStream ms, int v)
    {
        ms.WriteByte((byte)(v >> 8));
        ms.WriteByte((byte)v);
    }

    /// <summary>Giải mã gói (hiểu nén tên). Gói hỏng/cắt cụt/không hợp lệ → null, KHÔNG BAO GIỜ ném.</summary>
    public static MdnsMessage? Parse(byte[] p, int length)
    {
        try
        {
            if (length < 12 || length > p.Length) return null;
            int id = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(0, 2));
            int flags = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2, 2));
            int qd = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(4, 2));
            int an = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(6, 2));
            int ns = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(8, 2));
            int ar = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(10, 2));
            // Mỗi câu hỏi ≥ 5 byte, mỗi bản ghi ≥ 11 byte: số lượng khai báo không thể vượt quá độ dài thực.
            if (qd * 5L + (an + ns + ar) * 11L > length - 12) return null;
            int pos = 12;
            var qs = new List<MdnsQuestion>();
            for (int i = 0; i < qd; i++)
            {
                string name = DnsWire.ReadName(p, length, ref pos);
                if (pos + 4 > length) return null;
                int type = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(pos, 2));
                int cls = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(pos + 2, 2));
                pos += 4;
                qs.Add(new MdnsQuestion(name, type, (cls & 0x8000) != 0, cls & 0x7FFF));
            }
            var a = ReadRecords(p, length, ref pos, an);
            var n = ReadRecords(p, length, ref pos, ns);
            var d = ReadRecords(p, length, ref pos, ar);
            if (a is null || n is null || d is null) return null;
            return new MdnsMessage(id, flags, qs, a, n, d);
        }
        catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    private static List<MdnsRecord>? ReadRecords(byte[] p, int length, ref int pos, int count)
    {
        var list = new List<MdnsRecord>();
        for (int i = 0; i < count; i++)
        {
            string name = DnsWire.ReadName(p, length, ref pos);
            if (pos + 10 > length) return null;
            int type = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(pos, 2));
            int cls = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(pos + 2, 2));
            long ttl = BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(pos + 4, 4));
            int rdlen = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(pos + 8, 2));
            pos += 10;
            int end = pos + rdlen;
            if (end > length) return null;
            byte[] data;
            switch (type)
            {
                case DnsWire.TypePtr:
                {
                    int rp = pos;
                    data = MdnsNames.Encode(DnsWire.ReadName(p, length, ref rp));
                    break;
                }
                case DnsWire.TypeSrv:
                {
                    if (rdlen < 7) return null;
                    int rp = pos + 6;
                    byte[] t = MdnsNames.Encode(DnsWire.ReadName(p, length, ref rp));
                    data = new byte[6 + t.Length];
                    Array.Copy(p, pos, data, 0, 6);
                    t.CopyTo(data, 6);
                    break;
                }
                default:
                    data = p.AsSpan(pos, rdlen).ToArray();
                    break;
            }
            list.Add(new MdnsRecord(name, type, (int)Math.Min(ttl, int.MaxValue), (cls & 0x8000) != 0, data));
            pos = end;
        }
        return list;
    }
}
