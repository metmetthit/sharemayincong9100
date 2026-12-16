using PrinterTool.Core.Setup;

namespace PrinterTool.Tests;

public class UninstallerTests
{
    private sealed class FakeExec : IUninstallExecutor
    {
        public List<string> Calls = new();
        public HashSet<string> Fail = new();
        private Task<ExecResult> R(string c) { Calls.Add(c); return Task.FromResult(new ExecResult(!Fail.Contains(c), "x")); }
        public Task<ExecResult> RestorePowerAsync(CancellationToken ct) => R("power");
        public Task<ExecResult> RemovePrinterAsync(string n, CancellationToken ct) => R("printer:" + n);
        public Task<ExecResult> RemovePortAsync(string p, CancellationToken ct) => R("port:" + p);
        public Task<ExecResult> UninstallServiceAsync(CancellationToken ct) => R("service");
        public Task<ExecResult> RemoveFirewallRuleAsync(string r, CancellationToken ct) => R("fw:" + r);
        public Task<ExecResult> RemoveQueueAsync(string q, CancellationToken ct) => R("queue:" + q);
        public Task<ExecResult> RemoveInstallDirAsync(string d, CancellationToken ct) => R("installdir");
        public Task<ExecResult> RemoveWebPrintAsync(CancellationToken ct) => R("webprint");
        public Task<ExecResult> RemoveAirPrintAsync(CancellationToken ct) => R("airprint");
        public Task<ExecResult> RemoveDataDirAsync(string d, CancellationToken ct) => R("data");
    }

    private static UninstallDetection Det(bool svc = true, bool client = true, bool power = true, bool data = true)
    {
        var a = new PrinterRow("Brother (máy chủ PC)", "IP_192.168.1.94_9101", "Tạo bởi PrinterTool");
        var b = new PrinterRow("HP gốc", "USB001", "");
        var shared = new PrinterRow("Khác", "IP_192.168.1.94_9100", "");
        return new UninstallDetection(svc, svc ? new[] { "PrinterTool App", "PrinterTool RAW 9100" } : Array.Empty<string>(),
            svc ? new[] { "PrinterTool RAW - HP gốc" } : Array.Empty<string>(), @"C:\Program Files\PrinterTool", svc,
            client ? new[] { a } : Array.Empty<PrinterRow>(), new[] { a, b, shared },
            power ? new[] { "sleep" } : Array.Empty<string>(), @"C:\ProgramData\PrinterTool", data);
    }

    private static UninstallDetection DetWeb(bool svc, bool web) =>
        new(svc, Array.Empty<string>(), Array.Empty<string>(), @"C:\Program Files\PrinterTool", svc,
            Array.Empty<PrinterRow>(), Array.Empty<PrinterRow>(), Array.Empty<string>(), @"C:\ProgramData\PrinterTool", true, web);

    private static UninstallDetection DetAir(bool svc, bool air) =>
        new(svc, Array.Empty<string>(), Array.Empty<string>(), @"C:\Program Files\PrinterTool", svc,
            Array.Empty<PrinterRow>(), Array.Empty<PrinterRow>(), Array.Empty<string>(), @"C:\ProgramData\PrinterTool", true, false, air);

    [Fact]
    public async Task AirPrint_StepRunsInServerGroup_BeforeInstallDir_AndIsDescribed()
    {
        var ex = new FakeExec();
        var res = await Uninstaller.RunAsync(new(true, false, false, false), DetAir(svc: true, air: true), ex);
        Assert.Contains("airprint", ex.Calls);
        Assert.Contains(res, r => r.Id == "server.airprint" && r.Ok);
        Assert.True(ex.Calls.IndexOf("airprint") < ex.Calls.IndexOf("installdir"));
        Assert.Contains(Uninstaller.DescribePlan(new(true, false, false, false), DetAir(true, true)), l => l.Contains("AirPrint") && l.Contains("631") && l.Contains("5353"));
    }

    [Fact]
    public async Task AirPrint_NotCalledWhenNoAirPrintFiles_AndNotInClientOnlyRun()
    {
        var ex = new FakeExec();
        await Uninstaller.RunAsync(new(true, false, false, false), DetAir(svc: true, air: false), ex);
        Assert.DoesNotContain("airprint", ex.Calls);
        var ex2 = new FakeExec();
        await Uninstaller.RunAsync(new(false, true, false, false), DetAir(svc: true, air: true), ex2);
        Assert.DoesNotContain("airprint", ex2.Calls);
    }

    [Fact]
    public async Task AirPrint_FailureIsReportedButDoesNotStopLaterSteps()
    {
        var ex = new FakeExec();
        ex.Fail.Add("airprint");
        var res = await Uninstaller.RunAsync(new(true, false, false, false), DetAir(svc: true, air: true), ex);
        Assert.Contains(res, r => r.Id == "server.airprint" && !r.Ok);
        Assert.Contains("installdir", ex.Calls);
    }

    [Fact]
    public void AirPrintFilesAlone_CountAsServerToUninstall()
    {
        Assert.True(DetAir(svc: false, air: true).HasServer);
        Assert.False(DetAir(svc: false, air: false).HasServer);
    }

    [Fact]
    public async Task WebPrint_StepRunsInServerGroup_AfterFirewall_BeforeInstallDir()
    {
        var ex = new FakeExec();
        var res = await Uninstaller.RunAsync(new(true, false, false, false), DetWeb(svc: true, web: true), ex);
        Assert.Contains("webprint", ex.Calls);
        Assert.Contains(res, r => r.Id == "server.webprint" && r.Ok);
        Assert.True(ex.Calls.IndexOf("webprint") < ex.Calls.IndexOf("installdir"));
        Assert.Contains(Uninstaller.DescribePlan(new(true, false, false, false), DetWeb(true, true)), l => l.Contains("webprint.json"));
    }

    [Fact]
    public async Task WebPrint_NotCalledWhenNoWebPrintFiles()
    {
        var ex = new FakeExec();
        await Uninstaller.RunAsync(new(true, false, false, false), DetWeb(svc: true, web: false), ex);
        Assert.DoesNotContain("webprint", ex.Calls);
    }

    [Fact]
    public void WebPrintFilesAlone_CountAsServerToUninstall()
    {
        Assert.True(DetWeb(svc: false, web: true).HasServer);
        Assert.False(DetWeb(svc: false, web: false).HasServer);
    }

    [Fact]
    public void Defaults_ServerOnlyWhenFound()
    {
        Assert.Equal(new UninstallOptions(true, false, false, false), Uninstaller.DefaultOptions(Det()));
        Assert.Equal(new UninstallOptions(false, false, false, false), Uninstaller.DefaultOptions(Det(svc: false)));
    }

    [Fact]
    public void Effective_DropsUnavailable()
    {
        var o = Uninstaller.Effective(new(true, true, true, true), Det(svc: false, client: false, power: false, data: true));
        Assert.Equal(new UninstallOptions(false, false, false, true), o);
    }

    [Fact]
    public async Task Order_Power_Client_Server_Data()
    {
        var ex = new FakeExec();
        var res = await Uninstaller.RunAsync(new(true, true, true, true), Det(), ex);
        string[] ids = res.Select(r => r.Id.Split('.')[0]).Distinct().ToArray();
        Assert.Equal(new[] { "power", "client", "server", "data" }, ids);
        Assert.Equal("data", ex.Calls[^1]);
    }

    [Fact]
    public async Task EachStepIndependent_FailureDoesNotStopOthers()
    {
        var ex = new FakeExec { Fail = { "service", "power" } };
        var res = await Uninstaller.RunAsync(new(true, true, true, true), Det(), ex);
        Assert.Contains("data", ex.Calls);
        Assert.Contains("installdir", ex.Calls);
        Assert.Contains(res, r => !r.Ok && r.Id == "server.service");
    }

    [Fact]
    public async Task Run_NeverTouchesOriginalPrinters()
    {
        var ex = new FakeExec();
        await Uninstaller.RunAsync(new(true, true, false, false), Det(), ex);
        Assert.DoesNotContain("printer:HP gốc", ex.Calls);
        Assert.Contains("queue:PrinterTool RAW - HP gốc", ex.Calls);
    }

    [Fact]
    public void PortsToRemove_OnlyIfUnused()
    {
        var all = new[]
        {
            new PrinterRow("A", "IP_1.1.1.1_9100", ""), new PrinterRow("B", "IP_1.1.1.1_9100", ""),
            new PrinterRow("C", "IP_1.1.1.1_9101", ""), new PrinterRow("D", "USB001", ""),
        };
        // gỡ A: cổng 9100 còn B dùng → giữ; gỡ C: cổng 9101 không ai dùng → xoá
        var ports = ClientDetection.PortsToRemove(new[] { all[0], all[2] }, all);
        Assert.Equal(new[] { "IP_1.1.1.1_9101" }, ports);
        // gỡ cả A và B → cổng 9100 được xoá
        Assert.Contains("IP_1.1.1.1_9100", ClientDetection.PortsToRemove(new[] { all[0], all[1] }, all));
    }

    [Fact]
    public void ClientDetection_Union_RegistryCommentPattern_ExcludesPassthrough()
    {
        var all = new[]
        {
            new PrinterRow("InReg", "LPT1", ""), new PrinterRow("Commented", "LPT2", "ghi chú Tạo bởi PrinterTool"),
            new PrinterRow("Pattern", "IP_10.0.0.5_9100", ""), new PrinterRow("Plain", "USB001", ""),
            new PrinterRow("PrinterTool RAW - X", "IP_10.0.0.5_9100", ""),
        };
        var reg = new[] { new ClientPrinterEntry("inreg", "LPT1", "1.1.1.1", 9100, DateTime.Now) };
        var names = ClientDetection.Select(all, reg).Select(p => p.Name).ToList();
        Assert.Equal(new[] { "InReg", "Commented", "Pattern" }, names);
    }

    [Fact]
    public void Registry_RecordAndLoad()
    {
        string p = Path.Combine(Path.GetTempPath(), "ptcl_" + Guid.NewGuid().ToString("N"), "client.json");
        Assert.Empty(ClientRegistry.Load(p));
        ClientRegistry.Record(new("A", "IP_1_1", "1.1.1.1", 9100, DateTime.Now), p);
        ClientRegistry.Record(new("a", "IP_1_2", "1.1.1.1", 9101, DateTime.Now), p);
        var l = ClientRegistry.Load(p);
        Assert.Single(l);
        Assert.Equal("IP_1_2", l[0].PortName);
    }

    [Fact]
    public async Task DryRun_DoesNotExecute()
    {
        var ex = new FakeExec();
        var r = await Uninstaller.ExecuteAsync(new(true, true, true, true), Det(), ex, yes: false);
        Assert.Null(r);
        Assert.Empty(ex.Calls);
        var r2 = await Uninstaller.ExecuteAsync(new(true, false, false, false), Det(), ex, yes: true);
        Assert.NotNull(r2);
        Assert.NotEmpty(ex.Calls);
    }

    [Fact]
    public void Plan_ListsExactItems()
    {
        var plan = Uninstaller.DescribePlan(new(true, true, true, true), Det());
        Assert.Contains(plan, l => l.Contains("PrinterTool RAW - HP gốc"));
        Assert.Contains(plan, l => l.Contains("Brother (máy chủ PC)"));
        Assert.Contains(plan, l => l.Contains("IP_192.168.1.94_9101"));
        Assert.DoesNotContain(plan, l => l.Contains("IP_192.168.1.94_9100") && l.StartsWith("Xoá cổng"));
        Assert.Empty(Uninstaller.DescribePlan(new(true, true, true, true), Det(false, false, false, false)));
    }

    [Fact]
    public void DelayedDeleteArgs_Format() =>
        Assert.Equal("/c ping 127.0.0.1 -n 4 >nul & rmdir /s /q \"C:\\x\"", SystemUninstallExecutor.BuildDelayedDeleteArgs("C:\\x"));
}
