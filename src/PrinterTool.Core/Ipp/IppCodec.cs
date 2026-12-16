using System.Buffers.Binary;
using System.Text;

namespace PrinterTool.Core.Ipp;

public enum IppDecodeStatus { Ok, NeedMoreData, Malformed }

public sealed record IppDecodeResult(IppDecodeStatus Status, IppMessage? Message, int Consumed, string? Error);

internal sealed class IppTruncatedException : Exception { }

public sealed class IppFormatException : Exception
{
    public IppFormatException(string message) : base(message) { }
}

/// <summary>
/// Mã hoá / giải mã IPP (RFC 8010): header, nhóm thuộc tính, mọi value-tag, 1setOf, collection lồng nhau, out-of-band.
/// Giải mã dạng "thử trên bộ đệm": thiếu dữ liệu → NeedMoreData (đọc thêm rồi thử lại); sai định dạng → Malformed.
/// Chỉ giải mã tới end-of-attributes-tag; phần dữ liệu tài liệu phía sau do người gọi xử lý (Consumed = số byte đã dùng).
/// </summary>
public static class IppCodec
{
    public const int MaxAttributes = 1000;
    public const int MaxValuesTotal = 4000;
    public const int MaxDepth = 8;

    // ------------------------------------------------------------------ giải mã

    public static IppDecodeResult Decode(byte[] buf, int length)
    {
        try
        {
            var r = new Reader(buf, length);
            var msg = ReadMessage(r);
            return new IppDecodeResult(IppDecodeStatus.Ok, msg, r.Pos, null);
        }
        catch (IppTruncatedException) { return new IppDecodeResult(IppDecodeStatus.NeedMoreData, null, 0, null); }
        catch (IppFormatException ex) { return new IppDecodeResult(IppDecodeStatus.Malformed, null, 0, ex.Message); }
    }

    public static IppDecodeResult Decode(ReadOnlySpan<byte> data) => Decode(data.ToArray(), data.Length);

    private sealed class Reader
    {
        private readonly byte[] _b;
        private readonly int _len;
        public int Pos;
        public int AttrCount, ValueCount;

        public Reader(byte[] b, int len) { _b = b; _len = len; }

        public byte U8() { if (Pos >= _len) throw new IppTruncatedException(); return _b[Pos++]; }

        public ushort U16()
        {
            if (Pos + 2 > _len) throw new IppTruncatedException();
            ushort v = BinaryPrimitives.ReadUInt16BigEndian(_b.AsSpan(Pos, 2));
            Pos += 2;
            return v;
        }

        public int I32()
        {
            if (Pos + 4 > _len) throw new IppTruncatedException();
            int v = BinaryPrimitives.ReadInt32BigEndian(_b.AsSpan(Pos, 4));
            Pos += 4;
            return v;
        }

        public ReadOnlySpan<byte> Take(int n)
        {
            if (n < 0) throw new IppFormatException("Độ dài âm.");
            if (Pos + n > _len) throw new IppTruncatedException();
            var s = _b.AsSpan(Pos, n);
            Pos += n;
            return s;
        }

        public string Utf8(int n) => Encoding.UTF8.GetString(Take(n));
    }

    private static IppMessage ReadMessage(Reader r)
    {
        var msg = new IppMessage { Major = r.U8(), Minor = r.U8(), Code = r.U16(), RequestId = r.I32() };
        IppAttributeGroup? cur = null;
        IppAttribute? last = null;
        while (true)
        {
            byte tag = r.U8();
            if (tag == (byte)IppTag.EndOfAttributes) break;
            if (tag < 0x10)
            {
                if (tag == 0) throw new IppFormatException("Delimiter-tag 0x00 là dành riêng.");
                cur = msg.AddGroup((IppTag)tag);
                last = null;
                continue;
            }
            if (cur is null) throw new IppFormatException("Thuộc tính xuất hiện trước khi có nhóm.");
            ushort nameLen = r.U16();
            if (nameLen == 0)
            {
                if (last is null) throw new IppFormatException("Giá trị bổ sung không có thuộc tính đứng trước.");
                last.Values.Add(ReadValue(r, tag, 0));
                if (++r.ValueCount > MaxValuesTotal) throw new IppFormatException("Quá nhiều giá trị.");
            }
            else
            {
                string name = r.Utf8(nameLen);
                var v = ReadValue(r, tag, 0);
                last = new IppAttribute(name, v);
                cur.Attributes.Add(last);
                if (++r.AttrCount > MaxAttributes) throw new IppFormatException("Quá nhiều thuộc tính.");
                if (++r.ValueCount > MaxValuesTotal) throw new IppFormatException("Quá nhiều giá trị.");
            }
        }
        return msg;
    }

    /// <summary>Đọc value-length + value của một giá trị (value-tag và name-length đã đọc).</summary>
    private static IppValue ReadValue(Reader r, byte tag, int depth)
    {
        ushort vlen = r.U16();
        var t = (IppTag)tag;

        if (tag == (byte)IppTag.BegCollection)
        {
            if (vlen != 0) r.Take(vlen); // lý thuyết 0; dung thứ
            if (depth >= MaxDepth) throw new IppFormatException("Collection lồng quá sâu.");
            return new IppValue(t, ReadCollection(r, depth + 1));
        }

        if (tag is >= 0x10 and <= 0x1F) // out-of-band
        {
            if (vlen != 0) r.Take(vlen);
            return new IppValue(t, null);
        }

        var data = r.Take(vlen);
        switch (tag)
        {
            case (byte)IppTag.Integer:
            case (byte)IppTag.Enum:
                if (vlen != 4) throw new IppFormatException($"Số nguyên phải dài 4 byte (nhận {vlen}).");
                return new IppValue(t, BinaryPrimitives.ReadInt32BigEndian(data));
            case (byte)IppTag.Boolean:
                if (vlen != 1) throw new IppFormatException("Boolean phải dài 1 byte.");
                return new IppValue(t, data[0] != 0);
            case (byte)IppTag.DateTime:
                if (vlen != 11) throw new IppFormatException("dateTime phải dài 11 byte.");
                return new IppValue(t, DecodeDate(data));
            case (byte)IppTag.Resolution:
                if (vlen != 9) throw new IppFormatException("resolution phải dài 9 byte.");
                return new IppValue(t, new IppResolution(BinaryPrimitives.ReadInt32BigEndian(data), BinaryPrimitives.ReadInt32BigEndian(data[4..]), (sbyte)data[8]));
            case (byte)IppTag.RangeOfInteger:
                if (vlen != 8) throw new IppFormatException("rangeOfInteger phải dài 8 byte.");
                return new IppValue(t, new IppRange(BinaryPrimitives.ReadInt32BigEndian(data), BinaryPrimitives.ReadInt32BigEndian(data[4..])));
            case (byte)IppTag.TextWithLanguage:
            case (byte)IppTag.NameWithLanguage:
            {
                if (vlen < 4) throw new IppFormatException("Chuỗi có ngôn ngữ quá ngắn.");
                int a = BinaryPrimitives.ReadUInt16BigEndian(data);
                if (2 + a + 2 > vlen) throw new IppFormatException("Độ dài ngôn ngữ sai.");
                string lang = Encoding.UTF8.GetString(data.Slice(2, a));
                int c = BinaryPrimitives.ReadUInt16BigEndian(data[(2 + a)..]);
                if (4 + a + c > vlen) throw new IppFormatException("Độ dài text sai.");
                return new IppValue(t, new IppLangText(lang, Encoding.UTF8.GetString(data.Slice(4 + a, c))));
            }
            case (byte)IppTag.TextWithoutLanguage:
            case (byte)IppTag.NameWithoutLanguage:
            case (byte)IppTag.Keyword:
            case (byte)IppTag.Uri:
            case (byte)IppTag.UriScheme:
            case (byte)IppTag.Charset:
            case (byte)IppTag.NaturalLanguage:
            case (byte)IppTag.MimeMediaType:
            case (byte)IppTag.MemberAttrName:
                return new IppValue(t, Encoding.UTF8.GetString(data));
            default:
                return new IppValue(t, data.ToArray()); // octetString và tag lạ: giữ nguyên byte
        }
    }

    private static IppCollection ReadCollection(Reader r, int depth)
    {
        var col = new IppCollection();
        IppAttribute? member = null;
        while (true)
        {
            byte tag = r.U8();
            ushort nameLen = r.U16();
            if (tag == (byte)IppTag.EndCollection)
            {
                if (nameLen != 0) throw new IppFormatException("endCollection có tên.");
                ushort vl = r.U16();
                if (vl != 0) r.Take(vl);
                return col;
            }
            if (tag == (byte)IppTag.MemberAttrName)
            {
                if (nameLen != 0) throw new IppFormatException("memberAttrName có name-length khác 0.");
                ushort vl = r.U16();
                if (vl == 0)
                {
                    // Dạng "giá trị bổ sung của thành viên" (một số máy khách): đọc giá trị kế tiếp.
                    if (member is null) throw new IppFormatException("memberAttrName rỗng không có thành viên đứng trước.");
                    byte vt0 = r.U8();
                    if (r.U16() != 0) throw new IppFormatException("Giá trị thành viên có tên.");
                    member.Values.Add(ReadValue(r, vt0, depth));
                    continue;
                }
                string mname = r.Utf8(vl);
                byte vt = r.U8();
                if (r.U16() != 0) throw new IppFormatException("Giá trị thành viên có tên.");
                member = new IppAttribute(mname, ReadValue(r, vt, depth));
                col.Members.Add(member);
                if (++r.ValueCount > MaxValuesTotal) throw new IppFormatException("Quá nhiều giá trị.");
            }
            else
            {
                if (nameLen != 0 || member is null) throw new IppFormatException("Giá trị trong collection không hợp lệ.");
                member.Values.Add(ReadValue(r, tag, depth));
                if (++r.ValueCount > MaxValuesTotal) throw new IppFormatException("Quá nhiều giá trị.");
            }
        }
    }

    private static DateTimeOffset DecodeDate(ReadOnlySpan<byte> d)
    {
        int year = BinaryPrimitives.ReadUInt16BigEndian(d);
        try
        {
            var dt = new DateTime(year, d[2], d[3], d[4], d[5], d[6], DateTimeKind.Unspecified).AddMilliseconds(d[7] * 100);
            char dir = (char)d[8];
            if (dir is not ('+' or '-')) throw new IppFormatException("dateTime: hướng múi giờ sai.");
            var off = new TimeSpan(d[9], d[10], 0);
            if (dir == '-') off = -off;
            return new DateTimeOffset(dt, off);
        }
        catch (ArgumentException) { throw new IppFormatException("dateTime không hợp lệ."); }
    }

    // ------------------------------------------------------------------ mã hoá

    public static byte[] Encode(IppMessage msg)
    {
        using var ms = new MemoryStream();
        WriteHeader(ms, msg);
        foreach (var g in msg.Groups)
        {
            ms.WriteByte((byte)g.Tag);
            foreach (var a in g.Attributes) WriteAttribute(ms, a, topLevel: true);
        }
        ms.WriteByte((byte)IppTag.EndOfAttributes);
        return ms.ToArray();
    }

    private static void WriteHeader(Stream s, IppMessage m)
    {
        Span<byte> h = stackalloc byte[8];
        h[0] = m.Major; h[1] = m.Minor;
        BinaryPrimitives.WriteUInt16BigEndian(h[2..], m.Code);
        BinaryPrimitives.WriteInt32BigEndian(h[4..], m.RequestId);
        s.Write(h);
    }

    private static void WriteU16(Stream s, int v)
    {
        if (v is < 0 or > 0xFFFF) throw new ArgumentException("Độ dài IPP vượt 65535.");
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }

    private static void WriteI32(Stream s, int v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteAttribute(Stream s, IppAttribute a, bool topLevel)
    {
        if (a.Values.Count == 0) throw new ArgumentException($"Thuộc tính '{a.Name}' không có giá trị.");
        for (int i = 0; i < a.Values.Count; i++)
            WriteValue(s, a.Values[i], i == 0 ? a.Name : "");
    }

    private static void WriteValue(Stream s, IppValue v, string name)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        s.WriteByte((byte)v.Tag);
        WriteU16(s, nameBytes.Length);
        s.Write(nameBytes);

        if (v.Tag == IppTag.BegCollection)
        {
            WriteU16(s, 0);
            var col = v.Value as IppCollection ?? throw new ArgumentException("begCollection không có IppCollection.");
            foreach (var m in col.Members)
            {
                if (m.Values.Count == 0) throw new ArgumentException($"Thành viên '{m.Name}' không có giá trị.");
                for (int i = 0; i < m.Values.Count; i++)
                {
                    if (i == 0)
                    {
                        byte[] mn = Encoding.UTF8.GetBytes(m.Name);
                        s.WriteByte((byte)IppTag.MemberAttrName);
                        WriteU16(s, 0);
                        WriteU16(s, mn.Length);
                        s.Write(mn);
                    }
                    WriteValue(s, m.Values[i], "");
                }
            }
            s.WriteByte((byte)IppTag.EndCollection);
            WriteU16(s, 0);
            WriteU16(s, 0);
            return;
        }

        if (v.IsOutOfBand) { WriteU16(s, 0); return; }

        switch (v.Tag)
        {
            case IppTag.Integer:
            case IppTag.Enum:
                WriteU16(s, 4);
                WriteI32(s, v.Value is int i32 ? i32 : throw new ArgumentException("Giá trị integer/enum phải là int."));
                break;
            case IppTag.Boolean:
                WriteU16(s, 1);
                s.WriteByte((byte)(v.Value is true ? 1 : 0));
                break;
            case IppTag.DateTime:
            {
                var d = v.Value is DateTimeOffset dto ? dto : throw new ArgumentException("dateTime phải là DateTimeOffset.");
                WriteU16(s, 11);
                Span<byte> b = stackalloc byte[11];
                BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)d.Year);
                b[2] = (byte)d.Month; b[3] = (byte)d.Day; b[4] = (byte)d.Hour; b[5] = (byte)d.Minute; b[6] = (byte)d.Second;
                b[7] = (byte)(d.Millisecond / 100);
                var off = d.Offset;
                b[8] = (byte)(off < TimeSpan.Zero ? '-' : '+');
                var abs = off < TimeSpan.Zero ? -off : off;
                b[9] = (byte)abs.Hours; b[10] = (byte)abs.Minutes;
                s.Write(b);
                break;
            }
            case IppTag.Resolution:
            {
                var r = v.Value is IppResolution rr ? rr : throw new ArgumentException("resolution phải là IppResolution.");
                WriteU16(s, 9);
                WriteI32(s, r.CrossFeed); WriteI32(s, r.Feed); s.WriteByte((byte)r.Units);
                break;
            }
            case IppTag.RangeOfInteger:
            {
                var r = v.Value is IppRange rg ? rg : throw new ArgumentException("rangeOfInteger phải là IppRange.");
                WriteU16(s, 8);
                WriteI32(s, r.Lower); WriteI32(s, r.Upper);
                break;
            }
            case IppTag.TextWithLanguage:
            case IppTag.NameWithLanguage:
            {
                var l = v.Value is IppLangText lt ? lt : throw new ArgumentException("Cần IppLangText.");
                byte[] lang = Encoding.UTF8.GetBytes(l.Language), text = Encoding.UTF8.GetBytes(l.Text);
                WriteU16(s, 4 + lang.Length + text.Length);
                WriteU16(s, lang.Length); s.Write(lang);
                WriteU16(s, text.Length); s.Write(text);
                break;
            }
            case IppTag.TextWithoutLanguage:
            case IppTag.NameWithoutLanguage:
            case IppTag.Keyword:
            case IppTag.Uri:
            case IppTag.UriScheme:
            case IppTag.Charset:
            case IppTag.NaturalLanguage:
            case IppTag.MimeMediaType:
            {
                byte[] b = Encoding.UTF8.GetBytes(v.Value as string ?? throw new ArgumentException($"Tag 0x{(byte)v.Tag:X2} cần chuỗi."));
                WriteU16(s, b.Length);
                s.Write(b);
                break;
            }
            default:
            {
                byte[] b = v.Value as byte[] ?? throw new ArgumentException($"Tag 0x{(byte)v.Tag:X2} cần byte[].");
                WriteU16(s, b.Length);
                s.Write(b);
                break;
            }
        }
    }
}
