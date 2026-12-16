namespace PrinterTool.Core.Printing;

/// <summary>Quy tắc khổ giấy: máy in bill/tem giữ nguyên, còn lại đặt A4 (SPEC A3).</summary>
public static class PaperPolicy
{
    public static readonly string[] ReceiptLabelKeywords =
    {
        "POS", "Receipt", "Thermal", "Label", "XP-", "XPrinter", "TSC", "Zebra", "Godex", "Bixolon",
        "Citizen", "Star TSP", "Epson TM-", "TM-T", "Gprinter", "Rongta", "Sewoo", "80mm", "58mm",
    };

    /// <summary>Khổ lớn nhất rộng dưới ngưỡng này (mm) và không có A4 → coi là máy bill/tem.</summary>
    public const double ReceiptMaxWidthMm = 120;

    public static bool IsReceiptOrLabel(string? printerName, string? driverName, IReadOnlyCollection<PaperSizeInfo>? paperSizes)
    {
        foreach (string kw in ReceiptLabelKeywords)
        {
            if (Matches(printerName, kw) || Matches(driverName, kw)) return true;
        }

        if (paperSizes is { Count: > 0 } && !paperSizes.Any(p => p.IsA4))
        {
            double maxWidth = paperSizes.Max(p => p.WidthMm);
            if (maxWidth < ReceiptMaxWidthMm) return true;
        }
        return false;
    }

    /// <summary>Từ khoá quá ngắn dễ khớp nhầm (vd "POS" trong "PostScript") phải đứng riêng, không dính chữ cái.</summary>
    private static readonly HashSet<string> WholeWordKeywords = new(StringComparer.OrdinalIgnoreCase) { "POS", "TSC" };

    private static bool Matches(string? haystack, string keyword)
    {
        if (string.IsNullOrEmpty(haystack)) return false;
        if (!WholeWordKeywords.Contains(keyword))
            return haystack.Contains(keyword, StringComparison.OrdinalIgnoreCase);

        int i = 0;
        while ((i = haystack.IndexOf(keyword, i, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool leftOk = i == 0 || !char.IsLetter(haystack[i - 1]);
            int end = i + keyword.Length;
            bool rightOk = end >= haystack.Length || !char.IsLetter(haystack[end]);
            if (leftOk && rightOk) return true;
            i = end;
        }
        return false;
    }
}
