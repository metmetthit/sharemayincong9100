using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.PcDrivers;

namespace PrinterTool;

/// <summary>CLI cho trang Driver máy tính: pc-drivers [--all] | pc-drivers-backup [thư mục] | pc-drivers-restore &lt;thư mục&gt; [--yes].</summary>
internal static class PcDriverCli
{
    private static int UsageError(string msg)
    {
        Console.Error.WriteLine("Dùng: PrinterTool.exe --cli " + msg);
        return Cli.ExitUsage;
    }

    public static async Task<int> RunAsync(string cmd, string[] rest, CancellationToken ct)
    {
        switch (cmd)
        {
            case "pc-drivers":
            {
                bool all = rest.Contains("--all");
                if (rest.Any(r => r != "--all")) return UsageError("pc-drivers [--all]");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var list = await PcDeviceScanner.ScanAsync(all, ct);
                long scanMs = sw.ElapsedMilliseconds;
                if (all) list = await PcDeviceScanner.AddDriverInfoAsync(list, ct);
                Console.WriteLine($"Thiết bị\tLớp\tMã lỗi\tÝ nghĩa\tHardware ID" + (all ? "\tNhà cung cấp\tPhiên bản\tNgày" : ""));
                foreach (var d in list)
                    Console.WriteLine($"{d.Name}\t{d.DisplayClass}\t{d.ErrorCode}\t{PnpErrorCodes.Describe(d.ErrorCode)}\t{d.PrimaryHardwareId}" +
                        (all ? $"\t{d.DriverProvider}\t{d.DriverVersion}\t{d.DriverDate:yyyy-MM-dd}" : ""));
                Console.WriteLine($"TỔNG {list.Count} thiết bị{(all ? "" : " lỗi")}; {list.Count(d => d.HasProblem)} lỗi; quét {scanMs} ms.");
                return list.Any(d => d.HasProblem) ? Cli.ExitFail : Cli.ExitOk;
            }
            case "pc-drivers-backup":
            {
                if (rest.Length > 1) return UsageError("pc-drivers-backup [thư mục]");
                string folder = rest.Length == 1 ? rest[0] : BackupNaming.DefaultFolderNow();
                var res = await new PcDriverBackupService().ExportAsync(folder, null, ct);
                Console.WriteLine($"RESULT {(res.Success ? "OK" : "FAIL")}: {res.Message}");
                return res.Success ? Cli.ExitOk : Cli.ExitFail;
            }
            case "pc-drivers-restore":
            {
                bool yes = rest.Contains("--yes");
                var args = rest.Where(r => r != "--yes").ToArray();
                if (args.Length != 1) return UsageError("pc-drivers-restore <thư mục> [--yes]");
                var (inf, folders, bytes) = PcDriverBackupService.Measure(args[0]);
                if (inf == 0) { Console.WriteLine("RESULT FAIL: thư mục không có file .inf nào."); return Cli.ExitFail; }
                Console.WriteLine($"Sẽ THÊM driver từ '{args[0]}': {folders} gói, {inf} INF, {PcDriverBackupService.FormatBytes(bytes)} (không gỡ driver nào).");
                if (!yes)
                {
                    Console.Write("Tiếp tục? (y/N): ");
                    string? ans = Console.IsInputRedirected && Console.In.Peek() < 0 ? null : Console.ReadLine();
                    if (!string.Equals(ans?.Trim(), "y", StringComparison.OrdinalIgnoreCase) && !string.Equals(ans?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine("Đã hủy.");
                        return Cli.ExitCancelled;
                    }
                }
                var res = await new PcDriverBackupService().RestoreAsync(args[0], null, ct);
                Console.WriteLine(res.RawOutput);
                Console.WriteLine($"RESULT {(res.Success ? "OK" : "FAIL")}: {res.Message}");
                return res.Success ? Cli.ExitOk : Cli.ExitFail;
            }
            default:
                return UsageError($"Lệnh không biết: {cmd}");
        }
    }
}
