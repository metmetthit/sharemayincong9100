using System.Globalization;
using System.Text;

namespace PrinterTool;

/// <summary>Khớp tìm kiếm menu không phân biệt dấu/hoa thường: "cau hinh" khớp "Cấu hình máy".</summary>
public static class NavSearch
{
    /// <summary>Bỏ dấu tiếng Việt (kể cả đ/Đ), hạ chữ thường, gộp khoảng trắng.</summary>
    public static string Normalize(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        string d = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (char c in d)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(c == 'đ' || c == 'Đ' ? 'd' : char.ToLowerInvariant(c));
        }
        return string.Join(' ', sb.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Mọi từ trong <paramref name="query"/> phải xuất hiện trong ít nhất một chuỗi của <paramref name="haystack"/>. Query rỗng → khớp tất cả.</summary>
    public static bool Matches(string? query, params string?[] haystack)
    {
        string q = Normalize(query);
        if (q.Length == 0) return true;
        string hay = Normalize(string.Join(' ', haystack.Where(h => !string.IsNullOrWhiteSpace(h))));
        return q.Split(' ').All(t => hay.Contains(t, StringComparison.Ordinal));
    }
}
