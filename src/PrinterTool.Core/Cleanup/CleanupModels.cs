using System.Globalization;

namespace PrinterTool.Core.Cleanup;

public enum CleanupKind { Files, RecycleBin, DeliveryOptimization }

public enum CleanupServiceState { NotInstalled, Stopped, Running }

/// <summary>
/// Một vị trí được phép dọn: <see cref="Root"/> (chỉ dọn NỘI DUNG, không bao giờ xoá chính thư mục gốc),
/// lọc tuổi tuỳ chọn, lọc tên file tuỳ chọn (mẫu * ?), đệ quy tuỳ chọn.
/// </summary>
public sealed record CleanupTarget(string Root, TimeSpan? MinAge = null, IReadOnlyList<string>? Patterns = null, bool Recurse = true);

public sealed class CleanupCategory
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public bool DefaultChecked { get; init; }
    public CleanupKind Kind { get; init; } = CleanupKind.Files;
    public IReadOnlyList<CleanupTarget> Targets { get; init; } = Array.Empty<CleanupTarget>();
    /// <summary>Dịch vụ phải dừng trong lúc dọn (khôi phục trạng thái cũ sau đó).</summary>
    public IReadOnlyList<string> StopServices { get; init; } = Array.Empty<string>();
    /// <summary>Ghi chú lúc quét (vd. "Hãy đóng Chrome rồi quét lại").</summary>
    public string? Note { get; init; }
}

public sealed record CleanupScanResult(CleanupCategory Category, long FileCount, long Bytes, string? Note, string? Error, TimeSpan Elapsed);

public sealed record CleanupProgress(string CategoryId, string CategoryName, long Deleted, long Freed, long Skipped);

public sealed record CleanupCategoryResult(string Id, string Name, long DeletedFiles, long FreedBytes, long SkippedFiles, bool Cancelled, string? Error, string? Note);

public sealed record CleanupRunReport(IReadOnlyList<CleanupCategoryResult> Categories, long FreedBytes, long SkippedFiles,
    long? DriveFreeBefore, long? DriveFreeAfter, bool Cancelled, TimeSpan Elapsed)
{
    public long? DriveDelta => DriveFreeBefore is long b && DriveFreeAfter is long a ? a - b : null;
}

/// <summary>Vi phạm danh sách cho phép / an toàn: không bao giờ xoá đường dẫn này.</summary>
public sealed class CleanupSafetyException : InvalidOperationException
{
    public CleanupSafetyException(string message) : base(message) { }
}

public static class CleanupFormat
{
    /// <summary>"0 B", "1,5 KB", "12,3 MB", "1,25 GB" (dấu phẩy thập phân kiểu Việt Nam, không phụ thuộc culture máy).</summary>
    public static string Bytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024) return $"{bytes} B";
        double v = bytes / 1024.0;
        string unit = "KB";
        if (v >= 1024) { v /= 1024; unit = "MB"; }
        if (v >= 1024) { v /= 1024; unit = "GB"; }
        if (v >= 1024) { v /= 1024; unit = "TB"; }
        string s = v.ToString(unit is "GB" or "TB" ? "0.00" : "0.0", CultureInfo.InvariantCulture);
        return s.Replace('.', ',') + " " + unit;
    }

    /// <summary>Số nguyên có dấu chấm phân cách hàng nghìn: 12.345.</summary>
    public static string Count(long n) => n.ToString("N0", CultureInfo.InvariantCulture).Replace(',', '.');
}
