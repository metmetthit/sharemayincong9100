using PrinterTool.Core.Drivers;

namespace PrinterTool.Tests;

public class UpdateCatalogTests
{
    private const string Sample = """
        <table><tr id="x_header"><th>h</th></tr>
        <tr id="536825ec-81b1-45cd-8746-cf2e3891aaa5_R0">
          <td class="a" id="536825ec-81b1-45cd-8746-cf2e3891aaa5_C0_R0"></td><td class="b">
            <a id='536825ec-81b1-45cd-8746-cf2e3891aaa5_link' onclick='goToDetails("536825ec-81b1-45cd-8746-cf2e3891aaa5");'>
              Marvell - Printers - HP LaserJet P1006
            </a></td><td>Windows Server 2003, Windows Vista, Windows 7</td><td>Drivers (Printers)</td><td>4/14/2013</td><td>n/a</td>
          <td><span id="536825ec-81b1-45cd-8746-cf2e3891aaa5_size">6.6 MB</span> <span class="noDisplay">6967023</span></td>
          <td><input id="536825ec-81b1-45cd-8746-cf2e3891aaa5" type="button" value='Download' /></td>
        </tr><tr id="9618176f-d529-4790-9713-458446786576_R1">
          <td></td><td><a id='9618176f-d529-4790-9713-458446786576_link'>Marvell driver update for HP LaserJet P1006</a></td>
          <td>Windows 8.1 and later drivers
          , Windows 10 Creators Update and Later Servicing Drivers</td><td>Drivers (Printers)</td><td>4/14/2013</td><td>n/a</td>
          <td><span>6.6 MB</span></td><td></td></tr></table>
        """;

    [Fact]
    public void ParseSearchResults_RealShape()
    {
        var r = UpdateCatalogDriverSource.ParseSearchResults(Sample);
        Assert.Equal(2, r.Count);
        Assert.Equal("536825ec-81b1-45cd-8746-cf2e3891aaa5", r[0].UpdateId);
        Assert.Equal("Marvell - Printers - HP LaserJet P1006", r[0].Title);
        Assert.Equal("Drivers (Printers)", r[0].Classification);
        Assert.Equal(new DateTime(2013, 4, 14), r[0].LastUpdated);
        Assert.Equal("6.6 MB", r[0].Size);
        Assert.Contains("Windows 10 Creators", r[1].Products);
    }

    [Fact]
    public void ParseSearchResults_EmptyOrGarbage() => Assert.Empty(UpdateCatalogDriverSource.ParseSearchResults("<html>không có kết quả</html>"));

    [Fact]
    public void ParseDownloadUrls_AndForm()
    {
        const string js = "downloadInformation[0].files[0].url = 'https://catalog.s.download.windowsupdate.com/c/x/a.cab';\ndownloadInformation[0].files[1].url = 'https://evil.example.com/b.cab';";
        var urls = UpdateCatalogDriverSource.ParseDownloadUrls(js);
        Assert.Equal(2, urls.Count);
        Assert.Equal("updateIDs=%5B%7B%22size%22%3A0%2C%22languages%22%3A%22%22%2C%22uidInfo%22%3A%22abc%22%2C%22updateID%22%3A%22abc%22%7D%5D",
            UpdateCatalogDriverSource.BuildDownloadForm("abc"));
    }

    [Theory]
    [InlineData("https://catalog.s.download.windowsupdate.com/c/a.cab", true)]
    [InlineData("https://download.windowsupdate.com/a.cab", true)]
    [InlineData("https://windowsupdate.com/a.cab", true)]
    [InlineData("http://download.windowsupdate.com/a.cab", false)]
    [InlineData("https://evil.com/download.windowsupdate.com/a.cab", false)]
    [InlineData("https://download.windowsupdate.com.evil.com/a.cab", false)]
    [InlineData("https://notwindowsupdate.com/a.cab", false)]
    [InlineData("https://download.windowsupdate.com:8443/a.cab", false)]
    [InlineData("ftp://download.windowsupdate.com/a.cab", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void HostWhitelist(string? url, bool ok) => Assert.Equal(ok, UpdateCatalogDriverSource.IsAllowedDownloadUrl(url));

    [Fact]
    public void SearchTerms_SpecificFirst_DropsGeneric()
    {
        var t = UpdateCatalogDriverSource.SearchTerms(new[] { "USBPRINT\\Hewlett-PackardHP_LaBB7B", "Hewlett-PackardHP_LaBB7B" }, new[] { "USB\\Class_07&SubClass_01", "1284_CID_HP_LJ_P1006", "usbprint\\hewlett-packardhp_labb7b" });
        Assert.Equal(new[] { "USBPRINT\\Hewlett-PackardHP_LaBB7B", "Hewlett-PackardHP_LaBB7B", "1284_CID_HP_LJ_P1006" }, t.ToArray());
    }

    [Fact]
    public void Rank_PrefersDriverClass_MatchingTitle_RightArch_Newest()
    {
        var rows = new[]
        {
            new CatalogUpdate("1", "Marvell - Printers - HP LaserJet P1006", "Windows 7", "Drivers (Printers)", new DateTime(2013, 4, 1), "n/a", "6 MB"),
            new CatalogUpdate("2", "Marvell driver update for HP LaserJet P1006", "Windows 8.1 and later drivers, Windows 10", "Drivers (Printers)", new DateTime(2013, 4, 14), "n/a", "6 MB"),
            new CatalogUpdate("3", "HP LaserJet P1006 x86 update", "Windows 10", "Drivers (Printers)", new DateTime(2020, 1, 1), "1", "6 MB"),
            new CatalogUpdate("4", "HP LaserJet P1006 security", "Windows 10", "Security Updates", new DateTime(2024, 1, 1), "1", "1 MB"),
            new CatalogUpdate("5", "Totally unrelated scanner", "Windows 10", "Drivers (Scanners)", new DateTime(2024, 1, 1), "1", "1 MB"),
        };
        var r64 = UpdateCatalogDriverSource.Rank(rows, "HP LaserJet P1006", "amd64", 19045);
        Assert.Equal("2", r64[0].UpdateId);
        Assert.DoesNotContain(r64, u => u.UpdateId == "4");
        Assert.True(r64.FindIndex(u => u.UpdateId == "3") > r64.FindIndex(u => u.UpdateId == "2"));
        var r86 = UpdateCatalogDriverSource.Rank(rows, "HP LaserJet P1006", "x86", 19045);
        Assert.True(r86.FindIndex(u => u.UpdateId == "3") < r64.Count); // x86 không bị phạt
    }
}
