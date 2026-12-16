using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PrinterTool.Core.Ipp;

/// <summary>Khổ giấy theo tên tự mô tả PWG 5101.1; kích thước tính bằng 1/100 mm (đơn vị của media-size IPP).</summary>
public sealed record IppMediaSize(string Name, int X, int Y)
{
    public bool SameSize(int x, int y, int tolerance = 100) => Math.Abs(X - x) <= tolerance && Math.Abs(Y - y) <= tolerance;
}

public static class IppMediaNames
{
    // Tên chuẩn PWG 5101.1 hay gặp: (tên, rộng, cao) — 1/100 mm.
    private static readonly (string Name, int X, int Y)[] Known =
    {
        ("iso_a4_210x297mm", 21000, 29700),
        ("na_letter_8.5x11in", 21590, 27940),
        ("na_legal_8.5x14in", 21590, 35560),
        ("iso_a5_148x210mm", 14800, 21000),
        ("iso_a3_297x420mm", 29700, 42000),
        ("iso_a6_105x148mm", 10500, 14800),
        ("iso_b5_176x250mm", 17600, 25000),
        ("jis_b5_182x257mm", 18200, 25700),
        ("iso_b4_250x353mm", 25000, 35300),
        ("jis_b4_257x364mm", 25700, 36400),
        ("na_executive_7.25x10.5in", 18415, 26670),
        ("na_invoice_5.5x8.5in", 13970, 21590),
        ("na_ledger_11x17in", 27940, 43180),
        ("na_index-4x6_4x6in", 10160, 15240),
        ("na_5x7_5x7in", 12700, 17780),
        ("oe_photo-l_3.5x5in", 8890, 12700),
        ("jpn_hagaki_100x148mm", 10000, 14800),
        ("iso_dl_110x220mm", 11000, 22000),
        ("iso_c5_162x229mm", 16200, 22900),
    };

    /// <summary>Khổ giấy từ kích thước mm (số thực): tên chuẩn nếu khớp (±1 mm), nếu không tên "custom_&lt;tên&gt;_&lt;w&gt;x&lt;h&gt;mm".</summary>
    public static IppMediaSize FromMm(double widthMm, double heightMm, string? driverPaperName)
    {
        int x = (int)Math.Round(widthMm * 100), y = (int)Math.Round(heightMm * 100);
        if (x > y) (x, y) = (y, x); // PWG: x = cạnh ngắn (hướng dọc)
        foreach (var k in Known)
            if (Math.Abs(k.X - x) <= 100 && Math.Abs(k.Y - y) <= 100) return new IppMediaSize(k.Name, k.X, k.Y);
        return new IppMediaSize($"custom_{Slugify(driverPaperName, 24, "size")}_{FormatMm(x)}x{FormatMm(y)}mm", x, y);
    }

    private static string FormatMm(int hundredths)
    {
        double mm = hundredths / 100.0;
        return mm.ToString("0.##", CultureInfo.InvariantCulture);
    }

    /// <summary>Tên ASCII thường [a-z0-9-] (bỏ dấu, đ→d), tối đa <paramref name="max"/> ký tự; rỗng → <paramref name="fallback"/>.</summary>
    public static string Slugify(string? s, int max, string fallback)
    {
        if (string.IsNullOrWhiteSpace(s)) return fallback;
        var sb = new StringBuilder();
        bool lastDash = true;
        foreach (char c0 in s.Normalize(NormalizationForm.FormD))
        {
            char c = c0;
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (c == 'đ' || c == 'Đ') c = 'd';
            c = char.ToLowerInvariant(c);
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') { sb.Append(c); lastDash = false; }
            else if (!lastDash) { sb.Append('-'); lastDash = true; }
            if (sb.Length >= max) break;
        }
        string r = sb.ToString().Trim('-');
        return r.Length == 0 ? fallback : r;
    }

    /// <summary>Phân tích tên tự mô tả "class_name_WxHunit" thành kích thước 1/100 mm; null nếu không đúng dạng.</summary>
    public static (int X, int Y)? ParseSelfDescribing(string name)
    {
        var parts = name.Split('_');
        if (parts.Length < 3) return null;
        string dims = parts[^1];
        string unit;
        if (dims.EndsWith("mm", StringComparison.Ordinal)) unit = "mm";
        else if (dims.EndsWith("in", StringComparison.Ordinal)) unit = "in";
        else return null;
        dims = dims[..^unit.Length];
        var wh = dims.Split('x');
        if (wh.Length != 2) return null;
        if (!double.TryParse(wh[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double w) ||
            !double.TryParse(wh[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double h)) return null;
        if (w <= 0 || h <= 0 || w > 5000 || h > 5000) return null;
        double k = unit == "mm" ? 100 : 2540;
        return ((int)Math.Round(w * k), (int)Math.Round(h * k));
    }
}

/// <summary>Slug ổn định cho đường dẫn /ipp/print/&lt;slug&gt; (ASCII, duy nhất) và UUID ổn định theo tên máy in.</summary>
public static class IppSlug
{
    public const int MaxLength = 40;

    public static string Create(string printerName) => IppMediaNames.Slugify(printerName, MaxLength, "printer");

    /// <summary>
    /// Gán slug duy nhất cho một tập tên máy in. Thứ tự xử lý theo tên (Ordinal) nên kết quả ổn định giữa các lần chạy;
    /// trùng thì thêm hậu tố "-2", "-3"…
    /// </summary>
    public static Dictionary<string, string> AssignUnique(IEnumerable<string> printerNames)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in printerNames.Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal))
        {
            string baseSlug = Create(name), slug = baseSlug;
            for (int i = 2; !used.Add(slug); i++)
            {
                string suffix = "-" + i.ToString(CultureInfo.InvariantCulture);
                slug = (baseSlug.Length + suffix.Length > MaxLength ? baseSlug[..(MaxLength - suffix.Length)] : baseSlug) + suffix;
            }
            result[name] = slug;
        }
        return result;
    }

    /// <summary>UUID dạng "name-based" (SHA-1, version 5) từ (tên máy + tên máy in): ổn định qua các lần khởi động, không cần lưu file.</summary>
    public static Guid StableUuid(string machineName, string printerName)
    {
        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes("PrinterTool-IPP|" + machineName.ToUpperInvariant() + "|" + printerName));
        byte[] g = new byte[16];
        Array.Copy(hash, g, 16);
        g[6] = (byte)((g[6] & 0x0F) | 0x50); // version 5
        g[8] = (byte)((g[8] & 0x3F) | 0x80); // variant RFC 4122
        // Guid(byte[]) dùng thứ tự little-endian cho 3 trường đầu: đổi để chuỗi hiển thị đúng thứ tự byte.
        return new Guid(new[] { g[3], g[2], g[1], g[0], g[5], g[4], g[7], g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15] });
    }
}
