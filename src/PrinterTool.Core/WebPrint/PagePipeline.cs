using System.Runtime.ExceptionServices;

namespace PrinterTool.Core.WebPrint;

/// <summary>
/// Dựng trang trước một bước trên luồng nền trong lúc trang hiện tại đang được vẽ/spool:
/// <c>produce(k)</c> được gọi TUẦN TỰ k = 0, 1, 2… (an toàn cho nguồn đọc tuần tự như raster) trên MỘT luồng riêng,
/// nhưng không bao giờ dựng quá <c>lookahead</c> trang so với trang đang dùng → RAM bị chặn (tối đa lookahead + 1 bitmap sống).
/// Người dùng gọi <see cref="Take"/> theo thứ tự 0, 1, 2…; Dispose của <see cref="Lease"/> huỷ bitmap và mở chỗ cho trang sau.
/// Dispose pipeline: dừng sớm, huỷ MỌI trang đã dựng mà chưa ai lấy (không rò rỉ GDI).
/// </summary>
public sealed class PagePipeline<T> : IDisposable where T : class, IDisposable
{
    /// <summary>Trang đang cho mượn; Dispose = trả lại (huỷ T + cho phép dựng trang kế).</summary>
    public sealed class Lease : IDisposable
    {
        private readonly PagePipeline<T> _owner;
        private int _disposed;
        public T Value { get; }
        internal Lease(PagePipeline<T> owner, T value) { _owner = owner; Value = value; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Value.Dispose(); }
            finally { _owner.ReleaseSlot(); }
        }
    }

    private readonly int _count;
    private readonly Func<int, T> _produce;
    private readonly SemaphoreSlim _slots;           // số trang được phép tồn tại cùng lúc (đang dùng + dựng trước)
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _producer;
    private readonly Func<long>? _clock;
    private readonly Action<long>? _onWait;
    private readonly Action<long>? _onRender;

    // Hàng chờ kết quả theo chỉ số (chỉ producer ghi, consumer đọc): mỗi phần tử là TaskCompletionSource.
    private readonly TaskCompletionSource<T>[] _results;
    private int _next;                               // chỉ số trang kế tiếp consumer sẽ Take
    private int _disposedFlag;

    /// <param name="lookahead">Số trang dựng trước tối đa (≥ 0; 0 = không dựng trước, dựng khi Take).</param>
    /// <param name="onWait">Gọi với số tick consumer phải đứng chờ trang dựng xong (đo hiệu quả pipeline).</param>
    /// <param name="onRender">Gọi với số tick dựng của từng trang (chạy trên luồng nền).</param>
    public PagePipeline(int count, Func<int, T> produce, int lookahead = 1, Func<long>? clock = null, Action<long>? onWait = null, Action<long>? onRender = null)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        _count = count;
        _produce = produce;
        _clock = clock;
        _onWait = onWait;
        _onRender = onRender;
        _slots = new SemaphoreSlim(Math.Max(0, lookahead) + 1, Math.Max(0, lookahead) + 1);
        _results = new TaskCompletionSource<T>[count];
        for (int i = 0; i < count; i++) _results[i] = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _producer = count == 0 ? Task.CompletedTask : Task.Factory.StartNew(ProduceLoop, TaskCreationOptions.LongRunning);
    }

    public int Count => _count;

    private void ProduceLoop()
    {
        var ct = _cts.Token;
        for (int k = 0; k < _count; k++)
        {
            try
            {
                _slots.Wait(ct);
            }
            catch (OperationCanceledException)
            {
                for (int j = k; j < _count; j++) _results[j].TrySetCanceled();
                return;
            }
            try
            {
                long t0 = _clock?.Invoke() ?? 0;
                T item = _produce(k);
                if (_clock is not null) _onRender?.Invoke(_clock() - t0);
                if (_cts.IsCancellationRequested || !_results[k].TrySetResult(item))
                {
                    item.Dispose();             // consumer đã bỏ đi
                    ReleaseSlot();
                }
            }
            catch (Exception ex)
            {
                _results[k].TrySetException(ex);
                for (int j = k + 1; j < _count; j++) _results[j].TrySetCanceled();
                return;                          // lỗi dựng trang: dừng cả chuỗi (không dựng tiếp các trang sau)
            }
        }
    }

    /// <summary>Lấy trang kế tiếp (đúng thứ tự 0,1,2…); chờ nếu chưa dựng xong. Ném lại lỗi của <c>produce</c>.</summary>
    public Lease Take(int index)
    {
        if (Volatile.Read(ref _disposedFlag) != 0) throw new ObjectDisposedException(nameof(PagePipeline<T>));
        if (index != _next) throw new InvalidOperationException($"Take phải gọi tuần tự: mong đợi {_next}, nhận {index}.");
        if ((uint)index >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
        _next++;
        var task = _results[index].Task;
        T item;
        if (task.IsCompleted)
        {
            item = Unwrap(task);
        }
        else
        {
            long t0 = _clock?.Invoke() ?? 0;
            try { task.Wait(); } catch (AggregateException) { /* Unwrap ném lại đúng lỗi gốc */ }
            if (_clock is not null) _onWait?.Invoke(_clock() - t0);
            item = Unwrap(task);
        }
        return new Lease(this, item);
    }

    private static T Unwrap(Task<T> task)
    {
        if (task.IsCompletedSuccessfully) return task.Result;
        if (task.IsFaulted) ExceptionDispatchInfo.Capture(task.Exception!.InnerException ?? task.Exception).Throw();
        throw new OperationCanceledException("Pipeline đã dừng.");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;
        _cts.Cancel();
        try { _producer.Wait(); } catch (AggregateException) { }
        // Huỷ mọi trang đã dựng nhưng chưa ai Take.
        for (int i = _next; i < _count; i++)
        {
            var t = _results[i].Task;
            if (t.IsCompletedSuccessfully) t.Result.Dispose();
        }
        _cts.Dispose();
    }

    private void ReleaseSlot()
    {
        try { _slots.Release(); }
        catch (Exception ex) when (ex is ObjectDisposedException or SemaphoreFullException) { /* pipeline đã đóng */ }
    }
}
