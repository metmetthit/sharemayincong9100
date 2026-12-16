using System.Buffers;
using System.Net;
using System.Net.Sockets;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Printing;

namespace PrinterTool.Core.Server;

public sealed class RawPrintServerOptions
{
    /// <summary>Idle quá lâu (không nhận byte nào) thì kết thúc job. SPEC: 120 s.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(120);
    public int BufferSize { get; set; } = 64 * 1024;
    public IPAddress BindAddress { get; set; } = IPAddress.Any;
    /// <summary>Cổng bind lỗi (đang bị chiếm) được thử lại định kỳ; không bao giờ làm server thoát. TimeSpan.Zero = tắt.</summary>
    public TimeSpan BindRetryInterval { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Mỗi máy in một TcpListener. Mỗi kết nối: đọc chunk, chỉ StartDoc khi có byte đầu tiên, WritePrinter lặp tới hết,
/// kết thúc khi client đóng / idle, EndDoc luôn được gọi trong finally. Nhiều client cùng lúc (spooler tự xếp hàng).
/// </summary>
public sealed class RawPrintServer : IAsyncDisposable
{
    private sealed class Listener
    {
        public ServerEntry Entry = null!;
        public IPrintJobSink Sink = null!;
        public TcpListener Tcp = null!;
        public Task AcceptLoop = Task.CompletedTask;
    }

    private readonly RawPrintServerOptions _options;
    private readonly Func<string, IPrintJobSink> _sinkFactory;
    private readonly IReadOnlyList<ServerEntry> _entries;
    private readonly List<Listener> _listeners = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly object _connGate = new();
    private readonly HashSet<Task> _connections = new();
    private bool _started;

    private readonly object _gate = new();
    private readonly List<(ServerEntry Entry, string Error)> _failed = new();
    private Task _retryLoop = Task.CompletedTask;

    /// <summary>Các mục chưa mở được cổng (đã log) — máy in + lý do. Tự rút gọn khi thử lại thành công.</summary>
    public IReadOnlyList<(ServerEntry Entry, string Error)> Failed { get { lock (_gate) return _failed.ToList(); } }

    /// <param name="sinkFactory">Tạo sink cho từng máy in (thật: winspool; test: bộ nhớ/file).</param>
    public RawPrintServer(IEnumerable<ServerEntry> entries, Func<string, IPrintJobSink> sinkFactory, RawPrintServerOptions? options = null)
    {
        _entries = entries.Where(e => e.Enabled).ToList();
        _sinkFactory = sinkFactory;
        _options = options ?? new RawPrintServerOptions();
    }

    /// <summary>Cổng thực tế đang nghe của mục (hữu ích khi port = 0 trong test).</summary>
    public int GetBoundPort(ServerEntry entry)
    {
        lock (_gate) return ((IPEndPoint)_listeners.First(l => ReferenceEquals(l.Entry, entry)).Tcp.LocalEndpoint).Port;
    }

    public IReadOnlyList<ServerEntry> ListeningEntries { get { lock (_gate) return _listeners.Select(l => l.Entry).ToList(); } }

    public void Start()
    {
        if (_started) throw new InvalidOperationException("RawPrintServer đã chạy.");
        _started = true;
        foreach (var e in _entries) TryBind(e, firstAttempt: true);
        if (_options.BindRetryInterval > TimeSpan.Zero)
            _retryLoop = Task.Run(RetryLoopAsync);
    }

    /// <summary>Thử mở cổng cho một mục. Thành công → bắt đầu nhận kết nối; thất bại → ghi vào Failed.</summary>
    private bool TryBind(ServerEntry e, bool firstAttempt)
    {
        var l = new Listener { Entry = e, Sink = _sinkFactory(e.PrinterName) };
        try
        {
            l.Tcp = new TcpListener(_options.BindAddress, e.Port);
            l.Tcp.Start();
        }
        catch (SocketException ex)
        {
            string err = $"Không mở được cổng {e.Port} cho '{e.PrinterName}': {ex.Message} (cổng đang bị chương trình khác dùng?)";
            if (firstAttempt) Logger.Instance.Error(err);
            lock (_gate)
            {
                _failed.RemoveAll(f => ReferenceEquals(f.Entry, e));
                _failed.Add((e, err));
            }
            return false;
        }
        lock (_gate)
        {
            _failed.RemoveAll(f => ReferenceEquals(f.Entry, e));
            _listeners.Add(l);
        }
        Logger.Instance.Info($"Đang phát '{e.PrinterName}' trên TCP {((IPEndPoint)l.Tcp.LocalEndpoint).Port}" + (firstAttempt ? "." : " (cổng đã được giải phóng, mở lại thành công)."));
        l.AcceptLoop = Task.Run(() => AcceptLoopAsync(l));
        return true;
    }

    private async Task RetryLoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(_options.BindRetryInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            List<ServerEntry> pending;
            lock (_gate) pending = _failed.Select(f => f.Entry).ToList();
            foreach (var e in pending)
            {
                if (ct.IsCancellationRequested) break;
                TryBind(e, firstAttempt: false);
            }
        }
    }

    private async Task AcceptLoopAsync(Listener l)
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await l.Tcp.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                Logger.Instance.Warn($"Accept lỗi trên cổng của '{l.Entry.PrinterName}': {ex.Message}");
                try { await Task.Delay(200, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }

            Task? t = null;
            t = Task.Run(async () =>
            {
                try { await HandleClientAsync(l, client, ct).ConfigureAwait(false); }
                finally { lock (_connGate) _connections.Remove(t!); }
            });
            lock (_connGate) { if (!t.IsCompleted) _connections.Add(t); }
        }
    }

    private async Task HandleClientAsync(Listener l, TcpClient client, CancellationToken serverCt)
    {
        string remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
        string printer = l.Entry.PrinterName;
        IPrintJob? job = null;
        bool resetEnd = false;
        byte[] buf = ArrayPool<byte>.Shared.Rent(_options.BufferSize);
        using var _ = client;
        try
        {
            client.NoDelay = true;
            using var stream = client.GetStream();
            using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
            while (true)
            {
                idleCts.CancelAfter(_options.IdleTimeout); // đặt lại đồng hồ idle trước mỗi lần đọc
                int n;
                try { n = await stream.ReadAsync(buf.AsMemory(0, _options.BufferSize), idleCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!serverCt.IsCancellationRequested)
                {
                    Logger.Instance.Warn($"[{printer}] {remote}: idle quá {_options.IdleTimeout.TotalSeconds:0.#}s — kết thúc job.");
                    break;
                }
                if (n == 0) break; // client đóng kết nối

                if (job is null)
                {
                    string doc = $"Mạng - {remote} - {DateTime.Now:HH:mm:ss}";
                    job = l.Sink.StartJob(doc);
                    Logger.Instance.Info($"[{printer}] {remote}: bắt đầu job '{doc}'.");
                }
                await job.WriteAsync(buf.AsMemory(0, n), serverCt).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (serverCt.IsCancellationRequested)
        {
            Logger.Instance.Info($"[{printer}] {remote}: máy chủ đang dừng.");
        }
        catch (Exception ex) when (IsConnectionReset(ex))
        {
            // F10: một số driver (vd HP P1006) đóng cổng TCP bằng RST sau mỗi job — job đã nhận đủ, coi là kết thúc bình thường.
            resetEnd = true;
            if (job is null) Logger.Instance.Info($"[{printer}] {remote}: kết nối bị reset trước khi có dữ liệu — đóng im lặng.");
        }
        catch (Exception ex)
        {
            Logger.Instance.Error($"[{printer}] {remote}: lỗi giữa chừng", ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
            if (job is not null)
            {
                long bytes = job.BytesWritten;
                try
                {
                    job.End();
                    Logger.Instance.Info(resetEnd
                        ? $"[{printer}] {remote}: kết thúc job (máy trạm đóng kết nối kiểu reset — bình thường với một số driver), {bytes} byte."
                        : $"[{printer}] {remote}: kết thúc job, {bytes} byte.");
                }
                catch (Exception ex) { Logger.Instance.Error($"[{printer}] {remote}: EndDoc lỗi", ex); }
                finally { job.Dispose(); }
            }
            else if (!resetEnd)
            {
                Logger.Instance.Info($"[{printer}] {remote}: kết nối không có dữ liệu — không tạo job.");
            }
        }
    }

    /// <summary>SocketException ConnectionReset (10054), trực tiếp hoặc bọc trong IOException.</summary>
    public static bool IsConnectionReset(Exception ex) =>
        ex is SocketException { SocketErrorCode: SocketError.ConnectionReset } ||
        (ex is IOException && ex.InnerException is not null && IsConnectionReset(ex.InnerException));

    public async Task StopAsync()
    {
        if (!_started) return;
        _cts.Cancel();
        await _retryLoop.ConfigureAwait(false);
        Listener[] ls;
        lock (_gate) ls = _listeners.ToArray();
        foreach (var l in ls) { try { l.Tcp.Stop(); } catch (SocketException) { } }
        await Task.WhenAll(ls.Select(l => l.AcceptLoop)).ConfigureAwait(false);
        Task[] conns;
        lock (_connGate) conns = _connections.ToArray();
        await Task.WhenAll(conns).ConfigureAwait(false);
        lock (_gate) _listeners.Clear();
        _started = false;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
