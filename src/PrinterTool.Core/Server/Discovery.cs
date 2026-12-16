using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Server;

public sealed record DiscoveredServer(string Host, int InfoPort, IPAddress Address);

/// <summary>Giao thức tìm máy chủ: "PRINTERTOOL_DISCOVER" → "PRINTERTOOL_HERE|&lt;hostname&gt;|9180". Pure.</summary>
public static class DiscoveryProtocol
{
    public const string Request = "PRINTERTOOL_DISCOVER";
    public const string ReplyPrefix = "PRINTERTOOL_HERE";

    public static bool IsRequest(string message) => string.Equals(message.Trim(), Request, StringComparison.Ordinal);

    public static string BuildReply(string hostName, int infoPort = ServerConstants.InfoPort)
    {
        string safe = new string(hostName.Where(c => c >= 0x20 && c != '|' && c != 0x7F).ToArray());
        if (safe.Length == 0) safe = "?";
        return $"{ReplyPrefix}|{safe}|{infoPort}";
    }

    public static bool TryParseReply(string message, out string host, out int infoPort)
    {
        host = ""; infoPort = 0;
        string[] p = message.Trim().Split('|');
        if (p.Length != 3 || p[0] != ReplyPrefix || p[1].Length == 0) return false;
        if (!int.TryParse(p[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535) return false;
        host = p[1]; infoPort = port;
        return true;
    }
}

/// <summary>Trả lời UDP discovery trên cổng 9181.</summary>
public sealed class DiscoveryResponder : IAsyncDisposable
{
    private readonly UdpClient _udp;
    private readonly int _infoPort;
    private readonly string _hostName;
    private readonly CancellationTokenSource _cts = new();
    private Task _loop = Task.CompletedTask;

    public DiscoveryResponder(int udpPort = ServerConstants.DiscoveryPort, int infoPort = ServerConstants.InfoPort,
        string? hostName = null, IPAddress? bind = null)
    {
        _infoPort = infoPort;
        _hostName = hostName ?? Environment.MachineName;
        _udp = new UdpClient(new IPEndPoint(bind ?? IPAddress.Any, udpPort));
    }

    public int BoundPort => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    public void Start()
    {
        Logger.Instance.Info($"Tìm máy chủ: đang nghe UDP {BoundPort}.");
        _loop = Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _udp.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                // Windows trả WSAECONNRESET (10054) khi gói trả lời trước đó bị ICMP từ chối — bỏ qua.
                if (ex.SocketErrorCode != SocketError.ConnectionReset) Logger.Instance.Warn($"UDP discovery lỗi: {ex.Message}");
                continue;
            }
            if (r.Buffer.Length > 256) continue;
            string msg = Encoding.UTF8.GetString(r.Buffer);
            if (!DiscoveryProtocol.IsRequest(msg)) continue;
            try
            {
                byte[] reply = Encoding.UTF8.GetBytes(DiscoveryProtocol.BuildReply(_hostName, _infoPort));
                await _udp.SendAsync(reply, reply.Length, r.RemoteEndPoint).ConfigureAwait(false);
                Logger.Instance.Info($"Discovery: đã trả lời {r.RemoteEndPoint.Address}.");
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                Logger.Instance.Warn($"Không trả lời discovery: {ex.Message}");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _udp.Close();
        await _loop.ConfigureAwait(false);
        _cts.Dispose();
    }
}

/// <summary>Máy trạm: broadcast UDP và thu các phản hồi trong khoảng thời gian chờ.</summary>
public static class DiscoveryClient
{
    public static async Task<IReadOnlyList<DiscoveredServer>> FindServersAsync(TimeSpan wait, CancellationToken ct,
        int udpPort = ServerConstants.DiscoveryPort, IEnumerable<IPAddress>? targets = null)
    {
        var found = new Dictionary<string, DiscoveredServer>(StringComparer.OrdinalIgnoreCase);
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
        byte[] req = Encoding.UTF8.GetBytes(DiscoveryProtocol.Request);
        foreach (var t in (targets ?? BroadcastAddresses()).Distinct())
        {
            try { await udp.SendAsync(req, req.Length, new IPEndPoint(t, udpPort)).ConfigureAwait(false); }
            catch (SocketException ex) { Logger.Instance.Warn($"Không gửi discovery tới {t}: {ex.Message}"); }
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(wait);
        while (!cts.IsCancellationRequested)
        {
            try
            {
                var r = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                if (DiscoveryProtocol.TryParseReply(Encoding.UTF8.GetString(r.Buffer), out string host, out int port))
                    found[r.RemoteEndPoint.Address.ToString()] = new DiscoveredServer(host, port, r.RemoteEndPoint.Address);
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { /* ICMP unreachable: bỏ qua */ }
        }
        ct.ThrowIfCancellationRequested();
        return found.Values.ToList();
    }

    /// <summary>255.255.255.255 + địa chỉ broadcast của từng giao diện IPv4 đang chạy.</summary>
    public static IEnumerable<IPAddress> BroadcastAddresses()
    {
        yield return IPAddress.Broadcast;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null) continue;
                byte[] a = ua.Address.GetAddressBytes(), m = ua.IPv4Mask.GetAddressBytes();
                var b = new byte[4];
                for (int i = 0; i < 4; i++) b[i] = (byte)(a[i] | ~m[i]);
                yield return new IPAddress(b);
            }
        }
    }
}

/// <summary>Địa chỉ IPv4 LAN của máy (bỏ loopback, 169.254, giao diện không chạy) + cờ DHCP.</summary>
public sealed record LanAddress(string Interface, string Address, bool IsDhcp);

public static class NetworkInfo
{
    public static IReadOnlyList<LanAddress> GetLanAddresses()
    {
        var list = new List<LanAddress>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            bool dhcp = false;
            try { dhcp = ni.GetIPProperties().GetIPv4Properties().IsDhcpEnabled; }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException) { }
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (IsExcludedAddress(ua.Address)) continue;
                list.Add(new LanAddress(ni.Name, ua.Address.ToString(), dhcp));
            }
        }
        return list;
    }

    public static bool IsExcludedAddress(IPAddress a)
    {
        byte[] b = a.GetAddressBytes();
        return IPAddress.IsLoopback(a) || (b.Length == 4 && b[0] == 169 && b[1] == 254) || a.Equals(IPAddress.Any);
    }
}
