namespace PrinterTool.Core.Infrastructure;

public static class Wql
{
    /// <summary>Escape giá trị chuỗi đặt trong dấu nháy đơn của WQL: \ → \\ và ' → \'.</summary>
    public static string Escape(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
    }
}
