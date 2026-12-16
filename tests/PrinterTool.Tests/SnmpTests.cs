using System.Net;
using System.Net.Sockets;
using PrinterTool.Core.Printing;
using PrinterTool.Core.Server;

namespace PrinterTool.Tests;

public class SnmpTests
{
    private static byte[] H(string hex) => Convert.FromHexString(hex);

    // Ví dụ thật: HP driver, v1 Get, community "public", OID 1.3.6.1.2.1.25.3.2.1.3.1
    private const string HpRequest = "302902010004067075626c6963a01c0201020201000201003011300f060b2b060102011903020103010500";

    [Fact]
    public void V1Get_ReturnsNoSuchName_ExactBytes()
    {
        Assert.True(SnmpProtocol.TryBuildResponse(H(HpRequest), H(HpRequest).Length, out var reply));
        Assert.Equal("302902010004067075626c6963a21c0201020201020201013011300f060b2b060102011903020103010500",
            Convert.ToHexString(reply).ToLowerInvariant());
    }

    private static byte[] V2cRequest(byte pduTag, string oidTlvHex = "060b2b060102011903020103010") =>
        // 30 len | 02 01 01 | 04 06 public | pdu{ 02 01 07 | 02 01 00 | 02 01 00 | 30{ 30{ OID, 05 00 } } }
        H("302902010104067075626c6963" + pduTag.ToString("x2") + "1c" + "020107" + "020100" + "020100" + "3011300f" + "060b2b0601020119030201030105" + "00");

    [Fact]
    public void V2cGet_NoSuchObject_SameRequestId()
    {
        var req = V2cRequest(0xA0);
        Assert.True(SnmpProtocol.TryBuildResponse(req, req.Length, out var r));
        string hex = Convert.ToHexString(r).ToLowerInvariant();
        Assert.Equal("302902010104067075626c6963a21c0201070201000201003011300f060b2b0601020119030201030180" + "00", hex);
    }

    [Fact]
    public void V2cGetNext_EndOfMibView()
    {
        var req = V2cRequest(0xA1);
        Assert.True(SnmpProtocol.TryBuildResponse(req, req.Length, out var r));
        Assert.EndsWith("8200", Convert.ToHexString(r).ToLowerInvariant());
        Assert.Contains("a2", Convert.ToHexString(r).ToLowerInvariant());
    }

    [Fact]
    public void V2cGetBulk_EndOfMibView_StatusZero()
    {
        var req = V2cRequest(0xA5);
        Assert.True(SnmpProtocol.TryBuildResponse(req, req.Length, out var r));
        Assert.Contains("020100020100", Convert.ToHexString(r).ToLowerInvariant());
        Assert.EndsWith("8200", Convert.ToHexString(r).ToLowerInvariant());
    }

    [Fact]
    public void V1GetBulk_Ignored()
    {
        var bulk = H(HpRequest);
        bulk[Array.IndexOf(bulk, (byte)0xA0)] = 0xA5;
        Assert.False(SnmpProtocol.TryBuildResponse(bulk, bulk.Length, out _));
    }

    [Fact]
    public void MultiVarbind_OneAnswerEach()
    {
        // v1 Get với 2 varbind (cùng OID ngắn 1.3.6.1.2.1)
        byte[] oid = H("06052b06010201");
        byte[] one = new byte[] { 0x30, (byte)(oid.Length + 2) }.Concat(oid).Concat(new byte[] { 0x05, 0x00 }).ToArray();
        byte[] vbl = new byte[] { 0x30, (byte)(one.Length * 2) }.Concat(one).Concat(one).ToArray();
        byte[] pduBody = H("020109" + "020100" + "020100").Concat(vbl).ToArray();
        byte[] pdu = new byte[] { 0xA0, (byte)pduBody.Length }.Concat(pduBody).ToArray();
        byte[] body = H("020100" + "0404" + "61626364").Concat(pdu).ToArray();
        byte[] msg = new byte[] { 0x30, (byte)body.Length }.Concat(body).ToArray();
        Assert.True(SnmpProtocol.TryBuildResponse(msg, msg.Length, out var r));
        string hex = Convert.ToHexString(r).ToLowerInvariant();
        Assert.Equal(2, hex.Split("06052b06010201", StringSplitOptions.None).Length - 1);
        Assert.Contains("020109020102020101", hex);
    }

    [Fact]
    public void LongFormLengths_AreAccepted_AndReplyUsesThem()
    {
        // community 250 byte → length dạng dài (0x81 0xC8)
        byte[] comm = Enumerable.Repeat((byte)'a', 250).ToArray();
        byte[] oid = H("06052b06010201");
        byte[] vb = new byte[] { 0x30, (byte)(oid.Length + 2 + 0) }.Concat(oid).Concat(new byte[] { 0x05, 0x00 }).ToArray();
        vb[1] = (byte)(oid.Length + 2);
        byte[] vbl = new byte[] { 0x30, (byte)vb.Length }.Concat(vb).ToArray();
        byte[] pduBody = H("020101020100020100").Concat(vbl).ToArray();
        byte[] pdu = new byte[] { 0xA0, (byte)pduBody.Length }.Concat(pduBody).ToArray();
        byte[] body = H("020100").Concat(new byte[] { 0x04, 0x81, 250 }).Concat(comm).Concat(pdu).ToArray();
        byte[] msg = new byte[] { 0x30, 0x82, (byte)(body.Length >> 8), (byte)body.Length }.Concat(body).ToArray();
        Assert.True(SnmpProtocol.TryBuildResponse(msg, msg.Length, out var r));
        Assert.Equal(0x30, r[0]);
        Assert.Equal(0x82, r[1]); // phản hồi > 255 byte → length 2 byte
        Assert.Equal(r.Length - 4, (r[2] << 8) | r[3]);
    }

    [Fact]
    public void Malformed_NoReply()
    {
        byte[] good = H(HpRequest);
        // cắt cụt ở mọi độ dài
        for (int n = 0; n < good.Length; n++)
            Assert.False(SnmpProtocol.TryBuildResponse(good, n, out _), $"cắt {n}");
        // thừa byte cuối
        var extra = good.Concat(new byte[] { 0 }).ToArray();
        Assert.False(SnmpProtocol.TryBuildResponse(extra, extra.Length, out _));
        // SNMPv3 (version 3), Set (A3), trap (A4), response (A2)
        foreach (var (idx, val) in new[] { (4, (byte)3), (Array.IndexOf(good, (byte)0xA0), (byte)0xA3), (Array.IndexOf(good, (byte)0xA0), (byte)0xA4), (Array.IndexOf(good, (byte)0xA0), (byte)0xA2) })
        {
            var c = (byte[])good.Clone(); c[idx] = val;
            Assert.False(SnmpProtocol.TryBuildResponse(c, c.Length, out _));
        }
        // length bất định, tag nhiều byte, rác
        Assert.False(SnmpProtocol.TryBuildResponse(H("30800201000400"), 7, out _));
        Assert.False(SnmpProtocol.TryBuildResponse(H("1f8001000000000000"), 9, out _));
        Assert.False(SnmpProtocol.TryBuildResponse(new byte[64], 64, out _));
        Assert.False(SnmpProtocol.TryBuildResponse(Array.Empty<byte>(), 0, out _));
    }

    [Fact]
    public void Oversized_NoReply()
    {
        var big = new byte[1501];
        big[0] = 0x30; big[1] = 0x82; big[2] = 0x05; big[3] = 0xD9;
        Assert.False(SnmpProtocol.TryBuildResponse(big, big.Length, out _));
    }

    [Fact]
    public async Task Loopback_UdpRoundTrip()
    {
        TestSupport.Init();
        await using var resp = new SnmpResponder(0, IPAddress.Loopback);
        resp.Start();
        using var c = new UdpClient();
        byte[] req = H(HpRequest);
        await c.SendAsync(req, req.Length, new IPEndPoint(IPAddress.Loopback, resp.BoundPort));
        using var cts = new CancellationTokenSource(3000);
        var r = await c.ReceiveAsync(cts.Token);
        Assert.Equal("a21c", Convert.ToHexString(r.Buffer).ToLowerInvariant().Substring(26, 4));

        // rác → không có phản hồi
        await c.SendAsync(new byte[] { 1, 2, 3 }, 3, new IPEndPoint(IPAddress.Loopback, resp.BoundPort));
        using var cts2 = new CancellationTokenSource(400);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await c.ReceiveAsync(cts2.Token));
    }

    [Fact]
    public void SnmpPort_InUse_ThrowsSocketException()
    {
        using var holder = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)holder.Client.LocalEndPoint!).Port;
        Assert.Throws<SocketException>(() => new SnmpResponder(port, IPAddress.Loopback));
    }

    [Fact]
    public void FirewallSnmpRule() =>
        Assert.Contains("name=\"PrinterTool SNMP 161\"", Firewall.BuildAddArgs(Firewall.SnmpRuleName, "UDP", 161));

    [Fact]
    public void ParseBidi()
    {
        Assert.False(PrinterOps.ParseBidiOutput("EnableBIDI=False\r\n"));
        Assert.True(PrinterOps.ParseBidiOutput("x\nEnableBIDI=True"));
        Assert.Null(PrinterOps.ParseBidiOutput("nope"));
    }
}
