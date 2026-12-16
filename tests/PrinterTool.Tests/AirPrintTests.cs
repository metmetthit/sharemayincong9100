using System.Net;
using System.Text;
using PrinterTool.Core.Diagnostics;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Ipp;
using PrinterTool.Core.Printing;
using PrinterTool.Core.Server;
using PrinterTool.Core.WebPrint;
using static PrinterTool.Tests.IppTestKit;

namespace PrinterTool.Tests;

public class IppSlugAndMediaTests
{
    [Theory]
    [InlineData("HP LaserJet M15w", "hp-laserjet-m15w")]
    [InlineData("Máy in Văn phòng Đà Nẵng", "may-in-van-phong-da-nang")]
    [InlineData("Canon LBP2900 (Copy 2)", "canon-lbp2900-copy-2")]
    [InlineData("  ---  ", "printer")]
    [InlineData("日本語プリンタ", "printer")]
    [InlineData("", "printer")]
    public void Create_IsAsciiLowerAndStable(string name, string expected)
    {
        Assert.Equal(expected, IppSlug.Create(name));
        Assert.Equal(expected, IppSlug.Create(name)); // ổn định giữa các lần gọi
    }

    [Fact]
    public void Create_IsTruncatedAndNeverEndsWithDash()
    {
        string s = IppSlug.Create(new string('a', 100));
        Assert.Equal(IppSlug.MaxLength, s.Length);
        string t = IppSlug.Create(new string('a', 39) + " bbbb");
        Assert.False(t.EndsWith('-'));
        Assert.All(IppSlug.Create("Ünïcödé Naïve – Printer №5"), c => Assert.True(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'));
    }

    [Fact]
    public void AssignUnique_DisambiguatesCollisions_Deterministically_IndependentOfInputOrder()
    {
        var names = new[] { "HP Laser", "HP-Laser", "hp laser", "Brother", "HP Laser" /* trùng tên: gộp */ };
        var a = IppSlug.AssignUnique(names);
        var b = IppSlug.AssignUnique(names.Reverse());
        Assert.Equal(4, a.Count);
        Assert.Equal(4, a.Values.Distinct().Count());
        Assert.Equal(a.OrderBy(k => k.Key).ToList(), b.OrderBy(k => k.Key).ToList());
        Assert.Contains(a.Values, v => v == "hp-laser");
        Assert.Contains(a.Values, v => v == "hp-laser-2");
        Assert.Contains(a.Values, v => v == "hp-laser-3");
        Assert.All(a.Values, v => Assert.True(v.Length <= IppSlug.MaxLength));
    }

    [Fact]
    public void AssignUnique_LongCollidingNames_StayWithinMaxLength()
    {
        var names = new[] { new string('x', 60) + "1", new string('x', 60) + "2", new string('x', 60) + "3" };
        var m = IppSlug.AssignUnique(names);
        Assert.Equal(3, m.Values.Distinct().Count());
        Assert.All(m.Values, v => Assert.True(v.Length <= IppSlug.MaxLength, v));
    }

    [Fact]
    public void StableUuid_SameInputsSameGuid_DifferentInputsDiffer_AndIsVersion5()
    {
        var a = IppSlug.StableUuid("PC1", "HP");
        Assert.Equal(a, IppSlug.StableUuid("pc1", "HP")); // tên máy không phân biệt hoa/thường
        Assert.NotEqual(a, IppSlug.StableUuid("PC1", "HP2"));
        Assert.NotEqual(a, IppSlug.StableUuid("PC2", "HP"));
        Assert.Equal('5', a.ToString("D")[14]);
        Assert.Contains(a.ToString("D")[19], "89ab");
    }

    [Theory]
    [InlineData(210, 297, "iso_a4_210x297mm")]
    [InlineData(297, 210, "iso_a4_210x297mm")] // xoay ngang vẫn là A4
    [InlineData(215.9, 279.4, "na_letter_8.5x11in")]
    [InlineData(216, 356, "na_legal_8.5x14in")]
    [InlineData(148, 210, "iso_a5_148x210mm")]
    public void FromMm_KnownSizesGetPwgNames(double w, double h, string name) =>
        Assert.Equal(name, IppMediaNames.FromMm(w, h, "x").Name);

    [Fact]
    public void FromMm_Custom_UsesSlugOfDriverNameAndDimensions()
    {
        var m = IppMediaNames.FromMm(80, 200.5, "Hóa đơn K80");
        Assert.Equal("custom_hoa-don-k80_80x200.5mm", m.Name);
        Assert.Equal((8000, 20050), (m.X, m.Y));
    }

    [Fact]
    public void ParseSelfDescribing_Mm_In_AndGarbage()
    {
        Assert.Equal((21000, 29700), IppMediaNames.ParseSelfDescribing("iso_a4_210x297mm"));
        Assert.Equal((21590, 27940), IppMediaNames.ParseSelfDescribing("na_letter_8.5x11in"));
        Assert.Equal((8000, 12000), IppMediaNames.ParseSelfDescribing("custom_x_80x120mm"));
        Assert.Null(IppMediaNames.ParseSelfDescribing("a4"));
        Assert.Null(IppMediaNames.ParseSelfDescribing("iso_a4_axbmm"));
        Assert.Null(IppMediaNames.ParseSelfDescribing("x_y_0x0mm"));
        Assert.Null(IppMediaNames.ParseSelfDescribing("x_y_99999x1mm"));
    }
}

public class IppProfileTests
{
    [Fact]
    public void InstanceName_AppendsSuffix_AndTruncatesTo63Utf8Bytes_WithoutSplittingChars()
    {
        Assert.Equal("HP LaserJet (PrinterTool)", IppProfileBuilder.InstanceName("HP LaserJet"));
        string longAscii = IppProfileBuilder.InstanceName(new string('A', 200));
        Assert.True(Encoding.UTF8.GetByteCount(longAscii) <= 63);
        Assert.EndsWith(" (PrinterTool)", longAscii);

        string vi = IppProfileBuilder.InstanceName(string.Concat(Enumerable.Repeat("Đường Nguyễn Văn ", 10)));
        Assert.True(Encoding.UTF8.GetByteCount(vi) <= 63, $"{Encoding.UTF8.GetByteCount(vi)} byte");
        Assert.EndsWith(" (PrinterTool)", vi);
        Assert.DoesNotContain('�', vi);

        string emoji = IppProfileBuilder.InstanceName(string.Concat(Enumerable.Repeat("🖨", 60)));
        Assert.True(Encoding.UTF8.GetByteCount(emoji) <= 63);
        Assert.False(char.IsHighSurrogate(emoji[emoji.IndexOf(" (PrinterTool)", StringComparison.Ordinal) - 1])); // không cắt giữa cặp surrogate
    }

    [Theory]
    [InlineData("Máy.in.v1", "Máy-in-v1 (PrinterTool)")]
    [InlineData("A\\B", "AB (PrinterTool)")]
    [InlineData("", "PrinterTool")]
    [InlineData("  ", "PrinterTool")]
    public void InstanceName_Sanitizes(string input, string expected) => Assert.Equal(expected, IppProfileBuilder.InstanceName(input));

    [Fact]
    public void BuildMedia_DefaultFirst_NoDuplicates_BogusSizesDropped_CapAt30()
    {
        var sizes = new List<PaperSizeInfo>
        {
            new(1, "Letter", 215.9, 279.4), new(9, "A4", 210, 297), new(10, "A4 dup", 210, 297), new(2, "Tiny", 5, 5),
            new(3, "Huge", 5000, 5000), new(8, "A3", 297, 420), new(100, "Hóa đơn", 80, 200),
        };
        var (media, def) = IppProfileBuilder.BuildMedia(sizes, 9);
        Assert.Equal("iso_a4_210x297mm", def.Name);
        Assert.Equal(def, media[0]);
        Assert.Equal(media.Count, media.Select(m => m.Name).Distinct().Count());
        Assert.DoesNotContain(media, m => m.X < 3000);
        Assert.DoesNotContain(media, m => m.Y > 150000);
        Assert.True(media.ToList().FindIndex(m => m.Name.StartsWith("custom_")) > media.ToList().FindIndex(m => m.Name == "na_letter_8.5x11in")); // tên chuẩn trước tên tuỳ chọn

        var many = Enumerable.Range(0, 80).Select(i => new PaperSizeInfo((short)(100 + i), "S" + i, 100 + i * 3, 200 + i * 5)).ToList();
        Assert.Equal(IppProfileBuilder.MaxMediaCount, IppProfileBuilder.BuildMedia(many, null).Media.Count);
    }

    [Fact]
    public void BuildMedia_EmptyList_FallsBackToA4_AndNoDefaultIdPicksA4()
    {
        var (m, d) = IppProfileBuilder.BuildMedia(Array.Empty<PaperSizeInfo>(), null);
        Assert.Single(m);
        Assert.Equal("iso_a4_210x297mm", d.Name);
        var (m2, d2) = IppProfileBuilder.BuildMedia(new[] { new PaperSizeInfo(1, "Letter", 215.9, 279.4), new PaperSizeInfo(9, "A4", 210, 297) }, 77);
        Assert.Equal("iso_a4_210x297mm", d2.Name);
    }

    [Fact]
    public void MarginFor_NeverBelow3mm_AndDefaultsWhenUnknown()
    {
        Assert.Equal(423, IppProfileBuilder.MarginFor(0));
        Assert.Equal(300, IppProfileBuilder.MarginFor(1.0));
        Assert.Equal(520, IppProfileBuilder.MarginFor(5.2));
        Assert.Equal(2500, IppProfileBuilder.MarginFor(400));
    }

    [Fact]
    public void Build_SkipsDisabledAndUnreadablePrinters_AssignsUniqueSlugs_AndIsStable()
    {
        var entries = new List<ServerEntry>
        {
            new() { PrinterName = "B Printer", Port = 9101 }, new() { PrinterName = "A Printer", Port = 9100 },
            new() { PrinterName = "Off", Port = 9102, Enabled = false }, new() { PrinterName = "Gone", Port = 9103 },
            new() { PrinterName = "Boom", Port = 9104 },
        };
        PrinterCaps? Read(string n) => n switch { "Gone" => null, "Boom" => throw new InvalidOperationException("x"), _ => Caps() };
        var p1 = IppProfileBuilder.Build(entries, Read, "PC");
        var p2 = IppProfileBuilder.Build(entries.AsEnumerable().Reverse(), Read, "PC");
        Assert.Equal(new[] { "A Printer", "B Printer" }, p1.Select(p => p.PrinterName).ToArray()); // thứ tự ổn định theo tên
        Assert.Equal(p1.Select(p => (p.Slug, p.Uuid)).ToArray(), p2.Select(p => (p.Slug, p.Uuid)).ToArray());
        Assert.Equal("/ipp/print/a-printer", p1[0].Path);
        Assert.Equal("urn:uuid:" + p1[0].Uuid.ToString("D"), p1[0].UuidUrn);
        Assert.Equal("Máy chủ PC", p1[0].Location);
    }
}

public class DnsSdTests
{
    [Fact]
    public void Txt_ContainsRequiredKeys_RpFirst_EachUnder255_TotalUnder1300()
    {
        var p = OneProfile(color: true, duplex: true)[0];
        var txt = DnsSd.BuildTxt(p, "KETOAN-PC", "ketoan-pc.local");
        var d = txt.ToDictionary(t => t.Key, t => t.Value);
        Assert.Equal("rp", txt[0].Key);
        Assert.Equal("ipp/print/hp-laserjet-m15w", d["rp"]);
        Assert.Equal("1", d["txtvers"]);
        Assert.Equal("1", d["qtotal"]);
        Assert.Equal("HP LaserJet M15w", d["ty"]);
        Assert.Equal("Máy chủ KETOAN-PC", d["note"]);
        Assert.Equal("application/pdf,image/jpeg,image/urf,image/pwg-raster", d["pdl"]);
        Assert.DoesNotContain("octet-stream", d["pdl"]);
        Assert.Equal("V1.4,W8,SRGB24,CP1,RS300,IS1,MT1-2,OB10,PQ4-5,DM1", d["URF"]);
        Assert.Equal(p.Uuid.ToString("D"), d["UUID"]);
        Assert.Equal("T", d["Color"]);
        Assert.Equal("T", d["Duplex"]);
        Assert.Equal("document,photo", d["kind"]);
        Assert.Equal("legal-A4", d["PaperMax"]);
        Assert.Equal("none", d["air"]);
        Assert.Equal("http://ketoan-pc.local:631/", d["adminurl"]);
        Assert.StartsWith("0x", d["printer-type"]);
        Assert.False(d.ContainsKey("TLS"));
        Assert.Contains("PDF,URF,PWGRaster,JPEG", d["usb_CMD"]);
        Assert.All(txt, t => Assert.True(Encoding.UTF8.GetByteCount(t.Key + "=" + t.Value) <= 255, t.Key));
        Assert.True(DnsSd.TxtWireBytes(txt) <= 1300);
    }

    [Fact]
    public void Txt_MonochromeSimplexPrinter_And_PrinterTypeBits()
    {
        var p = OneProfile(color: false, duplex: false)[0];
        var d = DnsSd.BuildTxt(p, "PC", "pc.local").ToDictionary(t => t.Key, t => t.Value);
        Assert.Equal("F", d["Color"]);
        Assert.Equal("F", d["Duplex"]);
        Assert.DoesNotContain("DM1", d["URF"]);
        int mono = Convert.ToInt32(d["printer-type"], 16);
        Assert.Equal(0, mono & 0x8);
        Assert.Equal(0, mono & 0x10);
        var color = OneProfile(color: true, duplex: true)[0];
        int full = Convert.ToInt32(DnsSd.PrinterTypeHex(color), 16);
        Assert.Equal(0x18, full & 0x18);
    }

    [Fact]
    public void Txt_HugeDriverName_IsTruncatedToFit_AndStaysValid()
    {
        var p = OneProfile()[0] with { DriverName = new string('Đ', 400), Location = new string('x', 900) };
        var txt = DnsSd.BuildTxt(p, "PC", "pc.local");
        Assert.All(txt, t => Assert.True(Encoding.UTF8.GetByteCount(t.Key + "=" + t.Value) <= 255, t.Key));
        Assert.True(DnsSd.TxtWireBytes(txt) <= 1300);
        Assert.Equal("rp", txt[0].Key);
        Assert.All(txt, t => Assert.DoesNotContain('�', t.Value));
    }

    [Theory]
    [InlineData("KETOAN-PC", "ketoan-pc.local")]
    [InlineData("Máy_Kế Toán", "my-k-ton.local")]
    [InlineData("", "printertool.local")]
    [InlineData("---", "printertool.local")]
    public void HostName_IsRfc1123(string machine, string expected) => Assert.Equal(expected, DnsSd.HostName(machine));

    [Fact]
    public void FullServiceName_And_Subtypes_AreSpelledAsDnsSd()
    {
        Assert.Equal("HP (PrinterTool)._ipp._tcp.local", DnsSd.FullServiceName("HP (PrinterTool)", DnsSd.IppType));
        Assert.Equal("_universal._sub._ipp._tcp", DnsSd.UniversalSubType);
        Assert.Equal("_print._sub._ipp._tcp", DnsSd.PrintSubType);
    }

    [Fact]
    public void PickAdvertiseAddress_SkipsLinkLocalLoopbackAndIpv6()
    {
        Assert.Equal("192.168.1.5", DnsSd.PickAdvertiseAddress(new[] { "169.254.1.1", "::1", "127.0.0.1", "192.168.1.5", "10.0.0.2" })!.ToString());
        Assert.Null(DnsSd.PickAdvertiseAddress(new[] { "169.254.1.1", "fe80::1", "garbage" }));
    }
}

public class AirPrintConfigAndAdminTests
{
    private static string Tmp(string name = "airprint.json") => Path.Combine(Path.GetTempPath(), "ptair-" + Guid.NewGuid().ToString("N"), name);

    [Fact]
    public void Config_DefaultIsOff_AndRoundTrips_AndUnknownFieldsIgnored()
    {
        string path = Tmp();
        Assert.False(AirPrintConfigStore.Load(path).Enabled); // chưa có file → TẮT
        AirPrintConfigStore.Save(new AirPrintConfig { Enabled = true, Subtypes = false }, path);
        var c = AirPrintConfigStore.Load(path);
        Assert.True(c.Enabled);
        Assert.False(c.Subtypes);
        Assert.True(AirPrintConfigStore.Parse("""{"enabled":true,"future":123}""").Subtypes);
        Assert.Contains("\"enabled\": true", File.ReadAllText(path));
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"enabled":"yes"}""")]
    [InlineData("""{"subtypes":1}""")]
    public void Config_Invalid_Throws_AndLoadOrDefaultFallsBackToOff(string json)
    {
        Assert.Throws<InvalidDataException>(() => AirPrintConfigStore.Parse(json));
        string path = Tmp();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json);
        TestSupport.Init();
        Assert.False(AirPrintConfigStore.LoadOrDefault(path).Enabled);
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }

    [Fact]
    public async Task Admin_EnableDisable_WriteConfigOnly_WhenFirewallUntouched()
    {
        TestSupport.Init();
        string path = Tmp();
        var on = await AirPrintAdmin.EnableAsync(configPath: path, touchFirewall: false);
        Assert.True(on.Ok);
        Assert.True(AirPrintConfigStore.Load(path).Enabled);
        var off = await AirPrintAdmin.DisableAsync(configPath: path, touchFirewall: false);
        Assert.True(off.Ok);
        Assert.False(AirPrintConfigStore.Load(path).Enabled);
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }

    [Fact]
    public void StatusSummary_CoversAllStates()
    {
        var st = new AirPrintStatus { Printers = 2, Advertised = 2 };
        Assert.Equal("Đang tắt", new AirPrintStatusInfo(false, false, false, false, null, null).Summary);
        Assert.Equal("Đang quảng bá 2 máy in (mDNS tự quảng bá)", new AirPrintStatusInfo(true, true, true, true, null, st).Summary);
        st.Address = "192.168.1.5"; st.Port = 631;
        Assert.Equal("Đang quảng bá 2 máy in (mDNS tự quảng bá) tại 192.168.1.5:631", new AirPrintStatusInfo(true, true, true, true, null, st).Summary);
        st.Address = null;
        Assert.Contains("Lỗi quảng bá", new AirPrintStatusInfo(true, true, true, true, null, new AirPrintStatus { Error = "x" }).Summary);
        Assert.Contains("chưa có máy in", new AirPrintStatusInfo(true, true, true, true, null, new AirPrintStatus()).Summary);
        Assert.Contains("airprint.json", new AirPrintStatusInfo(true, false, false, false, "hỏng", null).Summary);
        Assert.Contains("631", new AirPrintStatusInfo(true, false, false, false, null, null).Summary);
        Assert.Contains("cổng", new AirPrintStatusInfo(true, false, false, false, null, new AirPrintStatus { Error = "cổng bận" }).Summary);
    }

    [Fact]
    public void StatusFile_RoundTrips_AndMissingOrCorruptIsNull()
    {
        string path = Tmp("airprint-status.json");
        Assert.Null(AirPrintStatusStore.Load(path));
        AirPrintStatusStore.Save(new AirPrintStatus { Advertised = 1, Printers = 2, Address = "192.168.1.5", Instances = { "A (PrinterTool)" }, Error = null }, path);
        var back = AirPrintStatusStore.Load(path)!;
        Assert.Equal((1, 2, "192.168.1.5"), (back.Advertised, back.Printers, back.Address));
        Assert.Equal("A (PrinterTool)", back.Instances[0]);
        File.WriteAllText(path, "{ nope");
        Assert.Null(AirPrintStatusStore.Load(path));
        AirPrintStatusStore.Delete(path);
        Assert.False(File.Exists(path));
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }
}

public class AirPrintPortAndFirewallTests
{
    [Fact]
    public void Constants_AreStandardPorts()
    {
        Assert.Equal(631, ServerConstants.IppPort);
        Assert.Equal(5353, ServerConstants.MdnsPort);
    }

    [Theory]
    [InlineData("""[{"printerName":"A","port":631,"enabled":true}]""")]
    [InlineData("""[{"printerName":"A","port":631,"enabled":false}]""")]
    public void ServerConfig_Rejects631AsRawPort(string json)
    {
        var ex = Assert.Throws<InvalidDataException>(() => ServerConfig.Parse(json));
        Assert.Contains("631", ex.Message);
    }

    [Fact]
    public void ServerConfig_Save_Rejects631_AndSuggestPortSkipsIt()
    {
        string path = Path.Combine(Path.GetTempPath(), "ptsc-" + Guid.NewGuid().ToString("N") + ".json");
        Assert.Throws<InvalidDataException>(() => ServerConfig.Save(new[] { new ServerEntry { PrinterName = "A", Port = 631 } }, path));
        Assert.False(File.Exists(path));
        Assert.NotEqual(631, ServerConfig.SuggestPort(Enumerable.Range(9100, 1)));
        // dù dải bắt đầu thấp hơn, gợi ý vẫn không bao giờ là 631
        Assert.All(Enumerable.Range(0, 200), i => Assert.NotEqual(631, ServerConfig.SuggestPort(Enumerable.Range(9100, i))));
    }

    [Fact]
    public void Firewall_AirPrintRules_ExactNamesProtocolsAndProfiles()
    {
        Assert.Equal("PrinterTool IPP 631", Firewall.IppRuleName);
        Assert.Equal("PrinterTool MDNS 5353", Firewall.MdnsRuleName);
        Assert.Equal("advfirewall firewall add rule name=\"PrinterTool IPP 631\" dir=in action=allow protocol=TCP localport=631 profile=private,domain",
            Firewall.BuildAddArgs(Firewall.IppRuleName, "TCP", ServerConstants.IppPort));
        Assert.Equal("advfirewall firewall add rule name=\"PrinterTool MDNS 5353\" dir=in action=allow protocol=UDP localport=5353 profile=private,domain",
            Firewall.BuildAddArgs(Firewall.MdnsRuleName, "UDP", ServerConstants.MdnsPort));
        Assert.Equal("advfirewall firewall delete rule name=\"PrinterTool IPP 631\"", Firewall.BuildDeleteArgs(Firewall.IppRuleName));
        Assert.DoesNotContain("public", Firewall.Profiles);
        // cả hai rule bắt đầu bằng "PrinterTool" nên bước gỡ firewall chung của Uninstaller (Get-NetFirewallRule 'PrinterTool*') cũng bắt được
        Assert.StartsWith("PrinterTool", Firewall.IppRuleName);
        Assert.StartsWith("PrinterTool", Firewall.MdnsRuleName);
    }
}

public class AirPrintReportTests
{
    private const string Listen631 = "TCP 0.0.0.0:631 PID 4 PrinterToolRawServer\nTCP 0.0.0.0:9100 PID 4 x";

    [Fact]
    public void Describe_Off_And_On_WithMdnsStatus()
    {
        Assert.Equal("TẮT; cổng TCP 631 KHÔNG lắng nghe", StandardCollectors.AirPrintDescribe("TCP 0.0.0.0:9100 PID 4 x", new AirPrintConfig { Enabled = false }, null, loadStatus: false));
        string on = StandardCollectors.AirPrintDescribe(Listen631, new AirPrintConfig { Enabled = true },
            new AirPrintStatus { Printers = 2, Advertised = 2, Address = "192.168.1.5" }, loadStatus: false);
        Assert.Contains("BẬT", on);
        Assert.Contains("631 đang lắng nghe", on);
        Assert.Contains("đang quảng bá 2/2 máy in tại 192.168.1.5", on);
        string err = StandardCollectors.AirPrintDescribe(Listen631, new AirPrintConfig { Enabled = true }, new AirPrintStatus { Error = "DnsServiceRegister lỗi" }, loadStatus: false);
        Assert.Contains("LỖI — DnsServiceRegister lỗi", err);
        string none = StandardCollectors.AirPrintDescribe("", new AirPrintConfig { Enabled = true }, null, loadStatus: false);
        Assert.Contains("KHÔNG lắng nghe", none);
        Assert.Contains("chưa có trạng thái", none);
        Assert.DoesNotContain(":6310 ", StandardCollectors.AirPrintDescribe("TCP 0.0.0.0:6310 PID 4 x", new AirPrintConfig { Enabled = true }, null, loadStatus: false).Replace("631 đang", ""));
        Assert.Contains("KHÔNG lắng nghe", StandardCollectors.AirPrintDescribe("TCP 0.0.0.0:6310 PID 4 x", new AirPrintConfig { Enabled = true }, null, loadStatus: false));
    }

    [Fact]
    public void SummaryFormatter_PrintsAirPrintLine()
    {
        var d = new SummaryData(DateTime.Now, "1.3.0", "PC", "Win", true, "Running",
            Array.Empty<SharedPrinterLine>(), Array.Empty<string>(), null, Array.Empty<string>(), Array.Empty<string>(),
            AirPrint: "BẬT; cổng TCP 631 đang lắng nghe");
        string text = SummaryFormatter.Format(d);
        Assert.Contains("AirPrint / Mopria", text);
        Assert.Contains("631 đang lắng nghe", text);
    }
}

public class AirPrintMdnsParsingTests
{
    private static byte[] Name(string n)
    {
        var ms = new MemoryStream();
        foreach (string l in n.Split('.')) { var b = Encoding.UTF8.GetBytes(l); ms.WriteByte((byte)b.Length); ms.Write(b); }
        ms.WriteByte(0);
        return ms.ToArray();
    }

    [Fact]
    public void BuildQuery_EncodesQuestions()
    {
        byte[] q = DnsWire.BuildQuery(new[] { ("_ipp._tcp.local", DnsWire.TypePtr), ("_universal._sub._ipp._tcp.local", DnsWire.TypePtr) });
        Assert.Equal(2, q[5]); // QDCOUNT
        var recs = DnsWire.ParseRecords(q, q.Length);
        Assert.Empty(recs); // chỉ có câu hỏi
        Assert.Contains(Encoding.ASCII.GetBytes("_universal"), Enumerable.Range(0, q.Length - 10).Select(i => q.AsSpan(i, 10).ToArray()).ToList(), new ByteArrayComparer());
    }

    private sealed class ByteArrayComparer : IEqualityComparer<byte[]>
    {
        public bool Equals(byte[]? a, byte[]? b) => a!.AsSpan().SequenceEqual(b);
        public int GetHashCode(byte[] o) => o.Length;
    }

    [Fact]
    public void ParseRecords_PtrSrvTxtA_WithNameCompression_AndSummarize()
    {
        var ms = new MemoryStream();
        ms.Write(new byte[] { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 3 }); // 1 answer + 3 additional
        int ptrNamePos = (int)ms.Position;
        ms.Write(Name("_universal._sub._ipp._tcp.local"));
        ms.Write(new byte[] { 0, 12, 0, 1, 0, 0, 0x11, 0x94 });
        var inst = new MemoryStream();
        inst.Write(Name("HP (PrinterTool)._ipp._tcp.local"));
        ms.Write(new byte[] { 0, (byte)inst.Length });
        int instPos = (int)ms.Position;
        ms.Write(inst.ToArray());
        // SRV: tên = con trỏ nén tới instance
        ms.Write(new byte[] { 0xC0, (byte)instPos, 0, 33, 0x80, 1, 0, 0, 0x11, 0x94 });
        var srvData = new MemoryStream();
        srvData.Write(new byte[] { 0, 0, 0, 0, 0x02, 0x77 }); // port 631
        int hostPos = (int)(ms.Position + 2 + 6);
        srvData.Write(Name("ketoan-pc.local"));
        ms.Write(new byte[] { 0, (byte)srvData.Length });
        ms.Write(srvData.ToArray());
        // TXT
        ms.Write(new byte[] { 0xC0, (byte)instPos, 0, 16, 0x80, 1, 0, 0, 0x11, 0x94 });
        byte[] t1 = Encoding.ASCII.GetBytes("rp=ipp/print/hp"), t2 = Encoding.ASCII.GetBytes("URF=V1.4");
        ms.Write(new byte[] { 0, (byte)(2 + t1.Length + t2.Length), (byte)t1.Length });
        ms.Write(t1); ms.WriteByte((byte)t2.Length); ms.Write(t2);
        // A: tên host = con trỏ tới hostPos
        ms.Write(new byte[] { 0xC0, (byte)hostPos, 0, 1, 0x80, 1, 0, 0, 0, 120, 0, 4, 192, 168, 1, 5 });
        var buf = ms.ToArray();
        var recs = DnsWire.ParseRecords(buf, buf.Length);
        Assert.Equal(4, recs.Count);
        Assert.Equal("HP (PrinterTool)._ipp._tcp.local", recs[0].Target);
        Assert.Equal(631, recs[1].Port);
        Assert.Equal("ketoan-pc.local", recs[1].Target);
        Assert.Equal(new[] { "rp=ipp/print/hp", "URF=V1.4" }, recs[2].Txt.ToArray());
        Assert.Equal("192.168.1.5", recs[3].Address);
        var found = Assert.Single(MdnsProbe.Summarize(recs));
        Assert.Equal("_universal._sub._ipp._tcp.local", found.QueryName);
        Assert.Equal("ketoan-pc.local", found.Host);
        Assert.Equal(631, found.Port);
        Assert.Equal(new[] { "192.168.1.5" }, found.Addresses.ToArray());
    }

    [Fact]
    public void ParseRecords_Garbage_NeverThrows_AndPointerLoopsAreBroken()
    {
        var rnd = new Random(7);
        for (int i = 0; i < 300; i++)
        {
            var b = new byte[rnd.Next(0, 120)];
            rnd.NextBytes(b);
            if (b.Length >= 12) { b[4] = 0; b[5] = 0; b[6] = 0; b[7] = 3; }
            _ = DnsWire.ParseRecords(b, b.Length);
        }
        // con trỏ nén tự trỏ vào chính nó
        byte[] loop = { 0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0xC0, 12, 0, 12, 0, 1, 0, 0, 0, 1, 0, 0 };
        Assert.Empty(DnsWire.ParseRecords(loop, loop.Length));
    }
}

/// <summary>Publisher giả: ghi lại mọi lần quảng bá (KHÔNG đụng mDNS / socket thật).</summary>
public sealed class FakePublisher : IMdnsPublisher
{
    public readonly List<MdnsPublication> Published = new();
    public int Withdrawn;
    public bool Disposed;
    public Func<MdnsPublication, MdnsPublishResult?>? Override;

    public MdnsPublishResult Publish(MdnsPublication p)
    {
        lock (Published) Published.Add(p);
        return Override?.Invoke(p) ?? new MdnsPublishResult(true, null, p.Host, p.Printers.Select(x => x.Instance).ToList());
    }

    public void Withdraw() => Interlocked.Increment(ref Withdrawn);
    public void Dispose() => Disposed = true;
}

public sealed class AirPrintServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ptairsvc-" + Guid.NewGuid().ToString("N"));
    private string Cfg => Path.Combine(_dir, "airprint.json");
    private string Status => Path.Combine(_dir, "airprint-status.json");
    private readonly List<ServerEntry> _printers = new()
    {
        new() { PrinterName = "HP LaserJet M15w", Port = 9100 }, new() { PrinterName = "Brother DCP", Port = 9101 },
    };
    private string? _ip = "192.168.1.5";
    private readonly FakePublisher _mdns = new();
    private readonly FakeProcessor _proc = new();

    public AirPrintServiceTests() { TestSupport.Init(); Directory.CreateDirectory(_dir); }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private AirPrintService Make(Func<string, PrinterCaps?>? caps = null) => new(
        () => _printers.ToList(), _proc, Cfg, Status, 0, Path.Combine(_dir, "tmp"),
        TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(0), IPAddress.Loopback,
        () => _mdns, caps ?? (_ => Caps()), () => _ip, "KETOAN-PC");

    private void SetEnabled(bool on, bool subtypes = true) =>
        AirPrintConfigStore.Save(new AirPrintConfig { Enabled = on, Subtypes = subtypes }, Cfg);

    [Fact]
    public async Task DefaultOff_NothingListensNothingAdvertised_NoStatusFile()
    {
        await using var s = Make();
        s.Start();
        Assert.False(s.IsListening);
        Assert.Empty(_mdns.Published);
        Assert.False(File.Exists(Status));
    }

    [Fact]
    public async Task Enable_StartsIppServer_PublishesOwnHostAndAllPrinters_AndWritesStatus()
    {
        SetEnabled(true);
        await using var s = Make();
        s.Start();
        Assert.True(s.IsListening);
        Assert.NotEqual(0, s.BoundPort);
        var pub = Assert.Single(_mdns.Published);
        Assert.Equal("PrinterTool-ketoan-pc.local", pub.Host); // KHÔNG dùng ketoan-pc.local (Windows tự trả lời)
        Assert.Equal("192.168.1.5", pub.Address.ToString());
        Assert.True(pub.Subtypes);
        Assert.Equal(2, pub.Printers.Count);
        Assert.Contains(pub.Printers, p => p.Instance == "HP LaserJet M15w (PrinterTool)");
        Assert.All(pub.Printers, p => Assert.Equal((ushort)s.BoundPort, p.Port));
        var main = pub.Printers[0];
        Assert.Contains(main.Txt, t => t.Key == "rp" && t.Value.StartsWith("ipp/print/"));
        Assert.Contains(main.Txt, t => t.Key == "adminurl" && t.Value.Contains("printertool-ketoan-pc.local", StringComparison.OrdinalIgnoreCase));
        var st = AirPrintStatusStore.Load(Status)!;
        Assert.True(st.IppListening);
        Assert.Equal((2, 2), (st.Printers, st.Advertised));
        Assert.Null(st.Error);
        Assert.Equal("192.168.1.5", st.Address);
        Assert.Equal(s.BoundPort, st.Port);
    }

    [Fact]
    public async Task SubtypesFlagOff_IsPassedThrough()
    {
        SetEnabled(true, subtypes: false);
        await using var s = Make();
        s.Start();
        Assert.False(Assert.Single(_mdns.Published).Subtypes);
    }

    [Fact]
    public async Task Disable_Withdraws_StopsServer_DeletesStatus()
    {
        SetEnabled(true);
        await using var s = Make();
        s.Start();
        Assert.True(s.IsListening);
        SetEnabled(false);
        s.Apply();
        Assert.False(s.IsListening);
        Assert.True(_mdns.Withdrawn >= 1);
        Assert.False(File.Exists(Status));
        Assert.Equal(0, s.RegisteredCount);
    }

    [Fact]
    public async Task IpChange_Republishes_WithNewAddress_UnchangedDoesNot()
    {
        SetEnabled(true);
        await using var s = Make();
        s.Start();
        _ip = "192.168.1.99";
        s.Apply();
        Assert.Equal(2, _mdns.Published.Count);
        Assert.Equal("192.168.1.99", _mdns.Published[1].Address.ToString());
        s.Apply();
        Assert.Equal(2, _mdns.Published.Count);
    }

    [Fact]
    public async Task PrinterListChange_Republishes_AndRemovedPrinterDisappears()
    {
        SetEnabled(true);
        await using var s = Make();
        s.Start();
        Assert.Equal(2, s.Profiles.Count);
        _printers.RemoveAt(1);
        s.Apply();
        Assert.Single(s.Profiles);
        Assert.Equal(2, _mdns.Published.Count);
        Assert.Single(_mdns.Published[1].Printers);
    }

    [Fact]
    public async Task MdnsFailure_IsReportedTruthfully_ButIppServerKeepsRunning()
    {
        SetEnabled(true);
        _mdns.Override = p => new MdnsPublishResult(false, "Không mở được UDP 5353 giả lập", p.Host, Array.Empty<string>());
        await using var s = Make();
        s.Start();
        Assert.True(s.IsListening);
        var st = AirPrintStatusStore.Load(Status)!;
        Assert.Equal(0, st.Advertised);
        Assert.Contains("UDP 5353", st.Error);
        string line = new AirPrintStatusInfo(true, true, true, true, null, st).Summary;
        Assert.StartsWith("Lỗi quảng bá", line);
        Assert.DoesNotContain("subtype", line, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LỖI", StandardCollectors.AirPrintDescribe("TCP 0.0.0.0:631 PID 4 x", new AirPrintConfig { Enabled = true }, st, loadStatus: false));
    }

    [Fact]
    public async Task PublisherThrowing_IsContained()
    {
        SetEnabled(true);
        _mdns.Override = _ => throw new InvalidOperationException("boom");
        await using var s = Make();
        s.Start();
        Assert.True(s.IsListening);
        Assert.Contains("boom", AirPrintStatusStore.Load(Status)!.Error);
    }

    [Fact]
    public async Task PartialRenameResult_ReportsFinalInstanceNames()
    {
        SetEnabled(true);
        _mdns.Override = p => new MdnsPublishResult(true, null, "PrinterTool-ketoan-pc-2.local", p.Printers.Select(x => x.Instance + " (2)").ToList());
        await using var s = Make();
        s.Start();
        Assert.All(AirPrintStatusStore.Load(Status)!.Instances, i => Assert.EndsWith("(2)", i));
    }

    [Fact]
    public async Task NoLanAddress_ReportsClearError_NoPublish_ServerStillUp()
    {
        SetEnabled(true);
        _ip = null;
        await using var s = Make();
        s.Start();
        Assert.True(s.IsListening);
        Assert.Empty(_mdns.Published);
        Assert.Contains("IPv4", AirPrintStatusStore.Load(Status)!.Error);
    }

    [Fact]
    public async Task PrinterWithUnreadableQueue_IsNotAdvertised()
    {
        SetEnabled(true);
        await using var s = Make(n => n.StartsWith("Brother") ? null : Caps());
        s.Start();
        Assert.Single(s.Profiles);
        Assert.Equal(1, AirPrintStatusStore.Load(Status)!.Advertised);
    }

    [Fact]
    public async Task BindFailure_IsLogged_Retries_AndDoesNotThrow()
    {
        SetEnabled(true);
        using var blocker = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        int busy = ((IPEndPoint)blocker.LocalEndpoint).Port;
        await using var s = new AirPrintService(() => _printers.ToList(), _proc, Cfg, Status, busy, Path.Combine(_dir, "tmp"),
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(0), IPAddress.Loopback,
            () => _mdns, _ => Caps(), () => _ip, "PC");
        s.Start();
        Assert.False(s.IsListening);
        Assert.Contains("TCP", AirPrintStatusStore.Load(Status)!.Error);
        Assert.Empty(_mdns.Published);
        blocker.Stop();
        Assert.True(await TestSupport.WaitUntilAsync(() => { s.Apply(); return s.IsListening; }, 5000)); // thử lại sau khi cổng rảnh
    }

    [Fact]
    public async Task EnableWhileRunning_AppliedByPolling_WithoutRestart()
    {
        await using var s = Make();
        s.Start();
        Assert.False(s.IsListening);
        SetEnabled(true);
        Assert.True(await TestSupport.WaitUntilAsync(() => s.IsListening, 5000));
        Assert.True(await TestSupport.WaitUntilAsync(() => _mdns.Published.Count >= 1, 5000));
    }

    [Fact]
    public async Task Dispose_WithdrawsAndDisposesPublisher()
    {
        SetEnabled(true);
        var s = Make();
        s.Start();
        await s.DisposeAsync();
        Assert.True(_mdns.Withdrawn >= 1);
        Assert.True(_mdns.Disposed);
        Assert.False(s.IsListening);
    }

    [Fact]
    public async Task EndToEnd_IppOverLoopback_ThroughService_PrintsViaProcessor()
    {
        SetEnabled(true);
        await using var s = Make();
        s.Start();
        var p = s.Profiles[0];
        using var c = await TestSupport.ConnectAsync(s.BoundPort);
        var st = c.GetStream();
        var ipp = IppCodec.Encode(Request(IppOperation.PrintJob, $"ipp://127.0.0.1:{s.BoundPort}{p.Path}", o => o.Add(IppAttr.Mime("document-format", "image/jpeg"))));
        await st.WriteAsync(IppServerFixture.IppPost(p.Path, ipp, Jpeg));
        var (status, _, body) = await IppServerFixture.ReadResponseAsync(st);
        Assert.Equal(200, status);
        Assert.Equal(IppStatus.SuccessfulOk, IppCodec.Decode(body).Message!.Status);
        Assert.True(await TestSupport.WaitUntilAsync(() => _proc.Jobs.Count == 1));
        Assert.Equal(p.PrinterName, _proc.Jobs[0].Printer.PrinterName);
    }
}
