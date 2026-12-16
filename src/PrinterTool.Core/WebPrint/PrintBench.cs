using System.Diagnostics;
using PrinterTool.Core.Server;

namespace PrinterTool.Core.WebPrint;

/// <summary>Kết quả một lần chạy đo tốc độ in.</summary>
public sealed record BenchRun(int Index, TimeSpan Wall, WebPrintResult Result);

/// <summary>
/// Đo tốc độ đường in thật (<see cref="GdiPrintProcessor"/>) trên một file: dùng cho `--cli bench-print`.
/// Chỉ nên in vào hàng đợi ảo (vd "Microsoft Print to PDF" với <paramref name="toFile"/>) — không tốn giấy.
/// </summary>
public static class PrintBench
{
    public static async Task<List<BenchRun>> RunAsync(string path, string printerName, string? toFile, bool mono, int copies, int repeat, CancellationToken ct, int mediaW = 0, int mediaH = 0, int duplex = 0)
    {
        var head = new byte[FileSniffer.HeaderBytes];
        int got;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) got = fs.Read(head, 0, head.Length);
        var kind = Ipp.IppSniffer.Detect(head.AsSpan(0, got));
        var entry = new ServerEntry { PrinterName = printerName, Port = 0, Enabled = true };
        var options = mono || mediaW > 0 || duplex != 0
            ? new PrintJobOptions { Monochrome = mono, MediaWidthHundredthsMm = mediaW, MediaHeightHundredthsMm = mediaH, Duplex = duplex }
            : null;
        var runs = new List<BenchRun>();
        string? old = GdiPrintProcessor.PrintToFileForDiagnostics;
        try
        {
            if (toFile is not null) GdiPrintProcessor.PrintToFileForDiagnostics = Path.GetFullPath(toFile);
            for (int i = 1; i <= Math.Max(1, repeat); i++)
            {
                var job = new WebPrintJob(path, kind, entry, Math.Max(1, copies), Path.GetFileName(path), "bench") { Options = options };
                var sw = Stopwatch.StartNew();
                var res = await new GdiPrintProcessor().PrintAsync(job, ct).ConfigureAwait(false);
                sw.Stop();
                runs.Add(new BenchRun(i, sw.Elapsed, res));
            }
        }
        finally { GdiPrintProcessor.PrintToFileForDiagnostics = old; }
        return runs;
    }
}
