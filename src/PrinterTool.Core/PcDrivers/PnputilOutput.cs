using System.Text.RegularExpressions;

namespace PrinterTool.Core.PcDrivers;

/// <summary>Kết quả đọc output pnputil. Output pnputil bị địa phương hoá → đọc bằng cấu trúc (số, oemNN.inf), không dựa vào chữ.</summary>
public sealed record PnputilSummary(int Attempted, int Succeeded, int Failed, int PublishedCount, bool FromSummaryBlock);

public static class PnputilOutput
{
    private static readonly Regex Published = new(@"\boem\d+\.inf\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NumberLine = new(@"^\s*[^:\r\n]{2,80}:\s*(\d+)\s*$", RegexOptions.CultureInvariant);

    // Từ khoá báo lỗi (Anh + Việt) — chỉ dùng khi output không có khối tổng kết.
    private static readonly Regex FailWord = new(
        @"\b(failed|failure|error)\b|không\s+thành\s+công|thất\s+bại|không\s+thể|lỗi|không\s+thêm\s+được|không\s+xuất\s+được",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// 1) Khối tổng kết cuối output: 2 dòng cuối dạng "nhãn: số" → (đã thử, thành công) — đúng cho cả 2 kiểu nhãn
    ///    ("Total attempted / Number successfully imported" và "Total driver packages / Added driver packages") và bản dịch.
    /// 2) Không có khối đó: đếm tên đã xuất bản oemNN.inf (không trùng) = thành công; dòng có từ khoá lỗi = thất bại.
    /// </summary>
    public static PnputilSummary Parse(string? output)
    {
        string text = output ?? "";
        var lines = text.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Trim().Length > 0).ToList();
        int published = lines.SelectMany(l => Published.Matches(l).Select(m => m.Value.ToLowerInvariant())).Distinct().Count();

        // Khối tổng kết: các dòng "nhãn: số" liên tiếp ở cuối.
        var tail = new List<int>();
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            var m = NumberLine.Match(lines[i]);
            if (!m.Success) break;
            tail.Insert(0, int.Parse(m.Groups[1].Value));
        }
        if (tail.Count >= 2)
        {
            int attempted = tail[0], ok = Math.Min(tail[1], tail[0]);
            return new PnputilSummary(attempted, ok, attempted - ok, published, true);
        }

        int failed = lines.Count(l => FailWord.IsMatch(l) && !Published.IsMatch(l));
        return new PnputilSummary(published + failed, published, failed, published, false);
    }

    /// <summary>pnputil: 0 = OK, 3010 = cần khởi động lại, 259 = đã nạp nhưng chưa có thiết bị khớp.</summary>
    public static bool IsSuccessExit(int exit) => exit is 0 or 3010 or 259;
}

/// <summary>Quy ước tên thư mục sao lưu.</summary>
public static class BackupNaming
{
    /// <summary>"DriverBackup_&lt;MÁY&gt;_yyyyMMdd" (ký tự cấm trong tên thư mục → "_").</summary>
    public static string FolderName(string machineName, DateTime date)
    {
        string m = string.IsNullOrWhiteSpace(machineName) ? "PC" : machineName.Trim();
        foreach (char c in Path.GetInvalidFileNameChars()) m = m.Replace(c, '_');
        return $"DriverBackup_{m}_{date:yyyyMMdd}";
    }

    /// <summary>D:\DriverBackup_… nếu có ổ D: (ổ cứng/USB sẵn sàng), nếu không thì trong Desktop.</summary>
    public static string DefaultFolder(string machineName, DateTime date, bool dDriveAvailable, string desktopPath) =>
        Path.Combine(dDriveAvailable ? @"D:\" : desktopPath, FolderName(machineName, date));

    public static bool DDriveAvailable()
    {
        try
        {
            var d = new DriveInfo("D");
            return d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return false; }
    }

    public static string DefaultFolderNow() =>
        DefaultFolder(Environment.MachineName, DateTime.Now, DDriveAvailable(),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
}
