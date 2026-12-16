using PrinterTool.Core.Server;

namespace PrinterTool.Tests;

public class ServerConfigTests
{
    [Fact]
    public void RoundTrip_PreservesEntries_AndUsesCamelCase()
    {
        var src = new List<ServerEntry>
        {
            new() { PrinterName = "Canon LBP2900", Port = 9100, Enabled = true },
            new() { PrinterName = "EPSON L120 (Tầng 2)", Port = 9101, Enabled = false },
        };
        string json = ServerConfig.Serialize(src);
        Assert.Contains("\"printerName\"", json);
        Assert.Contains("Tầng 2", json); // không escape tiếng Việt
        var back = ServerConfig.Parse(json);
        Assert.Equal(2, back.Count);
        Assert.Equal("EPSON L120 (Tầng 2)", back[1].PrinterName);
        Assert.Equal(9101, back[1].Port);
        Assert.False(back[1].Enabled);
    }

    [Fact]
    public void Parse_AcceptsSpecExample_AndCaseInsensitiveKeys()
    {
        var l = ServerConfig.Parse("""[{ "printerName": "A", "port": 9100, "enabled": true }, {"PrinterName":"B","Port":9105}]""");
        Assert.Equal(2, l.Count);
        Assert.True(l[1].Enabled); // mặc định bật
    }

    [Theory]
    [InlineData("""[{"printerName":"","port":9100,"enabled":true}]""")]
    [InlineData("""[{"printerName":"A","port":0,"enabled":true}]""")]
    [InlineData("""[{"printerName":"A","port":70000,"enabled":true}]""")]
    [InlineData("""[{"printerName":"A","port":9180,"enabled":true}]""")]
    [InlineData("""[{"printerName":"A","port":9181,"enabled":true}]""")]
    [InlineData("""[{"printerName":"A","port":9190,"enabled":true}]""")]
    [InlineData("""[{"printerName":"A","port":9190,"enabled":false}]""")]
    [InlineData("""[{"printerName":"A","port":9100,"enabled":true},{"printerName":"B","port":9100,"enabled":true}]""")]
    [InlineData("not json")]
    public void Parse_RejectsInvalid(string json) => Assert.Throws<InvalidDataException>(() => ServerConfig.Parse(json));

    [Fact]
    public void SuggestPort_SkipsWebPrintPort()
    {
        // 9100..9189 đã dùng trừ 9180/9181/9190 (dành riêng) → gợi ý phải nhảy qua 9190 sang 9191.
        var used = Enumerable.Range(9100, 90);
        Assert.Equal(9191, ServerConfig.SuggestPort(used));
        Assert.NotEqual(ServerConstants.WebPrintPort, ServerConfig.SuggestPort(Enumerable.Range(9100, 90).Concat(new[] { 9191 })));
        Assert.Equal(9190, ServerConstants.WebPrintPort);
    }

    [Fact]
    public void Parse_AllowsDuplicatePortWhenOneDisabled() =>
        Assert.Equal(2, ServerConfig.Parse("""[{"printerName":"A","port":9100,"enabled":true},{"printerName":"B","port":9100,"enabled":false}]""").Count);

    [Fact]
    public void SaveLoad_File_RoundTrip()
    {
        string path = Path.Combine(Path.GetTempPath(), "ptool-" + Guid.NewGuid().ToString("N"), "server.json");
        try
        {
            ServerConfig.Save(new[] { new ServerEntry { PrinterName = "X", Port = 9102 } }, path);
            var l = ServerConfig.Load(path);
            Assert.Single(l);
            Assert.Equal(9102, l[0].Port);
            Assert.Empty(ServerConfig.Load(path + ".missing"));
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch (IOException) { } }
    }

    [Theory]
    [InlineData(new int[0], 9100)]
    [InlineData(new[] { 9100 }, 9101)]
    [InlineData(new[] { 9100, 9101, 9103 }, 9102)]
    public void SuggestPort_PicksNextFree(int[] used, int expected) => Assert.Equal(expected, ServerConfig.SuggestPort(used));

    [Fact]
    public void SuggestPort_SkipsReserved() =>
        Assert.Equal(9182, ServerConfig.SuggestPort(Enumerable.Range(9100, 80)));
}
