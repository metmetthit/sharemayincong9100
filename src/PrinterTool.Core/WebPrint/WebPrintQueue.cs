using System.Threading.Channels;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Server;

namespace PrinterTool.Core.WebPrint;

/// <summary>Tuỳ chọn in thêm (D31 AirPrint/IPP): mặc định (null) = hành vi D30.</summary>
public sealed class PrintJobOptions
{
    /// <summary>In đen trắng (print-color-mode=monochrome): đặt Color=false cho driver và chuyển ảnh sang xám.</summary>
    public bool Monochrome { get; init; }
    /// <summary>0 = một mặt; 1 = hai mặt cạnh dài (Duplex.Vertical); 2 = hai mặt cạnh ngắn (Duplex.Horizontal).</summary>
    public int Duplex { get; init; }
    /// <summary>Khổ giấy yêu cầu (1/100 mm); 0 = khổ mặc định của hàng đợi. Chỉ dùng nếu driver có khổ giấy này.</summary>
    public int MediaWidthHundredthsMm { get; init; }
    public int MediaHeightHundredthsMm { get; init; }
    /// <summary>Được gọi trước mỗi trang: true → dừng in (Cancel-Job).</summary>
    public Func<bool>? IsCancelled { get; init; }
}

/// <summary>Một lệnh in từ điện thoại: file đã nằm trong thư mục tạm (queue sẽ xoá sau khi xong).</summary>
public sealed record WebPrintJob(string TempPath, WebFileKind Kind, ServerEntry Printer, int Copies, string FileName, string ClientIp)
{
    /// <summary>D31: tuỳ chọn in của IPP (null với In qua QR).</summary>
    public PrintJobOptions? Options { get; init; }
    /// <summary>D31: đối tượng của bên gọi (công việc IPP) để bộ xử lý cập nhật trạng thái.</summary>
    public object? Tag { get; init; }
    /// <summary>Thời gian nhận file từ điện thoại (đo ở bên nhận; chỉ để ghi nhật ký tốc độ).</summary>
    public TimeSpan ReceiveTime { get; init; }
}

/// <summary>Kết quả: Ok → HTTP 200; ngược lại HttpStatus (400 lỗi do file, 500 lỗi in).</summary>
public sealed record WebPrintResult(bool Ok, int Pages, string Message, int HttpStatus = 200)
{
    /// <summary>Thời gian từng khâu (null với bộ xử lý giả trong test).</summary>
    public PrintTimings? Timings { get; init; }

    public static WebPrintResult Success(int pages, int copies) =>
        new(true, pages, $"Đã gửi máy in: {pages} trang" + (copies > 1 ? $" × {copies} bản" : ""));
    public static WebPrintResult BadFile(string message) => new(false, 0, message, 400);
    public static WebPrintResult PrintFailed(string message) => new(false, 0, message, 500);
}

/// <summary>Phần in thật (GDI/PDF) — tách ra interface để test server bằng bản giả.</summary>
public interface IWebPrintProcessor
{
    Task<WebPrintResult> PrintAsync(WebPrintJob job, CancellationToken ct);
}

/// <summary>Hàng đợi in tuần tự (1 worker nền): lệnh vào trước in trước, không bao giờ in song song.</summary>
public sealed class WebPrintQueue : IAsyncDisposable
{
    public const int Capacity = 20;

    private sealed record Item(WebPrintJob Job, TaskCompletionSource<WebPrintResult> Done, long EnqueuedAt);

    private readonly IWebPrintProcessor _processor;
    private readonly Channel<Item> _channel = Channel.CreateBounded<Item>(new BoundedChannelOptions(Capacity)
    { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _worker;
    private int _pending;

    public WebPrintQueue(IWebPrintProcessor processor)
    {
        _processor = processor;
        _worker = Task.Run(WorkerAsync);
    }

    /// <summary>Số lệnh đang chờ + đang in.</summary>
    public int Pending => Volatile.Read(ref _pending);

    /// <summary>Đưa vào hàng đợi; false nếu đầy (khi đó người gọi tự xoá file tạm).</summary>
    public bool TryEnqueue(WebPrintJob job, out Task<WebPrintResult> result)
    {
        var tcs = new TaskCompletionSource<WebPrintResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        result = tcs.Task;
        Interlocked.Increment(ref _pending);
        if (_cts.IsCancellationRequested || !_channel.Writer.TryWrite(new Item(job, tcs, PrintTimings.Now())))
        {
            Interlocked.Decrement(ref _pending);
            return false;
        }
        return true;
    }

    private async Task WorkerAsync()
    {
        var ct = _cts.Token;
        try
        {
            await foreach (var item in _channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                WebPrintResult res;
                var queueWait = PrintTimings.ToSpan(PrintTimings.Now() - item.EnqueuedAt);
                try { res = await _processor.PrintAsync(item.Job, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { res = WebPrintResult.PrintFailed("Máy chủ đang dừng, lệnh in bị huỷ."); }
                catch (Exception ex)
                {
                    Logger.Instance.Error($"In QR: lỗi không mong đợi khi in '{item.Job.FileName}'", ex);
                    res = WebPrintResult.PrintFailed("Lỗi khi in: " + ex.Message);
                }
                finally { TryDelete(item.Job.TempPath); Interlocked.Decrement(ref _pending); }
                if (res.Timings is { } tm) { tm.Receive = item.Job.ReceiveTime; tm.QueueWait = queueWait; }
                item.Done.TrySetResult(res);
            }
        }
        catch (OperationCanceledException) { }
        // Dừng: huỷ các lệnh còn chờ.
        while (_channel.Reader.TryRead(out var left))
        {
            TryDelete(left.Job.TempPath);
            Interlocked.Decrement(ref _pending);
            left.Done.TrySetResult(WebPrintResult.PrintFailed("Máy chủ đang dừng, lệnh in bị huỷ."));
        }
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Instance.Warn($"In QR: không xoá được file tạm '{path}': {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Writer.TryComplete();
        _cts.Cancel();
        // Lệnh đang in dở có thể lâu: chờ tối đa 15 s rồi bỏ mặc (service sắp dừng).
        try { await Task.WhenAny(_worker, Task.Delay(TimeSpan.FromSeconds(15))).ConfigureAwait(false); } catch (OperationCanceledException) { }
        if (_worker.IsCompleted) _cts.Dispose();
    }
}
