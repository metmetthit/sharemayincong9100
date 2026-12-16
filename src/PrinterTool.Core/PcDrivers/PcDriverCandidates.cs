using System.Globalization;
using System.Text.RegularExpressions;
using PrinterTool.Core.Drivers;

namespace PrinterTool.Core.PcDrivers;

public enum PcDriverSource { LocalFolder = 0, DriverStore = 1, WindowsUpdate = 2, UpdateCatalog = 3 }

/// <summary>Một driver tìm được cho một thiết bị. MatchRank: 0.. = vị trí Hardware ID khớp (0 = cụ thể nhất); 100+ = Compatible ID.</summary>
public sealed record PcDriverCandidate(
    PcDriverSource Source, string Title, string? Version, DateTime? Date, int MatchRank,
    string? InfPath = null, WuDriverInfo? Wu = null, CatalogUpdate? Catalog = null)
{
    public string SourceText => Source switch
    {
        PcDriverSource.LocalFolder => "Thư mục Drivers cạnh exe",
        PcDriverSource.DriverStore => "Driver Store (đã nạp sẵn)",
        PcDriverSource.WindowsUpdate => "Windows Update",
        _ => "Microsoft Update Catalog",
    };

    /// <summary>Khoá để cài một gói chỉ một lần dù nhiều thiết bị dùng chung.</summary>
    public string DedupeKey => Source switch
    {
        PcDriverSource.WindowsUpdate => "wu:" + (Wu?.Title ?? Title) + "|" + (Wu?.HardwareId ?? ""),
        PcDriverSource.UpdateCatalog => "cat:" + (Catalog?.UpdateId ?? Title),
        _ => "inf:" + (InfPath ?? Title).ToLowerInvariant(),
    };
}

public static class PcDriverChooser
{
    public static Version? ParseVersion(string? v) =>
        !string.IsNullOrWhiteSpace(v) && Version.TryParse(v.Trim(), out var r) ? r : null;

    /// <summary>
    /// Chọn bản tốt nhất: khớp Hardware ID cụ thể nhất → ngày mới nhất → phiên bản cao nhất → nguồn ưu tiên (local trước).
    /// </summary>
    public static PcDriverCandidate? Best(IEnumerable<PcDriverCandidate> candidates) =>
        candidates
            .OrderBy(c => c.MatchRank)
            .ThenByDescending(c => c.Date ?? DateTime.MinValue)
            .ThenByDescending(c => ParseVersion(c.Version) ?? new Version(0, 0))
            .ThenBy(c => c.Source)
            .FirstOrDefault();

    /// <summary>Rank của một INF/Update đối với thiết bị: vị trí Hardware ID khớp (không phân biệt hoa/thường), hoặc 100+vị trí Compatible ID; null nếu không khớp.</summary>
    public static int? RankOf(IEnumerable<string> candidateIds, PcDevice device, bool allowCompatible)
    {
        var ids = candidateIds.ToList();
        for (int i = 0; i < device.HardwareIds.Count; i++)
            if (ids.Any(x => HardwareIdMatcher.ExactMatch(x, device.HardwareIds[i]))) return i;
        if (allowCompatible)
            for (int i = 0; i < device.CompatibleIds.Count; i++)
                if (ids.Any(x => HardwareIdMatcher.ExactMatch(x, device.CompatibleIds[i]))) return 100 + i;
        return null;
    }

    /// <summary>DriverVer=MM/dd/yyyy,a.b.c.d trong INF (kể cả DriverVer.ntamd64). Trả (null,null) nếu không có.</summary>
    public static (DateTime? Date, string? Version) ParseInfDriverVer(string infText)
    {
        var m = Regex.Match(infText, @"^\s*DriverVer(?:\.[\w.]+)?\s*=\s*([0-9/\-]+)\s*(?:,\s*([0-9.]+))?", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!m.Success) return (null, null);
        DateTime? date = null;
        foreach (string fmt in new[] { "M/d/yyyy", "MM/dd/yyyy", "M-d-yyyy", "M/d/yy" })
            if (DateTime.TryParseExact(m.Groups[1].Value, fmt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) { date = d; break; }
        string? ver = m.Groups[2].Success && m.Groups[2].Value.Length > 0 ? m.Groups[2].Value : null;
        return (date, ver);
    }

    /// <summary>Ngày của WuDriverInfo.VerDate (chuỗi theo locale hoặc ISO); null nếu không đọc được.</summary>
    public static DateTime? ParseWuDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (DateTime.TryParse(s, CultureInfo.CurrentCulture, DateTimeStyles.None, out var d)) return d;
        return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out d) ? d : null;
    }

    /// <summary>
    /// Xếp hạng kết quả Update Catalog cho thiết bị PC: chỉ lớp Driver, đúng kiến trúc, đúng đời Windows; mới nhất trước.
    /// (Rank cũ của máy in đòi tên máy in khớp tiêu đề nên không dùng cho thiết bị PC.)
    /// </summary>
    public static List<CatalogUpdate> RankCatalog(IEnumerable<CatalogUpdate> rows, string machineArch, int osBuild)
    {
        bool x64 = machineArch is "amd64" or "x64";
        bool arm = machineArch.StartsWith("arm", StringComparison.OrdinalIgnoreCase);
        bool win11 = osBuild >= 22000;
        int? Score(CatalogUpdate u)
        {
            if (!u.Classification.Contains("Driver", StringComparison.OrdinalIgnoreCase)) return null;
            string t = (u.Title + " " + u.Products).ToLowerInvariant();
            int s = 100;
            bool saysX86 = Regex.IsMatch(t, @"\bx86\b"), saysX64 = t.Contains("x64") || t.Contains("amd64"), saysArm = t.Contains("arm64");
            if (arm) { if (saysX64 || (saysX86 && !saysArm)) return null; }
            else if (x64) { if ((saysX86 && !saysX64) || saysArm) return null; }
            else if (saysX64 || saysArm) return null;
            if (t.Contains("windows 11")) s += win11 ? 20 : -200;
            else if (t.Contains("windows 10")) s += 10;
            else if (Regex.IsMatch(t, @"windows (7|8|vista|xp)")) s -= 60;
            return s;
        }
        return rows.Select(u => (u, s: Score(u))).Where(x => x.s is > 0)
            .OrderByDescending(x => x.s).ThenByDescending(x => x.u.LastUpdated ?? DateTime.MinValue)
            .Select(x => x.u).ToList();
    }
}
