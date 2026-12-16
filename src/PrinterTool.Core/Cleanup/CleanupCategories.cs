namespace PrinterTool.Core.Cleanup;

/// <summary>Định nghĩa các danh mục — CHỈ các vị trí quen thuộc, không có gì khác. Roots được resolve tại thời điểm gọi (lúc quét).</summary>
public static class CleanupCategories
{
    public const string IdUserTemp = "temp-user", IdWinTemp = "temp-windows", IdWuDownload = "wu-download",
        IdRecycle = "recycle-bin", IdWer = "wer", IdDump = "bsod-dump", IdThumbs = "thumbnails",
        IdDeliveryOpt = "delivery-opt", IdBrowser = "browser-cache", IdCbsLogs = "cbs-logs";

    public static readonly TimeSpan TempMinAge = TimeSpan.FromHours(24);
    public static readonly TimeSpan LogMinAge = TimeSpan.FromDays(7);

    public sealed record BrowserInfo(string Display, string Process, string UserDataRelative, bool IsFirefox, string? PathHint = null);

    public static readonly IReadOnlyList<BrowserInfo> Browsers = new[]
    {
        new BrowserInfo("Chrome", "chrome", @"Google\Chrome\User Data", false),
        new BrowserInfo("Edge", "msedge", @"Microsoft\Edge\User Data", false),
        new BrowserInfo("Cốc Cốc", "browser", @"CocCoc\Browser\User Data", false, "CocCoc"),
        new BrowserInfo("Brave", "brave", @"BraveSoftware\Brave-Browser\User Data", false),
        new BrowserInfo("Firefox", "firefox", @"Mozilla\Firefox\Profiles", true),
    };

    /// <summary>Thư mục cache (và CHỈ cache) bên trong một profile Chromium. Không bao giờ gồm Cookies/Login Data/History/Local Storage...</summary>
    public static readonly string[] ChromiumCacheRelative = { @"Cache\Cache_Data", "Code Cache", "GPUCache" };

    public static IReadOnlyList<CleanupCategory> Build(ICleanupHost host)
    {
        var profiles = host.GetUserProfileDirs();
        string Local(string p) => Path.Combine(p, "AppData", "Local");
        var cats = new List<CleanupCategory>();

        cats.Add(new CleanupCategory
        {
            Id = IdUserTemp, Name = "File tạm của người dùng", DefaultChecked = true,
            Description = "Thư mục Temp của mọi tài khoản trên máy; chỉ xoá file/thư mục cũ hơn 24 giờ (không đụng bộ cài đang chạy).",
            Targets = Existing(profiles.Select(p => new CleanupTarget(Path.Combine(Local(p), "Temp"), TempMinAge))),
        });
        cats.Add(new CleanupCategory
        {
            Id = IdWinTemp, Name = "File tạm Windows", DefaultChecked = true,
            Description = "C:\\Windows\\Temp; chỉ xoá file/thư mục cũ hơn 24 giờ.",
            Targets = Existing(new[] { new CleanupTarget(Path.Combine(host.WindowsDir, "Temp"), TempMinAge) }),
        });
        cats.Add(new CleanupCategory
        {
            Id = IdWuDownload, Name = "Bộ nhớ đệm Windows Update", DefaultChecked = true,
            Description = "File cập nhật đã tải (SoftwareDistribution\\Download). Mặc định ĐƯỢC TICK. Tool tạm dừng dịch vụ Windows Update/BITS rồi bật lại như cũ; Windows sẽ tự tải lại khi cần.",
            Targets = Existing(new[] { new CleanupTarget(Path.Combine(host.WindowsDir, "SoftwareDistribution", "Download")) }),
            StopServices = new[] { "wuauserv", "bits" },
        });
        cats.Add(new CleanupCategory
        {
            Id = IdRecycle, Name = "Thùng rác (tất cả ổ đĩa)", DefaultChecked = false,
            Description = "Xoá vĩnh viễn mọi thứ trong Thùng rác. Mặc định KHÔNG tick vì đây là dữ liệu người dùng.",
            Kind = CleanupKind.RecycleBin,
        });
        cats.Add(new CleanupCategory
        {
            Id = IdWer, Name = "Báo cáo lỗi Windows", DefaultChecked = true,
            Description = "Báo cáo lỗi đã lưu/đang chờ gửi (WER) và CrashDumps của từng người dùng.",
            Targets = Existing(new[]
            {
                new CleanupTarget(Path.Combine(host.ProgramData, "Microsoft", "Windows", "WER", "ReportArchive")),
                new CleanupTarget(Path.Combine(host.ProgramData, "Microsoft", "Windows", "WER", "ReportQueue")),
            }.Concat(profiles.Select(p => new CleanupTarget(Path.Combine(Local(p), "CrashDumps"))))),
        });
        cats.Add(new CleanupCategory
        {
            Id = IdDump, Name = "File dump lỗi màn hình xanh", DefaultChecked = false,
            Description = "C:\\Windows\\Minidump và MEMORY.DMP. Mặc định KHÔNG tick: kỹ thuật viên có thể cần để tìm nguyên nhân màn hình xanh.",
            Targets = Existing(new[] { new CleanupTarget(Path.Combine(host.WindowsDir, "Minidump")) })
                .Concat(File.Exists(Path.Combine(host.WindowsDir, "MEMORY.DMP"))
                    ? new[] { new CleanupTarget(host.WindowsDir, null, new[] { "MEMORY.DMP" }, false) }
                    : Array.Empty<CleanupTarget>()).ToList(),
        });
        cats.Add(new CleanupCategory
        {
            Id = IdThumbs, Name = "Bộ nhớ đệm hình thu nhỏ", DefaultChecked = true,
            Description = "thumbcache_*.db và iconcache_*.db của Explorer; file đang dùng sẽ được bỏ qua (Windows tự tạo lại).",
            Targets = Existing(profiles.Select(p => new CleanupTarget(Path.Combine(Local(p), "Microsoft", "Windows", "Explorer"), null,
                new[] { "thumbcache_*.db", "iconcache_*.db" }, false))),
        });
        cats.Add(new CleanupCategory
        {
            Id = IdDeliveryOpt, Name = "Delivery Optimization", DefaultChecked = true,
            Description = "Bộ nhớ đệm chia sẻ bản cập nhật Windows. Dùng lệnh Delete-DeliveryOptimizationCache nếu có, nếu không thì dọn thư mục Cache.",
            Kind = CleanupKind.DeliveryOptimization,
            Targets = Existing(new[] { new CleanupTarget(Path.Combine(host.WindowsDir, "ServiceProfiles", "NetworkService", "AppData", "Local",
                "Microsoft", "Windows", "DeliveryOptimization", "Cache")) }),
        });
        cats.Add(BuildBrowser(host, profiles));
        cats.Add(new CleanupCategory
        {
            Id = IdCbsLogs, Name = "Log cũ của Windows", DefaultChecked = false,
            Description = "C:\\Windows\\Logs\\CBS: *.log và *.cab cũ hơn 7 ngày. Mặc định KHÔNG tick (log có thể cần để chẩn đoán lỗi cập nhật).",
            Targets = Existing(new[] { new CleanupTarget(Path.Combine(host.WindowsDir, "Logs", "CBS"), LogMinAge, new[] { "*.log", "*.cab" }, false) }),
        });
        return cats;
    }

    private static CleanupCategory BuildBrowser(ICleanupHost host, IReadOnlyList<string> profiles)
    {
        var targets = new List<CleanupTarget>();
        var notes = new List<string>();
        foreach (var b in Browsers)
        {
            var bt = new List<CleanupTarget>();
            foreach (string p in profiles)
                bt.AddRange(BrowserCacheTargets(b, Path.Combine(p, "AppData", "Local")));
            if (bt.Count == 0) continue;
            if (host.IsProcessRunning(b.Process, b.PathHint)) { notes.Add($"Hãy đóng {b.Display} rồi quét lại"); continue; }
            targets.AddRange(bt);
        }
        return new CleanupCategory
        {
            Id = IdBrowser, Name = "Bộ nhớ đệm trình duyệt", DefaultChecked = true,
            Description = "CHỈ thư mục cache của Chrome, Edge, Cốc Cốc, Brave, Firefox (từng người dùng). Không đụng cookie, lịch sử, mật khẩu, dấu trang. Trình duyệt đang chạy sẽ được bỏ qua.",
            Targets = targets,
            Note = notes.Count == 0 ? null : string.Join("; ", notes),
        };
    }

    /// <summary>Ánh xạ trình duyệt → các thư mục cache hiện có của một người dùng (chỉ cache, nhờ vậy test được).</summary>
    public static IReadOnlyList<CleanupTarget> BrowserCacheTargets(BrowserInfo b, string localAppData)
    {
        var res = new List<CleanupTarget>();
        string baseDir = Path.Combine(localAppData, b.UserDataRelative);
        if (!Directory.Exists(baseDir)) return res;
        try
        {
            foreach (string profile in Directory.EnumerateDirectories(baseDir))
            {
                if (b.IsFirefox)
                {
                    string c = Path.Combine(profile, "cache2");
                    if (Directory.Exists(c)) res.Add(new CleanupTarget(c));
                    continue;
                }
                string name = Path.GetFileName(profile);
                bool isProfile = name.Equals("Default", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase)
                    || File.Exists(Path.Combine(profile, "Preferences"));
                if (!isProfile) continue;
                foreach (string rel in ChromiumCacheRelative)
                {
                    string c = Path.Combine(profile, rel);
                    if (Directory.Exists(c)) res.Add(new CleanupTarget(c));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return res;
    }

    private static IReadOnlyList<CleanupTarget> Existing(IEnumerable<CleanupTarget> targets) =>
        targets.Where(t => Directory.Exists(t.Root)).ToList();
}
