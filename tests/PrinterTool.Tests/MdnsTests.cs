using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Threading.Channels;
using PrinterTool.Core.Ipp;
using static PrinterTool.Tests.IppTestKit;

namespace PrinterTool.Tests;

/// <summary>Transport giả: ghi lại gói gửi, cho phép bơm gói nhận; tuỳ chọn "loopback" (gói gửi đa hướng quay lại như MulticastLoopback thật).</summary>
public sealed class FakeMdnsTransport : IMdnsTransport
{
    private readonly Channel<MdnsReceived> _rx = Channel.CreateUnbounded<MdnsReceived>();
    private readonly List<(byte[] Data, IPEndPoint Dest)> _sent = new();
    public IPAddress? Iface;
    public Exception? UseInterfaceFails;
    public bool Loopback;
    public bool Disposed;
    public static readonly IPEndPoint Peer = new(IPAddress.Parse("192.168.1.130"), 5353);

    public void UseInterface(IPAddress address)
    {
        if (UseInterfaceFails is not null) throw UseInterfaceFails;
        Iface = address;
    }

    public ValueTask SendAsync(byte[] data, IPEndPoint destination, CancellationToken ct)
    {
        lock (_sent) _sent.Add((data, destination));
        if (Loopback && Equals(destination, MdnsResponder.Group)) _rx.Writer.TryWrite(new MdnsReceived(data, new IPEndPoint(IPAddress.Parse("192.168.1.5"), 5353)));
        return ValueTask.CompletedTask;
    }

    public async ValueTask<MdnsReceived?> ReceiveAsync(CancellationToken ct)
    {
        try
        {
            if (await _rx.Reader.WaitToReadAsync(ct).ConfigureAwait(false) && _rx.Reader.TryRead(out var r)) return r;
        }
        catch (ChannelClosedException) { }
        return null;
    }

    public void Inject(byte[] data, IPEndPoint? from = null) => _rx.Writer.TryWrite(new MdnsReceived(data, from ?? Peer));
    public void Dispose() { Disposed = true; _rx.Writer.TryComplete(); }

    public List<(MdnsMessage Msg, IPEndPoint Dest)> Sent()
    {
        lock (_sent) return _sent.Select(s => (MdnsPacket.Parse(s.Data, s.Data.Length)!, s.Dest)).ToList();
    }

    public int Count { get { lock (_sent) return _sent.Count; } }
    public void Clear() { lock (_sent) _sent.Clear(); }
}

public class MdnsPacketTests
{
    private static MdnsRecord[] Sample() => new[]
    {
        MdnsRecord.Ptr("_ipp._tcp.local", "HP (PrinterTool)._ipp._tcp.local", 4500),
        MdnsRecord.Srv("HP (PrinterTool)._ipp._tcp.local", "printertool-pc.local", 631, 120),
        MdnsRecord.Txt("HP (PrinterTool)._ipp._tcp.local", new[] { ("rp", "ipp/print/hp"), ("URF", "V1.4,W8") }, 4500),
        MdnsRecord.A("printertool-pc.local", IPAddress.Parse("192.168.1.5"), 120),
    };

    [Fact]
    public void BuildParse_RoundTrip_AllRecordTypes_QuestionsAndFlags()
    {
        var qs = new[] { new MdnsQuestion("_ipp._tcp.local", DnsWire.TypePtr, true), new MdnsQuestion("x.local", 255) };
        byte[] pkt = MdnsPacket.Build(0x1234, 0x8400, qs, Sample(), new[] { Sample()[3] }, new[] { Sample()[2] });
        var m = MdnsPacket.Parse(pkt, pkt.Length)!;
        Assert.Equal((0x1234, 0x8400, true), (m.Id, m.Flags, m.IsResponse));
        Assert.Equal(2, m.Questions.Count);
        Assert.True(m.Questions[0].UnicastResponse);
        Assert.False(m.Questions[1].UnicastResponse);
        Assert.Equal(255, m.Questions[1].Type);
        Assert.Equal(4, m.Answers.Count);
        Assert.Single(m.Authority);
        Assert.Single(m.Additional);
        Assert.Equal("HP (PrinterTool)._ipp._tcp.local", m.Answers[0].PtrTarget);
        Assert.False(m.Answers[0].CacheFlush);
        Assert.True(m.Answers[1].CacheFlush);
        Assert.Equal(631, m.Answers[1].SrvPort);
        Assert.Equal("printertool-pc.local", m.Answers[1].SrvTarget);
        Assert.Equal(new[] { "rp=ipp/print/hp", "URF=V1.4,W8" }, m.Answers[2].TxtStrings.ToArray());
        Assert.Equal("192.168.1.5", m.Answers[3].Address!.ToString());
        Assert.Equal(120, m.Answers[3].Ttl);
        for (int i = 0; i < 4; i++) Assert.True(m.Answers[i].SameAs(Sample()[i]));
    }

    [Fact]
    public void Parse_CompressedNames_PointersInNamesAndRdata()
    {
        var ms = new MemoryStream();
        void Raw(params byte[] b) => ms.Write(b);
        void U16(int v) { ms.WriteByte((byte)(v >> 8)); ms.WriteByte((byte)v); }
        Raw(0, 0, 0x84, 0, 0, 0, 0, 2, 0, 0, 0, 0);
        int nameStart = (int)ms.Position;             // "_ipp._tcp.local"
        Raw(4); Raw(Encoding.ASCII.GetBytes("_ipp")); Raw(4); Raw(Encoding.ASCII.GetBytes("_tcp"));
        int localPos = (int)ms.Position;
        Raw(5); Raw(Encoding.ASCII.GetBytes("local")); Raw(0);
        U16(12); U16(1); Raw(0, 0, 0x11, 0x94);
        // rdata: "Foo" + pointer → nameStart
        int instPos = (int)ms.Position + 2;
        U16(1 + 3 + 2);
        Raw(3); Raw(Encoding.ASCII.GetBytes("Foo")); Raw((byte)(0xC0 | (nameStart >> 8)), (byte)nameStart);
        // bản ghi 2: tên = con trỏ tới instance; SRV; target "host" + pointer tới "local"
        Raw((byte)(0xC0 | (instPos >> 8)), (byte)instPos);
        U16(33); U16(0x8001); Raw(0, 0, 0, 120);
        U16(6 + 1 + 4 + 2);
        U16(0); U16(0); U16(631);
        Raw(4); Raw(Encoding.ASCII.GetBytes("host")); Raw((byte)(0xC0 | (localPos >> 8)), (byte)localPos);
        byte[] p = ms.ToArray();
        var m = MdnsPacket.Parse(p, p.Length)!;
        Assert.Equal(2, m.Answers.Count);
        Assert.Equal("_ipp._tcp.local", m.Answers[0].Name);
        Assert.Equal("Foo._ipp._tcp.local", m.Answers[0].PtrTarget);
        Assert.Equal("Foo._ipp._tcp.local", m.Answers[1].Name);
        Assert.Equal("host.local", m.Answers[1].SrvTarget);
        Assert.Equal(631, m.Answers[1].SrvPort);
        Assert.True(m.Answers[1].CacheFlush);
        // Dữ liệu chuẩn (không nén) khớp bản ghi dựng thẳng
        Assert.True(m.Answers[0].SameAs(MdnsRecord.Ptr("_ipp._tcp.local", "foo._IPP._tcp.local", 1))); // không phân biệt hoa/thường
    }

    [Fact]
    public void Parse_GarbageTruncatedAndLoops_ReturnNullNeverThrow()
    {
        var rnd = new Random(11);
        for (int i = 0; i < 2000; i++)
        {
            var b = new byte[rnd.Next(0, 200)];
            rnd.NextBytes(b);
            if (b.Length >= 12 && i % 2 == 0) { b[4] = 0; b[5] = (byte)rnd.Next(0, 3); b[6] = 0; b[7] = (byte)rnd.Next(0, 4); }
            _ = MdnsPacket.Parse(b, b.Length);
        }
        byte[] good = MdnsPacket.Build(0, 0x8400, Array.Empty<MdnsQuestion>(), Sample(), Array.Empty<MdnsRecord>(), Array.Empty<MdnsRecord>());
        for (int cut = 0; cut < good.Length; cut++) _ = MdnsPacket.Parse(good[..cut], cut); // mọi tiền tố: không ném
        Assert.Null(MdnsPacket.Parse(good, good.Length - 1));
        // con trỏ tự trỏ
        byte[] loop = { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0xC0, 12, 0, 12, 0, 1, 0, 0, 0, 1, 0, 0 };
        Assert.Null(MdnsPacket.Parse(loop, loop.Length));
        // số lượng khai báo khổng lồ
        byte[] huge = new byte[12];
        huge[7] = 255; huge[6] = 255;
        Assert.Null(MdnsPacket.Parse(huge, huge.Length));
        Assert.Null(MdnsPacket.Parse(new byte[5], 5));
    }

    [Fact]
    public void BuildResponses_SplitsUnder1440_KeepsEveryRecord_EchoesQuestionOnlyInFirst()
    {
        var recs = Enumerable.Range(0, 40).Select(i => MdnsRecord.Txt($"printer-{i:D2}._ipp._tcp.local", new[] { ("note", new string('x', 200)), ("ty", new string('y', 200)) }, 4500)).ToList();
        var q = new[] { new MdnsQuestion("_ipp._tcp.local", DnsWire.TypePtr) };
        var packets = MdnsPacket.BuildResponses(7, recs, new[] { MdnsRecord.A("h.local", IPAddress.Loopback, 120) }, q);
        Assert.True(packets.Count > 1);
        Assert.All(packets, p => Assert.True(p.Length <= MdnsPacket.MaxPacket, p.Length.ToString()));
        var parsed = packets.Select(p => MdnsPacket.Parse(p, p.Length)!).ToList();
        Assert.All(parsed, m => { Assert.Equal(7, m.Id); Assert.True(m.IsResponse); });
        Assert.Single(parsed[0].Questions);
        Assert.All(parsed.Skip(1), m => Assert.Empty(m.Questions));
        int total = parsed.Sum(m => m.Answers.Count + m.Additional.Count);
        Assert.Equal(41, total);
        Assert.Equal(40, parsed.SelectMany(m => m.Answers).Count(r => r.Type == DnsWire.TypeTxt));
    }

    [Fact]
    public void BuildResponses_EmptyInput_StillOneValidPacket_AndSmallStaysOne()
    {
        Assert.Single(MdnsPacket.BuildResponses(0, Array.Empty<MdnsRecord>(), Array.Empty<MdnsRecord>()));
        Assert.Single(MdnsPacket.BuildResponses(0, Sample(), Array.Empty<MdnsRecord>()));
    }

    [Fact]
    public void Txt_StringsOver255AreDropped_EmptyListIsSingleEmptyString()
    {
        var t = MdnsRecord.Txt("x.local", new[] { ("a", "1"), ("big", new string('z', 300)), ("b", "2") }, 10);
        Assert.Equal(new[] { "a=1", "b=2" }, t.TxtStrings.ToArray());
        Assert.All(t.TxtStrings, s => Assert.True(Encoding.UTF8.GetByteCount(s) <= 255));
        var e = MdnsRecord.Txt("x.local", Array.Empty<(string, string)>(), 10);
        Assert.Equal(new byte[] { 0 }, e.Data);
        Assert.Empty(e.TxtStrings);
        // TXT thật từ DnsSd.BuildTxt: mọi chuỗi ≤ 255 byte khi lên dây
        var txt = DnsSd.BuildTxt(OneProfile()[0] with { DriverName = new string('Đ', 300) }, "PC", "pc.local", 631);
        var rec = MdnsRecord.Txt("x.local", txt, 4500);
        Assert.Equal(txt.Count, rec.TxtStrings.Count);
        Assert.StartsWith("rp=", rec.TxtStrings[0]);
    }

    [Fact]
    public void Names_Encode_RejectsBadLabels_AndNormIsCaseInsensitive()
    {
        Assert.Throws<ArgumentException>(() => MdnsNames.Encode("a..b"));
        Assert.Throws<ArgumentException>(() => MdnsNames.Encode(new string('a', 64) + ".local"));
        Assert.Equal(new byte[] { 0 }, MdnsNames.Encode(""));
        Assert.True(MdnsNames.Equal("HP._ipp._tcp.local.", "hp._IPP._tcp.local"));
    }

    [Theory]
    [InlineData("HP", 1, "HP")]
    [InlineData("HP", 2, "HP (2)")]
    [InlineData("HP (PrinterTool)", 3, "HP (PrinterTool) (3)")]
    public void InstanceRename_AppendsCounter(string name, int n, string expected) => Assert.Equal(expected, MdnsNaming.Instance(name, n));

    [Fact]
    public void InstanceRename_StaysWithin63Bytes_NeverSplitsChars()
    {
        string b = string.Concat(Enumerable.Repeat("Đường", 20));
        string r = MdnsNaming.Instance(b, 12);
        Assert.True(Encoding.UTF8.GetByteCount(r) <= 63);
        Assert.EndsWith(" (12)", r);
        Assert.DoesNotContain('�', r);
    }

    [Fact]
    public void HostRename_AppendsDashN_AndKeepsLabelUnder64()
    {
        Assert.Equal("PrinterTool-pc.local", MdnsNaming.Host("PrinterTool-pc.local", 1));
        Assert.Equal("PrinterTool-pc-2.local", MdnsNaming.Host("PrinterTool-pc.local", 2));
        string longHost = new string('a', 63) + ".local";
        string r = MdnsNaming.Host(longHost, 10);
        Assert.EndsWith("-10.local", r);
        Assert.True(r.Length - ".local".Length <= 63);
    }

    [Theory]
    [InlineData("KETOAN-PC", "PrinterTool-ketoan-pc.local")]
    [InlineData("", "PrinterTool-printertool.local")]
    public void OwnHostName_IsPrefixedAndNeverTheWindowsMachineName(string machine, string expected)
    {
        Assert.Equal(expected, DnsSd.OwnHostName(machine));
        Assert.NotEqual(DnsSd.HostName(machine), DnsSd.OwnHostName(machine));
        Assert.True(DnsSd.OwnHostName(new string('A', 200)).Length - 6 <= 63);
    }
}

public class MdnsResponderTests
{
    private static readonly IPAddress Ip = IPAddress.Parse("192.168.1.5");
    private const string Host = "PrinterTool-pc.local";
    private const string Inst = "HP LaserJet (PrinterTool)";
    private static readonly string Fq = Inst + "._ipp._tcp.local";

    private static MdnsResponderOptions Fast(Func<DateTime>? clock = null, int probeMs = 1) => new()
    {
        ProbeInterval = TimeSpan.FromMilliseconds(probeMs), AnnounceInterval = TimeSpan.FromMilliseconds(1),
        Clock = clock ?? (() => DateTime.UtcNow),
    };

    private static MdnsPrinterEntry Entry(string name = Inst, ushort port = 631) =>
        new(name, port, new List<(string, string)> { ("txtvers", "1"), ("rp", "ipp/print/hp"), ("ty", "HP"), ("URF", "V1.4,W8,SRGB24") }, "Máy chủ PC");

    private static MdnsPublication Pub(IPAddress? ip = null, bool subtypes = true, params MdnsPrinterEntry[] printers) =>
        new(Host, ip ?? Ip, printers.Length == 0 ? new[] { Entry() } : printers, subtypes);

    private static byte[] Query(IEnumerable<MdnsQuestion> qs, int id = 0, IEnumerable<MdnsRecord>? known = null) =>
        MdnsPacket.Build(id, 0, qs.ToList(), (known ?? Array.Empty<MdnsRecord>()).ToList(), Array.Empty<MdnsRecord>(), Array.Empty<MdnsRecord>());

    private static MdnsQuestion Q(string name, int type, bool qu = false) => new(name, type, qu);

    private static async Task<(MdnsResponder R, FakeMdnsTransport T)> StartedAsync(Func<DateTime>? clock = null, MdnsPublication? pub = null)
    {
        TestSupport.Init();
        var t = new FakeMdnsTransport();
        var r = new MdnsResponder(t, Fast(clock));
        var res = await r.PublishAsync(pub ?? Pub());
        Assert.True(res.Ok, res.Error);
        t.Clear();
        return (r, t);
    }

    [Fact]
    public async Task Publish_SendsThreeProbes_ThenTwoAnnouncements_WithCorrectRecords()
    {
        TestSupport.Init();
        var t = new FakeMdnsTransport();
        using var r = new MdnsResponder(t, Fast());
        var res = await r.PublishAsync(Pub());
        Assert.True(res.Ok);
        Assert.Equal(Host, res.Host);
        Assert.Equal(new[] { Inst }, res.Instances.ToArray());
        Assert.Equal(Ip, t.Iface);

        var sent = t.Sent();
        Assert.All(sent, s => Assert.Equal(MdnsResponder.Group, s.Dest));
        var probes = sent.Where(s => !s.Msg.IsResponse).ToList();
        var announces = sent.Where(s => s.Msg.IsResponse).ToList();
        // host + instance _ipp + instance _printer = 3 tên, mỗi tên 3 lần
        Assert.Equal(9, probes.Count);
        Assert.All(probes, p =>
        {
            Assert.Equal(0, p.Msg.Flags);
            var q = Assert.Single(p.Msg.Questions);
            Assert.Equal(255, q.Type);
            Assert.True(q.UnicastResponse);
            Assert.NotEmpty(p.Msg.Authority);
        });
        Assert.Contains(probes, p => p.Msg.Questions[0].Name == Host && p.Msg.Authority[0].Type == DnsWire.TypeA);
        Assert.Contains(probes, p => p.Msg.Questions[0].Name == Fq && p.Msg.Authority.Any(a => a.Type == DnsWire.TypeSrv) && p.Msg.Authority.Any(a => a.Type == DnsWire.TypeTxt));
        // thứ tự: mọi probe đứng trước mọi announce
        Assert.True(sent.FindIndex(s => s.Msg.IsResponse) > sent.FindLastIndex(s => !s.Msg.IsResponse));
        Assert.Equal(2, announces.Count);
        Assert.All(announces, a => Assert.Equal(0x8400, a.Msg.Flags));

        var all = announces[0].Msg.Answers.Concat(announces[0].Msg.Additional).ToList();
        Assert.Equal(all.Count, r.Records.Count);
        Assert.Contains(all, x => x.Type == DnsWire.TypePtr && x.Name == "_ipp._tcp.local" && x.PtrTarget == Fq && !x.CacheFlush && x.Ttl == 4500);
        Assert.Contains(all, x => x.Type == DnsWire.TypePtr && x.Name == "_universal._sub._ipp._tcp.local" && x.PtrTarget == Fq);
        Assert.Contains(all, x => x.Type == DnsWire.TypePtr && x.Name == "_print._sub._ipp._tcp.local" && x.PtrTarget == Fq);
        Assert.Contains(all, x => x.Type == DnsWire.TypePtr && x.Name == "_services._dns-sd._udp.local" && x.PtrTarget == "_ipp._tcp.local");
        Assert.Contains(all, x => x.Type == DnsWire.TypePtr && x.Name == "_printer._tcp.local" && x.PtrTarget == Inst + "._printer._tcp.local");
        Assert.Contains(all, x => x.Type == DnsWire.TypeSrv && x.Name == Fq && x.SrvTarget == Host && x.SrvPort == 631 && x.CacheFlush && x.Ttl == 120);
        Assert.Contains(all, x => x.Type == DnsWire.TypeSrv && x.Name == Inst + "._printer._tcp.local" && x.SrvPort == 0);
        Assert.Contains(all, x => x.Type == DnsWire.TypeTxt && x.Name == Fq && x.CacheFlush && x.Ttl == 4500 && x.TxtStrings.Contains("rp=ipp/print/hp"));
        Assert.Contains(all, x => x.Type == DnsWire.TypeA && x.Name == Host && x.Address!.Equals(Ip) && x.CacheFlush && x.Ttl == 120);
        Assert.All(all.Where(x => x.Type == DnsWire.TypePtr), x => Assert.False(x.CacheFlush)); // PTR là bản ghi chia sẻ
    }

    [Fact]
    public async Task Publish_WithoutSubtypes_OmitsSubtypePtrs()
    {
        var (r, t) = await StartedAsync(pub: Pub(subtypes: false));
        using var _ = r;
        Assert.DoesNotContain(r.Records, x => x.Name.Contains("._sub."));
        Assert.Contains(r.Records, x => x.Name == "_ipp._tcp.local");
    }

    [Fact]
    public async Task Publish_ZeroPrinters_IsOk_AndWithdrawsEverything()
    {
        var (r, t) = await StartedAsync();
        using var _ = r;
        int n = r.Records.Count;
        var res = await r.PublishAsync(new MdnsPublication(Host, Ip, Array.Empty<MdnsPrinterEntry>()));
        Assert.True(res.Ok);
        Assert.Empty(r.Records);
        var bye = t.Sent().Where(s => s.Msg.IsResponse).SelectMany(s => s.Msg.Answers).ToList();
        Assert.Equal(n, bye.Count);
        Assert.All(bye, b => Assert.Equal(0, b.Ttl));
    }

    [Fact]
    public async Task UseInterfaceFailure_ReturnsError_NoThrow()
    {
        TestSupport.Init();
        var t = new FakeMdnsTransport { UseInterfaceFails = new System.Net.Sockets.SocketException(10048) };
        using var r = new MdnsResponder(t, Fast());
        var res = await r.PublishAsync(Pub());
        Assert.False(res.Ok);
        Assert.Contains("5353", res.Error);
        Assert.Empty(r.Records);
        Assert.Equal(0, t.Count);
    }

    // ------------------------------------------------------------------ trả lời truy vấn

    [Fact]
    public async Task Query_PtrQm_AnswersMulticast_WithSrvTxtAAsAdditional()
    {
        var (r, t) = await StartedAsync();
        using var _ = r;
        await r.HandlePacketAsync(new MdnsReceived(Query(new[] { Q("_ipp._tcp.local", DnsWire.TypePtr) }), FakeMdnsTransport.Peer));
        var (m, dest) = Assert.Single(t.Sent());
        Assert.Equal(MdnsResponder.Group, dest);
        Assert.Equal(0, m.Id);
        Assert.Equal(0x8400, m.Flags);
        var a = Assert.Single(m.Answers);
        Assert.Equal(Fq, a.PtrTarget);
        Assert.Contains(m.Additional, x => x.Type == DnsWire.TypeSrv && x.Name == Fq);
        Assert.Contains(m.Additional, x => x.Type == DnsWire.TypeTxt && x.Name == Fq);
        Assert.Contains(m.Additional, x => x.Type == DnsWire.TypeA && x.Name == Host);
        Assert.Empty(m.Questions);
    }

    [Theory]
    [InlineData("_universal._sub._ipp._tcp.local")]
    [InlineData("_print._sub._ipp._tcp.local")]
    public async Task Query_Subtype_AnswersWithInstancePtr(string sub)
    {
        var (r, t) = await StartedAsync();
        using var _ = r;
        await r.HandlePacketAsync(new MdnsReceived(Query(new[] { Q(sub, DnsWire.TypePtr) }), FakeMdnsTransport.Peer));
        var (m, _) = Assert.Single(t.Sent());
        Assert.Equal(sub, Assert.Single(m.Answers).Name);
        Assert.Equal(Fq, m.Answers[0].PtrTarget);
    }

    [Fact]
    public async Task Query_ServicesEnumeration_ReturnsIppAndPrinterTypes()
    {
        var (r, t) = await StartedAsync();
        using var _ = r;
        await r.HandlePacketAsync(new MdnsReceived(Query(new[] { Q("_services._dns-sd._udp.local", DnsWire.TypePtr) }), FakeMdnsTransport.Peer));
        var (m, _) = Assert.Single(t.Sent());
        Assert.Equal(new[] { "_ipp._tcp.local", "_printer._tcp.local" }, m.Answers.Select(x => x.PtrTarget!).OrderBy(x => x).ToArray());
    }

    [Fact]
    public async Task Query_SrvTxtAny_AndHostA_AreAnswered_CaseInsensitively()
    {
        var now = new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);
        var (r, t) = await StartedAsync(() => now);
        using var _ = r;
        await r.HandlePacketAsync(new MdnsReceived(Query(new[] { Q(Fq.ToUpperInvariant(), DnsWire.TypeSrv) }), FakeMdnsTransport.Peer));
        var (m1, _) = Assert.Single(t.Sent());
        Assert.Equal(631, Assert.Single(m1.Answers).SrvPort);
        Assert.Contains(m1.Additional, x => x.Type == DnsWire.TypeA); // SRV → A bổ sung
        t.Clear();
        now += TimeSpan.FromSeconds(2); // qua giới hạn 1 lần/giây cho SRV vừa gửi
        await r.HandlePacketAsync(new MdnsReceived(Query(new[] { Q(Fq, 255) }), FakeMdnsTransport.Peer));
        var (m2, _) = Assert.Single(t.Sent());
        Assert.Equal(new[] { DnsWire.TypeTxt, DnsWire.TypeSrv }, m2.Answers.Select(x => x.Type).OrderBy(x => x).ToArray());
        t.Clear();
        await r.HandlePacketAsync(new MdnsReceived(Query(new[] { Q(Host, DnsWire.TypeA) }), FakeMdnsTransport.Peer));
        var (m3, _) = Assert.Single(t.Sent());
        Assert.Equal(Ip, Assert.Single(m3.Answers).Address);
    }

    [Fact]
    public async Task Query_PrinterTcp_UsesPortZeroSrv()
    {
        var (r, t) = await StartedAsync();
        using var _ = r;
        await r.HandlePacketAsync(new MdnsReceived(Query(new[] { Q("_printer._tcp.local", DnsWire.TypePtr) }), FakeMdnsTransport.Peer));
        var (m, _) = Assert.Single(t.Sent());
        Assert.Equal(Inst + "._printer._tcp.local", m.Answers[0].PtrTarget);
        Assert.Equal(0, m.Additional.First(x => x.Type == DnsWire.TypeSrv).SrvPort);
    }

    [Fact]
    public async Task Query_UnknownNamesOrTypes_GetNoAnswer()
    {
        var (r, t) = await StartedAsync();
        using var _ = r;
        await r.HandlePacketAsync(new MdnsReceived(Query(new[] { Q("_http._tcp.local", DnsWire.TypePtr), Q("printertool-pc.local", DnsWire.TypeAaaa), Q("windows-pc.local", DnsWire.TypeA) }), FakeMdnsTransport.Peer));
        Assert.Equal(0, t.Count);
        await r.HandlePacketAsync(new MdnsReceived(new byte[] { 1, 2, 3 }, FakeMdnsTransport.Peer));
        await r.HandlePacketAsync(new MdnsReceived(Query(Array.Empty<MdnsQuestion>()), FakeMdnsTransport.Peer));
        Assert.Equal(0, t.Count);
    }

    [Fact]
    public async Task Query_QuBit_RepliesUnicastToSource_WithoutRateLimit()
    {
        var (r, t) = await StartedAsync();
        using var _ = r;
        var src = new IPEndPoint(IPAddress.Parse("192.168.1.77"), 5353);
        for (int i = 0; i < 2; i++)
            await r.HandlePacketAsync(new MdnsReceived(Query(new[] { Q("_ipp._tcp.local", DnsWire.TypePtr, qu: true) }), src));
        var sent = t.Sent();
        Assert.Equal(2, sent.Count);
        Assert.All(sent, s => { Assert.Equal(src, s.Dest); Assert.Equal(0, s.Msg.Id); Assert.Contains(s.Msg.Additional, x => x.CacheFlush); });
    }

    [Fact]
    public async Task Query_LegacyUnicast_EchoesIdAndQuestion_TtlAtMost10_NoCacheFlush()
    {
        var (r, t) = await StartedAsync();
        using var _ = r;
        var src = new IPEndPoint(IPAddress.Parse("192.168.1.77"), 49321);
        await r.HandlePacketAsync(new MdnsReceived(Query(new[] { Q("_ipp._tcp.local", DnsWire.TypePtr) }, id: 0xBEEF), src));
        var (m, dest) = Assert.Single(t.Sent());
        Assert.Equal(src, dest);
        Assert.Equal(0xBEEF, m.Id);
        Assert.Equal(0x8400, m.Flags);
        Assert.Equal("_ipp._tcp.local", Assert.Single(m.Questions).Name);
        var recs = m.Answers.Concat(m.Additional).ToList();
        Assert.NotEmpty(recs);
        Assert.All(recs, x => { Assert.True(x.Ttl <= 10); Assert.False(x.CacheFlush); });
    }

    [Fact]
    public async Task Query_KnownAnswerSuppression_OnlyWhenTtlAtLeastHalf()
    {
        var now = new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);
        var (r, t) = await StartedAsync(() => now);
        using var _ = r;
        var q = new[] { Q("_ipp._tcp.local", DnsWire.TypePtr) };
        await r.HandlePacketAsync(new MdnsReceived(Query(q, known: new[] { MdnsRecord.Ptr("_ipp._tcp.local", Fq, 4000) }), FakeMdnsTransport.Peer));
        Assert.Equal(0, t.Count); // đã biết, còn đủ TTL
        now += TimeSpan.FromSeconds(5);
        await r.HandlePacketAsync(new MdnsReceived(Query(q, known: new[] { MdnsRecord.Ptr("_ipp._tcp.local", Fq, 1000) }), FakeMdnsTransport.Peer));
        Assert.Equal(1, t.Count); // TTL < nửa → vẫn trả lời
    }

    [Fact]
    public async Task Query_MulticastReplies_AreRateLimitedPerRecord_OncePerSecond()
    {
        var now = new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);
        var (r, t) = await StartedAsync(() => now);
        using var _ = r;
        var q = Query(new[] { Q("_ipp._tcp.local", DnsWire.TypePtr) });
        await r.HandlePacketAsync(new MdnsReceived(q, FakeMdnsTransport.Peer));
        now += TimeSpan.FromMilliseconds(400);
        await r.HandlePacketAsync(new MdnsReceived(q, FakeMdnsTransport.Peer));
        Assert.Equal(1, t.Count);
        // một bản ghi khác (SRV) vẫn được trả lời — giới hạn theo từng bản ghi
        await r.HandlePacketAsync(new MdnsReceived(Query(new[] { Q(Fq, DnsWire.TypeSrv) }), FakeMdnsTransport.Peer));
        Assert.Equal(2, t.Count);
        now += TimeSpan.FromMilliseconds(700);
        await r.HandlePacketAsync(new MdnsReceived(q, FakeMdnsTransport.Peer));
        Assert.Equal(3, t.Count);
    }

    [Fact]
    public async Task OwnPackets_AreIgnored_NoAnswerNoConflict_WithMulticastLoopback()
    {
        TestSupport.Init();
        var t = new FakeMdnsTransport { Loopback = true };
        using var r = new MdnsResponder(t, Fast(probeMs: 10));
        var res = await r.PublishAsync(Pub());
        Assert.True(res.Ok);
        Assert.Equal(new[] { Inst }, res.Instances.ToArray()); // probe của chính mình quay lại nhưng KHÔNG gây đổi tên
        Assert.Equal(Host, res.Host);
        await Task.Delay(100);
        // mọi gói gửi đi là probe/announce; không có gói "trả lời" thừa do tự nghe chính mình
        Assert.Equal(9 + 2, t.Count);
    }

    // ------------------------------------------------------------------ xung đột

    private static async Task WaitProbeAsync(FakeMdnsTransport t, string name)
    {
        Assert.True(await TestSupport.WaitUntilAsync(() => t.Sent().Any(s => !s.Msg.IsResponse && s.Msg.Questions.Count > 0 && s.Msg.Questions[0].Name == name), 5000), "không thấy probe " + name);
    }

    [Fact]
    public async Task Conflict_DuringProbe_InstanceIsRenamedWithCounter()
    {
        TestSupport.Init();
        var t = new FakeMdnsTransport();
        using var r = new MdnsResponder(t, Fast(probeMs: 40));
        var task = r.PublishAsync(Pub());
        await WaitProbeAsync(t, Fq);
        var other = MdnsRecord.Srv(Fq, "other.local", 631, 120);
        t.Inject(MdnsPacket.Build(0, 0x8400, Array.Empty<MdnsQuestion>(), new[] { other }, Array.Empty<MdnsRecord>(), Array.Empty<MdnsRecord>()));
        var res = await task;
        Assert.True(res.Ok);
        Assert.Equal(new[] { Inst + " (2)" }, res.Instances.ToArray());
        Assert.Contains(r.Records, x => x.Type == DnsWire.TypePtr && x.Name == "_ipp._tcp.local" && x.PtrTarget == Inst + " (2)._ipp._tcp.local");
        Assert.DoesNotContain(r.Records, x => x.Name == Fq);
        Assert.Contains(t.Sent(), s => !s.Msg.IsResponse && s.Msg.Questions[0].Name == Inst + " (2)._ipp._tcp.local");
    }

    [Fact]
    public async Task Conflict_OnHostName_RenamesHostWithDash2_AndSrvTargetFollows()
    {
        TestSupport.Init();
        var t = new FakeMdnsTransport();
        using var r = new MdnsResponder(t, Fast(probeMs: 40));
        var task = r.PublishAsync(Pub());
        await WaitProbeAsync(t, Host);
        t.Inject(MdnsPacket.Build(0, 0x8400, Array.Empty<MdnsQuestion>(), new[] { MdnsRecord.A(Host, IPAddress.Parse("192.168.1.200"), 120) }, Array.Empty<MdnsRecord>(), Array.Empty<MdnsRecord>()));
        var res = await task;
        Assert.True(res.Ok);
        Assert.Equal("PrinterTool-pc-2.local", res.Host);
        Assert.Contains(r.Records, x => x.Type == DnsWire.TypeA && x.Name == "PrinterTool-pc-2.local");
        Assert.All(r.Records.Where(x => x.Type == DnsWire.TypeSrv), x => Assert.Equal("PrinterTool-pc-2.local", x.SrvTarget));
    }

    [Fact]
    public async Task Probe_Tiebreak_SimultaneousProbe_LosesOnlyAgainstLexicographicallyLargerData()
    {
        TestSupport.Init();
        // Đối phương probe cùng tên với dữ liệu "lớn hơn" (A 192.168.1.250 > 192.168.1.5) → ta thua → đổi tên.
        var t = new FakeMdnsTransport();
        using var r = new MdnsResponder(t, Fast(probeMs: 40));
        var task = r.PublishAsync(Pub());
        await WaitProbeAsync(t, Host);
        t.Inject(MdnsPacket.BuildProbe(new[] { Host }, new[] { MdnsRecord.A(Host, IPAddress.Parse("192.168.1.250"), 120) }));
        var res = await task;
        Assert.Equal("PrinterTool-pc-2.local", res.Host);

        // Đối phương có dữ liệu "nhỏ hơn" → ta thắng, giữ tên.
        var t2 = new FakeMdnsTransport();
        using var r2 = new MdnsResponder(t2, Fast(probeMs: 40));
        var task2 = r2.PublishAsync(Pub());
        await WaitProbeAsync(t2, Host);
        t2.Inject(MdnsPacket.BuildProbe(new[] { Host }, new[] { MdnsRecord.A(Host, IPAddress.Parse("192.168.1.2"), 120) }));
        Assert.Equal(Host, (await task2).Host);
    }

    [Fact]
    public async Task Response_WithIdenticalData_IsNotAConflict()
    {
        TestSupport.Init();
        var t = new FakeMdnsTransport();
        using var r = new MdnsResponder(t, Fast(probeMs: 40));
        var task = r.PublishAsync(Pub());
        await WaitProbeAsync(t, Host);
        t.Inject(MdnsPacket.Build(0, 0x8400, Array.Empty<MdnsQuestion>(), new[] { MdnsRecord.A(Host, Ip, 99) }, Array.Empty<MdnsRecord>(), Array.Empty<MdnsRecord>()));
        Assert.Equal(Host, (await task).Host);
    }

    [Fact]
    public async Task Conflict_AfterAnnounce_TriggersRenameAndReannounce()
    {
        var (r, t) = await StartedAsync();
        using var _ = r;
        t.Inject(MdnsPacket.Build(0, 0x8400, Array.Empty<MdnsQuestion>(), new[] { MdnsRecord.A(Host, IPAddress.Parse("192.168.1.201"), 120) }, Array.Empty<MdnsRecord>(), Array.Empty<MdnsRecord>()));
        Assert.True(await TestSupport.WaitUntilAsync(() => r.Records.Any(x => x.Type == DnsWire.TypeA && x.Name == "PrinterTool-pc-2.local"), 8000));
        Assert.All(r.Records.Where(x => x.Type == DnsWire.TypeSrv), x => Assert.Equal("PrinterTool-pc-2.local", x.SrvTarget));
        Assert.Contains(t.Sent(), s => s.Msg.IsResponse && s.Msg.Answers.Any(a => a.Type == DnsWire.TypeA && a.Name == "PrinterTool-pc-2.local"));
    }

    [Fact]
    public async Task TooManyConflicts_FailsGracefully()
    {
        TestSupport.Init();
        var t = new FakeMdnsTransport();
        using var r = new MdnsResponder(t, new MdnsResponderOptions { ProbeInterval = TimeSpan.FromMilliseconds(20), AnnounceInterval = TimeSpan.FromMilliseconds(1), MaxRenames = 2 });
        // Bơm xung đột cho mọi tên được probe.
        using var cts = new CancellationTokenSource();
        var feeder = Task.Run(async () =>
        {
            int seen = 0;
            while (!cts.IsCancellationRequested)
            {
                var sent = t.Sent().Where(s => !s.Msg.IsResponse && s.Msg.Questions.Count > 0).ToList();
                for (; seen < sent.Count; seen++)
                {
                    string n = sent[seen].Msg.Questions[0].Name;
                    var rec = n.EndsWith(".local") && !n.Contains("._") ? MdnsRecord.A(n, IPAddress.Parse("10.9.9.9"), 120) : MdnsRecord.Srv(n, "z.local", 1, 120);
                    t.Inject(MdnsPacket.Build(0, 0x8400, Array.Empty<MdnsQuestion>(), new[] { rec }, Array.Empty<MdnsRecord>(), Array.Empty<MdnsRecord>()));
                }
                await Task.Delay(2);
            }
        });
        var res = await r.PublishAsync(Pub());
        cts.Cancel();
        await feeder;
        Assert.False(res.Ok);
        Assert.Contains("duy nhất", res.Error);
    }

    // ------------------------------------------------------------------ cập nhật / goodbye

    [Fact]
    public async Task Withdraw_SendsGoodbyeTtl0ForEveryRecord_ThenStopsAnswering()
    {
        var (r, t) = await StartedAsync();
        using var _ = r;
        int n = r.Records.Count;
        r.Withdraw();
        var bye = t.Sent().Where(s => s.Msg.IsResponse).SelectMany(s => s.Msg.Answers).ToList();
        Assert.Equal(n, bye.Count);
        Assert.All(bye, b => Assert.Equal(0, b.Ttl));
        Assert.Empty(r.Records);
        t.Clear();
        await r.HandlePacketAsync(new MdnsReceived(Query(new[] { Q("_ipp._tcp.local", DnsWire.TypePtr) }), FakeMdnsTransport.Peer));
        Assert.Equal(0, t.Count);
        r.Withdraw(); // lần hai: không gửi thêm
        Assert.Equal(0, t.Count);
    }

    [Fact]
    public async Task Dispose_SendsGoodbye_AndClosesTransport()
    {
        var (r, t) = await StartedAsync();
        r.Dispose();
        Assert.True(t.Disposed);
        Assert.Contains(t.Sent(), s => s.Msg.IsResponse && s.Msg.Answers.Count > 0 && s.Msg.Answers.All(a => a.Ttl == 0));
        var res = await r.PublishAsync(Pub());
        Assert.False(res.Ok);
    }

    [Fact]
    public async Task Republish_PrinterRemoved_GoodbyesOnlyRemovedPrinter_AndSkipsReprobingKnownNames()
    {
        var two = new[] { Entry("A (PrinterTool)"), Entry("B (PrinterTool)") };
        var (r, t) = await StartedAsync(pub: Pub(null, true, two));
        using var _ = r;
        var res = await r.PublishAsync(Pub(null, true, two[0]));
        Assert.True(res.Ok);
        var sent = t.Sent();
        Assert.DoesNotContain(sent, s => !s.Msg.IsResponse); // tên A và host đã sở hữu → không probe lại
        var bye = sent.SelectMany(s => s.Msg.Answers).Where(a => a.Ttl == 0).ToList();
        Assert.Contains(bye, b => b.Type == DnsWire.TypePtr && b.PtrTarget == "B (PrinterTool)._ipp._tcp.local");
        Assert.Contains(bye, b => b.Type == DnsWire.TypeSrv && b.Name == "B (PrinterTool)._ipp._tcp.local");
        Assert.DoesNotContain(bye, b => b.PtrTarget is not null && b.PtrTarget.StartsWith("A (", StringComparison.Ordinal));
        Assert.DoesNotContain(r.Records, x => x.Name.StartsWith("B (", StringComparison.Ordinal) || x.PtrTarget?.StartsWith("B (", StringComparison.Ordinal) == true);
        // announce lại bản ghi của A
        Assert.Contains(sent, s => s.Msg.IsResponse && s.Msg.Answers.Any(a => a.Ttl > 0 && a.Name.StartsWith("A (", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Republish_IpChange_AnnouncesNewA_WithoutGoodbyeForReplacedUniqueRecord_AndSwitchesInterface()
    {
        var (r, t) = await StartedAsync();
        using var _ = r;
        var ip2 = IPAddress.Parse("192.168.1.99");
        var res = await r.PublishAsync(Pub(ip2));
        Assert.True(res.Ok);
        Assert.Equal(ip2, t.Iface);
        var answers = t.Sent().Where(s => s.Msg.IsResponse).SelectMany(s => s.Msg.Answers).ToList();
        Assert.Contains(answers, a => a.Type == DnsWire.TypeA && a.Ttl > 0 && a.Address!.Equals(ip2) && a.CacheFlush);
        Assert.DoesNotContain(answers, a => a.Type == DnsWire.TypeA && a.Ttl == 0); // cache-flush đã thay thế bản ghi A cũ
        Assert.Equal(ip2, r.Records.Single(x => x.Type == DnsWire.TypeA).Address);
    }

    [Fact]
    public async Task TwoPrintersWithSameLabel_GetDistinctInstances()
    {
        TestSupport.Init();
        var t = new FakeMdnsTransport();
        using var r = new MdnsResponder(t, Fast());
        var res = await r.PublishAsync(Pub(null, true, Entry("Same"), Entry("Same")));
        Assert.True(res.Ok);
        Assert.Equal(2, res.Instances.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task LargeTxt_AnnouncementIsSplitIntoPacketsUnder1440()
    {
        TestSupport.Init();
        var t = new FakeMdnsTransport();
        using var r = new MdnsResponder(t, Fast());
        var big = Enumerable.Range(0, 6).Select(i => new MdnsPrinterEntry($"P{i} (PrinterTool)", 631,
            Enumerable.Range(0, 5).Select(k => ($"k{k}", new string('v', 240))).ToList(), "n")).ToArray();
        var res = await r.PublishAsync(Pub(null, true, big));
        Assert.True(res.Ok);
        Assert.True(t.Count > 0);
        // dùng bytes thô: kiểm tra độ dài
        var field = typeof(FakeMdnsTransport).GetField("_sent", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var raw = (List<(byte[] Data, IPEndPoint Dest)>)field.GetValue(t)!;
        Assert.All(raw, s => Assert.True(s.Data.Length <= MdnsPacket.MaxPacket));
        Assert.True(raw.Count(s => MdnsPacket.Parse(s.Data, s.Data.Length)!.IsResponse) > 2); // nhiều gói announce
    }

    // ------------------------------------------------------------------ socket thật (chỉ khi PT_MDNS_LIVE=1)

    [Fact]
    public async Task Live_RealSockets_ProbeSeesOurSubtypes()
    {
        if (Environment.GetEnvironmentVariable("PT_MDNS_LIVE") != "1") return; // mặc định bỏ qua: bind UDP 5353 có thể bật hộp thoại firewall
        var lan = DnsSd.PickAdvertiseAddress(PrinterTool.Core.Server.NetworkInfo.GetLanAddresses().Select(a => a.Address));
        Assert.NotNull(lan);
        using var r = new MdnsResponder(new UdpMdnsTransport());
        var res = await r.PublishAsync(new MdnsPublication("PrinterTool-livetest.local", lan!, new[] { Entry("PT Live Test (PrinterTool)") }));
        Assert.True(res.Ok, res.Error);
        var found = await MdnsProbe.ProbeAsync(TimeSpan.FromSeconds(4), default, lan);
        Assert.Contains(found, f => f.QueryName == "_universal._sub._ipp._tcp.local" && f.Instance.StartsWith("PT Live Test"));
        Assert.Contains(found, f => f.QueryName == "_print._sub._ipp._tcp.local" && f.Port == 631);
        r.Withdraw();
    }
}
