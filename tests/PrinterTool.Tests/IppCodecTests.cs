using PrinterTool.Core.Ipp;

namespace PrinterTool.Tests;

public class IppCodecTests
{
    private static IppMessage Everything()
    {
        var m = new IppMessage { Major = 2, Minor = 0, Code = (ushort)IppOperation.GetPrinterAttributes, RequestId = 0x01020304 };
        var op = m.AddGroup(IppTag.OperationAttributes);
        op.Add(IppAttr.Charset("attributes-charset", "utf-8"));
        op.Add(IppAttr.Language("attributes-natural-language", "en"));
        op.Add(IppAttr.Uri("printer-uri", "ipp://host/ipp/print/x"));
        op.Add(IppAttr.Keyword("requested-attributes", "printer-name", "media-col-database", "job-template")); // 1setOf
        op.Add(IppAttr.Name("requesting-user-name", "Nguyễn Văn Á"));
        op.Add(IppAttr.Text("job-message", "xin chào"));
        op.Add(IppAttr.Mime("document-format", "application/pdf"));
        op.Add(IppAttr.UriScheme("x-scheme", "ipp"));
        var job = m.AddGroup(IppTag.JobAttributes);
        job.Add(IppAttr.Integer("copies", 3));
        job.Add(IppAttr.Integer("negative", -5));
        job.Add(IppAttr.Enum("orientation-requested", 4));
        job.Add(IppAttr.Boolean("ipp-attribute-fidelity", true));
        job.Add(IppAttr.Boolean("flag-false", false));
        job.Add(IppAttr.Resolution("printer-resolution", 600, 300));
        job.Add(IppAttr.Resolution("res-dpcm", 118, 118, IppEnums.ResolutionDpcm));
        job.Add(IppAttr.Range("page-ranges", 2, 9));
        job.Add(IppAttr.Date("date-time-at-creation", new DateTimeOffset(2026, 3, 4, 5, 6, 7, 800, TimeSpan.FromHours(7))));
        job.Add(IppAttr.Date("date-neg", new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.FromMinutes(-330))));
        job.Add(IppAttr.Octets("raw", new byte[] { 0, 1, 2, 250, 255 }));
        job.Add(new IppAttribute("name-lang", new IppValue(IppTag.NameWithLanguage, new IppLangText("vi", "Tên"))));
        job.Add(new IppAttribute("text-lang", new IppValue(IppTag.TextWithLanguage, new IppLangText("en-us", "hello"))));
        // collection media-col lồng nhau, thành viên nhiều giá trị
        var size = new IppCollection().Add(IppAttr.Integer("x-dimension", 21000)).Add(IppAttr.Integer("y-dimension", 29700));
        var mediaCol = new IppCollection()
            .Add(IppAttr.Integer("media-left-margin", 423, 500))
            .Add(IppAttr.Collection("media-size", size))
            .Add(IppAttr.Keyword("media-type", "stationery"));
        job.Add(IppAttr.Collection("media-col", mediaCol));
        // 1setOf collection
        job.Add(IppAttr.Collections("media-col-database", new[] { mediaCol, new IppCollection().Add(IppAttr.Keyword("media-source", "auto")) }));
        var pr = m.AddGroup(IppTag.PrinterAttributes);
        pr.Add(IppAttr.Enum("operations-supported", 2, 4, 5, 6, 8, 9, 10, 11, 0x39, 0x3B, 0x3C));
        var un = m.AddGroup(IppTag.UnsupportedAttributes);
        un.Add(IppAttr.UnsupportedValue("bad-attr"));
        un.Add(IppAttr.NoValue("nv"));
        un.Add(new IppAttribute("unk", new IppValue(IppTag.Unknown, null)));
        un.Add(new IppAttribute("ns", new IppValue(IppTag.NotSettable, null)));
        un.Add(new IppAttribute("del", new IppValue(IppTag.DeleteAttribute, null)));
        un.Add(new IppAttribute("adm", new IppValue(IppTag.AdminDefine, null)));
        return m;
    }

    [Fact]
    public void RoundTrip_AllValueTags_ReencodesToIdenticalBytes()
    {
        var src = Everything();
        byte[] wire = IppCodec.Encode(src);
        var r = IppCodec.Decode(wire);
        Assert.Equal(IppDecodeStatus.Ok, r.Status);
        Assert.Equal(wire.Length, r.Consumed);
        var back = r.Message!;
        Assert.Equal(src.Code, back.Code);
        Assert.Equal(0x01020304, back.RequestId);
        Assert.Equal(4, back.Groups.Count);
        Assert.Equal(wire, IppCodec.Encode(back)); // mã hoá lại phải trùng từng byte

        var op = back.Group(IppTag.OperationAttributes)!;
        Assert.Equal(new[] { "printer-name", "media-col-database", "job-template" }, op.Find("requested-attributes")!.Strings.ToArray());
        Assert.Equal("Nguyễn Văn Á", op.Find("requesting-user-name")!.First!.AsString);

        var job = back.Group(IppTag.JobAttributes)!;
        Assert.Equal(3, job.Find("copies")!.First!.AsInt);
        Assert.Equal(-5, job.Find("negative")!.First!.AsInt);
        Assert.True(job.Find("ipp-attribute-fidelity")!.First!.AsBool);
        Assert.False(job.Find("flag-false")!.First!.AsBool);
        Assert.Equal(new IppResolution(600, 300, IppEnums.ResolutionDpi), job.Find("printer-resolution")!.First!.Value);
        Assert.Equal(new IppRange(2, 9), job.Find("page-ranges")!.First!.Value);
        var d = (DateTimeOffset)job.Find("date-time-at-creation")!.First!.Value!;
        Assert.Equal(new DateTimeOffset(2026, 3, 4, 5, 6, 7, 800, TimeSpan.FromHours(7)), d);
        Assert.Equal(TimeSpan.FromMinutes(-330), ((DateTimeOffset)job.Find("date-neg")!.First!.Value!).Offset);
        Assert.Equal(new byte[] { 0, 1, 2, 250, 255 }, (byte[])job.Find("raw")!.First!.Value!);
        Assert.Equal(new IppLangText("vi", "Tên"), job.Find("name-lang")!.First!.Value);
        Assert.Equal(IppTag.TextWithLanguage, job.Find("text-lang")!.Tag);

        var mc = job.Find("media-col")!.First!.AsCollection!;
        Assert.Equal(new[] { 423, 500 }, mc.Find("media-left-margin")!.Values.Select(v => v.AsInt).ToArray()); // thành viên nhiều giá trị
        var sz = mc.Find("media-size")!.First!.AsCollection!;
        Assert.Equal(21000, sz.Find("x-dimension")!.First!.AsInt);
        var db = job.Find("media-col-database")!;
        Assert.Equal(2, db.Values.Count);
        Assert.Equal("auto", db.Values[1].AsCollection!.Find("media-source")!.First!.AsString);

        var un = back.Group(IppTag.UnsupportedAttributes)!;
        Assert.Equal(IppTag.Unsupported, un.Find("bad-attr")!.Tag);
        Assert.Equal(IppTag.NoValue, un.Find("nv")!.Tag);
        Assert.Equal(IppTag.Unknown, un.Find("unk")!.Tag);
        Assert.Equal(IppTag.NotSettable, un.Find("ns")!.Tag);
        Assert.Equal(IppTag.DeleteAttribute, un.Find("del")!.Tag);
        Assert.Equal(IppTag.AdminDefine, un.Find("adm")!.Tag);
        Assert.True(un.Find("nv")!.First!.IsOutOfBand);
    }

    [Fact]
    public void Encode_KnownBytes_MatchRfc8010Layout()
    {
        var m = new IppMessage { Major = 1, Minor = 1, Code = 0x000B, RequestId = 7 };
        var g = m.AddGroup(IppTag.OperationAttributes);
        g.Add(IppAttr.Charset("attributes-charset", "utf-8"));
        byte[] expected =
        {
            0x01, 0x01, 0x00, 0x0B, 0x00, 0x00, 0x00, 0x07,
            0x01,
            0x47, 0x00, 0x12, (byte)'a', (byte)'t', (byte)'t', (byte)'r', (byte)'i', (byte)'b', (byte)'u', (byte)'t', (byte)'e', (byte)'s', (byte)'-', (byte)'c', (byte)'h', (byte)'a', (byte)'r', (byte)'s', (byte)'e', (byte)'t',
            0x00, 0x05, (byte)'u', (byte)'t', (byte)'f', (byte)'-', (byte)'8',
            0x03,
        };
        Assert.Equal(expected, IppCodec.Encode(m));
    }

    [Fact]
    public void Encode_Collection_UsesBegMemberEndLayout()
    {
        var m = new IppMessage { Code = 2, RequestId = 1 };
        var g = m.AddGroup(IppTag.JobAttributes);
        g.Add(IppAttr.Collection("c", new IppCollection().Add(IppAttr.Integer("n", 5))));
        byte[] w = IppCodec.Encode(m);
        // sau header(8)+group(1): 34 | 0001 'c' | 0000 | 4A 0000 0001 'n' | 21 0000 0004 00000005 | 37 0000 0000
        byte[] body = w[9..^1];
        byte[] expect =
        {
            0x34, 0x00, 0x01, (byte)'c', 0x00, 0x00,
            0x4A, 0x00, 0x00, 0x00, 0x01, (byte)'n',
            0x21, 0x00, 0x00, 0x00, 0x04, 0x00, 0x00, 0x00, 0x05,
            0x37, 0x00, 0x00, 0x00, 0x00,
        };
        Assert.Equal(expect, body);
    }

    [Fact]
    public void Decode_EveryStrictPrefix_NeedsMoreData_NeverMalformedOrOk()
    {
        byte[] wire = IppCodec.Encode(Everything());
        for (int n = 0; n < wire.Length; n++)
        {
            var r = IppCodec.Decode(wire, n);
            Assert.True(r.Status == IppDecodeStatus.NeedMoreData, $"prefix {n}/{wire.Length} → {r.Status} {r.Error}");
        }
        Assert.Equal(IppDecodeStatus.Ok, IppCodec.Decode(wire, wire.Length).Status);
    }

    [Fact]
    public void Decode_LeavesDocumentBytesAfterEndTag()
    {
        byte[] head = IppCodec.Encode(Everything());
        byte[] doc = { 0xFF, 0xD8, 0xFF, 0x03, 0x03, 0x03 };
        byte[] all = head.Concat(doc).ToArray();
        var r = IppCodec.Decode(all, all.Length);
        Assert.Equal(IppDecodeStatus.Ok, r.Status);
        Assert.Equal(head.Length, r.Consumed);
        Assert.Equal(doc, all[r.Consumed..]);
    }

    private static byte[] Raw(params byte[] b) => b;

    [Fact]
    public void Decode_Malformed_IsDetected()
    {
        byte[] hdr = { 2, 0, 0, 0x0B, 0, 0, 0, 1 };
        // integer dài 3 byte
        var bad1 = hdr.Concat(new byte[] { 0x01, 0x21, 0, 1, (byte)'a', 0, 3, 0, 0, 0, 0x03 }).ToArray();
        Assert.Equal(IppDecodeStatus.Malformed, IppCodec.Decode(bad1, bad1.Length).Status);
        // boolean dài 2 byte
        var bad2 = hdr.Concat(new byte[] { 0x01, 0x22, 0, 1, (byte)'a', 0, 2, 1, 1, 0x03 }).ToArray();
        Assert.Equal(IppDecodeStatus.Malformed, IppCodec.Decode(bad2, bad2.Length).Status);
        // giá trị bổ sung (name-length 0) khi chưa có thuộc tính
        var bad3 = hdr.Concat(new byte[] { 0x01, 0x21, 0, 0, 0, 4, 0, 0, 0, 1, 0x03 }).ToArray();
        Assert.Equal(IppDecodeStatus.Malformed, IppCodec.Decode(bad3, bad3.Length).Status);
        // thuộc tính trước nhóm
        var bad4 = hdr.Concat(new byte[] { 0x21, 0, 1, (byte)'a', 0, 4, 0, 0, 0, 1, 0x03 }).ToArray();
        Assert.Equal(IppDecodeStatus.Malformed, IppCodec.Decode(bad4, bad4.Length).Status);
        // delimiter 0x00
        var bad5 = hdr.Concat(new byte[] { 0x00, 0x03 }).ToArray();
        Assert.Equal(IppDecodeStatus.Malformed, IppCodec.Decode(bad5, bad5.Length).Status);
        // collection thiếu endCollection nhưng gặp end-of-attributes: 0x03 bị đọc như value-tag → thiếu dữ liệu (không bao giờ Ok)
        var bad6 = hdr.Concat(new byte[] { 0x01, 0x34, 0, 1, (byte)'c', 0, 0, 0x03 }).ToArray();
        Assert.NotEqual(IppDecodeStatus.Ok, IppCodec.Decode(bad6, bad6.Length).Status);
    }

    [Fact]
    public void Decode_DeepCollectionNesting_IsRejected()
    {
        var ms = new MemoryStream();
        ms.Write(new byte[] { 2, 0, 0, 2, 0, 0, 0, 1, 0x02 });
        for (int i = 0; i < 12; i++)
        {
            if (i == 0) ms.Write(new byte[] { 0x34, 0, 1, (byte)'c', 0, 0 });
            else
            {
                ms.Write(new byte[] { 0x4A, 0, 0, 0, 1, (byte)'m' });
                ms.Write(new byte[] { 0x34, 0, 0, 0, 0 });
            }
        }
        var data = ms.ToArray();
        var r = IppCodec.Decode(data, data.Length);
        Assert.Equal(IppDecodeStatus.Malformed, r.Status);
    }

    [Fact]
    public void Decode_ManyAttributes_AreCapped()
    {
        var ms = new MemoryStream();
        ms.Write(new byte[] { 2, 0, 0, 2, 0, 0, 0, 1, 0x01 });
        for (int i = 0; i < IppCodec.MaxAttributes + 5; i++)
        {
            byte[] name = System.Text.Encoding.ASCII.GetBytes("a" + i);
            ms.WriteByte(0x21); ms.WriteByte(0); ms.WriteByte((byte)name.Length); ms.Write(name);
            ms.Write(new byte[] { 0, 4, 0, 0, 0, 1 });
        }
        ms.WriteByte(0x03);
        var d = ms.ToArray();
        Assert.Equal(IppDecodeStatus.Malformed, IppCodec.Decode(d, d.Length).Status);
    }

    [Fact]
    public void Decode_UnknownValueTag_KeepsRawBytes()
    {
        byte[] d = { 2, 0, 0, 2, 0, 0, 0, 1, 0x01, 0x7F, 0, 1, (byte)'x', 0, 2, 9, 8, 0x03 };
        var r = IppCodec.Decode(d, d.Length);
        Assert.Equal(IppDecodeStatus.Ok, r.Status);
        Assert.Equal(new byte[] { 9, 8 }, (byte[])r.Message!.Groups[0].Find("x")!.First!.Value!);
    }

    [Fact]
    public void Encode_RejectsOversizeLength_AndWrongValueType()
    {
        var m = new IppMessage { Code = 2, RequestId = 1 };
        m.AddGroup(IppTag.OperationAttributes).Add(new IppAttribute("big", new IppValue(IppTag.OctetString, new byte[70000])));
        Assert.Throws<ArgumentException>(() => IppCodec.Encode(m));
        var m2 = new IppMessage { Code = 2, RequestId = 1 };
        m2.AddGroup(IppTag.OperationAttributes).Add(new IppAttribute("x", new IppValue(IppTag.Integer, "not-int")));
        Assert.Throws<ArgumentException>(() => IppCodec.Encode(m2));
    }

    [Fact]
    public void Truncate_NeverSplitsUtf8OrSurrogates()
    {
        string s = "Máy in 😀😀😀";
        for (int max = 0; max < 30; max++)
        {
            string t = IppText.Truncate(s, max);
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(t) <= max);
            Assert.StartsWith(t, s, StringComparison.Ordinal);
            Assert.DoesNotContain('�', t);
        }
        Assert.Equal(s, IppText.Truncate(s, 200));
    }
}
