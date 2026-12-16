using System.Text.RegularExpressions;

namespace PrinterTool.Core.NetPrinters;

public enum CandidateSource { Installed = 0, Library = 1, Catalog = 2 }

public sealed record DriverCandidate(string Name, CandidateSource Source, string? InfPath, int Score);

/// <summary>Xếp hạng driver theo tên model (thuần): khớp mã model (m404, lbp2900, l3110...) mạnh hơn khớp chữ.</summary>
public static class DriverRanking
{
    private static readonly Regex CodeRx = new(@"\b([a-z]{1,4})[\s\-]?(\d{2,5})", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex NumRx = new(@"\b\d{3,5}\b", RegexOptions.Compiled);
    private static readonly string[] Brands = { "hp", "hewlett", "canon", "epson", "brother", "samsung", "xerox", "ricoh", "kyocera", "lexmark", "oki", "konica", "sharp", "pantum", "zebra", "xprinter" };
    private static readonly HashSet<string> Stop = new() { "series", "printer", "class", "driver", "pcl", "ps", "xps", "gdi", "ufr", "ii", "6", "5e", "laser", "jet", "inkjet", "pro" };

    public static string Normalize(string s) => Regex.Replace((s ?? "").ToLowerInvariant().Replace("hewlett-packard", "hp").Replace("hewlett packard", "hp"), @"[^a-z0-9\-\s]", " ").Trim();

    public static HashSet<string> Codes(string s)
    {
        string n = Normalize(s);
        var set = new HashSet<string>();
        foreach (Match m in CodeRx.Matches(n)) set.Add(m.Groups[1].Value + m.Groups[2].Value);
        foreach (Match m in NumRx.Matches(n)) set.Add(m.Value);
        return set;
    }

    private static HashSet<string> Words(string s) =>
        Regex.Split(Normalize(s), @"[\s\-]+").Where(w => w.Length > 1 && !w.Any(char.IsDigit) && !Stop.Contains(w)).ToHashSet();

    public static int Score(string model, string candidate)
    {
        var mc = Codes(model);
        var cc = Codes(candidate);
        int score = 0;
        int common = mc.Count(c => cc.Contains(c));
        score += common * 100;
        // mã gần giống (tiền tố): m404dn đã được rút thành m404; "dcp7060" vs "dcp7060d" đã rút tương tự.
        var mw = Words(model); var cw = Words(candidate);
        string? brandM = Brands.FirstOrDefault(b => mw.Contains(b) || Normalize(model).Split(' ').Contains(b));
        if (brandM is not null && (cw.Contains(brandM) || Normalize(candidate).Split(' ').Contains(brandM))) score += 20;
        else if (brandM is not null && Brands.Any(b => b != brandM && Normalize(candidate).Split(' ').Contains(b))) score -= 40;
        score += mw.Count(w => cw.Contains(w)) * 5;
        string cn = Normalize(candidate);
        if (cn.Contains("universal") || cn.Contains("generic") || cn.Contains("class driver")) score -= 30;
        return score;
    }

    /// <summary>Danh sách ứng viên có điểm &gt; 0, điểm giảm dần; cùng điểm: đã cài trước, rồi thư viện, rồi catalog.</summary>
    public static List<DriverCandidate> Rank(string model, IEnumerable<DriverCandidate> pool, int minScore = 1) =>
        pool.Select(c => c with { Score = Score(model, c.Name) })
            .Where(c => c.Score >= minScore)
            .OrderByDescending(c => c.Score).ThenBy(c => (int)c.Source).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(c => (c.Name.ToLowerInvariant(), c.Source))
            .ToList();
}
