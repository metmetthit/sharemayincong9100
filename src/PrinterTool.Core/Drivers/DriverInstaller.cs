using System.Text.RegularExpressions;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Drivers;

public sealed record InstallResult(bool Success, bool RebootRequired, bool NoMatchingDevice, int ExitCode, string? PublishedName, string Message);

/// <summary>Cài driver bằng pnputil.</summary>
public static class DriverInstaller
{
    public const int ExitRebootRequired = 3010;
    public const int ExitNoMatchingDevice = 259; // ERROR_NO_MORE_ITEMS: đã stage nhưng chưa có thiết bị khớp

    public static async Task<InstallResult> InstallInfAsync(string infPath, CancellationToken ct = default)
    {
        var r = await ProcessRunner.RunAsync("pnputil.exe", new[] { "/add-driver", infPath, "/install" },
            TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
        return Interpret(r.ExitCode, r.Combined, r.TimedOut, infPath);
    }

    /// <summary>pnputil /add-driver &lt;inf&gt; (KHÔNG /install): chỉ nạp vào Driver Store — dùng cho máy trạm.</summary>
    public static async Task<InstallResult> StageInfAsync(string infPath, CancellationToken ct = default)
    {
        var r = await ProcessRunner.RunAsync("pnputil.exe", new[] { "/add-driver", infPath },
            TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
        return Interpret(r.ExitCode, r.Combined, r.TimedOut, infPath);
    }

    /// <summary>Phiên dịch exit code pnputil (tách ra để test).</summary>
    public static InstallResult Interpret(int exitCode, string output, bool timedOut, string infPath)
    {
        string? published = Regex.Match(output ?? "", @"oem\d+\.inf", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) is { Success: true } m ? m.Value : null;
        if (timedOut)
            return new InstallResult(false, false, false, exitCode, null, "pnputil quá thời gian chờ.");
        switch (exitCode)
        {
            case 0:
                return new InstallResult(true, false, false, 0, published, $"Đã cài driver từ '{Path.GetFileName(infPath)}'.");
            case ExitRebootRequired:
                return new InstallResult(true, true, false, exitCode, published,
                    $"Đã cài driver '{Path.GetFileName(infPath)}' nhưng CẦN KHỞI ĐỘNG LẠI Windows để hoàn tất.");
            case ExitNoMatchingDevice:
                return new InstallResult(true, false, true, exitCode, published,
                    $"Đã nạp driver '{Path.GetFileName(infPath)}' vào Driver Store nhưng chưa có thiết bị nào khớp.");
            default:
                return new InstallResult(false, false, false, exitCode, published,
                    $"pnputil lỗi (exit {exitCode}): {ProcessRunner.Truncate(output ?? "", 400)}");
        }
    }

    /// <summary>pnputil /scan-devices: yêu cầu Windows quét lại phần cứng / Driver Store.</summary>
    public static async Task<bool> ScanDevicesAsync(CancellationToken ct = default)
    {
        var r = await ProcessRunner.RunAsync("pnputil.exe", new[] { "/scan-devices" }, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        return r.Success;
    }
}
