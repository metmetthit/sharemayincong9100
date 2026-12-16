using PrinterTool.Core.Client;
using PrinterTool.Core.Printing;
using PrinterTool.Core.Server;

namespace PrinterTool.Tests;

public class PassthroughTests
{
    [Fact]
    public void BuildName_UsesPrefix() => Assert.Equal("PrinterTool RAW - HP LaserJet M15w", Passthrough.BuildName("HP LaserJet M15w"));

    [Fact]
    public void BuildName_TruncatesTo220_AndStripsIllegal()
    {
        string n = Passthrough.BuildName(new string('x', 400));
        Assert.True(n.Length <= 220);
        Assert.StartsWith(Passthrough.NamePrefix, n);
        Assert.DoesNotContain("\\", Passthrough.BuildName("a\\b,c"));
    }

    [Theory]
    [InlineData("PrinterTool RAW - X", true)]
    [InlineData("printertool raw - x", true)]
    [InlineData("HP LaserJet", false)]
    [InlineData(null, false)]
    public void IsPassthroughName(string? n, bool e) => Assert.Equal(e, Passthrough.IsPassthroughName(n));

    [Theory]
    [InlineData(ShareMode.Auto, "", EffectiveMode.Passthrough)]
    [InlineData(ShareMode.Auto, "  ", EffectiveMode.Passthrough)]
    [InlineData(ShareMode.Auto, "USBMON", EffectiveMode.Queue)]
    [InlineData(ShareMode.Auto, "CAPT Monitor", EffectiveMode.Queue)]
    [InlineData(ShareMode.Auto, null, EffectiveMode.Passthrough)]
    [InlineData(ShareMode.Passthrough, "USBMON", EffectiveMode.Passthrough)]
    [InlineData(ShareMode.Passthrough, null, EffectiveMode.Passthrough)]
    [InlineData(ShareMode.Queue, "", EffectiveMode.Queue)]
    public void Resolve(ShareMode m, string? mon, EffectiveMode exp) => Assert.Equal(exp, Passthrough.Resolve(m, mon));

    [Theory]
    [InlineData("USB009", "USB009", false)]
    [InlineData("usb009", "USB009", false)]
    [InlineData("USB009", "USB010", true)]
    [InlineData("USB009,", "USB009", false)]
    [InlineData("", "USB010", true)]
    [InlineData("USB009", "", false)]
    public void NeedsPortSync(string p, string o, bool exp) => Assert.Equal(exp, Passthrough.NeedsPortSync(p, o));

    private static Passthrough.DriverTraits T(string mon, int ver, params string[] files) => new(mon, files, ver);

    [Fact]
    public void Decide_RealMachineData()
    {
        // HP XPSDrv: có monitor nhưng có pipelineconfig → trung chuyển
        var hp = Passthrough.Decide(ShareMode.Auto, T("HP be2a Status Monitor", 3, @"C:\Windows\System32\spool\DRIVERS\x64\3\hptps-pipelineconfig.xml", @"C:\x\a.dll"));
        Assert.Equal(EffectiveMode.Passthrough, hp.Mode);
        Assert.Contains("XPSDrv", hp.Reason);
        Assert.Equal(EffectiveMode.Queue, Passthrough.Decide(ShareMode.Auto, T("CNAB4 Monitor", 3, @"C:\a\cnab4.dll")).Mode);
        Assert.Equal(EffectiveMode.Queue, Passthrough.Decide(ShareMode.Auto, T("EPSON L3110 Series 64MonitorBE", 3)).Mode);
        Assert.Equal(EffectiveMode.Passthrough, Passthrough.Decide(ShareMode.Auto, T("", 3)).Mode); // Brother
    }

    [Fact]
    public void Decide_Version4_Passthrough_EvenWithMonitor() =>
        Assert.Equal(EffectiveMode.Passthrough, Passthrough.Decide(ShareMode.Auto, T("Some Monitor", 4)).Mode);

    [Fact]
    public void Decide_LookupFailure_Passthrough() =>
        Assert.Equal(EffectiveMode.Passthrough, Passthrough.Decide(ShareMode.Auto, null).Mode);

    [Fact]
    public void Decide_ManualWins()
    {
        Assert.Equal(EffectiveMode.Queue, Passthrough.Decide(ShareMode.Queue, T("", 4, "pipelineconfig.xml")).Mode);
        Assert.Equal(EffectiveMode.Passthrough, Passthrough.Decide(ShareMode.Passthrough, T("CNAB4 Monitor", 3)).Mode);
    }

    [Theory]
    [InlineData(@"C:\x\hptps-pipelineconfig.xml", true)]
    [InlineData(@"C:\x\PipelineConfig.XML", true)]
    [InlineData("pipelineconfig_v2.xml", true)]
    [InlineData(@"C:\pipelineconfig\other.xml", false)]
    [InlineData("pipelineconfig.xml.bak", false)]
    [InlineData("driver.dll", false)]
    public void IsPipelineConfigFile(string f, bool exp) => Assert.Equal(exp, Passthrough.IsPipelineConfigFile(f));

    [Theory]
    [InlineData("HP LaserJet M14-M17 PCLmS,3,Windows x64", "HP LaserJet M14-M17 PCLmS")]
    [InlineData("Canon LBP2900", "Canon LBP2900")]
    [InlineData("It's, odd,3,Windows x64", "It's")]
    public void DriverBaseName(string full, string expected) => Assert.Equal(expected, PassthroughManager.DriverBaseName(full));

    [Fact]
    public void FailureResetArgs() =>
        Assert.Equal("failure PrinterToolRawServer reset= 0 actions= \"\"", ScCommands.BuildFailureResetArgs());

    [Fact]
    public void FirstPort() => Assert.Equal("USB009", PrinterQueueInfo.FirstPort(" USB009 , USB010"));

    [Fact]
    public void PassthroughQueue_IsFilteredFromLists()
    {
        Assert.True(PrinterFilter.IsVirtual("PrinterTool RAW - HP", "Generic / Text Only", "USB009"));
        Assert.False(PrinterFilter.IsVirtual("HP LaserJet M15w", "HP LaserJet M14-M17 PCLmS", "USB009"));
    }

    [Fact]
    public void DisplayNames_RoundTrip()
    {
        foreach (var m in Enum.GetValues<ShareMode>()) Assert.Equal(m, Passthrough.ParseDisplay(Passthrough.DisplayName(m)));
    }

    [Fact]
    public void ServerJson_Mode_RoundTrip_AndDefaultsToAuto()
    {
        var old = ServerConfig.Parse("""[{"printerName":"A","port":9100,"enabled":true}]""");
        Assert.Equal(ShareMode.Auto, old[0].Mode);
        string json = ServerConfig.Serialize(new[] { new ServerEntry { PrinterName = "A", Port = 9100, Mode = ShareMode.Passthrough } });
        Assert.Contains("\"mode\": \"passthrough\"", json);
        Assert.Equal(ShareMode.Passthrough, ServerConfig.Parse(json)[0].Mode);
        Assert.Equal(ShareMode.Queue, ServerConfig.Parse("""[{"printerName":"A","port":9100,"mode":"queue"}]""")[0].Mode);
        Assert.Throws<InvalidDataException>(() => ServerConfig.Parse("""[{"printerName":"A","port":9100,"mode":"bogus"}]"""));
    }
}

public class PortOwnerTests
{
    [Fact]
    public void ParseOwner()
    {
        var o = PortOwner.ParseOwner("{\"Pid\":1234,\"Name\":\"powershell.exe\",\"CommandLine\":\"powershell -File PrinterTool.ps1\"}");
        Assert.Equal(1234, o!.Pid);
        Assert.Equal("powershell.exe", o.Name);
        Assert.False(o.IsSelf);
        Assert.Null(PortOwner.ParseOwner("NONE"));
        Assert.Null(PortOwner.ParseOwner(""));
        Assert.Null(PortOwner.ParseOwner("garbage"));
        Assert.True(PortOwner.ParseOwner("{\"Pid\":1,\"Name\":\"PrinterTool.exe\"}")!.IsSelf);
    }

    [Fact]
    public void ConflictMessage_NamesProcessAndSuggestsPort()
    {
        string m = PortOwner.BuildConflictMessage("HP", 9100, new PortOwnerInfo(77, "powershell.exe", "cmd line"), 9101);
        Assert.Contains("powershell.exe", m);
        Assert.Contains("77", m);
        Assert.Contains("9101", m);
        Assert.Contains("9100", m);
        Assert.Contains("không xác định", PortOwner.BuildConflictMessage("HP", 9100, null, 9101));
    }

    [Fact]
    public void SuggestFreePort_SkipsBusyPorts() =>
        Assert.Equal(9102, PortOwner.SuggestFreePort(new[] { 9100 }, p => p >= 9102));

    [Fact]
    public void IsPortFree_DetectsListener()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, 0);
        l.Start();
        int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        try { Assert.False(PortOwner.IsPortFree(port)); }
        finally { l.Stop(); }
    }
}

public class ClientServerCheckTests
{
    private static readonly RemotePrinter P = new("HP", "D", 9100, false);

    [Fact] public void Listed_Ok() => Assert.True(ClientServerCheck.Evaluate("1.2.3.4", 9100, new[] { P }).Ok);

    [Fact]
    public void PortOpen_ButNotListed_Warns()
    {
        var r = ClientServerCheck.Evaluate("1.2.3.4", 9105, new[] { P });
        Assert.False(r.Ok);
        Assert.Contains("chương trình khác", r.Message);
    }

    [Fact]
    public void InfoPortSilent_NotPrinterToolServer()
    {
        var r = ClientServerCheck.Evaluate("1.2.3.4", 9100, null);
        Assert.False(r.Ok);
        Assert.Contains("không phải máy chủ PrinterTool", r.Message);
    }
}

public class BindRetryTests
{
    public BindRetryTests() => TestSupport.Init();

    [Fact]
    public async Task OccupiedPort_ServerKeepsRunning_AndBindsWhenPortFrees()
    {
        var occupier = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        occupier.Start();
        int port = ((System.Net.IPEndPoint)occupier.LocalEndpoint).Port;

        var sink = new MemoryPrintJobSink();
        var entry = new ServerEntry { PrinterName = "P", Port = port, Enabled = true };
        await using var srv = new RawPrintServer(new[] { entry }, _ => sink, new RawPrintServerOptions
        {
            BindAddress = System.Net.IPAddress.Loopback,
            BindRetryInterval = TimeSpan.FromMilliseconds(200),
        });
        srv.Start();                       // không ném dù cổng bị chiếm
        Assert.Single(srv.Failed);
        Assert.Empty(srv.ListeningEntries);

        await Task.Delay(500);             // vẫn bị chiếm: vẫn thất bại, không crash
        Assert.Single(srv.Failed);

        occupier.Stop();                   // giải phóng cổng → lần thử lại kế tiếp phải mở được
        Assert.True(await TestSupport.WaitUntilAsync(() => srv.ListeningEntries.Count == 1, 5000));
        Assert.Empty(srv.Failed);

        using (var c = await TestSupport.ConnectAsync(port)) await c.GetStream().WriteAsync(new byte[] { 5, 6, 7 });
        Assert.True(await TestSupport.WaitUntilAsync(() => sink.Jobs.Count == 1 && sink.Jobs[0].Ended));
        Assert.Equal(new byte[] { 5, 6, 7 }, sink.Jobs[0].Data);
    }

    [Fact]
    public async Task OnlyFailedPortsAreRetried_OthersKeepServing()
    {
        var occupier = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        occupier.Start();
        int busy = ((System.Net.IPEndPoint)occupier.LocalEndpoint).Port;
        var sink = new MemoryPrintJobSink();
        var good = new ServerEntry { PrinterName = "G", Port = 0, Enabled = true };
        var bad = new ServerEntry { PrinterName = "B", Port = busy, Enabled = true };
        await using var srv = new RawPrintServer(new[] { good, bad }, _ => sink, new RawPrintServerOptions
        {
            BindAddress = System.Net.IPAddress.Loopback, BindRetryInterval = TimeSpan.FromMilliseconds(200),
        });
        srv.Start();
        try
        {
            Assert.Single(srv.ListeningEntries);
            int p = srv.GetBoundPort(good);
            using var c = await TestSupport.ConnectAsync(p);
            await c.GetStream().WriteAsync(new byte[] { 1 });
            Assert.True(await TestSupport.WaitUntilAsync(() => sink.Jobs.Count == 1));
        }
        finally { occupier.Stop(); }
    }
}
