using System.Net.Sockets;
using PrinterTool.Core.Printing;
using PrinterTool.Core.Server;

namespace PrinterTool.Tests;

public class RawPrintServerTests
{
    public RawPrintServerTests() => TestSupport.Init();

    private static (RawPrintServer Server, MemoryPrintJobSink Sink, ServerEntry Entry, int Port) Start(
        TimeSpan? idle = null, TimeSpan? writeDelay = null)
    {
        var sink = new MemoryPrintJobSink();
        if (writeDelay is not null) sink.WriteDelay = writeDelay.Value;
        var entry = new ServerEntry { PrinterName = "Test Printer", Port = 0, Enabled = true };
        var opt = new RawPrintServerOptions { IdleTimeout = idle ?? TimeSpan.FromSeconds(120), BindAddress = System.Net.IPAddress.Loopback };
        var srv = new RawPrintServer(new[] { entry }, _ => sink, opt);
        srv.Start();
        return (srv, sink, entry, srv.GetBoundPort(entry));
    }

    [Fact]
    public async Task OneMegabyte_MultiChunk_IsByteExact()
    {
        var (srv, sink, _, port) = Start();
        await using var _s = srv;
        var data = new byte[1024 * 1024];
        new Random(42).NextBytes(data);

        using (var c = await TestSupport.ConnectAsync(port))
        {
            var ns = c.GetStream();
            int pos = 0;
            int[] chunks = { 1, 4095, 65536, 70000, 12345, 100_000 };
            int i = 0;
            while (pos < data.Length)
            {
                int n = Math.Min(chunks[i++ % chunks.Length], data.Length - pos);
                await ns.WriteAsync(data.AsMemory(pos, n));
                pos += n;
            }
        } // đóng kết nối = hết job

        Assert.True(await TestSupport.WaitUntilAsync(() => sink.Jobs.Count == 1 && sink.Jobs[0].Ended));
        Assert.Equal(data, sink.Jobs[0].Data);
        Assert.StartsWith("Mạng - 127.0.0.1 - ", sink.Jobs[0].DocumentName);
    }

    [Fact]
    public async Task ZeroByteConnection_CreatesNoJob()
    {
        var (srv, sink, _, port) = Start();
        await using var _s = srv;
        using (await TestSupport.ConnectAsync(port)) { }
        await Task.Delay(300);
        Assert.Empty(sink.Jobs);

        // Máy chủ vẫn nhận job thật sau đó.
        using (var c = await TestSupport.ConnectAsync(port)) await c.GetStream().WriteAsync(new byte[] { 1, 2, 3 });
        Assert.True(await TestSupport.WaitUntilAsync(() => sink.Jobs.Count == 1 && sink.Jobs[0].Ended));
        Assert.Equal(new byte[] { 1, 2, 3 }, sink.Jobs[0].Data);
    }

    [Fact]
    public async Task TwoConcurrentClients_GetSeparateJobs_WithOwnData()
    {
        var (srv, sink, _, port) = Start(writeDelay: TimeSpan.FromMilliseconds(5));
        await using var _s = srv;
        var a = new byte[200_000]; var b = new byte[150_000];
        new Random(1).NextBytes(a); new Random(2).NextBytes(b);

        using var ca = await TestSupport.ConnectAsync(port);
        using var cb = await TestSupport.ConnectAsync(port);
        var ta = Task.Run(async () => { for (int p = 0; p < a.Length; p += 20_000) await ca.GetStream().WriteAsync(a.AsMemory(p, 20_000)); });
        var tb = Task.Run(async () => { for (int p = 0; p < b.Length; p += 15_000) await cb.GetStream().WriteAsync(b.AsMemory(p, 15_000)); });
        await Task.WhenAll(ta, tb);
        ca.Close(); cb.Close();

        Assert.True(await TestSupport.WaitUntilAsync(() => sink.Jobs.Count == 2 && sink.Jobs.All(j => j.Ended)));
        var datas = sink.Jobs.Select(j => j.Data).ToList();
        Assert.Contains(datas, d => d.SequenceEqual(a));
        Assert.Contains(datas, d => d.SequenceEqual(b));
    }

    [Fact]
    public async Task IdleTimeout_EndsJob_WhileClientStaysConnected()
    {
        var (srv, sink, _, port) = Start(idle: TimeSpan.FromMilliseconds(400));
        await using var _s = srv;
        using var c = await TestSupport.ConnectAsync(port);
        await c.GetStream().WriteAsync("abc"u8.ToArray());

        Assert.True(await TestSupport.WaitUntilAsync(() => sink.Jobs.Count == 1 && sink.Jobs[0].Ended, 5000));
        Assert.Equal("abc"u8.ToArray(), sink.Jobs[0].Data);
    }

    [Fact]
    public async Task Idle_IsResetByIncomingData()
    {
        var (srv, sink, _, port) = Start(idle: TimeSpan.FromMilliseconds(600));
        await using var _s = srv;
        using var c = await TestSupport.ConnectAsync(port);
        for (int i = 0; i < 4; i++) { await c.GetStream().WriteAsync(new byte[] { (byte)i }); await Task.Delay(250); }
        Assert.Single(sink.Jobs);
        Assert.False(sink.Jobs[0].Ended); // tổng 1 s > idle 0,6 s nhưng không có khoảng lặng đủ dài
        c.Close();
        Assert.True(await TestSupport.WaitUntilAsync(() => sink.Jobs[0].Ended));
        Assert.Equal(new byte[] { 0, 1, 2, 3 }, sink.Jobs[0].Data);
    }

    [Fact]
    public async Task ResetAfterData_IsNormalEnd_JobCompletedNotAborted()
    {
        var (srv, sink, _, port) = Start();
        await using var _s = srv;
        var data = new byte[200_000];
        new Random(5).NextBytes(data);

        var c = await TestSupport.ConnectAsync(port);
        await c.GetStream().WriteAsync(data);
        await c.GetStream().FlushAsync();
        // Chờ server nhận hết rồi mới RST, để thử đúng tình huống "đóng kiểu reset sau job".
        Assert.True(await TestSupport.WaitUntilAsync(() => sink.Jobs.Count == 1 && sink.Jobs[0].Data.Length == data.Length));
        c.Client.LingerState = new LingerOption(true, 0);
        c.Close(); // RST

        Assert.True(await TestSupport.WaitUntilAsync(() => sink.Jobs[0].Ended));
        Assert.Equal(data, sink.Jobs[0].Data);
    }

    [Fact]
    public async Task ResetBeforeAnyData_CreatesNoJob()
    {
        var (srv, sink, _, port) = Start();
        await using var _s = srv;
        var c = await TestSupport.ConnectAsync(port);
        c.Client.LingerState = new LingerOption(true, 0);
        c.Close();
        await Task.Delay(300);
        Assert.Empty(sink.Jobs);
    }

    [Fact]
    public void IsConnectionReset_DetectsDirectAndWrapped()
    {
        var se = new SocketException((int)SocketError.ConnectionReset);
        Assert.True(RawPrintServer.IsConnectionReset(se));
        Assert.True(RawPrintServer.IsConnectionReset(new IOException("x", se)));
        Assert.False(RawPrintServer.IsConnectionReset(new IOException("disk")));
        Assert.False(RawPrintServer.IsConnectionReset(new SocketException((int)SocketError.TimedOut)));
    }

    [Fact]
    public async Task Stop_EndsOpenJobs()
    {
        var (srv, sink, _, port) = Start();
        using var c = await TestSupport.ConnectAsync(port);
        await c.GetStream().WriteAsync(new byte[] { 9, 9 });
        Assert.True(await TestSupport.WaitUntilAsync(() => sink.Jobs.Count == 1 && sink.Jobs[0].Data.Length == 2));
        await srv.StopAsync();
        Assert.True(sink.Jobs[0].Ended);
        await srv.DisposeAsync();
    }

    [Fact]
    public async Task PortInUse_IsReportedAsFailed_NotThrown()
    {
        var (srv, _, entry, port) = Start();
        await using var _s = srv;
        var sink2 = new MemoryPrintJobSink();
        var clash = new ServerEntry { PrinterName = "B", Port = port, Enabled = true };
        await using var srv2 = new RawPrintServer(new[] { clash }, _ => sink2,
            new RawPrintServerOptions { BindAddress = System.Net.IPAddress.Loopback });
        srv2.Start();
        Assert.Single(srv2.Failed);
        Assert.Empty(srv2.ListeningEntries);
    }

    [Fact]
    public async Task DisabledEntries_AreNotListened()
    {
        var sink = new MemoryPrintJobSink();
        await using var srv = new RawPrintServer(new[] { new ServerEntry { PrinterName = "X", Port = 0, Enabled = false } }, _ => sink);
        srv.Start();
        Assert.Empty(srv.ListeningEntries);
        Assert.Empty(srv.Failed);
    }

    [Fact]
    public async Task FilePrintJobSink_WritesBytes()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ptool-" + Guid.NewGuid().ToString("N"));
        try
        {
            var sink = new FilePrintJobSink(dir);
            using (var job = sink.StartJob("doc"))
            {
                await job.WriteAsync(new byte[] { 1, 2, 3 }, default);
                job.End();
            }
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Directory.GetFiles(dir)[0]));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
