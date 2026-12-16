namespace PrinterTool.Core.Printing;

/// <summary>Lọc máy in ảo (PDF/XPS/Fax/OneNote...) khỏi danh sách phát.</summary>
public static class PrinterFilter
{
    private static readonly string[] VirtualNameKeywords =
    {
        "Microsoft Print to PDF", "Microsoft XPS", "XPS Document Writer", "Fax", "OneNote", "Send To",
        "PDF", "CutePDF", "PDFCreator", "doPDF", "Snagit", "Adobe PDF", "Foxit", "Bullzip", "Virtual",
    };

    private static readonly string[] VirtualPorts = { "PORTPROMPT:", "nul:", "XPSPort:", "SHRFAX:", "FILE:", "Microsoft.Office" };

    public static bool IsVirtual(string? name, string? driverName, string? portName)
    {
        if (Server.Passthrough.IsPassthroughName(name)) return true;
        foreach (string k in VirtualNameKeywords)
            if ((name?.Contains(k, StringComparison.OrdinalIgnoreCase) ?? false) || (driverName?.Contains(k, StringComparison.OrdinalIgnoreCase) ?? false))
                return true;
        foreach (string p in VirtualPorts)
            if (portName?.StartsWith(p, StringComparison.OrdinalIgnoreCase) ?? false) return true;
        return false;
    }

    public static bool IsVirtual(PrinterInfo p) => IsVirtual(p.Name, p.DriverName, p.PortName);
}
