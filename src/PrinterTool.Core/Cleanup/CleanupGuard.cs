using System.IO.Enumeration;

namespace PrinterTool.Core.Cleanup;

/// <summary>
/// Kiểm tra an toàn tập trung. Mọi đường dẫn sắp xoá PHẢI nằm trong một thư mục gốc của danh mục (đã resolve lúc quét),
/// không phải chính thư mục gốc, và không đi qua thư mục dữ liệu người dùng. Vi phạm → ném <see cref="CleanupSafetyException"/>.
/// </summary>
public static class CleanupGuard
{
    /// <summary>Tên thư mục (một đoạn đường dẫn) tuyệt đối không được xoá / nằm trong đường xoá.</summary>
    public static readonly string[] ForbiddenSegments =
    {
        "Downloads", "Documents", "Desktop", "Pictures", "Videos", "Music", "OneDrive",
        "Windows.old", "$Recycle.Bin", "Program Files", "Program Files (x86)",
    };

    public static string Normalize(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd('\\', '/') : full;
    }

    public static bool IsInside(string path, string root)
    {
        string p = Normalize(path), r = Normalize(root);
        return p.Length > r.Length && p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasForbiddenSegment(string normalizedPath)
    {
        foreach (string seg in normalizedPath.Split('\\', '/'))
            foreach (string f in ForbiddenSegments)
                if (string.Equals(seg, f, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static bool HasWildcard(string s) => s.IndexOfAny(new[] { '*', '?' }) >= 0;

    /// <summary>Kiểm tra thư mục gốc của một target trước khi quét/xoá.</summary>
    public static void ValidateTarget(CleanupTarget t, IEnumerable<string> protectedDirs)
    {
        if (string.IsNullOrWhiteSpace(t.Root) || !Path.IsPathRooted(t.Root))
            throw new CleanupSafetyException($"Thư mục gốc không hợp lệ: '{t.Root}'");
        string root = Normalize(t.Root);
        if (Path.GetPathRoot(root)!.Length >= root.Length)
            throw new CleanupSafetyException($"Không được dọn cả ổ đĩa: {t.Root}");
        if (HasForbiddenSegment(root))
            throw new CleanupSafetyException($"Thư mục nằm trong vùng dữ liệu người dùng/hệ thống bị cấm: {t.Root}");
        // Thư mục hệ thống (C:\Windows, C:\Users, hồ sơ người dùng...) chỉ được làm "gốc" khi nhắm đúng 1 file cụ thể (vd. MEMORY.DMP).
        bool exactFilesOnly = !t.Recurse && t.Patterns is { Count: > 0 } && t.Patterns.All(p => !HasWildcard(p));
        if (!exactFilesOnly)
            foreach (string pd in protectedDirs)
                if (string.Equals(Normalize(pd), root, StringComparison.OrdinalIgnoreCase))
                    throw new CleanupSafetyException($"Không được dọn trực tiếp thư mục hệ thống: {t.Root}");
    }

    public static bool MatchesPatterns(string fileName, IReadOnlyList<string>? patterns)
    {
        if (patterns is null) return true;
        foreach (string p in patterns)
            if (FileSystemName.MatchesSimpleExpression(p, fileName, ignoreCase: true)) return true;
        return false;
    }

    /// <summary>Ném nếu <paramref name="path"/> không nằm trong target nào của danh mục (hoặc không khớp mẫu/đệ quy).</summary>
    public static void EnsureAllowed(string path, IReadOnlyList<CleanupTarget> targets, bool isDirectory)
    {
        string p = Normalize(path);
        if (HasForbiddenSegment(p)) throw new CleanupSafetyException($"Từ chối xoá (vùng cấm): {path}");
        foreach (var t in targets)
        {
            if (!IsInside(p, t.Root)) continue;
            if (isDirectory)
            {
                if (t.Patterns is null && t.Recurse) return;
                continue; // mẫu tên file / không đệ quy: không bao giờ xoá thư mục
            }
            if (!t.Recurse && !string.Equals(Path.GetDirectoryName(p), Normalize(t.Root), StringComparison.OrdinalIgnoreCase)) continue;
            if (!MatchesPatterns(Path.GetFileName(p), t.Patterns)) continue;
            return;
        }
        throw new CleanupSafetyException($"Từ chối xoá (ngoài danh sách cho phép): {path}");
    }
}
