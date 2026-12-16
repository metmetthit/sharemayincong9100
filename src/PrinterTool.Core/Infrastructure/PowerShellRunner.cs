using System.Text;

namespace PrinterTool.Core.Infrastructure;

/// <summary>Chạy PowerShell 5.1: powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command ...</summary>
public static class PowerShellRunner
{
    /// <summary>
    /// Bọc chuỗi thành literal single-quote an toàn: <c>'</c> → <c>''</c>.
    /// PowerShell còn coi các dấu nháy đơn "cong" (U+2018, U+2019, U+201A, U+201B) là dấu nháy đơn nên cũng nhân đôi.
    /// </summary>
    public static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('\'');
        foreach (char c in value)
        {
            sb.Append(c);
            if (c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B') sb.Append(c);
        }
        sb.Append('\'');
        return sb.ToString();
    }

    /// <summary>Script bao ngoài: dừng khi lỗi, output UTF-8, lỗi → stderr + exit 1.</summary>
    public static string Wrap(string script) =>
        "$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';" +
        "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8;" +
        "try{" + script + "\n}catch{[Console]::Error.WriteLine($_.Exception.Message);exit 1};exit 0";

    public static Task<ProcessResult> RunAsync(string script, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var args = new List<string>
        {
            "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", Wrap(script)
        };
        return ProcessRunner.RunAsync("powershell.exe", args, timeout ?? TimeSpan.FromSeconds(120), ct, Encoding.UTF8);
    }
}
