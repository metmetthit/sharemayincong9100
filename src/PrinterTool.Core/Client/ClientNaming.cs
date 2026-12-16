using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PrinterTool.Core.Client;


/// <summary>Quy ước đặt tên + kiểm tra đầu vào của máy trạm (thuần, test được).</summary>
public static class ClientNaming
{
    /// <summary>"IP_&lt;ip&gt;_&lt;port&gt;".</summary>
    public static string PortName(string ip, int port) => $"IP_{ip}_{port}";

    /// <summary>"PT_    public static string PortName(string ip, int port) => $"IP_{ip}_{port}";lt;hostname    public static string PortName(string ip, int port) => $"IP_{ip}_{port}";gt;_    public static string PortName(string ip, int port) => $"IP_{ip}_{port}";lt;port    public static string PortName(string ip, int port) => $"IP_{ip}_{port}";gt;" — cổng theo tên máy chủ (D27).</summary>
    public static string HostPortName(string host, int port) => $"PT_{host.Trim()}_{port}";

    /// <summary>Tên NetBIOS/DNS đơn giản: chữ, số, gạch ngang (không dấu chấm, không khoảng trắng); không phải IP.</summary>
    public static bool IsValidHostname(string? name) =>
        !string.IsNullOrWhiteSpace(name) && System.Text.RegularExpressions.Regex.IsMatch(name.Trim(), @"^[A-Za-z][A-Za-z0-9\-]{0,62}$");

    /// <summary>"&lt;printerName&gt; (máy chủ &lt;hostname&gt;)" — bỏ ký tự cấm trong tên máy in Windows (\ , và ký tự điều khiển), tối đa 220.</summary>
    public static string LocalPrinterName(string remotePrinterName, string serverHost)
    {
        string host = Clean(string.IsNullOrWhiteSpace(serverHost) ? "?" : serverHost);
        string name = Clean(remotePrinterName);
        string full = $"{name} (máy chủ {host})";
        return full.Length <= 220 ? full : name[..Math.Max(1, 220 - host.Length - 14)].TrimEnd() + $" (máy chủ {host})";
    }

    private static string Clean(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            sb.Append(c < 0x20 || c == 0x7F || c is '\\' or ',' or '"' ? '_' : c);
        return sb.ToString().Trim();
    }

    /// <summary>Chỉ nhận IPv4 dạng a.b.c.d (không hostname, không IPv6) để đưa vào lệnh PowerShell an toàn.</summary>
    public static bool TryParseIPv4(string text, out string normalized)
    {
        normalized = "";
        string t = text.Trim();
        if (t.Split('.').Length != 4) return false;
        if (!IPAddress.TryParse(t, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return false;
        normalized = ip.ToString();
        return true;
    }

    public static string ArchToServerArch(string machineArch) => machineArch switch
    {
        "amd64" => "x64",
        "x86" => "x86",
        _ => "",
    };
}

/// <summary>F8: cổng RAW mở chưa đủ — phải xác nhận là máy chủ PrinterTool qua cổng thông tin 9180.</summary>
public static class ClientServerCheck
{
    /// <param name="listed">Danh sách /printers; null nếu cổng 9180 không trả lời.</param>
    public static (bool Ok, string Message) Evaluate(string ip, int rawPort, IReadOnlyList<RemotePrinter>? listed)
    {
        if (listed is null)
            return (false, $"Cổng {rawPort} trên {ip} đang mở nhưng không phải máy chủ PrinterTool (cổng thông tin {Server.ServerConstants.InfoPort} không trả lời). " +
                           "Có thể máy chủ chưa bật phát / bị firewall chặn cổng thông tin, hoặc chương trình khác đang dùng cổng này.");
        if (!listed.Any(p => p.Port == rawPort))
            return (false, $"Máy chủ {ip} không phát máy in nào ở cổng {rawPort} (đang phát: {string.Join(", ", listed.Select(p => p.Port))}). " +
                           $"Cổng {rawPort} có thể đang do chương trình khác trên máy đó chiếm.");
        return (true, "");
    }
}

/// <summary>D27: quyết định có dùng tên máy chủ thay IP cho cổng hay không (thuần).</summary>
public sealed record HostnameDecision(bool Use, string Message)
{
    /// <param name="resolved">Các IP mà tên phân giải ra; null nếu không phân giải được.</param>
    public static HostnameDecision Decide(string? name, string serverIp, IReadOnlyList<string>? resolved)
    {
        if (!ClientNaming.IsValidHostname(name))
            return new(false, "Không biết tên máy chủ hợp lệ — dùng IP.");
        if (resolved is null || resolved.Count == 0)
            return new(false, $"Không phân giải được tên '{name}' — dùng IP {serverIp}.");
        if (!resolved.Contains(serverIp, StringComparer.OrdinalIgnoreCase))
            return new(false, $"Tên '{name}' phân giải ra {string.Join(", ", resolved)} chứ không phải {serverIp} — dùng IP để tránh in nhầm máy.");
        return new(true, $"Tên '{name}' phân giải đúng {serverIp} — dùng tên máy chủ cho cổng.");
    }
}
