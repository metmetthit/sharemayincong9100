using System.Net;
using PrinterTool.Core.Client;
using PrinterTool.Core.Drivers;
using PrinterTool.Core.NetPrinters;

namespace PrinterTool.Tests;

public class SnmpClientTests
{
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    [Fact]
    public void BuildGet_SysDescr_KnownBytes() =>
        Assert.Equal("302602010004067075626c6963a019020101020100020100300e300c06082b060102010101000500",
            Hex(SnmpClient.BuildGet("public", new[] { SnmpClient.SysDescr })));

    [Fact]
    public void EncodeOid_MultiByteArc()
    {
        // 1.3.6.1.4.1.311 → 311 = 0x82 0x37
        Assert.Equal("06072b060104018237", Hex(SnmpClient.EncodeOid("1.3.6.1.4.1.311")));
    }

    [Fact]
    public void ParseResponse_ReadsOctetStrings()
    {
        // GetResponse: sysDescr = "HP LaserJet"
        var oid = SnmpClient.EncodeOid(SnmpClient.SysDescr);
        var val = new byte[] { 0x04, 0x0B }.Concat(System.Text.Encoding.ASCII.GetBytes("HP LaserJet")).ToArray();
        var vb = new byte[] { 0x30, (byte)(oid.Length + val.Length) }.Concat(oid).Concat(val).ToArray();
        var vbl = new byte[] { 0x30, (byte)vb.Length }.Concat(vb).ToArray();
        var pduBody = new byte[] { 2, 1, 1, 2, 1, 0, 2, 1, 0 }.Concat(vbl).ToArray();
        var pdu = new byte[] { 0xA2, (byte)pduBody.Length }.Concat(pduBody).ToArray();
        var msgBody = new byte[] { 2, 1, 0, 4, 6 }.Concat(System.Text.Encoding.ASCII.GetBytes("public")).Concat(pdu).ToArray();
        var msg = new byte[] { 0x30, (byte)msgBody.Length }.Concat(msgBody).ToArray();
        var r = SnmpClient.ParseResponse(msg, msg.Length);
        Assert.Equal("HP LaserJet", r[SnmpClient.SysDescr]);
    }

    [Fact]
    public void ParseResponse_GarbageAndErrorStatus_Empty()
    {
        Assert.Empty(SnmpClient.ParseResponse(new byte[] { 1, 2, 3 }, 3));
        Assert.Empty(SnmpClient.ParseResponse(Array.Empty<byte>(), 0));
        var bad = new byte[] { 0x30, 0x10, 2, 1, 0, 4, 6, 0x70, 0x75, 0x62, 0x6c, 0x69, 0x63, 0xA2, 0x20 };
        Assert.Empty(SnmpClient.ParseResponse(bad, bad.Length));
    }
}

public class NetPrinterLogicTests
{
    private static List<DriverCandidate> Pool(params string[] names) =>
        names.Select(n => new DriverCandidate(n, CandidateSource.Installed, null, 0)).ToList();

    [Fact]
    public void Rank_HpM404()
    {
        var r = DriverRanking.Rank("HP LaserJet Pro M404dn", Pool("HP Universal Printing PCL 6", "HP LaserJet Pro M404-M405 PCL 6", "HP LaserJet P1006", "Canon LBP2900"));
        Assert.Equal("HP LaserJet Pro M404-M405 PCL 6", r[0].Name);
        Assert.True(r.FindIndex(c => c.Name.Contains("Universal")) > 0 || r.All(c => !c.Name.Contains("Universal")));
    }

    [Fact]
    public void Rank_CanonEpsonBrother()
    {
        Assert.Equal("Canon LBP2900", DriverRanking.Rank("Canon LBP2900", Pool("Canon LBP6030/6040/6018L", "Canon LBP2900", "HP LaserJet P1006"))[0].Name);
        Assert.Equal("EPSON L3110 Series", DriverRanking.Rank("EPSON L3110 Series", Pool("EPSON L120 Series", "EPSON L3110 Series", "EPSON L3150 Series"))[0].Name);
        Assert.Equal("Brother DCP-7060D Printer", DriverRanking.Rank("Brother DCP-7060D", Pool("Brother HL-L2320D series", "Brother DCP-7060D Printer"))[0].Name);
    }

    [Fact]
    public void Rank_InstalledBeatsLibraryOnTie()
    {
        var pool = new[] { new DriverCandidate("HP LaserJet P1006", CandidateSource.Library, "x.inf", 0), new DriverCandidate("HP LaserJet P1006", CandidateSource.Installed, null, 0) };
        var r = DriverRanking.Rank("HP LaserJet P1006", pool);
        Assert.Equal(CandidateSource.Installed, r[0].Source);
    }

    [Fact]
    public void Rank_NoModel_NoMatch() => Assert.Empty(DriverRanking.Rank("Zzz Qqq", Pool("Canon LBP2900")));

    [Fact]
    public void EnumerateHosts_Slash24_ExcludesOwnNetworkBroadcast()
    {
        var h = NetworkPrinterScanner.EnumerateHosts(IPAddress.Parse("192.168.1.94"), IPAddress.Parse("255.255.255.0"));
        Assert.Equal(253, h.Count);
        Assert.DoesNotContain(h, a => a.ToString() is "192.168.1.94" or "192.168.1.0" or "192.168.1.255");
    }

    [Fact]
    public void EnumerateHosts_WideMask_LimitedTo24_NarrowMaskRespected()
    {
        Assert.Equal(253, NetworkPrinterScanner.EnumerateHosts(IPAddress.Parse("10.1.2.3"), IPAddress.Parse("255.255.0.0")).Count);
        Assert.Equal(61, NetworkPrinterScanner.EnumerateHosts(IPAddress.Parse("192.168.1.70"), IPAddress.Parse("255.255.255.192")).Count);
    }

    [Fact]
    public void PortName_UniqueAndReused()
    {
        var ex = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal("IP_10.0.0.5", NetPrinterNaming.PickPortName("10.0.0.5", ex));
        ex["IP_10.0.0.5"] = "10.0.0.5";
        Assert.Equal("IP_10.0.0.5", NetPrinterNaming.PickPortName("10.0.0.5", ex)); // cùng host → dùng lại
        ex["IP_10.0.0.5"] = "10.0.0.9";
        Assert.Equal("IP_10.0.0.5_2", NetPrinterNaming.PickPortName("10.0.0.5", ex));
    }

    [Fact]
    public void PrinterName_Unique()
    {
        Assert.Equal("Máy in 10.0.0.5", NetPrinterNaming.PickPrinterName("", "10.0.0.5", Array.Empty<string>()));
        Assert.Equal("HP M404 (3)", NetPrinterNaming.PickPrinterName("HP M404", "1.1.1.1", new[] { "HP M404", "hp m404 (2)" }));
        Assert.Equal("A B", NetPrinterNaming.PickPrinterName("A,\\B", "1.1.1.1", Array.Empty<string>()));
    }

    [Fact]
    public void Protocol_Selection()
    {
        Assert.Equal("RAW", NetPrinterNaming.Protocol(new[] { 515, 9100 }));
        Assert.Equal("LPR", NetPrinterNaming.Protocol(new[] { 515, 631 }));
        Assert.Null(NetPrinterNaming.Protocol(new[] { 631 }));
    }

    [Fact]
    public void PickModel_Priority_AndTitle()
    {
        var d = new Dictionary<string, string> { [SnmpClient.SysDescr] = "sys", [SnmpClient.HrDeviceDescr] = "HP LaserJet  M404" };
        Assert.Equal("HP LaserJet M404", NetworkPrinterScanner.PickModel(d, "t"));
        Assert.Equal("Title X", NetworkPrinterScanner.PickModel(new Dictionary<string, string>(), "Title X"));
        Assert.Equal("Abc", NetworkPrinterScanner.ExtractTitle("<html><TITLE> Abc </TITLE>"));
    }

    [Fact]
    public void HostnameDecision_Cases()
    {
        Assert.True(HostnameDecision.Decide("SERVER-1", "192.168.1.94", new[] { "192.168.1.94" }).Use);
        Assert.False(HostnameDecision.Decide("SERVER-1", "192.168.1.94", new[] { "192.168.1.50" }).Use);
        Assert.False(HostnameDecision.Decide("SERVER-1", "192.168.1.94", null).Use);
        Assert.False(HostnameDecision.Decide("192.168.1.94", "192.168.1.94", new[] { "192.168.1.94" }).Use);
        Assert.False(HostnameDecision.Decide("", "1.1.1.1", new[] { "1.1.1.1" }).Use);
        Assert.Equal("PT_SERVER-1_9100", ClientNaming.HostPortName("SERVER-1", 9100));
    }

    [Fact]
    public void WuFilter_ByHardwareIdOrPrinterModel()
    {
        var ups = new[]
        {
            new WuDriverInfo("A", "USBPRINT\\HPLASERJET_P1006", "Printer", "HP LaserJet P1006", "HP", ""),
            new WuDriverInfo("B", "USB\\VID_9999&PID_0001", "USB", "Other", "X", ""),
            new WuDriverInfo("C", "", "Printer", "HP LaserJet P1006", "HP", ""),
            new WuDriverInfo("D", "", "Printer", "Canon LBP2900", "Canon", ""),
        };
        var hit = WindowsUpdateDriverSource.Filter(ups, new[] { "usbprint\\hplaserjet_p1006" }, "HP LaserJet P1006");
        Assert.Equal(new[] { "A", "C" }, hit.Select(h => h.Title).ToArray());
        Assert.Empty(WindowsUpdateDriverSource.Filter(ups, Array.Empty<string>(), "Brother DCP-7060D"));
    }
}

public class ArchGuardTests
{
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void Refuse_OnlyX86On64(bool os64, bool proc64, bool refuse) =>
        Assert.Equal(refuse, PrinterTool.Core.Infrastructure.ArchGuard.ShouldRefuse(os64, proc64));

    [Theory]
    [InlineData("NTx86", "x86", true)]
    [InlineData("NTamd64", "x86", false)]
    [InlineData("NTx86", "amd64", false)]
    public void InfArch_Decoration(string deco, string machine, bool match) =>
        Assert.Equal(match, InfParser.ArchitectureMatches(InfParser.ArchFromDecoration(deco) ?? "any", machine));

    [Fact]
    public void ServerArch_Mapping()
    {
        Assert.Equal("x86", ClientNaming.ArchToServerArch("x86"));
        Assert.Equal("x64", ClientNaming.ArchToServerArch("amd64"));
    }
}
