using PrinterTool.Core.Network;

namespace PrinterTool.Tests;

public class NetworkProfileTests
{
    [Theory]
    [InlineData("Public\r\n", NetworkCategory.Public)]
    [InlineData("private", NetworkCategory.Private)]
    [InlineData("DomainAuthenticated\n", NetworkCategory.DomainAuthenticated)]
    [InlineData("NetworkCategory : Public", NetworkCategory.Public)]
    [InlineData("\r\n  Private  \r\n", NetworkCategory.Private)]
    [InlineData("", NetworkCategory.Unknown)]
    [InlineData(null, NetworkCategory.Unknown)]
    [InlineData("garbage", NetworkCategory.Unknown)]
    public void Parse(string? s, NetworkCategory expected) => Assert.Equal(expected, NetworkProfile.Parse(s));

    [Fact]
    public void OnlyPublicBlocksClients()
    {
        Assert.True(NetworkProfile.BlocksClients(NetworkCategory.Public));
        Assert.False(NetworkProfile.BlocksClients(NetworkCategory.Private));
        Assert.False(NetworkProfile.BlocksClients(NetworkCategory.DomainAuthenticated));
        Assert.False(NetworkProfile.BlocksClients(NetworkCategory.Unknown));
    }

    [Fact]
    public void Describe_Texts()
    {
        Assert.Contains("Public", NetworkProfile.Describe(NetworkCategory.Public));
        Assert.Contains("KHÔNG", NetworkProfile.Describe(NetworkCategory.Public));
        Assert.Contains("OK", NetworkProfile.Describe(NetworkCategory.Private));
        Assert.Contains("OK", NetworkProfile.Describe(NetworkCategory.DomainAuthenticated));
    }

    [Fact]
    public void Summary_ShowsNetworkCategory()
    {
        var s = PrinterTool.Core.Diagnostics.SummaryFormatter.Format(new(DateTime.Now, "v", "M", "W", true, "x",
            Array.Empty<PrinterTool.Core.Diagnostics.SharedPrinterLine>(), Array.Empty<string>(), null, Array.Empty<string>(), Array.Empty<string>(), "Public — máy trạm sẽ KHÔNG kết nối được"));
        Assert.Contains("Loại mạng Windows: Public", s);
    }
}

public class NetworkCategorySetTests
{
    [Theory]
    [InlineData(NetworkCategory.Public, NetworkCategory.Private, NetworkProfile.SetDecision.Apply)]
    [InlineData(NetworkCategory.Private, NetworkCategory.Public, NetworkProfile.SetDecision.Apply)]
    [InlineData(NetworkCategory.Private, NetworkCategory.Private, NetworkProfile.SetDecision.NoChange)]
    [InlineData(NetworkCategory.DomainAuthenticated, NetworkCategory.Private, NetworkProfile.SetDecision.NoChange)]
    [InlineData(NetworkCategory.DomainAuthenticated, NetworkCategory.Public, NetworkProfile.SetDecision.NoChange)]
    [InlineData(NetworkCategory.Unknown, NetworkCategory.Private, NetworkProfile.SetDecision.Apply)]
    [InlineData(NetworkCategory.Public, NetworkCategory.DomainAuthenticated, NetworkProfile.SetDecision.NotAllowed)]
    [InlineData(NetworkCategory.Public, NetworkCategory.Unknown, NetworkProfile.SetDecision.NotAllowed)]
    public void DecideSet(NetworkCategory cur, NetworkCategory target, NetworkProfile.SetDecision exp) =>
        Assert.Equal(exp, NetworkProfile.DecideSet(cur, target));

    [Fact]
    public void Verify_RequiresTarget_DomainIsOk()
    {
        Assert.True(NetworkProfile.Verify(NetworkCategory.Private, NetworkCategory.Private));
        Assert.False(NetworkProfile.Verify(NetworkCategory.Private, NetworkCategory.Public));
        Assert.False(NetworkProfile.Verify(NetworkCategory.Public, NetworkCategory.Unknown));
        Assert.True(NetworkProfile.Verify(NetworkCategory.Private, NetworkCategory.DomainAuthenticated));
    }

    private static AdapterInfo Ad(bool dhcp) => new("Ethernet 3", 1, "AA", "192.168.1.94", 24, "255.255.255.0", "192.168.1.1", new[] { "8.8.8.8" }, dhcp);

    [Fact]
    public void Summary_StaticPrivate_IsOk()
    {
        var (t, l) = NetworkSummary.Format(Ad(false), NetworkCategory.Private);
        Assert.Equal("IP máy này: 192.168.1.94 (IP tĩnh) · Loại mạng: Private — chỉnh ở tab Mạng", t);
        Assert.Equal(NetworkSummary.Level.Ok, l);
    }

    [Fact]
    public void Summary_DhcpWarn_PublicBad_NullUnknown()
    {
        Assert.Equal(NetworkSummary.Level.Warn, NetworkSummary.Format(Ad(true), NetworkCategory.Private).Level);
        Assert.Contains("DHCP", NetworkSummary.Format(Ad(true), NetworkCategory.Private).Text);
        Assert.Equal(NetworkSummary.Level.Bad, NetworkSummary.Format(Ad(false), NetworkCategory.Public).Level);
        Assert.Equal(NetworkSummary.Level.Unknown, NetworkSummary.Format(null, NetworkCategory.Unknown).Level);
    }
}
