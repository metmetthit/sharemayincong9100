using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Server;

public sealed record PortOwnerInfo(int Pid, string Name, string CommandLine)
{
    /// <summary>Chính PrinterTool (service) đang giữ cổng — không phải xung đột.</summary>
    public bool IsSelf => Name.StartsWith("PrinterTool", StringComparison.OrdinalIgnoreCase);
}

/// <summary>F8: tìm tiến trình chiếm cổng TCP và báo rõ cho kỹ thuật viên.</summary>
public static class PortOwner
{
    public static bool IsPortFree(int port)
    {
        try
        {
            var l = new TcpListener(IPAddress.Any, port);
            l.Start();
            l.Stop();
            return true;
        }
        catch (SocketException) { return false; }
    }

    public static PortOwnerInfo? ParseOwner(string output)
    {
        string t = output.Trim();
        if (t.Length == 0 || t.Equals("NONE", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            using var doc = JsonDocument.Parse(t);
            var r = doc.RootElement;
            int pid = r.TryGetProperty("Pid", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;
            string name = r.TryGetProperty("Name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "?";
            string cmd = r.TryGetProperty("CommandLine", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "";
            return new PortOwnerInfo(pid, name, cmd);
        }
        catch (JsonException) { return null; }
    }

    public static async Task<PortOwnerInfo?> FindOwnerAsync(int port, CancellationToken ct = default)
    {
        string script =
            "$c = Get-NetTCPConnection -LocalPort " + port.ToString(System.Globalization.CultureInfo.InvariantCulture) +
            " -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1;" +
            "if ($null -eq $c) { 'NONE' } else { $p = Get-CimInstance Win32_Process -Filter ('ProcessId=' + $c.OwningProcess);" +
            "if ($null -eq $p) { 'NONE' } else { [pscustomobject]@{Pid=[int]$c.OwningProcess;Name=$p.Name;CommandLine=$p.CommandLine} | ConvertTo-Json -Compress } }";
        var r = await PowerShellRunner.RunAsync(script, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return r.Success ? ParseOwner(r.StdOut) : null;
    }

    /// <summary>Cổng trống kế tiếp (bỏ qua cổng đã dùng trong cấu hình và cổng thực sự đang bị chiếm).</summary>
    public static int SuggestFreePort(IEnumerable<int> usedPorts, Func<int, bool>? isFree = null)
    {
        isFree ??= IsPortFree;
        var used = new HashSet<int>(usedPorts);
        for (int i = 0; i < 200; i++)
        {
            int p = ServerConfig.SuggestPort(used);
            if (isFree(p)) return p;
            used.Add(p);
        }
        return ServerConfig.SuggestPort(used);
    }

    public static string BuildConflictMessage(string printerName, int port, PortOwnerInfo? owner, int suggestedPort)
    {
        string who = owner is null
            ? "một chương trình khác (không xác định được tên)"
            : $"tiến trình '{owner.Name}' (PID {owner.Pid})" + (owner.CommandLine.Length > 0 ? $"\n    Lệnh: {ProcessRunner.Truncate(owner.CommandLine, 200)}" : "");
        return $"Cổng {port} (máy in '{printerName}') đang bị {who} chiếm.\n" +
               $"Hãy tắt chương trình đó hoặc đổi sang cổng khác, ví dụ cổng {suggestedPort}.";
    }
}
