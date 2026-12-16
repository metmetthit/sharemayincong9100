using System.Security.Cryptography;
using System.Text;
using PrinterTool.Core.Diagnostics;
using PrinterTool.Core.Security;

namespace PrinterTool.Tests;

/// <summary>D32 — khoá mật khẩu app. Dùng số vòng PBKDF2 tối thiểu (210000) cho nhanh; đồng hồ và bộ mã hoá được tiêm vào.</summary>
public sealed class AppLockTests : IDisposable
{
    private const string Pw = "Mật-khẩu-Đúng 123";
    private static readonly AppLockHash HashA = AppLockHash.Create(Pw, AppLockHash.MinIterations);
    private static readonly AppLockHash HashB = AppLockHash.Create("mat-khau-khac-456", AppLockHash.MinIterations);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "applock-tests-" + Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 12, 16, 8, 0, 0, DateTimeKind.Utc);

    public AppLockTests() { TestSupport.Init(); Directory.CreateDirectory(_dir); }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private string StatePath => Path.Combine(_dir, "applock.state");

    /// <summary>Bộ mã hoá giả: gắn thẻ entropy + tổng kiểm; sửa 1 byte hoặc sai entropy → CryptographicException (giống DPAPI).</summary>
    private sealed class FakeProtector : IAppLockProtector
    {
        public byte[] Protect(byte[] data, byte[] entropy)
        {
            byte[] tag = SHA256.HashData(entropy.Concat(data).ToArray());
            return tag.Concat(data.Select(b => (byte)(b ^ 0x5A))).ToArray();
        }
        public byte[] Unprotect(byte[] data, byte[] entropy)
        {
            if (data.Length < 32) throw new CryptographicException("ngắn");
            byte[] plain = data.Skip(32).Select(b => (byte)(b ^ 0x5A)).ToArray();
            if (!SHA256.HashData(entropy.Concat(plain).ToArray()).AsSpan().SequenceEqual(data.AsSpan(0, 32))) throw new CryptographicException("sai thẻ");
            return plain;
        }
    }

    private AppLockService NewService(AppLockHash? hash = null, IAppLockProtector? prot = null)
    {
        hash ??= HashA;
        return new AppLockService(hash, new AppLockStateStore(StatePath, prot ?? new FakeProtector(), hash), () => _now);
    }

    // ------------------------------------------------------------ băm

    [Fact]
    public void Hash_RoundTrip_and_wrong_password()
    {
        Assert.True(HashA.Verify(Pw));
        Assert.False(HashA.Verify(Pw + "x"));
        Assert.False(HashA.Verify(""));
        Assert.False(HashA.Verify(null));
        Assert.False(HashA.Verify(Pw.ToUpperInvariant()));
        Assert.True(HashA.Iterations >= 210_000);
        Assert.True(HashA.Salt.Length >= 16);
        Assert.Equal(32, HashA.Hash.Length);
    }

    [Fact]
    public void Hash_unicode_composition_does_not_matter()
    {
        var h = AppLockHash.Create("Việt Nam 2026", AppLockHash.MinIterations);
        Assert.True(h.Verify("Việt Nam 2026".Normalize(NormalizationForm.FormC)));
        Assert.True(h.Verify("Việt Nam 2026".Normalize(NormalizationForm.FormD)));
    }

    [Fact]
    public void Hash_salt_is_random_per_creation()
    {
        var h2 = AppLockHash.Create(Pw, AppLockHash.MinIterations);
        Assert.False(h2.Salt.SequenceEqual(HashA.Salt));
        Assert.False(h2.Hash.SequenceEqual(HashA.Hash));
        Assert.NotEqual(h2.Fingerprint, HashA.Fingerprint);
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    public void Create_rejects_short_password(string pw) => Assert.Throws<ArgumentException>(() => AppLockHash.Create(pw, AppLockHash.MinIterations));

    [Fact]
    public void Create_rejects_low_iterations() => Assert.Throws<ArgumentOutOfRangeException>(() => AppLockHash.Create(Pw, 1000));

    [Fact]
    public void Hash_file_serialize_parse_round_trip()
    {
        string text = HashA.Serialize();
        Assert.Contains("PBKDF2-SHA256", text);
        Assert.DoesNotContain(Pw, text);
        var back = AppLockHash.Parse(text);
        Assert.True(back.Verify(Pw));
        Assert.Equal(HashA.Fingerprint, back.Fingerprint);
        Assert.Equal(HashA.Iterations, back.Iterations);
        Assert.True(AppLockHash.Parse("\uFEFF" + text).Verify(Pw)); // BOM không sao
    }

    [Theory]
    [InlineData("")]
    [InlineData("không phải json")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    public void Parse_rejects_garbage(string text) => Assert.Throws<InvalidDataException>(() => AppLockHash.Parse(text));

    [Fact]
    public void Parse_rejects_tampered_fields()
    {
        string good = HashA.Serialize();
        string salt = Convert.ToBase64String(HashA.Salt.ToArray()), hash = Convert.ToBase64String(HashA.Hash.ToArray());
        string[] bad =
        {
            good.Replace("PBKDF2-SHA256", "MD5"),
            good.Replace("\"version\": 1", "\"version\": 2"),
            good.Replace($"\"iterations\": {HashA.Iterations}", "\"iterations\": 1000"),
            good.Replace($"\"iterations\": {HashA.Iterations}", "\"iterations\": 999999999"),
            good.Replace(salt, Convert.ToBase64String(new byte[8])),
            good.Replace(salt, "!!!không-base64!!!"),
            good.Replace(hash, Convert.ToBase64String(new byte[16])),
            good.Replace(hash, ""),
            good[..(good.Length / 2)],
        };
        foreach (string b in bad) Assert.Throws<InvalidDataException>(() => AppLockHash.Parse(b));
        Assert.False(AppLockHash.TryParse(bad[0], out var h)); Assert.Null(h);
    }

    [Fact]
    public void Tampered_hash_bytes_no_longer_verify()
    {
        // sửa 1 byte trong hash (vẫn base64 hợp lệ, đúng độ dài) → file hợp lệ nhưng mật khẩu cũ không còn khớp
        byte[] h = HashA.Hash.ToArray(); h[0] ^= 1;
        string text = HashA.Serialize().Replace(Convert.ToBase64String(HashA.Hash.ToArray()), Convert.ToBase64String(h));
        Assert.False(AppLockHash.Parse(text).Verify(Pw));
    }

    [Fact]
    public void ConstantTimeEquals_semantics()
    {
        byte[] a = { 1, 2, 3, 4 };
        Assert.True(AppLockHash.ConstantTimeEquals(a, new byte[] { 1, 2, 3, 4 }));
        Assert.False(AppLockHash.ConstantTimeEquals(a, new byte[] { 1, 2, 3, 5 }));
        Assert.False(AppLockHash.ConstantTimeEquals(a, new byte[] { 1, 2, 3 }));
        Assert.False(AppLockHash.ConstantTimeEquals(a, new byte[] { 9, 2, 3, 4 }));
    }

    // ------------------------------------------------------------ nhớ 8 giờ

    [Fact]
    public void Initially_locked_then_unlock_remembered()
    {
        var s = NewService();
        Assert.True(s.IsEnabled);
        Assert.False(s.IsUnlocked());
        var r = s.TryUnlock(Pw);
        Assert.Equal(AppLockOutcome.Success, r.Outcome);
        Assert.True(s.IsUnlocked());
        Assert.True(NewService().IsUnlocked()); // "khởi động lại": instance mới đọc lại từ file
    }

    [Fact]
    public void Unlock_expires_at_exactly_8_hours()
    {
        var s = NewService();
        s.TryUnlock(Pw);
        _now += TimeSpan.FromHours(8) - TimeSpan.FromMilliseconds(1);
        Assert.True(s.IsUnlocked());
        _now += TimeSpan.FromMilliseconds(1); // đúng 8h
        Assert.False(s.IsUnlocked());
        _now += TimeSpan.FromDays(3);
        Assert.False(s.IsUnlocked());
    }

    [Fact]
    public void Clock_rolled_back_more_than_8h_locks()
    {
        var s = NewService();
        s.TryUnlock(Pw);
        _now -= TimeSpan.FromHours(1); // lùi 1h → unlockedUntil cách now 9h > 8h
        Assert.False(s.IsUnlocked());
        _now += TimeSpan.FromHours(1); // đồng hồ về đúng: lại mở được
        Assert.True(s.IsUnlocked());
        _now -= TimeSpan.FromMinutes(30); // lùi ít (vẫn ≤ 8h còn lại... = 8h30) → khoá
        Assert.False(s.IsUnlocked());
    }

    [Fact]
    public void Forged_far_future_unlock_record_is_rejected()
    {
        var store = new AppLockStateStore(StatePath, new FakeProtector(), HashA);
        Assert.True(store.Save(new AppLockState(_now + TimeSpan.FromDays(400), 0, null, HashA.Fingerprint)));
        Assert.False(NewService().IsUnlocked());
    }

    [Fact]
    public void Fingerprint_mismatch_after_password_change_invalidates_remembered_unlock()
    {
        NewService(HashA).TryUnlock(Pw);
        Assert.True(NewService(HashA).IsUnlocked());
        Assert.False(NewService(HashB).IsUnlocked());                 // exe mới (mật khẩu mới) → phải nhập lại
        Assert.Equal(AppLockOutcome.Success, NewService(HashB).TryUnlock("mat-khau-khac-456").Outcome);
        Assert.True(NewService(HashB).IsUnlocked());
        Assert.False(NewService(HashA).IsUnlocked());                 // và ngược lại
    }

    [Fact]
    public void Lock_clears_remembered_unlock_but_keeps_failed_counter()
    {
        var s = NewService();
        s.TryUnlock("sai-sai-sai");
        s.TryUnlock(Pw);   // thành công → failed = 0
        s.Lock();
        Assert.False(s.IsUnlocked());
        Assert.False(File.Exists(StatePath)); // không còn gì đáng giữ

        s.TryUnlock("sai-1"); s.TryUnlock("sai-2");
        s.TryUnlock(Pw);   // đúng → reset
        s.TryUnlock("sai-3");
        s.Lock();          // còn failed=1 → giữ file, chỉ bỏ nhớ
        Assert.False(s.IsUnlocked());
        Assert.Equal(AppLockService.MaxAttempts - 1, s.RemainingAttempts());
    }

    [Fact]
    public void Dev_build_without_hash_is_always_unlocked()
    {
        var s = new AppLockService(null, null, () => _now);
        Assert.False(s.IsEnabled);
        Assert.True(s.IsUnlocked());
        Assert.Equal(AppLockOutcome.Success, s.TryUnlock("bất kỳ").Outcome);
        s.Lock(); // không ném
        Assert.False(File.Exists(StatePath));
    }

    // ------------------------------------------------------------ sai 5 lần

    [Fact]
    public void Five_wrong_attempts_lock_out_for_60_seconds()
    {
        var s = NewService();
        for (int i = 1; i <= 4; i++)
        {
            var r = s.TryUnlock("sai-" + i);
            Assert.Equal(AppLockOutcome.WrongPassword, r.Outcome);
            Assert.Equal(AppLockService.MaxAttempts - i, r.RemainingAttempts);
            Assert.Equal(TimeSpan.Zero, r.LockoutRemaining);
        }
        var fifth = s.TryUnlock("sai-5");
        Assert.Equal(AppLockOutcome.WrongPassword, fifth.Outcome);
        Assert.Equal(0, fifth.RemainingAttempts);
        Assert.Equal(TimeSpan.FromSeconds(60), fifth.LockoutRemaining);

        // trong lúc khoá: mật khẩu ĐÚNG cũng bị từ chối
        _now += TimeSpan.FromSeconds(30);
        var during = s.TryUnlock(Pw);
        Assert.Equal(AppLockOutcome.LockedOut, during.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(30), during.LockoutRemaining);
        Assert.False(s.IsUnlocked());

        _now += TimeSpan.FromSeconds(30); // đúng hết 60s
        Assert.Equal(TimeSpan.Zero, s.LockoutRemaining());
        Assert.Equal(AppLockOutcome.Success, s.TryUnlock(Pw).Outcome);
    }

    [Fact]
    public void Lockout_and_counter_persist_across_restart()
    {
        var s1 = NewService();
        s1.TryUnlock("a-a-a-a"); s1.TryUnlock("b-b-b-b"); s1.TryUnlock("c-c-c-c");
        var s2 = NewService(); // "đóng/mở lại app"
        Assert.Equal(2, s2.RemainingAttempts());
        s2.TryUnlock("d-d-d-d");
        var last = NewService().TryUnlock("e-e-e-e");
        Assert.Equal(TimeSpan.FromSeconds(60), last.LockoutRemaining);

        var s3 = NewService(); // mở lại giữa lúc đang khoá
        Assert.Equal(TimeSpan.FromSeconds(60), s3.LockoutRemaining());
        Assert.Equal(AppLockOutcome.LockedOut, s3.TryUnlock(Pw).Outcome);
        _now += TimeSpan.FromSeconds(45);
        Assert.Equal(TimeSpan.FromSeconds(15), NewService().LockoutRemaining());
    }

    [Fact]
    public void After_lockout_expires_counter_restarts_from_zero()
    {
        var s = NewService();
        for (int i = 0; i < 5; i++) s.TryUnlock("sai-" + i);
        _now += TimeSpan.FromSeconds(61);
        Assert.Equal(AppLockService.MaxAttempts, s.RemainingAttempts());
        var r = s.TryUnlock("lại-sai");
        Assert.Equal(AppLockOutcome.WrongPassword, r.Outcome);
        Assert.Equal(4, r.RemainingAttempts);
        Assert.Equal(TimeSpan.Zero, r.LockoutRemaining);
    }

    [Fact]
    public void Success_resets_failed_counter()
    {
        var s = NewService();
        s.TryUnlock("sai-1"); s.TryUnlock("sai-2"); s.TryUnlock("sai-3");
        Assert.Equal(AppLockOutcome.Success, s.TryUnlock(Pw).Outcome);
        Assert.Equal(AppLockService.MaxAttempts, s.RemainingAttempts());
    }

    [Fact]
    public void Lockout_with_clock_rolled_back_never_exceeds_60_seconds()
    {
        var s = NewService();
        for (int i = 0; i < 5; i++) s.TryUnlock("sai-" + i);
        _now -= TimeSpan.FromDays(2);
        Assert.Equal(TimeSpan.FromSeconds(60), s.LockoutRemaining());
    }

    [Fact]
    public void Wrong_password_while_locked_out_does_not_run_pbkdf2()
    {
        var s = NewService();
        for (int i = 0; i < 5; i++) s.TryUnlock("sai-" + i);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 20; i++) Assert.Equal(AppLockOutcome.LockedOut, s.TryUnlock("spam-" + i).Outcome);
        Assert.True(sw.ElapsedMilliseconds < 1500, $"20 lần thử khi đang khoá mất {sw.ElapsedMilliseconds} ms — có vẻ vẫn chạy PBKDF2");
    }

    // ------------------------------------------------------------ file trạng thái hỏng

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(40)]
    [InlineData(500)]
    public void Corrupt_state_file_is_locked_and_does_not_crash(int len)
    {
        File.WriteAllBytes(StatePath, RandomNumberGenerator.GetBytes(len));
        var s = NewService();
        Assert.False(s.IsUnlocked());
        Assert.Equal(AppLockService.MaxAttempts, s.RemainingAttempts());
        Assert.Equal(AppLockOutcome.Success, s.TryUnlock(Pw).Outcome); // và vẫn mở khoá được bình thường (ghi đè file hỏng)
        Assert.True(NewService().IsUnlocked());
    }

    [Fact]
    public void Tampered_state_file_is_locked()
    {
        NewService().TryUnlock(Pw);
        byte[] b = File.ReadAllBytes(StatePath);
        b[^1] ^= 0xFF;
        File.WriteAllBytes(StatePath, b);
        Assert.False(NewService().IsUnlocked());
        // kéo dài hạn bằng cách sửa file tay cũng không được
        NewService().TryUnlock(Pw);
        b = File.ReadAllBytes(StatePath); b[40] ^= 0x01; File.WriteAllBytes(StatePath, b);
        Assert.False(NewService().IsUnlocked());
    }

    [Fact]
    public void Plaintext_state_file_is_not_accepted()
    {
        File.WriteAllText(StatePath, $"v=1\nfp={HashA.Fingerprint}\nfailed=0\nunlockedUntil={(_now + TimeSpan.FromHours(1)).Ticks}\nlockoutUntil=\n");
        Assert.False(NewService().IsUnlocked());
    }

    [Fact]
    public void Unwritable_state_path_does_not_throw()
    {
        var hash = HashA;
        string blocked = Path.Combine(_dir, "file-chặn");
        File.WriteAllText(blocked, "x"); // dùng file làm "thư mục cha" → không tạo/ghi được
        var s = new AppLockService(hash, new AppLockStateStore(Path.Combine(blocked, "applock.state"), new FakeProtector(), hash), () => _now);
        Assert.Equal(AppLockOutcome.Success, s.TryUnlock(Pw).Outcome);
        Assert.False(s.IsUnlocked()); // không lưu được → lần sau hỏi lại (an toàn)
    }

    [Fact]
    public void State_file_never_contains_password_or_hash_in_plain()
    {
        NewService().TryUnlock(Pw);
        byte[] raw = File.ReadAllBytes(StatePath);
        string text = Encoding.UTF8.GetString(raw);
        Assert.DoesNotContain(HashA.Fingerprint, text);
        Assert.DoesNotContain("unlockedUntil", text);
        Assert.False(raw.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Pw)) >= 0);
    }

    [Fact]
    public void Real_dpapi_round_trip_and_entropy_binding()
    {
        var real = new DpapiAppLockProtector();
        var s = NewService(HashA, real);
        Assert.False(s.IsUnlocked());
        s.TryUnlock(Pw);
        Assert.True(NewService(HashA, real).IsUnlocked());
        Assert.False(NewService(HashB, real).IsUnlocked()); // entropy khác → không giải mã được
        byte[] b = File.ReadAllBytes(StatePath);
        b[b.Length / 2] ^= 0x10;
        File.WriteAllBytes(StatePath, b);
        Assert.False(NewService(HashA, real).IsUnlocked());
    }

    [Fact]
    public void Remembered_unlock_check_is_fast()
    {
        var real = new DpapiAppLockProtector();
        NewService(HashA, real).TryUnlock(Pw);
        NewService(HashA, real).IsUnlocked(); // làm nóng JIT
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 20; i++) Assert.True(NewService(HashA, real).IsUnlocked());
        Assert.True(sw.ElapsedMilliseconds / 20.0 < 50, $"mỗi lần kiểm tra {sw.ElapsedMilliseconds / 20.0:0.0} ms");
    }

    // ------------------------------------------------------------ bảng khoá lệnh CLI / đường dẫn mặc định

    [Theory]
    [InlineData(new string[0], true)]                               // mở GUI
    [InlineData(new[] { "--cli" }, true)]                           // không lệnh
    [InlineData(new[] { "--cli", "list-printers" }, true)]
    [InlineData(new[] { "--cli", "service-install" }, true)]
    [InlineData(new[] { "--cli", "uninstall", "--all", "--yes" }, true)]
    [InlineData(new[] { "--cli", "app-lock" }, true)]
    [InlineData(new[] { "--cli", "bench-print", "a.pdf" }, true)]
    [InlineData(new[] { "--cli", "lệnh-lạ" }, true)]
    [InlineData(new[] { "--CLI", "List-Printers" }, true)]
    [InlineData(new[] { "--cli", "make-password-hash" }, false)]    // lệnh duy nhất không cần mở khoá
    [InlineData(new[] { "--cli", "MAKE-PASSWORD-HASH", "x.hash" }, false)]
    [InlineData(new[] { "--cli", "x", "make-password-hash" }, true) ] // chỉ tính lệnh đứng ngay sau --cli
    [InlineData(new[] { "--service" }, false)]                      // service LocalSystem không bao giờ bị khoá
    [InlineData(new[] { "--SERVICE", "--cli" }, false)]
    [InlineData(new[] { "make-password-hash" }, true)]              // không có --cli thì không phải lệnh CLI
    public void Cli_gating_table(string[] args, bool requires) => Assert.Equal(requires, AppLockPolicy.RequiresUnlock(args));

    [Fact]
    public void Non_interactive_message_and_exit_code_are_as_specified()
    {
        Assert.Equal(5, AppLockPolicy.ExitLocked);
        Assert.Equal("PrinterTool đang khoá: mở app và nhập mật khẩu trước, hoặc chạy lệnh trong cửa sổ dòng lệnh có thể nhập", AppLockPolicy.NonInteractiveMessage);
    }

    [Fact]
    public void FindDefaultHashPath_searches_upwards()
    {
        string appLock = Path.Combine(_dir, "repo", "src", "PrinterTool", "AppLock");
        Directory.CreateDirectory(appLock);
        string deep = Path.Combine(_dir, "repo", "tests", "x", "y");
        Directory.CreateDirectory(deep);
        Assert.Equal(Path.Combine(appLock, "applock.hash"), AppLockPolicy.FindDefaultHashPath(deep));
        Assert.Equal(Path.Combine(appLock, "applock.hash"), AppLockPolicy.FindDefaultHashPath(Path.Combine(_dir, "repo")));
        string elsewhere = Path.Combine(_dir, "khac"); Directory.CreateDirectory(elsewhere);
        // _dir nằm trong %TEMP% — trên máy dev bình thường không có src\PrinterTool\AppLock phía trên
        var found = AppLockPolicy.FindDefaultHashPath(elsewhere);
        Assert.True(found is null || !found.StartsWith(_dir, StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------ nhúng + báo cáo

    [Fact]
    public void Embedded_in_assembly_without_resource_is_dev_build()
    {
        var r = AppLockEmbedded.Load(typeof(AppLockTests).Assembly);
        Assert.Equal(EmbeddedHashStatus.NotEmbedded, r.Status);
        Assert.Null(r.Hash);
        Assert.Equal("không (bản phát triển)", AppLockEmbedded.Describe(r));
        Assert.Equal("có", AppLockEmbedded.Describe(new(EmbeddedHashStatus.Valid, HashA, null)));
        Assert.StartsWith("LỖI", AppLockEmbedded.Describe(new(EmbeddedHashStatus.Invalid, null, "x")));
    }

    [Fact]
    public void Report_summary_has_lock_line_without_secrets()
    {
        var d = new SummaryData(DateTime.Now, "v1", "M", "W", false, "Chưa cài", Array.Empty<SharedPrinterLine>(), Array.Empty<string>(), null,
            Array.Empty<string>(), Array.Empty<string>(), AppLock: AppLockEmbedded.Describe(new(EmbeddedHashStatus.Valid, HashA, null)));
        string text = SummaryFormatter.Format(d);
        Assert.Contains("Khoá mật khẩu: có", text);
        Assert.DoesNotContain(HashA.Fingerprint, text);
        Assert.DoesNotContain(Convert.ToBase64String(HashA.Hash.ToArray()), text);
        string dev = SummaryFormatter.Format(d with { AppLock = AppLockEmbedded.Describe(new(EmbeddedHashStatus.NotEmbedded, null, null)) });
        Assert.Contains("Khoá mật khẩu: không (bản phát triển)", dev);
    }
}
