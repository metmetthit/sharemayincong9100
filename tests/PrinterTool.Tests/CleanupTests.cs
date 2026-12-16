using System.Diagnostics;
using PrinterTool.Core.Cleanup;

namespace PrinterTool.Tests;

internal sealed class FakeCleanupHost : ICleanupHost, IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "cleanup-test-" + Guid.NewGuid().ToString("N"));
    public string WindowsDir => Path.Combine(Root, "Windows");
    public string ProgramData => Path.Combine(Root, "ProgramData");
    public List<string> Profiles { get; } = new();
    public HashSet<string> RunningProcesses { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, CleanupServiceState> Services { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> FailStop { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> FailStart { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Calls { get; } = new();
    public DateTime UtcNow { get; set; } = DateTime.UtcNow;

    public FakeCleanupHost() { Directory.CreateDirectory(Root); Directory.CreateDirectory(WindowsDir); Directory.CreateDirectory(ProgramData); }

    public string AddProfile(string name)
    {
        string p = Path.Combine(Root, "Users", name);
        Directory.CreateDirectory(Path.Combine(p, "AppData", "Local"));
        Profiles.Add(p);
        return p;
    }

    public IReadOnlyList<string> GetUserProfileDirs() => Profiles;
    public bool IsProcessRunning(string processName, string? pathHint = null) => RunningProcesses.Contains(processName);
    public CleanupServiceState GetServiceState(string n) => Services.GetValueOrDefault(n, CleanupServiceState.NotInstalled);
    public void StopService(string n, TimeSpan t)
    {
        Calls.Add("stop:" + n);
        if (FailStop.Contains(n)) throw new InvalidOperationException("không dừng được " + n);
        Services[n] = CleanupServiceState.Stopped;
    }
    public void StartService(string n, TimeSpan t)
    {
        Calls.Add("start:" + n);
        if (FailStart.Contains(n)) throw new InvalidOperationException("không bật được " + n);
        Services[n] = CleanupServiceState.Running;
    }
    public (long Items, long Bytes) QueryRecycleBin() => (0, 0);
    public void EmptyRecycleBin() => Calls.Add("empty-bin");
    public Task<bool> TryDeleteDeliveryOptimizationCacheAsync(CancellationToken ct) { Calls.Add("do-cmdlet"); return Task.FromResult(false); }
    public long? GetSystemDriveFreeBytes() => 1000;

    public void Dispose()
    {
        try
        {
            foreach (string f in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            Directory.Delete(Root, true);
        }
        catch { /* dọn rác test: bỏ qua */ }
    }
}

public class CleanupTests
{
    private static readonly string[] NoProtected = Array.Empty<string>();

    private static string Write(string path, int bytes = 100, DateTime? age = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        if (age is { } a) { File.SetCreationTimeUtc(path, a); File.SetLastWriteTimeUtc(path, a); }
        return path;
    }

    private static CleanupCounters Delete(FakeCleanupHost h, IReadOnlyList<CleanupTarget> targets, Action? tick = null, CancellationToken ct = default)
    {
        var c = new CleanupCounters();
        CleanupEngine.Delete(targets, NoProtected, h.UtcNow, c, tick, ct);
        return c;
    }

    // ---------------------------------------------------------------- định dạng
    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1536, "1,5 KB")]
    [InlineData(1048576, "1,0 MB")]
    [InlineData(1342177280, "1,25 GB")]
    [InlineData(-5, "0 B")]
    public void FormatBytes(long v, string expect) => Assert.Equal(expect, CleanupFormat.Bytes(v));

    [Fact] public void FormatCount() => Assert.Equal("12.345", CleanupFormat.Count(12345));

    // ---------------------------------------------------------------- allow-list
    [Fact]
    public void Guard_RefusesOutsideRootSiblingRootItselfAndTraversal()
    {
        using var h = new FakeCleanupHost();
        string root = Path.Combine(h.Root, "x", "Temp");
        var targets = new[] { new CleanupTarget(root) };
        CleanupGuard.EnsureAllowed(Path.Combine(root, "a", "b.tmp"), targets, false); // hợp lệ
        Assert.Throws<CleanupSafetyException>(() => CleanupGuard.EnsureAllowed(Path.Combine(h.Root, "x", "Other", "b.tmp"), targets, false));
        Assert.Throws<CleanupSafetyException>(() => CleanupGuard.EnsureAllowed(Path.Combine(h.Root, "x", "Temp2", "b.tmp"), targets, false)); // trùng tiền tố
        Assert.Throws<CleanupSafetyException>(() => CleanupGuard.EnsureAllowed(root, targets, true));                                         // chính thư mục gốc
        Assert.Throws<CleanupSafetyException>(() => CleanupGuard.EnsureAllowed(Path.Combine(root, "..", "Other", "b.tmp"), targets, false));    // thoát bằng ..
        Assert.Throws<CleanupSafetyException>(() => CleanupGuard.EnsureAllowed(Path.Combine(root, "Downloads", "b.tmp"), targets, false));     // vùng cấm
    }

    [Fact]
    public void Guard_PatternTargetOnlyMatchesNamesAndNeverDirectories()
    {
        using var h = new FakeCleanupHost();
        string root = Path.Combine(h.Root, "Explorer");
        var targets = new[] { new CleanupTarget(root, null, new[] { "thumbcache_*.db" }, false) };
        CleanupGuard.EnsureAllowed(Path.Combine(root, "thumbcache_256.db"), targets, false);
        Assert.Throws<CleanupSafetyException>(() => CleanupGuard.EnsureAllowed(Path.Combine(root, "other.db"), targets, false));
        Assert.Throws<CleanupSafetyException>(() => CleanupGuard.EnsureAllowed(Path.Combine(root, "sub", "thumbcache_1.db"), targets, false));
        Assert.Throws<CleanupSafetyException>(() => CleanupGuard.EnsureAllowed(Path.Combine(root, "sub"), targets, true));
    }

    [Fact]
    public void ValidateTarget_RefusesDriveUserFoldersAndSystemDirs()
    {
        using var h = new FakeCleanupHost();
        var prot = new[] { h.WindowsDir, h.ProgramData };
        Assert.Throws<CleanupSafetyException>(() => CleanupGuard.ValidateTarget(new CleanupTarget(Path.GetPathRoot(h.Root)!), prot));
        Assert.Throws<CleanupSafetyException>(() => CleanupGuard.ValidateTarget(new CleanupTarget(Path.Combine(h.Root, "Users", "bob", "Downloads")), prot));
        Assert.Throws<CleanupSafetyException>(() => CleanupGuard.ValidateTarget(new CleanupTarget(Path.Combine(h.Root, "Windows.old", "x")), prot));
        Assert.Throws<CleanupSafetyException>(() => CleanupGuard.ValidateTarget(new CleanupTarget(h.WindowsDir), prot));
        Assert.Throws<CleanupSafetyException>(() => CleanupGuard.ValidateTarget(new CleanupTarget(@"relative\path"), prot));
        CleanupGuard.ValidateTarget(new CleanupTarget(Path.Combine(h.WindowsDir, "Temp")), prot);
        // MEMORY.DMP: gốc là C:\Windows nhưng chỉ nhắm đúng 1 tên file, không đệ quy → được phép
        CleanupGuard.ValidateTarget(new CleanupTarget(h.WindowsDir, null, new[] { "MEMORY.DMP" }, false), prot);
        Assert.Throws<CleanupSafetyException>(() => CleanupGuard.ValidateTarget(new CleanupTarget(h.WindowsDir, null, new[] { "*.dmp" }, false), prot));
    }

    [Fact]
    public void Delete_RefusesWholeRunWhenAnyTargetIsForbidden_BeforeTouchingAnything()
    {
        using var h = new FakeCleanupHost();
        string good = Write(Path.Combine(h.Root, "Good", "a.tmp"), 10);
        string dl = Write(Path.Combine(h.Root, "Users", "bob", "Downloads", "keep.pdf"), 10);
        var targets = new[] { new CleanupTarget(Path.GetDirectoryName(good)!), new CleanupTarget(Path.GetDirectoryName(dl)!) };
        Assert.Throws<CleanupSafetyException>(() => Delete(h, targets));
        Assert.True(File.Exists(good));
        Assert.True(File.Exists(dl));
    }

    // ---------------------------------------------------------------- xoá cơ bản, tuổi, gốc
    [Fact]
    public void Delete_AgeFilter_KeepsRecentFiles_RemovesOldFilesAndEmptyOldDirs_KeepsRoot()
    {
        using var h = new FakeCleanupHost();
        string root = Path.Combine(h.Root, "Temp");
        var old = DateTime.UtcNow.AddDays(-3);
        string oldFile = Write(Path.Combine(root, "old.tmp"), 1000, old);
        string newFile = Write(Path.Combine(root, "new.tmp"), 1000, DateTime.UtcNow.AddHours(-1));
        // file copy: mtime cũ nhưng creation mới → phải giữ
        string copied = Write(Path.Combine(root, "copied.tmp"), 1000, old);
        File.SetCreationTimeUtc(copied, DateTime.UtcNow.AddMinutes(-5));
        string nested = Write(Path.Combine(root, "dirOld", "deep", "x.tmp"), 500, old);
        Directory.SetLastWriteTimeUtc(Path.Combine(root, "dirOld", "deep"), old); Directory.SetCreationTimeUtc(Path.Combine(root, "dirOld", "deep"), old);
        Directory.SetLastWriteTimeUtc(Path.Combine(root, "dirOld"), old); Directory.SetCreationTimeUtc(Path.Combine(root, "dirOld"), old);
        string keepDir = Path.Combine(root, "dirNew"); Directory.CreateDirectory(keepDir);

        var c = Delete(h, new[] { new CleanupTarget(root, TimeSpan.FromHours(24)) });

        Assert.False(File.Exists(oldFile));
        Assert.False(File.Exists(nested));
        Assert.False(Directory.Exists(Path.Combine(root, "dirOld")));   // rỗng + cũ → xoá
        Assert.True(File.Exists(newFile));
        Assert.True(File.Exists(copied));
        Assert.True(Directory.Exists(keepDir));                          // mới → giữ
        Assert.True(Directory.Exists(root));                             // KHÔNG xoá thư mục gốc
        Assert.Equal(2, c.Deleted);
        Assert.Equal(1500, c.Freed);
        Assert.Equal(0, c.Skipped);
    }

    [Fact]
    public void Delete_NoAge_RemovesEverythingButKeepsRoot()
    {
        using var h = new FakeCleanupHost();
        string root = Path.Combine(h.Root, "Cache");
        Write(Path.Combine(root, "a.bin"), 10); Write(Path.Combine(root, "s", "b.bin"), 20);
        var ro = Write(Path.Combine(root, "ro.bin"), 5); File.SetAttributes(ro, FileAttributes.ReadOnly);
        var c = Delete(h, new[] { new CleanupTarget(root) });
        Assert.True(Directory.Exists(root));
        Assert.Empty(Directory.GetFileSystemEntries(root));
        Assert.Equal(3, c.Deleted);
        Assert.Equal(35, c.Freed);
    }

    [Fact]
    public void Scan_MatchesDelete_AndCountsOnlyQualifyingFiles()
    {
        using var h = new FakeCleanupHost();
        string root = Path.Combine(h.Root, "Temp");
        Write(Path.Combine(root, "old.tmp"), 100, DateTime.UtcNow.AddDays(-2));
        Write(Path.Combine(root, "s", "old2.tmp"), 50, DateTime.UtcNow.AddDays(-2));
        Write(Path.Combine(root, "new.tmp"), 999);
        var (f, b) = CleanupEngine.Scan(new[] { new CleanupTarget(root, TimeSpan.FromHours(24)) }, NoProtected, h.UtcNow, default);
        Assert.Equal(2, f);
        Assert.Equal(150, b);
    }

    [Fact]
    public void Delete_CbsPatterns_OnlyOldLogAndCab_NotRecursive()
    {
        using var h = new FakeCleanupHost();
        string root = Path.Combine(h.Root, "CBS");
        var old = DateTime.UtcNow.AddDays(-30);
        string log = Write(Path.Combine(root, "a.log"), 10, old), cab = Write(Path.Combine(root, "b.cab"), 10, old);
        string txt = Write(Path.Combine(root, "c.txt"), 10, old), logx = Write(Path.Combine(root, "d.log2"), 10, old);
        string recent = Write(Path.Combine(root, "e.log"), 10, DateTime.UtcNow.AddDays(-1));
        string sub = Write(Path.Combine(root, "sub", "f.log"), 10, old);
        Delete(h, new[] { new CleanupTarget(root, TimeSpan.FromDays(7), new[] { "*.log", "*.cab" }, false) });
        Assert.False(File.Exists(log)); Assert.False(File.Exists(cab));
        Assert.True(File.Exists(txt)); Assert.True(File.Exists(logx)); Assert.True(File.Exists(recent)); Assert.True(File.Exists(sub));
    }

    [Fact]
    public void Delete_ThumbCachePatterns_LeavesOtherFilesInExplorerFolder()
    {
        using var h = new FakeCleanupHost();
        string root = Path.Combine(h.Root, "Explorer");
        string t = Write(Path.Combine(root, "thumbcache_256.db")), i = Write(Path.Combine(root, "iconcache_32.db"));
        string other = Write(Path.Combine(root, "settings.dat")), sub = Write(Path.Combine(root, "sub", "thumbcache_1.db"));
        var c = Delete(h, new[] { new CleanupTarget(root, null, new[] { "thumbcache_*.db", "iconcache_*.db" }, false) });
        Assert.False(File.Exists(t)); Assert.False(File.Exists(i));
        Assert.True(File.Exists(other)); Assert.True(File.Exists(sub));
        Assert.Equal(2, c.Deleted);
    }

    // ---------------------------------------------------------------- đang dùng / reparse / huỷ
    [Fact]
    public void Delete_InUseFile_IsSkippedAndCounted_OthersStillDeleted()
    {
        using var h = new FakeCleanupHost();
        string root = Path.Combine(h.Root, "Temp");
        string locked = Write(Path.Combine(root, "locked.tmp"), 50);
        string free = Write(Path.Combine(root, "free.tmp"), 70);
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var c = Delete(h, new[] { new CleanupTarget(root) });
            Assert.Equal(1, c.Skipped);
            Assert.Equal(1, c.Deleted);
            Assert.Equal(70, c.Freed);
        }
        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(free));
    }

    [Fact]
    public void Delete_DoesNotFollowOrDeleteJunction()
    {
        using var h = new FakeCleanupHost();
        string root = Path.Combine(h.Root, "Temp");
        string outside = Path.Combine(h.Root, "Outside");
        string precious = Write(Path.Combine(outside, "precious.doc"), 10);
        Directory.CreateDirectory(root);
        string link = Path.Combine(root, "link");
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        using (var p = Process.Start(psi)!) { p.WaitForExit(10000); }
        if (!Directory.Exists(link)) return; // không tạo được junction trên máy này → bỏ qua test
        Write(Path.Combine(root, "normal.tmp"), 5);

        var c = Delete(h, new[] { new CleanupTarget(root) });
        var (files, _) = CleanupEngine.Scan(new[] { new CleanupTarget(root) }, NoProtected, h.UtcNow, default);

        Assert.True(File.Exists(precious));             // không đi theo junction
        Assert.True(Directory.Exists(link));            // bản thân junction cũng giữ nguyên
        Assert.Equal(1, c.Deleted);
        Assert.Equal(0, files);
        // gỡ junction (không đệ quy) để dọn thư mục test
        Directory.Delete(link, false);
    }

    [Fact]
    public void Delete_Cancel_StopsBetweenFiles()
    {
        using var h = new FakeCleanupHost();
        string root = Path.Combine(h.Root, "Temp");
        for (int i = 0; i < 20; i++) Write(Path.Combine(root, $"f{i}.tmp"), 10);
        using var cts = new CancellationTokenSource();
        int n = 0;
        var c = Delete(h, new[] { new CleanupTarget(root) }, () => { if (++n == 3) cts.Cancel(); }, cts.Token);
        Assert.True(c.Cancelled);
        Assert.Equal(3, c.Deleted);
        Assert.Equal(17, Directory.GetFiles(root).Length);
    }

    // ---------------------------------------------------------------- trình duyệt
    private static void MakeChromeProfile(string local, string browserRel, string profile)
    {
        string p = Path.Combine(local, browserRel, profile);
        foreach (string f in new[] { @"Cache\Cache_Data\data_0", @"Code Cache\js\a", @"GPUCache\g", "Cookies", "Network\\Cookies", "Login Data", "History", "Bookmarks", "Preferences", @"Local Storage\leveldb\x", @"Extensions\e\m.json", "Web Data" })
            Write(Path.Combine(p, f), 10);
    }

    [Fact]
    public void BrowserTargets_AreCacheFoldersOnly_AndDeleteLeavesCookiesPasswordsHistory()
    {
        using var h = new FakeCleanupHost();
        string user = h.AddProfile("bob");
        string local = Path.Combine(user, "AppData", "Local");
        foreach (var b in CleanupCategories.Browsers.Where(b => !b.IsFirefox))
        {
            MakeChromeProfile(local, b.UserDataRelative, "Default");
            MakeChromeProfile(local, b.UserDataRelative, "Profile 2");
        }
        Write(Path.Combine(local, @"Mozilla\Firefox\Profiles\abc.default\cache2\entries\e1"), 10);
        Write(Path.Combine(local, @"Mozilla\Firefox\Profiles\abc.default\cookies.sqlite"), 10);

        var cat = CleanupCategories.Build(h).Single(c => c.Id == CleanupCategories.IdBrowser);
        Assert.Null(cat.Note);
        Assert.Equal(4 * 2 * 3 + 1, cat.Targets.Count);
        foreach (var t in cat.Targets)
        {
            string n = t.Root.Replace('/', '\\');
            Assert.True(n.EndsWith(@"\Cache\Cache_Data") || n.EndsWith(@"\Code Cache") || n.EndsWith(@"\GPUCache") || n.EndsWith(@"\cache2"), n);
            foreach (string bad in new[] { "Cookies", "Login Data", "History", "Bookmarks", "Web Data", "Local Storage", "Extensions", "Preferences" })
                Assert.DoesNotContain(@"\" + bad, n);
        }

        var c = Delete(h, cat.Targets);
        Assert.True(c.Deleted > 0);
        foreach (var b in CleanupCategories.Browsers.Where(b => !b.IsFirefox))
        {
            string p = Path.Combine(local, b.UserDataRelative, "Default");
            Assert.True(File.Exists(Path.Combine(p, "Cookies")));
            Assert.True(File.Exists(Path.Combine(p, "Network", "Cookies")));
            Assert.True(File.Exists(Path.Combine(p, "Login Data")));
            Assert.True(File.Exists(Path.Combine(p, "History")));
            Assert.True(File.Exists(Path.Combine(p, "Bookmarks")));
            Assert.True(File.Exists(Path.Combine(p, "Web Data")));
            Assert.True(File.Exists(Path.Combine(p, "Local Storage", "leveldb", "x")));
            Assert.True(File.Exists(Path.Combine(p, "Extensions", "e", "m.json")));
            Assert.False(File.Exists(Path.Combine(p, "Cache", "Cache_Data", "data_0")));
        }
        Assert.True(File.Exists(Path.Combine(local, @"Mozilla\Firefox\Profiles\abc.default\cookies.sqlite")));
        Assert.False(File.Exists(Path.Combine(local, @"Mozilla\Firefox\Profiles\abc.default\cache2\entries\e1")));
    }

    [Fact]
    public void Browser_RunningBrowserIsSkippedWithVietnameseMessage()
    {
        using var h = new FakeCleanupHost();
        string local = Path.Combine(h.AddProfile("bob"), "AppData", "Local");
        MakeChromeProfile(local, @"Google\Chrome\User Data", "Default");
        MakeChromeProfile(local, @"Microsoft\Edge\User Data", "Default");
        h.RunningProcesses.Add("chrome");
        var cat = CleanupCategories.Build(h).Single(c => c.Id == CleanupCategories.IdBrowser);
        Assert.Equal("Hãy đóng Chrome rồi quét lại", cat.Note);
        Assert.DoesNotContain(cat.Targets, t => t.Root.Contains("Chrome"));
        Assert.Contains(cat.Targets, t => t.Root.Contains("Edge"));
    }

    // ---------------------------------------------------------------- danh mục
    [Fact]
    public void Categories_DefaultsAndRoots()
    {
        using var h = new FakeCleanupHost();
        string a = h.AddProfile("alice"), b = h.AddProfile("bob");
        Directory.CreateDirectory(Path.Combine(a, "AppData", "Local", "Temp"));
        Directory.CreateDirectory(Path.Combine(b, "AppData", "Local", "Temp"));
        Directory.CreateDirectory(Path.Combine(h.WindowsDir, "Temp"));
        Write(Path.Combine(h.WindowsDir, "MEMORY.DMP"), 10);
        var cats = CleanupCategories.Build(h).ToDictionary(c => c.Id);
        Assert.Equal(10, cats.Count);
        Assert.Equal(2, cats[CleanupCategories.IdUserTemp].Targets.Count);                       // mọi profile
        Assert.All(cats[CleanupCategories.IdUserTemp].Targets, t => Assert.Equal(TimeSpan.FromHours(24), t.MinAge));
        Assert.Equal(TimeSpan.FromHours(24), cats[CleanupCategories.IdWinTemp].Targets.Single().MinAge);
        Assert.False(cats[CleanupCategories.IdRecycle].DefaultChecked);
        Assert.False(cats[CleanupCategories.IdDump].DefaultChecked);
        Assert.False(cats[CleanupCategories.IdCbsLogs].DefaultChecked);
        Assert.True(cats[CleanupCategories.IdWuDownload].DefaultChecked);
        Assert.Contains("TICK", cats[CleanupCategories.IdWuDownload].Description);
        Assert.Equal(new[] { "wuauserv", "bits" }, cats[CleanupCategories.IdWuDownload].StopServices);
        Assert.Contains(cats[CleanupCategories.IdDump].Targets, t => t.Patterns is { Count: 1 } p && p[0] == "MEMORY.DMP" && !t.Recurse);
        Assert.Equal(CleanupKind.RecycleBin, cats[CleanupCategories.IdRecycle].Kind);
    }

    // ---------------------------------------------------------------- dịch vụ
    [Fact]
    public async Task ServiceGuard_StopsRunningAndRestoresOnlyThoseThatWereRunning()
    {
        using var h = new FakeCleanupHost();
        h.Services["wuauserv"] = CleanupServiceState.Running;
        h.Services["bits"] = CleanupServiceState.Stopped; // đã dừng sẵn → không được bật lên
        var problems = new List<string>();
        bool ran = false;
        await ServiceGuard.WithStoppedAsync(h, new[] { "wuauserv", "bits" }, problems, () => { ran = true; Assert.Equal(CleanupServiceState.Stopped, h.Services["wuauserv"]); return Task.CompletedTask; });
        Assert.True(ran);
        Assert.Equal(new[] { "stop:wuauserv", "start:wuauserv" }, h.Calls);
        Assert.Equal(CleanupServiceState.Running, h.Services["wuauserv"]);
        Assert.Equal(CleanupServiceState.Stopped, h.Services["bits"]);
        Assert.Empty(problems);
    }

    [Fact]
    public async Task ServiceGuard_FailureInTheMiddle_StillRestoresWhatWasStopped()
    {
        using var h = new FakeCleanupHost();
        h.Services["wuauserv"] = CleanupServiceState.Running;
        h.Services["bits"] = CleanupServiceState.Running;
        h.FailStop.Add("bits");
        bool ran = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => ServiceGuard.WithStoppedAsync(h, new[] { "wuauserv", "bits" }, new List<string>(), () => { ran = true; return Task.CompletedTask; }));
        Assert.False(ran);                                                       // không xoá khi chưa dừng hết dịch vụ
        Assert.Equal(CleanupServiceState.Running, h.Services["wuauserv"]);       // wuauserv được bật lại
        Assert.Contains("start:bits", h.Calls);                                  // bits cũng được thử bật lại (có thể đã dừng 1 phần)
    }

    [Fact]
    public async Task ServiceGuard_BodyThrows_OrCancelled_RestoresInFinally()
    {
        using var h = new FakeCleanupHost();
        h.Services["wuauserv"] = CleanupServiceState.Running;
        h.Services["bits"] = CleanupServiceState.Running;
        await Assert.ThrowsAsync<OperationCanceledException>(() => ServiceGuard.WithStoppedAsync(h, new[] { "wuauserv", "bits" }, new List<string>(), () => throw new OperationCanceledException()));
        Assert.Equal(CleanupServiceState.Running, h.Services["wuauserv"]);
        Assert.Equal(CleanupServiceState.Running, h.Services["bits"]);
        Assert.Equal(new[] { "stop:wuauserv", "stop:bits", "start:bits", "start:wuauserv" }, h.Calls); // bật lại ngược thứ tự
    }

    [Fact]
    public async Task ServiceGuard_RestoreFailureIsReported_AndOtherServicesStillRestored()
    {
        using var h = new FakeCleanupHost();
        h.Services["wuauserv"] = CleanupServiceState.Running;
        h.Services["bits"] = CleanupServiceState.Running;
        h.FailStart.Add("bits");
        var problems = new List<string>();
        await ServiceGuard.WithStoppedAsync(h, new[] { "wuauserv", "bits" }, problems, () => Task.CompletedTask);
        Assert.Single(problems);
        Assert.Contains("bits", problems[0]);
        Assert.Equal(CleanupServiceState.Running, h.Services["wuauserv"]);
    }

    [Fact]
    public async Task ServiceGuard_NotInstalledServiceIsIgnored()
    {
        using var h = new FakeCleanupHost();
        await ServiceGuard.WithStoppedAsync(h, new[] { "wuauserv" }, new List<string>(), () => Task.CompletedTask);
        Assert.Empty(h.Calls);
    }

    // ---------------------------------------------------------------- end-to-end với host giả
    [Fact]
    public async Task Service_ScanThenRun_EndToEnd_WithServicesAndSkippedFile()
    {
        using var h = new FakeCleanupHost();
        string user = h.AddProfile("bob");
        var old = DateTime.UtcNow.AddDays(-5);
        string t1 = Write(Path.Combine(user, "AppData", "Local", "Temp", "a.tmp"), 1000, old);
        string locked = Write(Path.Combine(user, "AppData", "Local", "Temp", "b.tmp"), 400, old);
        string wu = Write(Path.Combine(h.WindowsDir, "SoftwareDistribution", "Download", "u", "pkg.cab"), 3000, old);
        string precious = Write(Path.Combine(user, "Documents", "keep.docx"), 10, old);
        h.Services["wuauserv"] = CleanupServiceState.Running;
        h.Services["bits"] = CleanupServiceState.Running;

        var svc = new CleanupService(h);
        var seen = new List<string>();
        var scan = await svc.ScanAsync(svc.BuildCategories(), r => { lock (seen) seen.Add(r.Category.Id); }, default);
        Assert.Equal(10, seen.Count);
        Assert.Equal(CleanupCategories.IdWuDownload, scan[0].Category.Id);   // sắp xếp giảm dần theo dung lượng
        Assert.Equal(3000, scan[0].Bytes);
        var picked = scan.Where(r => r.Category.Id is CleanupCategories.IdUserTemp or CleanupCategories.IdWuDownload).ToList();

        CleanupRunReport rep;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            rep = await svc.RunAsync(picked, null, default);

        Assert.Equal(4000, rep.FreedBytes);
        Assert.Equal(1, rep.SkippedFiles);
        Assert.False(rep.Cancelled);
        Assert.False(File.Exists(t1)); Assert.False(File.Exists(wu)); Assert.True(File.Exists(locked)); Assert.True(File.Exists(precious));
        Assert.Equal(CleanupServiceState.Running, h.Services["wuauserv"]);
        Assert.Equal(CleanupServiceState.Running, h.Services["bits"]);
        Assert.Equal(1000, rep.DriveFreeBefore);
    }

    [Fact]
    public async Task Service_ServiceStopFailure_AbortsThatCategoryOnly_NoFilesDeleted()
    {
        using var h = new FakeCleanupHost();
        var old = DateTime.UtcNow.AddDays(-5);
        string wu = Write(Path.Combine(h.WindowsDir, "SoftwareDistribution", "Download", "pkg.cab"), 3000, old);
        h.Services["wuauserv"] = CleanupServiceState.Running;
        h.Services["bits"] = CleanupServiceState.Running;
        h.FailStop.Add("bits");
        var svc = new CleanupService(h);
        var scan = await svc.ScanAsync(svc.BuildCategories().Where(c => c.Id == CleanupCategories.IdWuDownload).ToList(), null, default);
        var rep = await svc.RunAsync(scan, null, default);
        Assert.NotNull(rep.Categories.Single().Error);
        Assert.True(File.Exists(wu));
        Assert.Equal(CleanupServiceState.Running, h.Services["wuauserv"]);
    }
}
