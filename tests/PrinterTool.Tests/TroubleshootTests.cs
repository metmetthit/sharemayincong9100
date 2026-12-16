using PrinterTool.Core.Troubleshoot;

namespace PrinterTool.Tests;

public class TroubleshootTests
{
    [Theory]
    [InlineData("HP LaserJet P1006, 61", "HP LaserJet P1006", 61)]
    [InlineData("Brother DCP-7060D Printer, 5", "Brother DCP-7060D Printer", 5)]
    [InlineData("Máy in, có phẩy, 12", "Máy in, có phẩy", 12)]
    public void ParseJobName(string n, string printer, int id)
    {
        var r = PrintQueueLogic.ParseJobName(n);
        Assert.Equal((printer, id), r!.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no comma")]
    [InlineData("Printer, abc")]
    public void ParseJobName_Invalid(string? n) => Assert.Null(PrintQueueLogic.ParseJobName(n));

    [Theory]
    [InlineData("Mạng - 192.168.1.145 - 10:30:05", "192.168.1.145")]
    [InlineData("Mạng - 10.0.0.2:51234 - 09:00:00", "10.0.0.2")]
    [InlineData("Microsoft Word - a.docx", null)]
    [InlineData(null, null)]
    public void ClientIp(string? doc, string? ip) => Assert.Equal(ip, PrintQueueLogic.ClientIpFromDocument(doc));

    [Fact]
    public void Sender_Fallbacks()
    {
        Assert.Equal("192.168.1.145", PrintQueueLogic.Sender("Mạng - 192.168.1.145 - 10:30:05", "\\\\PC", "u"));
        Assert.Equal("PC1", PrintQueueLogic.Sender("a.docx", "\\\\PC1", "user"));
        Assert.Equal("user", PrintQueueLogic.Sender("a.docx", "", "user"));
    }

    [Theory]
    [InlineData(3u, 2u, false, false, "Sẵn sàng", HealthLevel.Ok)]
    [InlineData(4u, 2u, false, false, "Đang in", HealthLevel.Busy)]
    [InlineData(3u, 2u, true, false, "Offline (Use Printer Offline)", HealthLevel.Warn)]
    [InlineData(3u, 2u, false, true, "Tạm dừng", HealthLevel.Warn)]
    [InlineData(7u, 2u, false, false, "Offline", HealthLevel.Warn)]
    [InlineData(3u, 4u, false, false, "Hết giấy", HealthLevel.Bad)]
    [InlineData(4u, 8u, true, false, "Kẹt giấy", HealthLevel.Bad)]
    [InlineData(3u, 3u, false, false, "Sắp hết giấy", HealthLevel.Warn)]
    [InlineData(3u, 9u, false, false, "Offline", HealthLevel.Warn)]
    [InlineData(99u, 0u, false, false, "Lỗi", HealthLevel.Bad)]
    public void StatusText(uint ps, uint err, bool off, bool paused, string text, HealthLevel level)
        => Assert.Equal((text, level), PrintQueueLogic.StatusText(ps, err, off, paused));

    [Fact]
    public void RefreshGuard_NoOverlap_AndStop()
    {
        var g = new RefreshGuard();
        Assert.True(g.TryEnter());
        Assert.False(g.TryEnter());
        g.Release();
        Assert.True(g.TryEnter());
        g.Release();
        g.Stop();
        Assert.False(g.TryEnter());
        g.Start();
        Assert.True(g.TryEnter());
    }
}
