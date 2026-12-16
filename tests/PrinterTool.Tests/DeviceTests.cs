using PrinterTool.Core.Devices;
using PrinterTool.Core.Printing;

namespace PrinterTool.Tests;

public class DeviceTests
{
    private static UsbPrinterDevice Dev(string id, string name, string cls = "Printer", uint err = 0, params string[] hw) =>
        new(id, name, hw, Array.Empty<string>(), err, true, cls);

    [Fact]
    public void IsPrinterDevice_FiltersVirtualQueues()
    {
        Assert.True(UsbPrinterWatcher.IsPrinterDevice(Dev(@"USBPRINT\HPHP_LASERJET_M14-M17\7&284CB497&0&USB009", "HP", "")));
        Assert.True(UsbPrinterWatcher.IsPrinterDevice(Dev(@"USB\VID_04A9&PID_2676\ABC", "Canon", "Printer")));
        Assert.False(UsbPrinterWatcher.IsPrinterDevice(Dev(@"SWD\PRINTENUM\WSD-6AF8", "IPP", "Printer")));
        Assert.False(UsbPrinterWatcher.IsPrinterDevice(Dev(@"USB\VID_1&PID_2\1", "Mouse", "HIDClass")));
    }

    [Fact]
    public void PortSuffix_FromInstanceId()
    {
        var d = Dev(@"USBPRINT\HPHP_LASERJET_M14-M17\7&284CB497&0&USB009", "HP");
        Assert.Equal("USB009", d.PortSuffixFromInstanceId);
        Assert.Null(Dev(@"USB\VID_04A9&PID_2676\ABC", "x").PortSuffixFromInstanceId);
    }

    [Fact]
    public void StatusAndVidPid()
    {
        var d = Dev(@"USB\VID_04a9&PID_2676\ABC", "Canon", err: 28, hw: new[] { @"USB\VID_04A9&PID_2676&REV_0100" });
        Assert.True(d.NeedsDriver);
        Assert.Equal("Chưa có driver", d.StatusText);
        Assert.Equal("VID_04A9&PID_2676", d.VidPid);
    }

    [Fact]
    public void FindQueue_ByPortThenByDriverName()
    {
        var dev = Dev(@"USBPRINT\CANONLBP2900\6&344F3F4B&0&USB025", "Canon LBP2900", hw: new[] { @"USBPRINT\CanonLBP2900287A" });
        var printers = new[]
        {
            new PrinterInfo("EPSON L3110", "EPSON L3110 Series", "USB024", false, false, 0, true, false),
            new PrinterInfo("Canon LBP2900", "Canon LBP2900", "USB025", false, false, 0, true, false),
        };
        Assert.Equal("Canon LBP2900", DeviceQueueMatcher.FindQueue(dev, printers)?.Name);

        // Không có cổng khớp (registry/hậu tố khác) → khớp theo tên driver nằm trong tên/HWID thiết bị.
        var dev2 = Dev(@"USBPRINT\CANONLBP2900\6&1&0&XYZ", "Canon LBP2900", hw: new[] { @"USBPRINT\CanonLBP2900287A" });
        Assert.Equal("Canon LBP2900", DeviceQueueMatcher.FindQueue(dev2, printers)?.Name);

        var none = Dev(@"USBPRINT\OTHER\6&1&0&XYZ", "Unknown Thing");
        Assert.Null(DeviceQueueMatcher.FindQueue(none, printers));
    }
}
