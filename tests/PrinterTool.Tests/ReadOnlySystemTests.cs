using PrinterTool.Core.Devices;
using PrinterTool.Core.Printing;

namespace PrinterTool.Tests;

/// <summary>Chỉ ĐỌC hệ thống (WMI / winspool) — không đổi máy in, driver hay cổng.</summary>
public class ReadOnlySystemTests
{
    [Fact]
    public async Task ListPrinters_And_PaperSizes_And_DefaultPaper_DoNotThrow()
    {
        var printers = await PrinterOps.ListPrintersAsync();
        foreach (var p in printers.Where(p => p.Name.Length > 0).Take(5))
        {
            var sizes = await PrinterOps.GetPaperSizesAsync(p.Name);
            Assert.All(sizes, s => Assert.True(s.WidthMm >= 0));
            _ = await PrinterOps.ReadPaperAsync(p.Name);
            _ = PrinterOps.ReadEffectivePaperSize(p.Name);
        }
    }

    [Fact]
    public async Task ScanUsbPrinters_DoesNotThrow()
    {
        var devices = await UsbPrinterWatcher.ScanAsync();
        Assert.All(devices, d => Assert.False(string.IsNullOrEmpty(d.PnpDeviceId)));
    }
}
