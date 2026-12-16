using System.Net;
using PrinterTool.Core.Client;
using PrinterTool.Core.Printing;
using PrinterTool.Core.Server;

namespace PrinterTool.Tests;

public class DiscoveryTests
{
    public DiscoveryTests() => TestSupport.Init();

    [Fact]
    public void Request_Detected_WithWhitespace()
    {
        Assert.True(DiscoveryProtocol.IsRequest("PRINTERTOOL_DISCOVER"));
        Assert.True(DiscoveryProtocol.IsRequest("PRINTERTOOL_DISCOVER\r\n"));
        Assert.False(DiscoveryProtocol.IsRequest("printertool_discover"));
        Assert.False(DiscoveryProtocol.IsRequest("PRINTERTOOL_HERE|x|9180"));
    }

    [Fact]
    public void Reply_RoundTrip()
    {
        string m = DiscoveryProtocol.BuildReply("KETOAN-PC");
        Assert.Equal("PRINTERTOOL_HERE|KETOAN-PC|9180", m);
        Assert.True(DiscoveryProtocol.TryParseReply(m, out string host, out int port));
        Assert.Equal("KETOAN-PC", host);
        Assert.Equal(9180, port);
    }

    [Fact]
    public void BuildReply_StripsPipes() => Assert.Equal("PRINTERTOOL_HERE|ab|9180", DiscoveryProtocol.BuildReply("a|b"));

    [Theory]
    [InlineData("")]
    [InlineData("PRINTERTOOL_HERE")]
    [InlineData("PRINTERTOOL_HERE||9180")]
    [InlineData("PRINTERTOOL_HERE|h|abc")]
    [InlineData("PRINTERTOOL_HERE|h|0")]
    [InlineData("PRINTERTOOL_HERE|h|70000")]
    [InlineData("PRINTERTOOL_HERE|h|9180|x")]
    [InlineData("OTHER|h|9180")]
    public void TryParseReply_RejectsGarbage(string m) => Assert.False(DiscoveryProtocol.TryParseReply(m, out _, out _));

    [Fact]
    public async Task Responder_And_Client_OverLoopback()
    {
        await using var resp = new DiscoveryResponder(0, 9180, "TESTHOST", IPAddress.Loopback);
        resp.Start();
        var found = await DiscoveryClient.FindServersAsync(TimeSpan.FromMilliseconds(1500), default, resp.BoundPort, new[] { IPAddress.Loopback });
        var f = Assert.Single(found);
        Assert.Equal("TESTHOST", f.Host);
        Assert.Equal(9180, f.InfoPort);
        Assert.Equal(IPAddress.Loopback, f.Address);
    }

    [Fact]
    public void LanAddress_Filter_ExcludesLinkLocalAndLoopback()
    {
        Assert.True(NetworkInfo.IsExcludedAddress(IPAddress.Parse("169.254.10.1")));
        Assert.True(NetworkInfo.IsExcludedAddress(IPAddress.Loopback));
        Assert.False(NetworkInfo.IsExcludedAddress(IPAddress.Parse("192.168.1.20")));
        Assert.All(NetworkInfo.GetLanAddresses(), a => Assert.False(a.Address.StartsWith("169.254.")));
    }
}

public class FirewallAndScCommandTests
{
    [Fact]
    public void Firewall_AddArgs_MatchSpec() =>
        Assert.Equal("advfirewall firewall add rule name=\"PrinterTool RAW 9100\" dir=in action=allow protocol=TCP localport=9100 profile=private,domain",
            Firewall.BuildAddArgs(Firewall.RawRuleName(9100), "TCP", 9100));

    [Fact]
    public void Firewall_InfoAndDiscoveryRules()
    {
        Assert.Equal("PrinterTool INFO 9180", Firewall.InfoRuleName);
        Assert.Equal("PrinterTool DISCOVER 9181", Firewall.DiscoveryRuleName);
        Assert.Contains("protocol=UDP localport=9181", Firewall.BuildAddArgs(Firewall.DiscoveryRuleName, "UDP", 9181));
    }

    [Fact]
    public void Firewall_ProgramRule_MatchesSpec() =>
        Assert.Equal("advfirewall firewall add rule name=\"PrinterTool App\" dir=in action=allow program=\"C:\\Tools\\PrinterTool.exe\" enable=yes profile=private,domain",
            Firewall.BuildAddProgramArgs(Firewall.AppRuleName, @"C:\Tools\PrinterTool.exe"));

    [Fact]
    public void Firewall_ProgramRule_RejectsQuotes() =>
        Assert.Throws<ArgumentException>(() => Firewall.BuildAddProgramArgs("x", "C:\\a\"b.exe"));

    [Fact]
    public void Firewall_DeleteArgs() =>
        Assert.Equal("advfirewall firewall delete rule name=\"PrinterTool RAW 9101\"", Firewall.BuildDeleteArgs("PrinterTool RAW 9101"));

    [Fact]
    public void Firewall_RejectsInjection()
    {
        Assert.Throws<ArgumentException>(() => Firewall.BuildAddArgs("x\" & calc & \"", "TCP", 1));
        Assert.Throws<ArgumentException>(() => Firewall.BuildAddArgs("ok", "ICMP", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Firewall.BuildAddArgs("ok", "TCP", 0));
        Assert.Throws<ArgumentException>(() => Firewall.BuildDeleteArgs("a\"b"));
    }

    private const string Exe = @"C:\Program Files\PrinterTool\PrinterTool.exe";

    [Fact]
    public void Sc_Create_MatchesSpec() =>
        Assert.Equal("create PrinterToolRawServer binPath= \"\\\"C:\\Program Files\\PrinterTool\\PrinterTool.exe\\\" --service\" start= auto DisplayName= \"PrinterTool - Phat may in IP 9100\"",
            ScCommands.BuildCreateArgs(Exe));

    [Fact]
    public void Sc_Config_SameAsCreateButVerb() =>
        Assert.Equal(ScCommands.BuildCreateArgs(Exe)["create".Length..], ScCommands.BuildConfigArgs(Exe)["config".Length..]);

    [Fact]
    public void Sc_Failure_MatchesSpec() =>
        Assert.Equal("failure PrinterToolRawServer reset= 86400 actions= restart/5000/restart/5000/restart/5000", ScCommands.BuildFailureArgs());

    [Fact]
    public void Sc_StartStopDelete()
    {
        Assert.Equal("start PrinterToolRawServer", ScCommands.BuildStartArgs());
        Assert.Equal("stop PrinterToolRawServer", ScCommands.BuildStopArgs());
        Assert.Equal("delete PrinterToolRawServer", ScCommands.BuildDeleteArgs());
    }

    [Theory]
    [InlineData(ScCommands.Op.Create, 0, true)]
    [InlineData(ScCommands.Op.Create, 1073, false)] // người gọi xử lý riêng bằng sc config
    [InlineData(ScCommands.Op.Create, 5, false)]
    [InlineData(ScCommands.Op.Stop, 1062, true)]
    [InlineData(ScCommands.Op.Start, 1056, true)]
    [InlineData(ScCommands.Op.Start, 1062, false)]
    [InlineData(ScCommands.Op.Delete, 1060, true)]
    [InlineData(ScCommands.Op.Delete, 1072, true)]
    [InlineData(ScCommands.Op.Delete, 5, false)]
    public void Sc_ExitCodes(ScCommands.Op op, int code, bool ok) => Assert.Equal(ok, ScCommands.Interpret(op, code).Ok);

    [Fact]
    public void ServiceStatus_Description() => Assert.Equal("Chưa cài service", ServiceManager.DescribeStatus(null));
}

public class PaperLogicTests
{
    private static readonly PaperSizeInfo A4 = new(9, "A4", 210, 297);
    private static readonly PaperSizeInfo Letter = new(1, "Letter", 215.9, 279.4);

    [Fact]
    public void ResolveA4_PrefersId9WithDriverName()
    {
        var r = PaperLogic.ResolveA4(new[] { Letter, new PaperSizeInfo(9, "A4 (210 x 297 mm)", 210, 297) });
        Assert.Equal((short)9, r!.Value.Id);
        Assert.Equal("A4 (210 x 297 mm)", r.Value.FormName);
    }

    [Fact]
    public void ResolveA4_FallsBackToOtherA4Like() =>
        Assert.Equal((short)66, PaperLogic.ResolveA4(new[] { Letter, new PaperSizeInfo(66, "ISO A4 Custom", 210, 297) })!.Value.Id);

    [Fact]
    public void ResolveA4_EmptyListMeansUnknown_UsesDefaults() =>
        Assert.Equal(((short)9, "A4"), PaperLogic.ResolveA4(Array.Empty<PaperSizeInfo>())!.Value);

    [Fact]
    public void ResolveA4_NoA4_ReturnsNull() => Assert.Null(PaperLogic.ResolveA4(new[] { Letter }));

    [Fact]
    public void ResolveA4_BlankName_UsesA4() =>
        Assert.Equal("A4", PaperLogic.ResolveA4(new[] { new PaperSizeInfo(9, " ", 210, 297) })!.Value.FormName);

    [Fact]
    public void IsEffectiveA4_OnlyWhenReadAndEqual()
    {
        Assert.True(PaperLogic.IsEffectiveA4(9, 9));
        Assert.False(PaperLogic.IsEffectiveA4(1, 9));
        Assert.False(PaperLogic.IsEffectiveA4(null, 9)); // không đọc được ≠ đã xác nhận
    }

    [Fact]
    public void DevMode_SetPaperSize_WritesPaperAndFormName()
    {
        var dm = new byte[220 + 8];
        BitConverter.TryWriteBytes(dm.AsSpan(PrinterTool.Core.Native.DevModeBuffer.OffsetSize), (ushort)220);
        BitConverter.TryWriteBytes(dm.AsSpan(PrinterTool.Core.Native.DevModeBuffer.OffsetDriverExtra), (ushort)8);
        PrinterTool.Core.Native.DevModeBuffer.SetPaperSize(dm, 9, "A4");
        Assert.Equal((short)9, PrinterTool.Core.Native.DevModeBuffer.GetPaperSize(dm));
        Assert.Equal("A4", PrinterTool.Core.Native.DevModeBuffer.GetFormName(dm));
        Assert.NotEqual(0u, PrinterTool.Core.Native.DevModeBuffer.GetFields(dm) & PrinterTool.Core.Native.DevModeBuffer.DM_PAPERSIZE);
    }
}

public class ClientAndMiscTests
{
    [Fact]
    public void PortName_Format() => Assert.Equal("IP_192.168.1.10_9100", ClientNaming.PortName("192.168.1.10", 9100));

    [Fact]
    public void LocalPrinterName_MatchesSpec() =>
        Assert.Equal("Canon LBP2900 (máy chủ KETOAN-PC)", ClientNaming.LocalPrinterName("Canon LBP2900", "KETOAN-PC"));

    [Fact]
    public void LocalPrinterName_StripsIllegalChars_AndLimitsLength()
    {
        string n = ClientNaming.LocalPrinterName("A\\B,C\"D", "H");
        Assert.DoesNotContain("\\", n);
        Assert.DoesNotContain(",", n);
        Assert.True(ClientNaming.LocalPrinterName(new string('x', 500), "HOST").Length <= 220);
    }

    [Theory]
    [InlineData("192.168.1.10", true)]
    [InlineData(" 10.0.0.1 ", true)]
    [InlineData("::1", false)]
    [InlineData("1.2.3", false)]
    [InlineData("1.2.3.4'; calc; '", false)]
    [InlineData("server-pc", false)]
    [InlineData("256.1.1.1", false)]
    [InlineData("", false)]
    public void TryParseIPv4(string s, bool ok) => Assert.Equal(ok, ClientNaming.TryParseIPv4(s, out _));

    [Fact]
    public void ArchMapping()
    {
        Assert.Equal("x64", ClientNaming.ArchToServerArch("amd64"));
        Assert.Equal("x86", ClientNaming.ArchToServerArch("x86"));
        Assert.Equal("", ClientNaming.ArchToServerArch("arm64"));
    }

    [Fact]
    public void ParsePrinters_Valid_AndInvalid()
    {
        var l = ServerClient.ParsePrinters("""[{"printerName":"A","driverName":"D","port":9100,"isReceipt":false}]""");
        Assert.Equal("D", l[0].DriverName);
        Assert.Throws<InvalidDataException>(() => ServerClient.ParsePrinters("""[{"printerName":"","driverName":"D","port":9100}]"""));
        Assert.Throws<InvalidDataException>(() => ServerClient.ParsePrinters("{"));
    }

    [Fact]
    public void DriverUrl_EncodesName() =>
        Assert.Equal("http://1.2.3.4:9180/driver/Canon%20LBP2900?arch=x64", ServerClient.DriverUrl("1.2.3.4", 9180, "Canon LBP2900", "x64"));

    [Fact]
    public void ParseTcpPort()
    {
        Assert.False(PrinterOps.ParseTcpPort("NONE").Exists);
        var p = PrinterOps.ParseTcpPort("{\"Protocol\":1,\"SNMPEnabled\":false}");
        Assert.True(p.Exists); Assert.Equal(1, p.Protocol); Assert.False(p.SnmpEnabled);
        Assert.True(PrinterOps.ParseTcpPort("{\"Protocol\":1,\"SNMPEnabled\":true}").SnmpEnabled);
    }

    [Theory]
    [InlineData("Microsoft Print to PDF", "Microsoft Print To PDF", "PORTPROMPT:", true)]
    [InlineData("Microsoft XPS Document Writer", "Microsoft XPS Document Writer v4", "PORTPROMPT:", true)]
    [InlineData("Fax", "Microsoft Shared Fax Driver", "SHRFAX:", true)]
    [InlineData("OneNote (Desktop)", "Send to Microsoft OneNote 16 Driver", "Microsoft.Office.OneNote_16001.14326.20404.0_x64__8wekyb3d8bbwe", true)]
    [InlineData("Canon LBP2900", "Canon LBP2900", "USB001", false)]
    [InlineData("EPSON L120 Series", "EPSON L120 Series", "USB002", false)]
    public void VirtualPrinterFilter(string name, string driver, string port, bool virt) =>
        Assert.Equal(virt, PrinterFilter.IsVirtual(name, driver, port));

    [Theory]
    [InlineData("oem12.inf", true)]
    [InlineData("OEM3.INF", true)]
    [InlineData("oem.inf", false)]
    [InlineData("prnca00x.inf", false)]
    public void OemName(string n, bool ok) => Assert.Equal(ok, DriverExporter.IsOemInfName(n));

    [Theory]
    [InlineData("Windows x64", "x64", true)]
    [InlineData("Windows NT x86", "x86", true)]
    [InlineData("Windows x64", "x86", false)]
    [InlineData("Windows NT x86", "x64", false)]
    [InlineData("Windows x64", "arm64", false)]
    public void PlatformMatch(string plat, string arch, bool ok) => Assert.Equal(ok, DriverExporter.PlatformMatches(plat, arch));

    [Fact]
    public void FindOemName_MatchesByContent()
    {
        string root = Path.Combine(Path.GetTempPath(), "ptool-" + Guid.NewGuid().ToString("N"));
        string infDir = Path.Combine(root, "INF");
        Directory.CreateDirectory(infDir);
        try
        {
            string repo = Path.Combine(root, "pkg.inf");
            File.WriteAllText(repo, "[Version]\r\nSignature=\"$Windows NT$\"\r\n; real");
            File.WriteAllText(Path.Combine(infDir, "oem1.inf"), "other content entirely");
            File.Copy(repo, Path.Combine(infDir, "oem7.inf"));
            File.Copy(repo, Path.Combine(infDir, "notoem.inf"));
            Assert.Equal("oem7.inf", DriverExporter.FindOemName(repo, infDir));
            Assert.Null(DriverExporter.FindOemName(Path.Combine(root, "missing.inf"), infDir));
        }
        finally { Directory.Delete(root, true); }
    }
}
