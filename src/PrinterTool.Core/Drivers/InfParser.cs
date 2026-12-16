using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Drivers;

/// <summary>Một dòng model trong INF: "Tên model" = InstallSection, HWID1, HWID2…</summary>
public sealed record InfModel(
    string InfPath,
    string ModelName,
    string InstallSection,
    IReadOnlyList<string> HardwareIds,
    string Architecture,      // "amd64" | "x86" | "arm64" | "arm" | "ia64" | "any" (section không decoration)
    string Manufacturer,
    string SectionName)
{
    public bool MatchesArchitecture(string machineArch) => InfParser.ArchitectureMatches(Architecture, machineArch);
}

/// <summary>Đọc file .inf (UTF-16 / UTF-8 / ANSI), lấy danh sách model + Hardware ID theo kiến trúc.</summary>
public static class InfParser
{
    static InfParser()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public const string Any = "any";

    /// <summary>Kiến trúc máy đang chạy theo cách gọi của INF: amd64 / x86 / arm64.</summary>
    public static string MachineArchitecture => RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 => "amd64",
        Architecture.X86 => "x86",
        Architecture.Arm64 => "arm64",
        Architecture.Arm => "arm",
        _ => "amd64",
    };

    public static bool ArchitectureMatches(string modelArch, string machineArch) =>
        modelArch.Equals(Any, StringComparison.OrdinalIgnoreCase)
        || modelArch.Equals(machineArch, StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- đọc file

    public static IReadOnlyList<InfModel> ParseFile(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        return ParseText(DecodeBytes(bytes), path);
    }

    /// <summary>Phát hiện BOM UTF-16 LE/BE / UTF-8; UTF-16 không BOM; UTF-8 hợp lệ; còn lại ANSI của máy.</summary>
    public static string DecodeBytes(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 4 && bytes[0] != 0 && bytes[1] == 0 && bytes[2] != 0 && bytes[3] == 0) return Encoding.Unicode.GetString(bytes);
        if (bytes.Length >= 4 && bytes[0] == 0 && bytes[1] != 0 && bytes[2] == 0 && bytes[3] != 0) return Encoding.BigEndianUnicode.GetString(bytes);

        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException) { /* không phải UTF-8 → ANSI */ }

        Encoding ansi;
        try { ansi = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { ansi = Encoding.Latin1; }
        return ansi.GetString(bytes);
    }

    // ---------------------------------------------------------------- phân tích

    public static IReadOnlyList<InfModel> ParseText(string text, string infPath = "")
    {
        var sections = ReadSections(text);
        var strings = ReadStrings(sections);
        var result = new List<InfModel>();

        if (!sections.TryGetValue("Manufacturer", out var mfgLines)) return result;

        foreach (string mfgLine in mfgLines)
        {
            string mfgName;
            string modelsBase;
            var decorations = new List<string>();

            if (TrySplitKeyValue(mfgLine, out string key, out string value))
            {
                mfgName = Resolve(Unquote(key), strings);
                var parts = SplitCsv(value);
                if (parts.Count == 0 || parts[0].Length == 0) continue;
                modelsBase = parts[0];
                decorations.AddRange(parts.Skip(1).Where(d => d.Length > 0));
            }
            else
            {
                // Dạng rút gọn chỉ có tên section.
                modelsBase = Unquote(mfgLine.Trim());
                mfgName = modelsBase;
                if (modelsBase.Length == 0) continue;
            }

            if (decorations.Count == 0)
            {
                AddModels(result, sections, strings, infPath, mfgName, modelsBase, modelsBase, Any);
            }
            else
            {
                foreach (string dec in decorations)
                {
                    string? arch = ArchFromDecoration(dec);
                    if (arch is null) continue; // không phải "NT..." → bỏ qua
                    AddModels(result, sections, strings, infPath, mfgName, modelsBase + "." + dec, modelsBase, arch);
                }
            }
        }
        return result;
    }

    private static void AddModels(List<InfModel> result, Dictionary<string, List<string>> sections,
        Dictionary<string, string> strings, string infPath, string mfg, string sectionName, string baseName, string arch)
    {
        if (!sections.TryGetValue(sectionName, out var lines)) return;
        foreach (string line in lines)
        {
            if (!TrySplitKeyValue(line, out string key, out string value)) continue;
            string model = Resolve(Unquote(key), strings);
            var parts = SplitCsv(value);
            if (parts.Count == 0) continue;
            string install = parts[0];
            var ids = parts.Skip(1).Select(p => Resolve(Unquote(p), strings)).Where(p => p.Length > 0).ToList();
            if (model.Length == 0 || ids.Count == 0) continue;
            result.Add(new InfModel(infPath, model, install, ids, arch, mfg, sectionName));
        }
    }

    private static readonly Regex DecorationRegex = new(
        @"^NT(?<arch>x86|amd64|arm64|arm|ia64)?(\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>"NTamd64.6.0" → "amd64"; "NT" / "NTx86" → "x86"; không phải NT... → null.</summary>
    public static string? ArchFromDecoration(string decoration)
    {
        var m = DecorationRegex.Match(decoration.Trim());
        if (!m.Success) return null;
        return m.Groups["arch"].Success ? m.Groups["arch"].Value.ToLowerInvariant() : "x86";
    }

    // ---------------------------------------------------------------- tiền xử lý

    /// <summary>Tách section: bỏ comment ';' (ngoài dấu nháy), nối dòng '\', tên section không phân biệt hoa thường.</summary>
    private static Dictionary<string, List<string>> ReadSections(string text)
    {
        var sections = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        List<string>? current = null;
        string? pending = null;

        foreach (string raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            string line = StripComment(raw);
            if (pending is not null)
            {
                line = pending + line.TrimStart();
                pending = null;
            }
            else
            {
                line = line.TrimStart();
            }

            line = line.TrimEnd();
            if (line.EndsWith('\\'))
            {
                pending = line[..^1];
                continue;
            }
            if (line.Length == 0) continue;

            if (line[0] == '[')
            {
                int close = line.IndexOf(']');
                string name = (close > 0 ? line[1..close] : line[1..]).Trim();
                if (!sections.TryGetValue(name, out current))
                {
                    current = new List<string>();
                    sections[name] = current;
                }
                continue;
            }
            current?.Add(line);
        }
        if (pending is { Length: > 0 } && current is not null) current.Add(pending.Trim());
        return sections;
    }

    private static string StripComment(string line)
    {
        bool inQuote = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"') inQuote = !inQuote;
            else if (c == ';' && !inQuote) return line[..i];
        }
        return line;
    }

    private static Dictionary<string, string> ReadStrings(Dictionary<string, List<string>> sections)
    {
        var strings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // [Strings] trước, rồi các [Strings.xxxx] chỉ bổ sung token còn thiếu.
        var names = sections.Keys
            .Where(k => k.Equals("Strings", StringComparison.OrdinalIgnoreCase) || k.StartsWith("Strings.", StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k.Equals("Strings", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToList();
        foreach (string n in names)
        {
            foreach (string line in sections[n])
            {
                if (!TrySplitKeyValue(line, out string key, out string value)) continue;
                string k = Unquote(key);
                if (!strings.ContainsKey(k)) strings[k] = Unquote(value.Trim());
            }
        }
        return strings;
    }

    private static readonly Regex TokenRegex = new(@"%([^%]*)%", RegexOptions.CultureInvariant);

    /// <summary>Thay %token% bằng giá trị trong [Strings]; không có thì giữ nguyên "%token%".</summary>
    public static string Resolve(string s, IReadOnlyDictionary<string, string> strings) =>
        TokenRegex.Replace(s, m =>
        {
            string token = m.Groups[1].Value;
            if (token.Length == 0) return "%"; // "%%" → '%'
            return strings.TryGetValue(token, out string? v) ? v : m.Value;
        }).Trim();

    // ---------------------------------------------------------------- tiện ích chuỗi

    /// <summary>Tách "key = value" ở dấu '=' đầu tiên nằm ngoài dấu nháy.</summary>
    internal static bool TrySplitKeyValue(string line, out string key, out string value)
    {
        bool inQuote = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"') inQuote = !inQuote;
            else if (c == '=' && !inQuote)
            {
                key = line[..i].Trim();
                value = line[(i + 1)..].Trim();
                return key.Length > 0;
            }
        }
        key = value = "";
        return false;
    }

    /// <summary>Tách theo dấu phẩy ngoài dấu nháy, trim từng phần (giữ nguyên dấu nháy).</summary>
    internal static List<string> SplitCsv(string value)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        bool inQuote = false;
        foreach (char c in value)
        {
            if (c == '"') { inQuote = !inQuote; sb.Append(c); }
            else if (c == ',' && !inQuote) { parts.Add(sb.ToString().Trim()); sb.Clear(); }
            else sb.Append(c);
        }
        parts.Add(sb.ToString().Trim());
        return parts;
    }

    internal static string Unquote(string s)
    {
        s = s.Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') return s[1..^1].Replace("\"\"", "\"");
        return s;
    }

    /// <summary>Ghi log và bỏ qua INF lỗi — dùng khi quét cả thư mục.</summary>
    public static IReadOnlyList<InfModel> TryParseFile(string path)
    {
        try { return ParseFile(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Logger.Instance.Warn($"Bỏ qua INF không đọc được '{path}': {ex.Message}");
            return Array.Empty<InfModel>();
        }
    }
}
