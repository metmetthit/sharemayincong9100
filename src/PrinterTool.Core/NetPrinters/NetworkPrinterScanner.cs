using System.Management;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using PrinterTool.Core.Client;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Network;
using PrinterTool.Core.Server;

namespace PrinterTool.Core.NetPrinters;

public sealed record NetPrinterInfo(
    string Ip, IReadOnlyList<int> Ports, string Model, string HostName, bool IsPrinterToolServer, string? InstalledAs)
{
    public string PortsText => string.Join(", ", Ports);
    public string Note => IsPrinterToolServer ? "Máy chủ PrinterTool — dùng tab Máy trạm"
        : InstalledAs is not null ? $"đã cài: {InstalledAs}"
        : Ports.Contains(9100) || Ports.Contains(515) ? "" : Ports.Contains(631) ? "chỉ hỗ trợ IPP" : "";
    public bool CanInstall => !IsPrinterToolServer && (Ports.Contains(9100) || Ports.Contains(515));
}

/// <summary>Quét LAN tìm máy in mạng (chỉ kết nối rồi đóng + SNMP GET + HTTP GET; không ghi gì).</summary>
public static class NetworkPrinterScanner
{
    public static readonly int[] ProbePorts = { 9100, 631, 515 };
    public const int MaxConcurrency = 64;
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(300);

    /// <summary>Các host trong /24 chứa IP của ta (nếu mask rộng hơn /24 thì giới hạn /24; mask hẹp hơn thì theo mask). Bỏ network, broadcast và chính ta.</summary>
    public static List<IPAddress> EnumerateHosts(IPAddress own, IPAddress mask)
    {
        int prefix = Math.Max(24, StaticIpManager.MaskToPrefix(mask));
        uint m = prefix >= 32 ? uint.MaxValue : uint.MaxValue << (32 - prefix);
        uint ip = StaticIpManager.ToUInt(own), net = ip & m, bcast = net | ~m;
        var list = new List<IPAddress>();
        for (uint a = net + 1; a < bcast; a++)
            if (a != ip) list.Add(StaticIpManager.FromUInt(a));
        return list;
    }

    private static async Task<bool> OpenAsync(IPAddress ip, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var c = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await c.ConnectAsync(ip, port, cts.Token).ConfigureAwait(false); return true; }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException) { ct.ThrowIfCancellationRequested(); return false; }
    }

    /// <summary>Ghép tên model: hrDeviceDescr ưu tiên, rồi sysDescr, rồi &lt;title&gt; HTTP.</summary>
    public static string PickModel(IReadOnlyDictionary<string, string> snmp, string? httpTitle)
    {
        string Clean(string s) => Regex.Replace(s, @"\s+", " ").Trim();
        if (snmp.TryGetValue(SnmpClient.HrDeviceDescr, out var h) && h.Length > 0) return Clean(h);
        if (snmp.TryGetValue(SnmpClient.SysDescr, out var d) && d.Length > 0) return Clean(d);
        return httpTitle is { Length: > 0 } ? Clean(httpTitle) : "";
    }

    public static string? ExtractTitle(string html)
    {
        var m = Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        string t = m.Success ? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : "";
        return t.Length > 0 && t.Length < 120 ? t : null;
    }

    private static async Task<string?> HttpTitleAsync(IPAddress ip, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
            string html = await http.GetStringAsync($"http://{ip}/", ct).ConfigureAwait(false);
            return ExtractTitle(html.Length > 20000 ? html[..20000] : html);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException) { ct.ThrowIfCancellationRequested(); return null; }
    }

    private static async Task<bool> IsPrinterToolServerAsync(IPAddress ip, CancellationToken ct)
    {
        if (!await OpenAsync(ip, ServerConstants.InfoPort, ConnectTimeout, ct).ConfigureAwait(false)) return false;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(1500) };
            string json = await http.GetStringAsync($"http://{ip}:{ServerConstants.InfoPort}/printers", ct).ConfigureAwait(false);
            ServerClient.ParsePrinters(json);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or OperationCanceledException) { ct.ThrowIfCancellationRequested(); return false; }
    }

    /// <summary>Dò một IP; null nếu không mở cổng in nào và không phải máy chủ PrinterTool.</summary>
    public static async Task<NetPrinterInfo?> ProbeAsync(IPAddress ip, IReadOnlyDictionary<string, string>? installedByIp, CancellationToken ct)
    {
        var open = new List<int>();
        var tasks = ProbePorts.Select(async p => (p, ok: await OpenAsync(ip, p, ConnectTimeout, ct).ConfigureAwait(false))).ToList();
        foreach (var t in tasks) { var (p, ok) = await t.ConfigureAwait(false); if (ok) open.Add(p); }
        open.Sort();
        bool ptServer = await IsPrinterToolServerAsync(ip, ct).ConfigureAwait(false);
        if (open.Count == 0 && !ptServer) return null;

        var snmp = await SnmpClient.QueryAsync(ip, TimeSpan.FromMilliseconds(800), ct).ConfigureAwait(false);
        string? title = snmp.Count == 0 || PickModel(snmp, null).Length == 0 ? await HttpTitleAsync(ip, ct).ConfigureAwait(false) : null;
        string model = PickModel(snmp, title);
        snmp.TryGetValue(SnmpClient.SysName, out var host);
        string ipText = ip.ToString();
        string? installed = installedByIp is not null && installedByIp.TryGetValue(ipText, out var pn) ? pn : null;
        return new NetPrinterInfo(ipText, open, model, host ?? "", ptServer, installed);
    }

    /// <summary>IP → tên máy in đang dùng cổng Standard TCP/IP trỏ tới IP đó (chỉ đọc).</summary>
    public static Task<Dictionary<string, string>> ReadInstalledByIpAsync(CancellationToken ct = default) =>
        Task.Run(() =>
        {
            var portHost = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var s = new ManagementObjectSearcher("SELECT Name, HostAddress FROM Win32_TCPIPPrinterPort"))
            using (var res = s.Get())
                foreach (ManagementBaseObject mo in res)
                    using (mo) portHost[mo["Name"] as string ?? ""] = mo["HostAddress"] as string ?? "";
            var map = new Dictionary<string, string>();
            using (var s = new ManagementObjectSearcher("SELECT Name, PortName FROM Win32_Printer"))
            using (var res = s.Get())
                foreach (ManagementBaseObject mo in res)
                    using (mo)
                        if (portHost.TryGetValue(mo["PortName"] as string ?? "", out var h) && h.Length > 0 && !map.ContainsKey(h))
                            map[h] = mo["Name"] as string ?? "";
            return map;
        }, ct);

    /// <summary>Quét cả /24. progress = (đã xong, tổng). Nhẹ: tối đa 64 kết nối đồng thời, timeout 300 ms.</summary>
    public static async Task<List<NetPrinterInfo>> ScanAsync(IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        var ad = await StaticIpManager.GetPrimaryAdapterAsync(ct).ConfigureAwait(false);
        if (ad is null || !IPAddress.TryParse(ad.Ip, out var own) || !IPAddress.TryParse(ad.Mask, out var mask))
            throw new InvalidOperationException("Không đọc được IP/mask của card mạng chính.");
        var hosts = EnumerateHosts(own, mask);
        var installed = await ReadInstalledByIpAsync(ct).ConfigureAwait(false);
        Logger.Instance.Info($"Quét {hosts.Count} địa chỉ trong mạng của {ad.Ip}/{ad.Mask} (cổng 9100/631/515, tối đa {MaxConcurrency} kết nối đồng thời)...");
        var found = new List<NetPrinterInfo>();
        int done = 0;
        using var gate = new SemaphoreSlim(MaxConcurrency);
        var tasks = hosts.Select(async h =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var r = await ProbeAsync(h, installed, ct).ConfigureAwait(false);
                if (r is not null) lock (found) found.Add(r);
            }
            finally { gate.Release(); progress?.Report((Interlocked.Increment(ref done), hosts.Count)); }
        }).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        Logger.Instance.Info($"Quét xong: {found.Count} thiết bị.");
        return found.OrderBy(f => StaticIpManager.ToUInt(IPAddress.Parse(f.Ip))).ToList();
    }
}
