using System.Net;
using System.Text;

namespace PrinterTool.Core.Ipp;

/// <summary>Các hàm thuần của DNS-SD cho máy in IPP: bản ghi TXT, tên host, tên instance.</summary>
public static class DnsSd
{
    public const string IppType = "_ipp._tcp";
    public const string UniversalSubType = "_universal._sub._ipp._tcp";
    public const string PrintSubType = "_print._sub._ipp._tcp";
    public const string PrinterType = "_printer._tcp";
    public const int MaxTxtStringBytes = 255;
    public const int MaxTxtTotalBytes = 1300;

    /// <summary>Tên host mDNS "&lt;MÁY&gt;.local": chỉ chữ/số/'-' (RFC 1123), ≤ 63 ký tự; rỗng → "printertool".</summary>
    public static string HostName(string machineName)
    {
        var sb = new StringBuilder();
        foreach (char c in machineName)
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') sb.Append(c);
            else if (c is >= 'A' and <= 'Z') sb.Append(char.ToLowerInvariant(c));
            else if (c is '_' or ' ' or '.') sb.Append('-');
        }
        string h = sb.ToString().Trim('-');
        if (h.Length > 56) h = h[..56].TrimEnd('-');
        return (h.Length == 0 ? "printertool" : h) + ".local";
    }

    /// <summary>
    /// Tên host RIÊNG của PrinterTool: "PrinterTool-&lt;MÁY&gt;.local" (≤ 63 ký tự nhãn). KHÔNG dùng "&lt;MÁY&gt;.local" vì Windows tự trả lời tên đó
    /// (hai bên cùng trả lời sẽ xung đột). Responder mDNS tự trả lời bản ghi A cho tên này.
    /// </summary>
    public static string OwnHostName(string machineName)
    {
        string h = HostName(machineName);
        h = h[..^".local".Length];
        string full = "PrinterTool-" + h;
        if (full.Length > 63) full = full[..63].TrimEnd('-');
        return full + ".local";
    }

    /// <summary>Tên đầy đủ của instance: "&lt;instance&gt;.&lt;type&gt;.local" (đây là dạng DnsServiceConstructInstance yêu cầu).</summary>
    public static string FullServiceName(string instance, string type) => $"{instance}.{type}.local";

    /// <summary>
    /// Bản ghi TXT (PWG 5100.14 mục 4.2 + Apple AirPrint). Thứ tự quan trọng: "rp" phải nằm trong 400 byte đầu.
    /// Mỗi chuỗi "key=value" ≤ 255 byte, tổng ≤ 1300 byte.
    /// </summary>
    public static List<(string Key, string Value)> BuildTxt(IppPrinterProfile p, string machineName, string host, int port = IppConstants.Port)
    {
        var l = new List<(string, string)>
        {
            ("rp", p.Path.TrimStart('/')),
            ("txtvers", "1"),
            ("qtotal", "1"),
            ("ty", p.DriverName),
            ("note", p.Location),
            ("product", "(" + p.DriverName + ")"),
            ("adminurl", $"http://{host}:{port}/"),
            ("pdl", string.Join(",", IppConstants.PdlFormats)),
            ("URF", string.Join(",", IppConstants.UrfSupported(p.Duplex))),
            ("UUID", p.Uuid.ToString("D")),
            ("Color", p.Color ? "T" : "F"),
            ("Duplex", p.Duplex ? "T" : "F"),
            ("Copies", "T"),
            ("kind", "document,photo"),
            ("PaperMax", "legal-A4"),
            ("printer-type", PrinterTypeHex(p)),
            ("air", "none"),
        };
        string devId = IppPrinterAttributes.DeviceId(p.DriverName);
        foreach (var part in devId.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int c = part.IndexOf(':');
            if (c <= 0) continue;
            string k = part[..c], v = part[(c + 1)..];
            string key = k switch { "MFG" => "usb_MFG", "MDL" => "usb_MDL", "CMD" => "usb_CMD", _ => "" };
            if (key.Length > 0) l.Add((key, v));
        }
        // Cắt từng chuỗi ≤ 255 byte (tính cả "key="), rồi cắt bớt từ cuối nếu tổng quá 1300.
        var result = new List<(string, string)>();
        int total = 0;
        foreach (var (k, v) in l)
        {
            int room = MaxTxtStringBytes - Encoding.UTF8.GetByteCount(k) - 1;
            string vv = IppText.Truncate(v, Math.Max(0, room));
            int len = Encoding.UTF8.GetByteCount(k) + 1 + Encoding.UTF8.GetByteCount(vv);
            if (total + len + 1 > MaxTxtTotalBytes) break; // +1: byte độ dài
            total += len + 1;
            result.Add((k, vv));
        }
        return result;
    }

    /// <summary>Bit "printer-type" của CUPS: 0x800000 | 0x8000 | 0x1000 | 0x40 (copies) | 0x4 (đen trắng) | 0x2 (remote), +0x8 màu, +0x10 hai mặt.</summary>
    public static string PrinterTypeHex(IppPrinterProfile p)
    {
        int t = 0x800000 | 0x8000 | 0x1000 | 0x40 | 0x4 | 0x2;
        if (p.Color) t |= 0x8;
        if (p.Duplex) t |= 0x10;
        return "0x" + t.ToString("X");
    }

    /// <summary>Tổng số byte của bản ghi TXT khi mã hoá DNS (mỗi chuỗi có 1 byte độ dài).</summary>
    public static int TxtWireBytes(IEnumerable<(string Key, string Value)> txt) =>
        txt.Sum(t => 1 + Encoding.UTF8.GetByteCount(t.Key) + 1 + Encoding.UTF8.GetByteCount(t.Value));

    /// <summary>Địa chỉ IPv4 hợp lệ để quảng bá (không link-local 169.254, không loopback); null nếu không có.</summary>
    public static IPAddress? PickAdvertiseAddress(IEnumerable<string> addresses)
    {
        foreach (string a in addresses)
        {
            if (!IPAddress.TryParse(a, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
            var b = ip.GetAddressBytes();
            if (b[0] == 127 || (b[0] == 169 && b[1] == 254) || b[0] == 0) continue;
            return ip;
        }
        return null;
    }
}
