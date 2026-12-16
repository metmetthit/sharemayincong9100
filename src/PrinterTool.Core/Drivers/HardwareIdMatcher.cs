using System.Text.RegularExpressions;

namespace PrinterTool.Core.Drivers;

public static class HardwareIdMatcher
{
    /// <summary>So khớp không phân biệt hoa thường; <c>*</c> = nhiều ký tự bất kỳ, <c>?</c> = đúng một ký tự.</summary>
    public static bool WildcardMatch(string pattern, string id)
    {
        if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(id)) return false;
        pattern = pattern.Trim();
        id = id.Trim();
        if (pattern.IndexOfAny(new[] { '*', '?' }) < 0)
            return string.Equals(pattern, id, StringComparison.OrdinalIgnoreCase);

        string regex = "^" + Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return Regex.IsMatch(id, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    }

    public static bool AnyWildcardMatch(IEnumerable<string> patterns, IEnumerable<string> ids)
    {
        var idList = ids as IList<string> ?? ids.ToList();
        return patterns.Any(p => idList.Any(i => WildcardMatch(p, i)));
    }

    /// <summary>So khớp chính xác (không wildcard) Hardware ID của INF với ID của thiết bị.</summary>
    public static bool ExactMatch(string a, string b) =>
        string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
}
