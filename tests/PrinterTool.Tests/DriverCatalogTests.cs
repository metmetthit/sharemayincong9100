using PrinterTool.Core.Devices;
using PrinterTool.Core.Drivers;

namespace PrinterTool.Tests;

public class DriverCatalogTests
{
    private const string Json = @"{
      // comment allowed
      ""version"": 1,
      ""drivers"": [
        { ""id"": ""canon-lbp2900"", ""models"": [""Canon LBP2900""], ""hardwareIds"": [""USBPRINT\\CanonLBP2900*""],
          ""arch"": ""x64"", ""url"": ""https://example.invalid/a.zip"", ""sha256"": ""ABCD"", ""fileType"": ""ZIP"", ""extractArgs"": """" },
        { ""id"": ""x86-one"", ""models"": [""Epson L3110 Series""], ""hardwareIds"": [], ""arch"": ""x86"", ""url"": """", ""sha256"": """", ""fileType"": ""exe"", ""extractArgs"": ""/s /x"" },
      ]
    }";

    private static UsbPrinterDevice Dev(string name, params string[] hw) =>
        new(@"USBPRINT\X\7&1&0&USB001", name, hw, Array.Empty<string>(), 28, true, "Printer");

    [Fact]
    public void Parse_ReadsEntries()
    {
        var c = DriverCatalog.Parse(Json);
        Assert.Equal(1, c.Version);
        Assert.Equal(2, c.Entries.Count);
        var e = c.Entries[0];
        Assert.Equal("canon-lbp2900", e.Id);
        Assert.Equal(@"USBPRINT\CanonLBP2900*", Assert.Single(e.HardwareIds));
        Assert.Equal("amd64", e.NormalizedArch);
        Assert.Equal("zip", e.FileType); // chuẩn hoá chữ thường
        Assert.True(e.HasUrl);
        Assert.False(c.Entries[1].HasUrl);
        Assert.Equal("/s /x", c.Entries[1].ExtractArgs);
    }

    [Fact]
    public void FindForDevice_ByWildcardHardwareId_AndArch()
    {
        var c = DriverCatalog.Parse(Json);
        var found = c.FindForDevice(Dev("Whatever", @"USBPRINT\CanonLBP2900287A"), "amd64");
        Assert.Equal("canon-lbp2900", Assert.Single(found).Id);
        Assert.Empty(c.FindForDevice(Dev("Whatever", @"USBPRINT\CanonLBP2900287A"), "x86")); // sai kiến trúc
    }

    [Fact]
    public void FindForDevice_ByModelName()
    {
        var c = DriverCatalog.Parse(Json);
        Assert.Equal("x86-one", Assert.Single(c.FindForDevice(Dev("EPSON L3110 Series", "zzz"), "x86")).Id);
        Assert.Equal("x86-one", Assert.Single(c.FindByModel("Epson L3110 Series", "x86")).Id);
    }

    [Theory]
    [InlineData("{ \"version\": 2, \"drivers\": [] }")]
    [InlineData("{ \"version\": 1, \"drivers\": [ { \"id\": \"\", \"fileType\": \"zip\" } ] }")]
    [InlineData("{ \"version\": 1, \"drivers\": [ { \"id\": \"a\", \"fileType\": \"rar\" } ] }")]
    [InlineData("{ \"version\": 1, \"drivers\": [ { \"id\": \"a\", \"fileType\": \"zip\" }, { \"id\": \"A\", \"fileType\": \"zip\" } ] }")]
    [InlineData("not json")]
    public void Parse_Invalid_Throws(string json) =>
        Assert.Throws<InvalidDataException>(() => DriverCatalog.Parse(json));

    [Fact]
    public void RepoDriversJson_IsValidAndExamplesHaveNoUrl()
    {
        string? dir = AppContext.BaseDirectory;
        string? path = null;
        while (dir is not null)
        {
            string p = Path.Combine(dir, "drivers.json");
            if (File.Exists(p)) { path = p; break; }
            dir = Path.GetDirectoryName(dir);
        }
        Assert.NotNull(path);
        var c = DriverCatalog.Load(path!);
        Assert.NotEmpty(c.Entries);
        Assert.All(c.Entries, e => Assert.False(e.HasUrl)); // ví dụ: không bịa URL hãng
    }

    [Theory]
    [InlineData("/s /x", new[] { "/s", "/x" })]
    [InlineData("/s /d \"C:\\a b\\c\"", new[] { "/s", "/d", "C:\\a b\\c" })]
    [InlineData("   ", new string[0])]
    public void SplitArgs_RespectsQuotes(string input, string[] expected) =>
        Assert.Equal(expected, DriverDownloader.SplitArgs(input));

    [Fact]
    public void SafeName_StripsDangerousCharacters()
    {
        Assert.Equal("canon_lbp2900", DriverDownloader.SafeName("canon lbp2900"));
        Assert.DoesNotContain("..", DriverDownloader.SafeName("../../evil"));
        Assert.Equal("___", DriverDownloader.SafeName("..."));
        Assert.Equal("pkg", DriverDownloader.SafeName(""));
    }

    [Fact]
    public void ExtractZip_RejectsZipSlip()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "pt_zip_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string zip = Path.Combine(tmp, "evil.zip");
            using (var fs = File.Create(zip))
            using (var za = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
            {
                var e = za.CreateEntry("../evil.txt");
                using var w = new StreamWriter(e.Open());
                w.Write("x");
            }
            string dest = Path.Combine(tmp, "out");
            Directory.CreateDirectory(dest);
            Assert.False(DriverDownloader.ExtractZip(zip, dest));
            Assert.False(File.Exists(Path.Combine(tmp, "evil.txt")));
        }
        finally { Directory.Delete(tmp, true); }
    }

    [Fact]
    public void ExtractZip_ExtractsNormalFiles()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "pt_zip_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            string zip = Path.Combine(tmp, "ok.zip");
            using (var fs = File.Create(zip))
            using (var za = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
            {
                var e = za.CreateEntry("sub/a.inf");
                using var w = new StreamWriter(e.Open());
                w.Write("hello");
            }
            string dest = Path.Combine(tmp, "out");
            Directory.CreateDirectory(dest);
            Assert.True(DriverDownloader.ExtractZip(zip, dest));
            Assert.Equal("hello", File.ReadAllText(Path.Combine(dest, "sub", "a.inf")));
        }
        finally { Directory.Delete(tmp, true); }
    }
}
