using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PrinterTool.Core.NetPrinters;

/// <summary>SNMP v1 GET tối thiểu (BER) để hỏi tên model máy in mạng. Chỉ đọc.</summary>
public static class SnmpClient
{
    public const string SysDescr = "1.3.6.1.2.1.1.1.0";
    public const string HrDeviceDescr = "1.3.6.1.2.1.25.3.2.1.3.1";
    public const string SysName = "1.3.6.1.2.1.1.5.0";

    private static void WriteLen(List<byte> o, int len)
    {
        if (len < 0x80) o.Add((byte)len);
        else if (len <= 0xFF) { o.Add(0x81); o.Add((byte)len); }
        else { o.Add(0x82); o.Add((byte)(len >> 8)); o.Add((byte)len); }
    }

    private static byte[] Tlv(byte tag, IEnumerable<byte> content)
    {
        var c = content.ToList();
        var o = new List<byte> { tag };
        WriteLen(o, c.Count);
        o.AddRange(c);
        return o.ToArray();
    }

    private static byte[] Int(int v) => Tlv(0x02, new[] { (byte)v });

    public static byte[] EncodeOid(string oid)
    {
        var parts = oid.Split('.').Select(int.Parse).ToArray();
        var body = new List<byte> { (byte)(parts[0] * 40 + parts[1]) };
        foreach (int p in parts.Skip(2))
        {
            var tmp = new Stack<byte>();
            int v = p;
            tmp.Push((byte)(v & 0x7F));
            v >>= 7;
            while (v > 0) { tmp.Push((byte)(0x80 | (v & 0x7F))); v >>= 7; }
            body.AddRange(tmp);
        }
        return Tlv(0x06, body);
    }

    /// <summary>GetRequest v1 cho các OID (request-id 1 byte, đủ cho quét).</summary>
    public static byte[] BuildGet(string community, IEnumerable<string> oids, byte requestId = 1)
    {
        var varbinds = oids.SelectMany(o => Tlv(0x30, EncodeOid(o).Concat(new byte[] { 0x05, 0x00 }))).ToArray();
        var pdu = Tlv(0xA0, Int(requestId).Concat(Int(0)).Concat(Int(0)).Concat(Tlv(0x30, varbinds)));
        return Tlv(0x30, Int(0).Concat(Tlv(0x04, Encoding.ASCII.GetBytes(community))).Concat(pdu));
    }

    private static bool Read(byte[] d, ref int pos, int limit, out byte tag, out int start, out int len)
    {
        tag = 0; start = 0; len = 0;
        if (pos + 2 > limit) return false;
        tag = d[pos++];
        int b = d[pos++];
        if (b < 0x80) len = b;
        else
        {
            int n = b & 0x7F;
            if (n is 0 or > 2 || pos + n > limit) return false;
            for (int i = 0; i < n; i++) len = (len << 8) | d[pos++];
        }
        start = pos;
        return len >= 0 && start + len <= limit;
    }

    private static string DecodeOid(byte[] d, int s, int len)
    {
        if (len == 0) return "";
        var sb = new StringBuilder();
        sb.Append(d[s] / 40).Append('.').Append(d[s] % 40);
        long v = 0;
        for (int i = s + 1; i < s + len; i++)
        {
            v = (v << 7) | (uint)(d[i] & 0x7F);
            if ((d[i] & 0x80) == 0) { sb.Append('.').Append(v); v = 0; }
        }
        return sb.ToString();
    }

    /// <summary>Parse GetResponse: trả OID → chuỗi (chỉ OctetString). Rỗng khi sai định dạng hoặc error-status ≠ 0.</summary>
    public static Dictionary<string, string> ParseResponse(byte[] d, int length)
    {
        var result = new Dictionary<string, string>();
        try
        {
            int pos = 0;
            if (!Read(d, ref pos, length, out byte t, out int s, out int l) || t != 0x30) return result;
            pos = s; int end = s + l;
            if (!Read(d, ref pos, end, out t, out s, out l) || t != 0x02) return result; pos = s + l;          // version
            if (!Read(d, ref pos, end, out t, out s, out l) || t != 0x04) return result; pos = s + l;          // community
            if (!Read(d, ref pos, end, out t, out s, out l) || t != 0xA2) return result;                       // GetResponse
            pos = s; end = s + l;
            if (!Read(d, ref pos, end, out t, out s, out l) || t != 0x02) return result; pos = s + l;          // request-id
            if (!Read(d, ref pos, end, out t, out s, out l) || t != 0x02) return result;                       // error-status
            if (l != 1 || d[s] != 0) return result; pos = s + l;
            if (!Read(d, ref pos, end, out t, out s, out l) || t != 0x02) return result; pos = s + l;          // error-index
            if (!Read(d, ref pos, end, out t, out s, out l) || t != 0x30) return result;                       // varbind list
            pos = s; end = s + l;
            while (pos < end)
            {
                if (!Read(d, ref pos, end, out t, out s, out l) || t != 0x30) break;
                int vpos = s, vend = s + l; pos = vend;
                if (!Read(d, ref vpos, vend, out t, out int os, out int ol) || t != 0x06) break;
                string oid = DecodeOid(d, os, ol); vpos = os + ol;
                if (!Read(d, ref vpos, vend, out t, out int vs, out int vl)) break;
                if (t == 0x04)
                {
                    string text = Encoding.UTF8.GetString(d, vs, vl).Replace("\0", "").Trim();
                    if (text.Length > 0) result[oid] = text;
                }
            }
        }
        catch (IndexOutOfRangeException) { }
        return result;
    }

    public static async Task<Dictionary<string, string>> QueryAsync(IPAddress ip, TimeSpan timeout, CancellationToken ct, string community = "public")
    {
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            var req = BuildGet(community, new[] { SysDescr, HrDeviceDescr, SysName });
            await udp.SendAsync(req, req.Length, new IPEndPoint(ip, 161)).ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            var res = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
            return ParseResponse(res.Buffer, res.Buffer.Length);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException) { ct.ThrowIfCancellationRequested(); return new(); }
    }
}
