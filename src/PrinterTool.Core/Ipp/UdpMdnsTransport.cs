using System.Net;
using System.Net.Sockets;

namespace PrinterTool.Core.Ipp;

/// <summary>
/// Socket UDP thật cho mDNS: bind 0.0.0.0:5353 với SO_REUSEADDR (Chrome, dịch vụ DNS Client của Windows... cũng đang giữ 5353),
/// gia nhập 224.0.0.251 trên MỘT giao diện LAN IPv4 (theo địa chỉ), bật MulticastLoopback (để tiến trình khác trên cùng máy,
/// kể cả "airprint-list", nhận được gói của mình). IPv6 chưa hỗ trợ.
/// </summary>
public sealed class UdpMdnsTransport : IMdnsTransport
{
    private readonly object _gate = new();
    private Socket? _sock;
    private IPAddress? _iface;
    private bool _disposed;

    public IPAddress? Interface { get { lock (_gate) return _iface; } }

    public void UseInterface(IPAddress address)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sock is not null && address.Equals(_iface)) return;
            Socket? old = _sock;
            _sock = null;
            try { old?.Dispose(); } catch (SocketException) { }

            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                s.ExclusiveAddressUse = false;
                s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                try { s.IOControl((IOControlCode)(-1744830452), new byte[] { 0, 0, 0, 0 }, null); } // SIO_UDP_CONNRESET = off
                catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException or NotSupportedException) { }
                s.Bind(new IPEndPoint(IPAddress.Any, Mdns.Port));
                s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Mdns.GroupAddress, address));
                s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
                s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            }
            catch
            {
                s.Dispose();
                throw;
            }
            _sock = s;
            _iface = address;
        }
    }

    public async ValueTask SendAsync(byte[] data, IPEndPoint destination, CancellationToken ct)
    {
        Socket? s;
        lock (_gate) s = _sock;
        if (s is null) throw new InvalidOperationException("Chưa chọn giao diện mDNS.");
        await s.SendToAsync(data, SocketFlags.None, destination, ct).ConfigureAwait(false);
    }

    public async ValueTask<MdnsReceived?> ReceiveAsync(CancellationToken ct)
    {
        var buf = new byte[9000];
        while (!ct.IsCancellationRequested)
        {
            Socket? s;
            bool disposed;
            lock (_gate) { s = _sock; disposed = _disposed; }
            if (disposed) return null;
            if (s is null) { await Task.Delay(100, ct).ConfigureAwait(false); continue; }
            try
            {
                var r = await s.ReceiveFromAsync(buf, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false);
                return new MdnsReceived(buf.AsSpan(0, r.ReceivedBytes).ToArray(), (IPEndPoint)r.RemoteEndPoint);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // socket bị thay (đổi giao diện) hoặc ICMP "port unreachable" — thử lại.
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
        ct.ThrowIfCancellationRequested();
        return null;
    }

    public void Dispose()
    {
        Socket? s;
        lock (_gate) { _disposed = true; s = _sock; _sock = null; }
        try { s?.Dispose(); } catch (SocketException) { }
    }
}

public static class Mdns
{
    public const int Port = 5353;
    public static readonly IPAddress GroupAddress = IPAddress.Parse("224.0.0.251");
}
