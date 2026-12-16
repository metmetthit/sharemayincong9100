using PrinterTool.Core.Drivers;
using Xunit;

public class WuBlockedTests
{
    [Theory]
    [InlineData(0, 0, 0, null, 3, false)]
    [InlineData(0, 0, 0, null, 4, true)]
    [InlineData(1, 0, 0, null, 3, true)]
    [InlineData(0, 1, 0, null, 3, true)]
    [InlineData(0, 0, 1, "http://127.0.0.1", 3, true)]
    [InlineData(0, 0, 1, "http://wsus.congty.local:8530", 3, false)]
    [InlineData(0, 0, 0, "http://127.0.0.1", 3, false)]
    public void DecideBlocked_Cases(int dnc, int dis, int use, string? srv, int start, bool blocked) =>
        Assert.Equal(blocked, WindowsUpdateDriverSource.DecideBlocked(dnc, dis, use, srv, start) is not null);
}
