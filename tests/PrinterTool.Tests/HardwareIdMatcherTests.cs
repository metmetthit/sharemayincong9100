using PrinterTool.Core.Devices;
using PrinterTool.Core.Drivers;

namespace PrinterTool.Tests;

public class HardwareIdMatcherTests
{
    [Theory]
    [InlineData(@"USBPRINT\CanonLBP2900*", @"USBPRINT\CanonLBP2900287A", true)]
    [InlineData(@"usbprint\canonlbp2900*", @"USBPRINT\CanonLBP2900287A", true)]
    [InlineData(@"USBPRINT\CanonLBP2900287A", @"USBPRINT\CanonLBP2900287A", true)]
    [InlineData(@"USBPRINT\CanonLBP2900287A", @"USBPRINT\CanonLBP2900287B", false)]
    [InlineData(@"USBPRINT\CanonLBP2900?87A", @"USBPRINT\CanonLBP2900287A", true)]
    [InlineData(@"USBPRINT\CanonLBP2900?", @"USBPRINT\CanonLBP2900287A", false)]
    [InlineData(@"*LBP2900*", @"USBPRINT\CanonLBP2900287A", true)]
    [InlineData(@"USBPRINT\Epson*", @"USBPRINT\CanonLBP2900287A", false)]
    [InlineData(@"USBPRINT\A.B", @"USBPRINT\AxB", false)] // '.' không phải wildcard
    [InlineData(@"USBPRINT\A(1)*", @"USBPRINT\A(1)zz", true)] // ký tự regex được escape
    [InlineData("", "x", false)]
    public void WildcardMatch(string pattern, string id, bool expected) =>
        Assert.Equal(expected, HardwareIdMatcher.WildcardMatch(pattern, id));

    [Fact]
    public void AnyWildcardMatch_ChecksAllPairs()
    {
        Assert.True(HardwareIdMatcher.AnyWildcardMatch(new[] { "Nope", @"USBPRINT\Canon*" }, new[] { "X", @"USBPRINT\CanonLBP6030" }));
        Assert.False(HardwareIdMatcher.AnyWildcardMatch(new[] { "Nope" }, new[] { "X" }));
    }

    [Fact]
    public void ExactMatch_IgnoresCaseAndSpaces() =>
        Assert.True(HardwareIdMatcher.ExactMatch(@" usbprint\foo ", @"USBPRINT\FOO"));

    private static UsbPrinterDevice Dev(string name, string[] hw, string[]? compat = null) =>
        new(@"USBPRINT\X\7&1&0&USB001", name, hw, compat ?? Array.Empty<string>(), 28, true, "Printer");

    [Fact]
    public void DriverLibrary_PrefersHardwareIdThenCompatibleThenModel()
    {
        var models = InfParser.ParseText(InfParserTests.SampleInf, "c.inf");
        var dev = Dev("Canon LBP2900", new[] { @"USBPRINT\CanonLBP2900287A" });
        var matches = DriverLibrary.Match(models, dev, "amd64");
        Assert.NotEmpty(matches);
        Assert.Equal(MatchKind.HardwareId, matches[0].Kind);
        Assert.Equal("amd64", matches[0].Model.Architecture); // x86 bị loại trên máy amd64
        Assert.DoesNotContain(matches, m => m.Model.Architecture == "x86");

        var onlyCompat = Dev("Unknown", new[] { "other" }, new[] { @"USBPRINT\AcmeP100" });
        var m2 = DriverLibrary.Match(models, onlyCompat, "amd64");
        Assert.Equal(MatchKind.CompatibleId, Assert.Single(m2).Kind);

        var byName = Dev("Generic Printer", new[] { "nothing" });
        var m3 = DriverLibrary.Match(models, byName, "amd64");
        Assert.Contains(m3, m => m.Kind == MatchKind.ModelName && m.Model.ModelName == "Generic Printer");
    }

    [Fact]
    public void DriverLibrary_X86Machine_PicksX86Section()
    {
        var models = InfParser.ParseText(InfParserTests.SampleInf, "c.inf");
        var dev = Dev("Canon LBP2900", new[] { @"USBPRINT\CanonLBP2900287A" });
        var m = DriverLibrary.Match(models, dev, "x86");
        Assert.Equal("x86", Assert.Single(m).Model.Architecture);
    }
}
