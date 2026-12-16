using System.Security;

namespace PrinterTool.Core.Cleanup;

public sealed class CleanupCounters
{
    private long _deleted, _freed, _skipped;
    public long Deleted => Interlocked.Read(ref _deleted);
    public long Freed => Interlocked.Read(ref _freed);
    public long Skipped => Interlocked.Read(ref _skipped);
    public bool Cancelled { get; set; }
    internal void AddDeleted(long bytes) { Interlocked.Increment(ref _deleted); Interlocked.Add(ref _freed, bytes); }
    internal void AddSkipped() => Interlocked.Increment(ref _skipped);
    /// <summary>Đặt kết quả đo được bằng cách khác (thùng rác, Delivery Optimization).</summary>
    internal void SetMeasured(long deleted, long freed) { Interlocked.Exchange(ref _deleted, deleted); Interlocked.Exchange(ref _freed, freed); }
}

/// <summary>Quét và xoá file theo <see cref="CleanupTarget"/>. Không theo reparse point, không đổi ACL, không xoá khi khởi động lại.</summary>
public static class CleanupEngine
{
    private static EnumerationOptions Options(bool recurse) => new()
    {
        RecurseSubdirectories = recurse,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint, // bỏ qua junction/symlink (cả file lẫn thư mục); KHÔNG bỏ Hidden/System
        ReturnSpecialDirectories = false,
        MatchType = MatchType.Simple,
        MatchCasing = MatchCasing.CaseInsensitive,
    };

    private static bool IsReparse(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { return true; }
    }

    /// <summary>Mốc "lần chạm cuối" = lớn hơn của LastWrite và Creation (file copy giữ mtime cũ nhưng creation mới).</summary>
    private static DateTime Touched(FileSystemInfo fi) =>
        fi.LastWriteTimeUtc > fi.CreationTimeUtc ? fi.LastWriteTimeUtc : fi.CreationTimeUtc;

    private static bool Qualifies(FileSystemInfo fi, CleanupTarget t, DateTime? cutoffUtc) =>
        (cutoffUtc is null || Touched(fi) < cutoffUtc) && CleanupGuard.MatchesPatterns(fi.Name, t.Patterns);

    private static DateTime? Cutoff(CleanupTarget t, DateTime nowUtc) => t.MinAge is { } a ? nowUtc - a : null;

    private static bool RootUsable(CleanupTarget t) => Directory.Exists(t.Root) && !IsReparse(t.Root);

    /// <summary>Quét song song các target; trả (số file, tổng byte) sẽ bị xoá nếu dọn.</summary>
    public static (long Files, long Bytes) Scan(IReadOnlyList<CleanupTarget> targets, IEnumerable<string> protectedDirs, DateTime nowUtc, CancellationToken ct)
    {
        long files = 0, bytes = 0;
        var prot = protectedDirs.ToList();
        foreach (var t in targets) CleanupGuard.ValidateTarget(t, prot);
        Parallel.ForEach(targets, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount), CancellationToken = ct }, t =>
        {
            if (!RootUsable(t)) return;
            DateTime? cutoff = Cutoff(t, nowUtc);
            long f = 0, b = 0;
            foreach (var fi in new DirectoryInfo(t.Root).EnumerateFiles("*", Options(t.Recurse)))
            {
                if (!Qualifies(fi, t, cutoff)) continue;
                f++;
                try { b += fi.Length; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                if ((f & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            }
            Interlocked.Add(ref files, f);
            Interlocked.Add(ref bytes, b);
        });
        return (files, bytes);
    }

    /// <summary>
    /// Xoá nội dung các target (tuần tự). Dừng giữa các file khi huỷ (counters.Cancelled = true).
    /// <paramref name="tick"/> gọi sau mỗi file. Ném <see cref="CleanupSafetyException"/> nếu có đường dẫn ngoài danh sách cho phép.
    /// </summary>
    public static void Delete(IReadOnlyList<CleanupTarget> targets, IEnumerable<string> protectedDirs, DateTime nowUtc,
        CleanupCounters counters, Action? tick, CancellationToken ct)
    {
        var prot = protectedDirs.ToList();
        foreach (var t in targets) CleanupGuard.ValidateTarget(t, prot); // kiểm tra TẤT CẢ trước khi xoá bất cứ thứ gì
        foreach (var t in targets)
        {
            if (ct.IsCancellationRequested) { counters.Cancelled = true; return; }
            if (!RootUsable(t)) continue;
            DeleteTarget(t, targets, Cutoff(t, nowUtc), counters, tick, ct);
            if (counters.Cancelled) return;
        }
    }

    private static void DeleteTarget(CleanupTarget t, IReadOnlyList<CleanupTarget> all, DateTime? cutoff, CleanupCounters c, Action? tick, CancellationToken ct)
    {
        var dirs = new List<(string Path, DateTime Touched)>();
        bool removeDirs = t.Recurse && t.Patterns is null;
        foreach (var fsi in new DirectoryInfo(t.Root).EnumerateFileSystemInfos("*", Options(t.Recurse)))
        {
            if (ct.IsCancellationRequested) { c.Cancelled = true; return; }
            if (fsi is DirectoryInfo)
            {
                // Chụp mốc thời gian TRƯỚC khi xoá file con (xoá con làm đổi mtime của thư mục cha).
                if (removeDirs) dirs.Add((fsi.FullName, Touched(fsi)));
                continue;
            }
            if (!Qualifies(fsi, t, cutoff)) continue;
            CleanupGuard.EnsureAllowed(fsi.FullName, all, false);
            if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            TryDeleteFile((FileInfo)fsi, c);
            tick?.Invoke();
        }
        // Xoá thư mục rỗng (sâu nhất trước), chỉ nếu đủ cũ; không bao giờ xoá thư mục gốc.
        foreach (var (path, touched) in dirs.OrderByDescending(d => d.Path.Length))
        {
            if (ct.IsCancellationRequested) { c.Cancelled = true; return; }
            if (cutoff is not null && touched >= cutoff) continue;
            CleanupGuard.EnsureAllowed(path, all, true);
            try
            {
                if (IsReparse(path)) continue;
                if (Directory.EnumerateFileSystemEntries(path).Any()) continue;
                Directory.Delete(path, false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { /* đang dùng / không đủ quyền: bỏ qua */ }
        }
    }

    private static void TryDeleteFile(FileInfo fi, CleanupCounters c)
    {
        string path = fi.FullName;
        long len = 0;
        FileAttributes attrs = fi.Attributes;
        bool clearedRo = false;
        try
        {
            len = fi.Length;
            if ((attrs & FileAttributes.ReadOnly) != 0) { File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly); clearedRo = true; }
            File.Delete(path);
            c.AddDeleted(len);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            c.AddSkipped(); // đang được dùng / không có quyền: bỏ qua, KHÔNG đổi ACL, KHÔNG xoá khi khởi động lại
            if (clearedRo) { try { File.SetAttributes(path, attrs); } catch (Exception) { } }
        }
    }
}
