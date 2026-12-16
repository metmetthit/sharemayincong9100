using System.Net;
using System.Net.Sockets;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Server;

/// <summary>
/// Bộ phân tích/đáp BER tối thiểu cho SNMP v1/v2c (D17). Driver HP hỏi SNMP tới IP máy in; không có ai trả lời thì mỗi job
/// chờ hàng chục giây. Ta chỉ trả "không có đối tượng" — KHÔNG tiết lộ dữ liệu nào. Pure, nghiêm ngặt: sai là bỏ im lặng.
/// </summary>
public static class SnmpProtocol
{
    public const int MaxDatagram = 1500;
    public const int MaxVarbinds = 32;
    private const byte TagInteger = 0x02, TagOctets = 0x04, TagNull = 0x05, TagOid = 0x06, TagSequence = 0x30;
    private const byte PduGet = 0xA0, PduGetNext = 0xA1, PduGetResponse = 0xA2, PduGetBulk = 0xA5;

    private readonly struct Tlv
    {
        public readonly byte Tag; public readonly int Start; public readonly int ContentStart; public readonly int ContentLength; public readonly int End;
        public Tlv(byte tag, int start, int cs, int cl) { Tag = tag; Start = start; ContentStart = cs; ContentLength = cl; End = cs + cl; }
    }

    /// <summary>Đọc một TLV tại <paramref name="pos"/> trong d[..limit]; false nếu sai (length bất định, tag nhiều byte, vượt biên).</summary>
    private static bool TryRead(byte[] d, int pos, int limit, out Tlv tlv)
    {
        tlv = default;
        if (pos + 2 > limit) return false;
        byte tag = d[pos];
        if ((tag & 0x1F) == 0x1F) return false;
        int b = d[pos + 1], p = pos + 2, len;
        if (b < 0x80) len = b;
        else
        {
            int n = b & 0x7F;
            if (n == 0 || n > 2 || p + n > limit) return false; // 0x80 = bất định → từ chối; datagram ≤ 1500 nên tối đa 2 byte
            len = 0;
            for (int i = 0; i < n; i++) len = (len << 8) | d[p++];
        }
        if (len < 0 || p + len > limit) return false;
        tlv = new Tlv(tag, pos, p, len);
        return true;
    }

    /// <summary>Trả true + bytes phản hồi nếu là request hợp lệ cần trả lời; false = bỏ qua im lặng.</summary>
    public static bool TryBuildResponse(byte[] datagram, int length, out byte[] reply)
    {
        reply = Array.Empty<byte>();
        if (length < 8 || length > MaxDatagram || length > datagram.Length) return false;

        if (!TryRead(datagram, 0, length, out var msg) || msg.Tag != TagSequence || msg.End != length) return false;

        if (!TryRead(datagram, msg.ContentStart, msg.End, out var ver) || ver.Tag != TagInteger || ver.ContentLength != 1) return false;
        int version = datagram[ver.ContentStart];
        if (version is not (0 or 1)) return false; // chỉ v1, v2c (bỏ v3)

        if (!TryRead(datagram, ver.End, msg.End, out var comm) || comm.Tag != TagOctets || comm.ContentLength > 255) return false;
        if (!TryRead(datagram, comm.End, msg.End, out var pdu) || pdu.End != msg.End) return false;
        byte pduTag = pdu.Tag;
        bool isGet = pduTag == PduGet, isNext = pduTag == PduGetNext, isBulk = pduTag == PduGetBulk;
        if (!(isGet || isNext || isBulk)) return false;   // Set, trap, response... bỏ qua
        if (isBulk && version != 1) return false;          // GetBulk chỉ có ở v2c

        if (!TryRead(datagram, pdu.ContentStart, pdu.End, out var reqId) || reqId.Tag != TagInteger || reqId.ContentLength is < 1 or > 4) return false;
        if (!TryRead(datagram, reqId.End, pdu.End, out var f2) || f2.Tag != TagInteger || f2.ContentLength is < 1 or > 4) return false;
        if (!TryRead(datagram, f2.End, pdu.End, out var f3) || f3.Tag != TagInteger || f3.ContentLength is < 1 or > 4) return false;
        if (!TryRead(datagram, f3.End, pdu.End, out var vbl) || vbl.Tag != TagSequence || vbl.End != pdu.End) return false;

        var oids = new List<(int Start, int End)>();
        int pos = vbl.ContentStart;
        while (pos < vbl.End)
        {
            if (!TryRead(datagram, pos, vbl.End, out var vb) || vb.Tag != TagSequence) return false;
            if (!TryRead(datagram, vb.ContentStart, vb.End, out var oid) || oid.Tag != TagOid || oid.ContentLength == 0) return false;
            if (!TryRead(datagram, oid.End, vb.End, out var val) || val.End != vb.End) return false;
            oids.Add((vb.ContentStart, oid.End)); // nguyên TLV của OID
            if (oids.Count > MaxVarbinds) return false;
            pos = vb.End;
        }

        // Dựng varbind list
        var vbBody = new List<byte>();
        foreach (var (s, e) in oids)
        {
            var one = new List<byte>();
            one.AddRange(new ArraySegment<byte>(datagram, s, e - s));
            if (version == 0) { one.Add(TagNull); one.Add(0x00); }                       // v1: NULL
            else if (isGet) { one.Add(0x80); one.Add(0x00); }                              // noSuchObject
            else { one.Add(0x82); one.Add(0x00); }                                         // endOfMibView
            vbBody.AddRange(Wrap(TagSequence, one));
        }

        var pduBody = new List<byte>();
        pduBody.AddRange(new ArraySegment<byte>(datagram, reqId.Start, reqId.End - reqId.Start));
        if (version == 0) { pduBody.AddRange(new byte[] { 0x02, 0x01, 0x02, 0x02, 0x01, 0x01 }); } // noSuchName, index 1
        else { pduBody.AddRange(new byte[] { 0x02, 0x01, 0x00, 0x02, 0x01, 0x00 }); }
        pduBody.AddRange(Wrap(TagSequence, vbBody));

        var msgBody = new List<byte> { TagInteger, 0x01, (byte)version };
        msgBody.AddRange(Wrap(TagOctets, new ArraySegment<byte>(datagram, comm.ContentStart, comm.ContentLength).ToArray()));
        msgBody.AddRange(Wrap(PduGetResponse, pduBody));
        reply = Wrap(TagSequence, msgBody).ToArray();
        return reply.Length <= MaxDatagram;
    }

    private static List<byte> Wrap(byte tag, IEnumerable<byte> content)
    {
        var c = content as ICollection<byte> ?? content.ToList();
        var r = new List<byte> { tag };
        int n = c.Count;
        if (n < 0x80) r.Add((byte)n);
        else if (n <= 0xFF) { r.Add(0x81); r.Add((byte)n); }
        else { r.Add(0x82); r.Add((byte)(n >> 8)); r.Add((byte)n); }
        r.AddRange(c);
        return r;
    }
}

/// <summary>Nghe UDP 161, trả lời SNMP rỗng để driver máy in không phải chờ timeout.</summary>
public sealed class SnmpResponder : IAsyncDisposable
{
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cts = new();
    private Task _loop = Task.CompletedTask;

    /// <summary>Ném SocketException nếu cổng đã bị dùng (vd dịch vụ SNMP của Windows).</summary>
    public SnmpResponder(int port = ServerConstants.SnmpPort, IPAddress? bind = null) =>
        _udp = new UdpClient(new IPEndPoint(bind ?? IPAddress.Any, port));

    public int BoundPort => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    public void Start()
    {
        Logger.Instance.Info($"SNMP: đang nghe UDP {BoundPort} (trả lời rỗng để driver in không chờ timeout).");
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
            catch (SocketException) { continue; }
            if (!SnmpProtocol.TryBuildResponse(r.Buffer, r.Buffer.Length, out var reply)) continue;
            try { await _udp.SendAsync(reply, reply.Length, r.RemoteEndPoint).ConfigureAwait(false); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                Logger.Instance.Warn($"SNMP: không trả lời được {r.RemoteEndPoint.Address}: {ex.Message}");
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
