using System.Net;
using System.Net.Sockets;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Tests;

internal static class TestSupport
{
    static TestSupport() => Logger.Instance.WriteToFile = false;

    public static void Init() { /* kích hoạt static ctor */ }

    public static async Task<bool> WaitUntilAsync(Func<bool> cond, int timeoutMs = 5000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < end)
        {
            if (cond()) return true;
            await Task.Delay(20);
        }
        return cond();
    }

    public static async Task<TcpClient> ConnectAsync(int port)
    {
        var c = new TcpClient();
        await c.ConnectAsync(IPAddress.Loopback, port);
        return c;
    }
}
