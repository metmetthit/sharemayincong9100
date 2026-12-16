namespace PrinterTool.Core.Printing;

public sealed record PaperSizeInfo(short Id, string Name, double WidthMm, double HeightMm)
{
    public bool IsA4 => Id == 9 || string.Equals(Name, "A4", StringComparison.OrdinalIgnoreCase)
                        || (Math.Abs(WidthMm - 210) <= 2 && Math.Abs(HeightMm - 297) <= 2);
}

public sealed record PrinterInfo(
    string Name,
    string DriverName,
    string PortName,
    bool IsDefault,
    bool WorkOffline,
    uint PrinterStatus,
    bool IsLocal,
    bool IsNetwork)
{
    public bool IsUsbPort => PortName.StartsWith("USB", StringComparison.OrdinalIgnoreCase);
}

public enum PaperSetOutcome { AlreadyA4, SetByPowerShell, SetByWinspool, SkippedReceiptLabel, Failed }

public sealed record PaperSetResult(PaperSetOutcome Outcome, string Message)
{
    public bool Ok => Outcome != PaperSetOutcome.Failed;
}

public enum TestPageOutcome { Printed, Spooling, JobError, NoJobSeen, Failed }

public sealed record TestPageResult(TestPageOutcome Outcome, string Message)
{
    public bool Ok => Outcome is TestPageOutcome.Printed or TestPageOutcome.Spooling or TestPageOutcome.NoJobSeen;
}
