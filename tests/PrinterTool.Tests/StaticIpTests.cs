using System.Net;
using PrinterTool.Core.Network;

namespace PrinterTool.Tests;

public class StaticIpTests
{
    [Theory]
    [InlineData("192.168.1.200", "255.255.255.0", "192.168.1.1")]
    [InlineData("10.0.5.77", "255.255.0.0", "10.0.0.1")]
    [InlineData("192.168.1.130", "255.255.255.128", "192.168.1.129")]
    public void Validate_Ok(string ip, string mask, string gw) => Assert.Empty(StaticIpManager.Validate(ip, mask, gw));

    [Theory]
    [InlineData("192.168.1", "255.255.255.0", "192.168.1.1")]                 // sai cú pháp
    [InlineData("192.168.1.300", "255.255.255.0", "192.168.1.1")]
    [InlineData("192.168.1.5", "255.0.255.0", "192.168.1.1")]                 // mask không liên tục
    [InlineData("192.168.1.5", "0.0.0.0", "192.168.1.1")]
    [InlineData("192.168.2.5", "255.255.255.0", "192.168.1.1")]               // khác subnet
    [InlineData("192.168.1.0", "255.255.255.0", "192.168.1.1")]               // network
    [InlineData("192.168.1.255", "255.255.255.0", "192.168.1.1")]             // broadcast
    [InlineData("192.168.1.1", "255.255.255.0", "192.168.1.1")]               // = gateway
    [InlineData("0.1.2.3", "255.0.0.0", "0.1.2.4")]
    [InlineData("127.0.0.5", "255.0.0.0", "127.0.0.1")]
    [InlineData("169.254.3.4", "255.255.0.0", "169.254.0.1")]
    [InlineData("224.0.0.5", "240.0.0.0", "224.0.0.1")]
    [InlineData("192.168.1.5", "255.255.255.0", "")]
    [InlineData("1.2.3.4'; calc", "255.255.255.0", "1.2.3.1")]
    public void Validate_Rejects(string ip, string mask, string gw) => Assert.NotEmpty(StaticIpManager.Validate(ip, mask, gw));

    [Theory]
    [InlineData("255.255.255.0", true)]
    [InlineData("255.255.254.0", true)]
    [InlineData("255.255.255.252", true)]
    [InlineData("255.0.255.0", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("255.255.255.1", false)]
    public void ContiguousMask(string m, bool ok) => Assert.Equal(ok, StaticIpManager.IsContiguousMask(IPAddress.Parse(m)));

    [Fact]
    public void PrefixMask_RoundTrip()
    {
        for (int p = 1; p <= 31; p++) Assert.Equal(p, StaticIpManager.MaskToPrefix(StaticIpManager.PrefixToMask(p)));
        Assert.Equal("255.255.255.0", StaticIpManager.PrefixToMask(24).ToString());
    }

    [Fact]
    public void Candidates_Are200to250_ExcludingSelfAndGateway()
    {
        var c = StaticIpManager.CandidateIps(IPAddress.Parse("192.168.1.210"), IPAddress.Parse("255.255.255.0"), IPAddress.Parse("192.168.1.1"));
        Assert.Equal(50, c.Count); // 51 - chính IP máy
        Assert.DoesNotContain(IPAddress.Parse("192.168.1.210"), c);
        Assert.Equal("192.168.1.200", c[0].ToString());
        var gwIn = StaticIpManager.CandidateIps(IPAddress.Parse("192.168.1.5"), IPAddress.Parse("255.255.255.0"), IPAddress.Parse("192.168.1.201"));
        Assert.DoesNotContain(IPAddress.Parse("192.168.1.201"), gwIn);
    }

    [Fact]
    public void Candidates_RespectSmallSubnet()
    {
        // /25: .128-.255 → chỉ .200-.250 nằm trong; /26 (.64-.127) thì không có ứng viên
        Assert.Equal(51, StaticIpManager.CandidateIps(IPAddress.Parse("192.168.1.130"), IPAddress.Parse("255.255.255.128"), IPAddress.Parse("192.168.1.129")).Count);
        Assert.Empty(StaticIpManager.CandidateIps(IPAddress.Parse("192.168.1.70"), IPAddress.Parse("255.255.255.192"), IPAddress.Parse("192.168.1.65")));
    }

    [Fact]
    public void Dns_FallsBackToGateway()
    {
        Assert.Equal(new[] { "192.168.1.1" }, StaticIpManager.EffectiveDns(null, "192.168.1.1"));
        Assert.Equal(new[] { "8.8.8.8", "1.1.1.1" }, StaticIpManager.EffectiveDns(new[] { "8.8.8.8", "bad", "1.1.1.1", "8.8.8.8" }, "192.168.1.1"));
    }

    [Fact]
    public void Netsh_SetAddress_ExactString() =>
        Assert.Equal("interface ipv4 set address name=\"Ethernet 2\" source=static address=192.168.1.200 mask=255.255.255.0 gateway=192.168.1.1 gwmetric=1",
            StaticIpManager.BuildSetAddressArgs("Ethernet 2", "192.168.1.200", "255.255.255.0", "192.168.1.1"));

    [Fact]
    public void Netsh_Dns_ExactStrings()
    {
        Assert.Equal("interface ipv4 set dnsservers name=\"Wi-Fi\" source=static address=8.8.8.8 register=primary validate=no",
            StaticIpManager.BuildSetDnsArgs("Wi-Fi", "8.8.8.8"));
        Assert.Equal("interface ipv4 add dnsservers name=\"Wi-Fi\" address=1.1.1.1 index=2 validate=no",
            StaticIpManager.BuildAddDnsArgs("Wi-Fi", "1.1.1.1", 2));
        Assert.Equal("interface ipv4 set address name=\"Wi-Fi\" source=dhcp", StaticIpManager.BuildDhcpAddressArgs("Wi-Fi"));
        Assert.Equal("interface ipv4 set dnsservers name=\"Wi-Fi\" source=dhcp", StaticIpManager.BuildDhcpDnsArgs("Wi-Fi"));
    }

    [Fact]
    public void Netsh_VietnameseAlias_AndMultipleDns()
    {
        var cmds = StaticIpManager.BuildStaticCommands(new StaticIpConfig("Mạng cục bộ", "10.0.0.200", "255.255.255.0", "10.0.0.1",
            new[] { "8.8.8.8", "8.8.4.4", "1.1.1.1" }));
        Assert.Equal(4, cmds.Count);
        Assert.Contains("name=\"Mạng cục bộ\"", cmds[0]);
        Assert.Contains("index=2", cmds[2]);
        Assert.Contains("index=3", cmds[3]);
    }

    [Fact]
    public void Netsh_NoDns_UsesGateway()
    {
        var cmds = StaticIpManager.BuildStaticCommands(new StaticIpConfig("Ethernet", "10.0.0.200", "255.255.255.0", "10.0.0.1", Array.Empty<string>()));
        Assert.Equal(2, cmds.Count);
        Assert.Contains("address=10.0.0.1 register=primary", cmds[1]);
    }

    [Theory]
    [InlineData("a\"b")]
    [InlineData("")]
    [InlineData("a\nb")]
    public void Netsh_RejectsBadAlias(string alias) =>
        Assert.Throws<ArgumentException>(() => StaticIpManager.BuildSetAddressArgs(alias, "10.0.0.2", "255.255.255.0", "10.0.0.1"));

    [Fact]
    public void Netsh_RejectsNonIpArguments() =>
        Assert.Throws<ArgumentException>(() => StaticIpManager.BuildSetAddressArgs("E", "10.0.0.2 & calc", "255.255.255.0", "10.0.0.1"));

    [Fact]
    public async Task ReadOnly_PrimaryAdapterAndArp_DoNotThrow()
    {
        var a = await StaticIpManager.GetPrimaryAdapterAsync();
        if (a is not null) Assert.Empty(StaticIpManager.Validate(a.Ip, a.Mask, a.Gateway).Where(e => !e.Contains("network") && !e.Contains("broadcast")));
        _ = StaticIpManager.ReadArpTable();
    }
}
