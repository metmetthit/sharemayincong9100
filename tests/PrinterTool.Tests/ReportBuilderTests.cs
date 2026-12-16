using System.IO.Compression;
using PrinterTool.Core.Diagnostics;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Network;

namespace PrinterTool.Tests;

public class ReportBuilderTests
{
    private static ReportCollector Ok(string name, string text) =>
        new(name, _ => Task.FromResult<IReadOnlyList<ReportEntry>>(new[] { new ReportEntry(name, text) }));

    private static string TempDir()
    {
        string d = Path.Combine(Path.GetTempPath(), "ptreport_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public void FileName_Format_AndSanitized()
    {
        Assert.Equal("PrinterTool_BaoCao_PC-01_20261215_0930.zip", ReportBuilder.BuildFileName("PC-01", new DateTime(2026, 12, 15, 9, 30, 0)));
        Assert.Equal("PrinterTool_BaoCao_a_b_20261215_0930.zip", ReportBuilder.BuildFileName("a b", new DateTime(2026, 12, 15, 9, 30, 0)));
        Assert.StartsWith("PrinterTool_BaoCao_PC_", ReportBuilder.BuildFileName("", DateTime.Now));
    }

    [Fact]
    public void OutputDirectory_FallsBackWhenDesktopMissing()
    {
        string root = TempDir();
        string dir = ReportBuilder.ResolveOutputDirectory(Path.Combine(root, "nodesktop"), root);
        Assert.Equal(Path.Combine(root, "reports"), dir);
        Assert.Equal(root, ReportBuilder.ResolveOutputDirectory(root, "x"));
    }

    [Fact]
    public async Task ThrowingCollector_ProducesErrorFile_OthersStillWritten()
    {
        var bad = new ReportCollector("bad.json", _ => throw new InvalidOperationException("boom"));
        var b = new ReportBuilder(new[] { Ok("a.txt", "AAA"), bad, Ok("logs/b.txt", "BBB") });
        string dir = TempDir();
        string zipPath = await b.BuildAsync(dir, default, new DateTime(2026, 12, 15, 9, 30, 0));
        Assert.True(File.Exists(zipPath));
        using var z = ZipFile.OpenRead(zipPath);
        var names = z.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("a.txt", names);
        Assert.Contains("logs/b.txt", names);
        Assert.Contains("bad.json.error.txt", names);
        using var r = new StreamReader(z.GetEntry("bad.json.error.txt")!.Open());
        Assert.Contains("boom", r.ReadToEnd());
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
    }

    [Fact]
    public async Task SlowCollector_TimesOut_AndIsIsolated()
    {
        var slow = new ReportCollector("slow.json", async ct => { await Task.Delay(Timeout.Infinite, ct); return Array.Empty<ReportEntry>(); });
        var b = new ReportBuilder(new[] { slow, Ok("ok.txt", "x") }) { CollectorTimeout = TimeSpan.FromMilliseconds(200) };
        string zipPath = await b.BuildAsync(TempDir());
        using var z = ZipFile.OpenRead(zipPath);
        Assert.NotNull(z.GetEntry("slow.json.error.txt"));
        Assert.NotNull(z.GetEntry("ok.txt"));
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var b = new ReportBuilder(new[] { Ok("a", "b") });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b.BuildAsync(TempDir(), cts.Token));
    }

    [Fact]
    public void Summary_ContainsKeyFacts_Vietnamese()
    {
        var data = new SummaryData(new DateTime(2026, 12, 15, 9, 30, 0), "v1.0.0-test.1 (build 20261215)", "PC-01", "Windows 10 Pro", true, "Đang chạy",
            new[] { new SharedPrinterLine("HP M15w", 9100, "Auto", "PASSTHROUGH: có pipelineconfig") },
            new[] { "TCP 0.0.0.0:9100 PID 4 PrinterTool" },
            new AdapterInfo("Ethernet", 1, "AA", "192.168.1.5", 24, "255.255.255.0", "192.168.1.1", new[] { "8.8.8.8" }, false),
            new[] { "09:00:00 [ERROR] hỏng" }, new[] { "ports.json" });
        string s = SummaryFormatter.Format(data);
        Assert.Contains("v1.0.0-test.1", s);
        Assert.Contains("PC-01", s);
        Assert.Contains("HP M15w", s);
        Assert.Contains("PASSTHROUGH", s);
        Assert.Contains("IP tĩnh", s);
        Assert.Contains("hỏng", s);
        Assert.Contains("ports.json", s);
        Assert.Contains("có", s);
    }

    [Fact]
    public void Summary_HandlesEmptyData()
    {
        var s = SummaryFormatter.Format(new SummaryData(DateTime.Now, "v1", "M", "W", false, "Chưa cài",
            Array.Empty<SharedPrinterLine>(), Array.Empty<string>(), null, Array.Empty<string>(), Array.Empty<string>()));
        Assert.Contains("KHÔNG", s);
        Assert.Contains("(không đọc được)", s);
    }

    [Fact]
    public void LastIssues_KeepsOnlyErrorWarn_AndLimits()
    {
        var lines = Enumerable.Range(0, 50).Select(i => $"00:00:{i:00} [WARN ] w{i}")
            .Concat(new[] { "00:01:00 [INFO ] x", "00:02:00 [ERROR] e" });
        var r = StandardCollectors.LastIssues(lines, 30);
        Assert.Equal(30, r.Count);
        Assert.Equal("00:02:00 [ERROR] e", r[^1]);
        Assert.DoesNotContain(r, l => l.Contains("[INFO ]"));
    }

    [Fact]
    public void AppInfo_ParsesVersion()
    {
        Assert.Equal("v1.0.0-test.1 (build 20261215)", AppInfo.DisplayVersion("1.0.0-test.1+20261215"));
        Assert.Equal("v1.2.3", AppInfo.DisplayVersion("1.2.3+abcdef0"));
        Assert.Equal("v0.0.0", AppInfo.DisplayVersion(null));
    }
}
