using System.Collections.Concurrent;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Printing;

/// <summary>Một job đang ghi dữ liệu RAW. End() luôn được gọi (kể cả khi lỗi giữa chừng).</summary>
public interface IPrintJob : IDisposable
{
    long BytesWritten { get; }
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct);
    /// <summary>Kết thúc job bình thường (EndPage + EndDoc).</summary>
    void End();
}

/// <summary>Nơi nhận dữ liệu của RawPrintServer: thật = winspool, test = bộ nhớ / file.</summary>
public interface IPrintJobSink
{
    /// <summary>Bắt đầu job mới. Chỉ được gọi khi đã nhận byte đầu tiên.</summary>
    IPrintJob StartJob(string documentName);
}

/// <summary>Sink thật: OpenPrinter + StartDocPrinter(RAW) + WritePrinter vào hàng đợi máy in.</summary>
public sealed class WinspoolPrintJobSink : IPrintJobSink
{
    public string PrinterName { get; }
    public WinspoolPrintJobSink(string printerName) => PrinterName = printerName;

    public IPrintJob StartJob(string documentName) => new Job(RawPrintJob.Start(PrinterName, documentName));

    private sealed class Job : IPrintJob
    {
        private readonly RawPrintJob _job;
        public Job(RawPrintJob job) => _job = job;
        public long BytesWritten => _job.BytesWritten;

        // WritePrinter có thể chặn khi spooler chậm: chạy trên thread pool để không giữ thread đọc socket async.
        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) =>
            new(Task.Run(() => _job.Write(data.Span), ct));

        public void End() => _job.End();
        public void Dispose() => _job.Dispose();
    }
}

/// <summary>Sink bộ nhớ dùng cho test: ghi lại từng job (tên, dữ liệu, đã End chưa).</summary>
public sealed class MemoryPrintJobSink : IPrintJobSink
{
    public sealed class JobRecord
    {
        public string DocumentName { get; init; } = "";
        public bool Ended { get; internal set; }
        private readonly MemoryStream _data = new();
        public byte[] Data { get { lock (_data) return _data.ToArray(); } }
        internal void Append(ReadOnlyMemory<byte> d) { lock (_data) _data.Write(d.Span); }
    }

    private readonly ConcurrentQueue<JobRecord> _jobs = new();
    public IReadOnlyList<JobRecord> Jobs => _jobs.ToArray();

    /// <summary>Độ trễ giả mỗi lần ghi (để test idle/đồng thời). Mặc định không trễ.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.Zero;

    public IPrintJob StartJob(string documentName)
    {
        var rec = new JobRecord { DocumentName = documentName };
        _jobs.Enqueue(rec);
        return new Job(rec, this);
    }

    private sealed class Job : IPrintJob
    {
        private readonly JobRecord _rec;
        private readonly MemoryPrintJobSink _sink;
        private long _bytes;
        public Job(JobRecord rec, MemoryPrintJobSink sink) { _rec = rec; _sink = sink; }
        public long BytesWritten => Interlocked.Read(ref _bytes);

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (_sink.WriteDelay > TimeSpan.Zero) await Task.Delay(_sink.WriteDelay, ct).ConfigureAwait(false);
            _rec.Append(data);
            Interlocked.Add(ref _bytes, data.Length);
        }

        public void End() => _rec.Ended = true;
        public void Dispose() { }
    }
}

/// <summary>Sink ghi mỗi job ra một file trong thư mục (test tích hợp không cần máy in).</summary>
public sealed class FilePrintJobSink : IPrintJobSink
{
    private readonly string _dir;
    private int _seq;
    public FilePrintJobSink(string directory) { _dir = directory; Directory.CreateDirectory(directory); }

    public IPrintJob StartJob(string documentName)
    {
        string path = Path.Combine(_dir, $"job{Interlocked.Increment(ref _seq):D4}.bin");
        Logger.Instance.Info($"FilePrintJobSink: '{documentName}' -> {path}");
        return new Job(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read));
    }

    private sealed class Job : IPrintJob
    {
        private readonly FileStream _fs;
        public Job(FileStream fs) => _fs = fs;
        public long BytesWritten { get; private set; }
        public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            await _fs.WriteAsync(data, ct).ConfigureAwait(false);
            BytesWritten += data.Length;
        }
        public void End() => _fs.Flush();
        public void Dispose() => _fs.Dispose();
    }
}
