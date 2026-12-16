using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace PrinterTool.Core.Infrastructure;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    public bool Success => !TimedOut && ExitCode == 0;
    public string Combined => string.IsNullOrWhiteSpace(StdErr) ? StdOut : StdOut + Environment.NewLine + StdErr;
}

/// <summary>Chạy tiến trình ngoài (pnputil, powershell, sc.exe, netsh, expand.exe ...).</summary>
public static class ProcessRunner
{
    static ProcessRunner()
    {
        // Cần để lấy được encoding OEM (vd 850, 437) cho output pnputil / netsh.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>Encoding OEM của máy (pnputil, netsh, sc.exe in theo codepage này).</summary>
    public static Encoding OemEncoding
    {
        get
        {
            try { return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return Encoding.UTF8;
            }
        }
    }

    public static Task<ProcessResult> RunAsync(string file, string arguments, TimeSpan timeout,
        CancellationToken ct = default, Encoding? outputEncoding = null, int[]? expectedExitCodes = null)
        => RunCoreAsync(file, arguments, null, timeout, ct, outputEncoding, expectedExitCodes);

    public static Task<ProcessResult> RunAsync(string file, IReadOnlyList<string> arguments, TimeSpan timeout,
        CancellationToken ct = default, Encoding? outputEncoding = null, int[]? expectedExitCodes = null)
        => RunCoreAsync(file, null, arguments, timeout, ct, outputEncoding, expectedExitCodes);

    private static async Task<ProcessResult> RunCoreAsync(string file, string? argString,
        IReadOnlyList<string>? argList, TimeSpan timeout, CancellationToken ct, Encoding? enc, int[]? expected = null)
    {
        enc ??= OemEncoding;
        var psi = new ProcessStartInfo
        {
            FileName = file,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = enc,
            StandardErrorEncoding = enc,
        };
        if (argString is not null) psi.Arguments = argString;
        if (argList is not null) foreach (string a in argList) psi.ArgumentList.Add(a);

        string display = argString ?? string.Join(' ', argList!.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        if (display.Length > 300) display = display[..300] + "...";
        Logger.Instance.Info($"Chạy: {file} {display}");

        using var proc = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (stdout) stdout.AppendLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderr) stderr.AppendLine(e.Data); };

        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            Logger.Instance.Error($"Không chạy được '{file}'", ex);
            return new ProcessResult(-1, "", ex.Message, false);
        }

        try { proc.StandardInput.Close(); }
        catch (IOException) { /* tiến trình đã thoát sớm, bỏ qua */ }
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        bool timedOut = false;
        try
        {
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            // Đảm bảo đọc hết output bất đồng bộ.
            proc.WaitForExit();
        }
        catch (OperationCanceledException)
        {
            TryKill(proc);
            if (ct.IsCancellationRequested)
            {
                Logger.Instance.Warn($"Đã hủy: {file}");
                throw;
            }
            timedOut = true;
            Logger.Instance.Error($"Quá thời gian ({timeout.TotalSeconds:0}s): {file}");
        }

        string so, se;
        lock (stdout) so = stdout.ToString();
        lock (stderr) se = stderr.ToString();
        int code = timedOut ? -1 : proc.ExitCode;
        var result = new ProcessResult(code, so.TrimEnd(), se.TrimEnd(), timedOut);

        if (code == 0) Logger.Instance.Info($"  -> exit 0 ({Path.GetFileName(file)})");
        else if (!timedOut && expected is not null && Array.IndexOf(expected, code) >= 0) Logger.Instance.Info($"  -> exit {code} ({Path.GetFileName(file)}) (mã dự kiến) {Truncate(result.Combined, 200)}");
        else Logger.Instance.Warn($"  -> exit {code} ({Path.GetFileName(file)}) {Truncate(result.Combined, 600)}");
        return result;
    }

    private static void TryKill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch (Exception ex) { Logger.Instance.Warn($"Không kill được tiến trình: {ex.Message}"); }
    }

    public static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}
