using PrinterTool.Core.Devices;
using PrinterTool.Core.Drivers;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Printing;

namespace PrinterTool.Core.Workflow;

public sealed record OneTouchResult(DriverSetupResult Driver, PaperSetResult? Paper, TestPageResult? TestPage)
{
    public bool Success => Driver.Success && (Paper?.Ok ?? true) && (TestPage?.Ok ?? true);
}

/// <summary>1 chạm cho thiết bị USB: cài driver → set A4 (trừ bill/tem) → in trang thử.</summary>
public sealed class OneTouchService
{
    public bool SetA4 { get; set; } = true;
    public bool PrintTestPage { get; set; } = true;
    public DriverSetupService DriverSetup { get; } = new();

    public async Task<OneTouchResult> RunAsync(UsbPrinterDevice device, CancellationToken ct = default)
    {
        var log = Logger.Instance;
        var drv = await DriverSetup.SetupAsync(device, ct).ConfigureAwait(false);
        if (!drv.Success || drv.QueueName is null)
            return new OneTouchResult(drv, null, null);

        log.Info(drv.Message);
        PaperSetResult? paper = null;
        TestPageResult? test = null;

        if (SetA4)
        {
            paper = await PrinterOps.SetA4Async(drv.QueueName, drv.DriverName, ct).ConfigureAwait(false);
            if (paper.Ok) log.Info(paper.Message); else log.Error(paper.Message);
        }
        if (PrintTestPage)
        {
            log.Info($"Đang in trang thử trên '{drv.QueueName}'...");
            test = await PrinterOps.PrintTestPageAsync(drv.QueueName, ct).ConfigureAwait(false);
            if (test.Ok) log.Info(test.Message); else log.Error(test.Message);
        }
        return new OneTouchResult(drv, paper, test);
    }
}
