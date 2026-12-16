using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PrinterTool.Core.Security;

// D32 — Khoá mật khẩu app. Toàn bộ logic nằm ở Core để test được (đồng hồ, đường dẫn, bộ mã hoá đều tiêm vào).
// Trung thực: đây chỉ chặn người dùng thường; exe .NET vẫn có thể bị dịch ngược/vá. Mật khẩu KHÔNG bao giờ được log hay ghi ra đâu.

/// <summary>Băm mật khẩu PBKDF2-SHA256 (file applock.hash, nhúng vào exe). Mật khẩu được chuẩn hoá Unicode FormKC rồi mã hoá UTF-8.</summary>
public sealed class AppLockHash
{
    public const string AlgorithmId = "PBKDF2-SHA256";
    public const int DefaultIterations = 310_000;
    public const int MinIterations = 210_000;
    public const int MaxIterations = 10_000_000;
    public const int NewSaltBytes = 32;
    public const int MinSaltBytes = 16;
    public const int MaxSaltBytes = 128;
    public const int HashBytes = 32;
    public const int MinPasswordLength = 6;

    public int Iterations { get; }
    private readonly byte[] _salt;
    private readonly byte[] _hash;
    public ReadOnlySpan<byte> Salt => _salt;
    public ReadOnlySpan<byte> Hash => _hash;

    private AppLockHash(int iterations, byte[] salt, byte[] hash) { Iterations = iterations; _salt = salt; _hash = hash; }

    private static byte[] PasswordBytes(string password) => Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormKC));

    private static byte[] Derive(string password, byte[] salt, int iterations)
    {
        byte[] pw = PasswordBytes(password);
        try { return Rfc2898DeriveBytes.Pbkdf2(pw, salt, iterations, HashAlgorithmName.SHA256, HashBytes); }
        finally { CryptographicOperations.ZeroMemory(pw); }
    }

    /// <summary>Tạo băm mới với salt ngẫu nhiên. Ném ArgumentException nếu mật khẩu ngắn hơn <see cref="MinPasswordLength"/>.</summary>
    public static AppLockHash Create(string password, int iterations = DefaultIterations)
    {
        if (!IsAcceptablePassword(password)) throw new ArgumentException($"Mật khẩu phải có ít nhất {MinPasswordLength} ký tự.", nameof(password));
        if (iterations < MinIterations || iterations > MaxIterations) throw new ArgumentOutOfRangeException(nameof(iterations));
        byte[] salt = RandomNumberGenerator.GetBytes(NewSaltBytes);
        return new AppLockHash(iterations, salt, Derive(password, salt, iterations));
    }

    public static bool IsAcceptablePassword(string? password) => password is not null && password.Length >= MinPasswordLength;

    /// <summary>So khớp mật khẩu — so sánh thời gian cố định.</summary>
    public bool Verify(string? password)
    {
        if (password is null) return false;
        byte[] derived = Derive(password, _salt, Iterations);
        try { return ConstantTimeEquals(derived, _hash); }
        finally { CryptographicOperations.ZeroMemory(derived); }
    }

    public static bool ConstantTimeEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => CryptographicOperations.FixedTimeEquals(a, b);

    private sealed class Dto
    {
        public int Version { get; set; }
        public string? Algorithm { get; set; }
        public int Iterations { get; set; }
        public string? Salt { get; set; }
        public string? Hash { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        // base64 chứa '+': ghi nguyên văn (mặc định bị thoát thành \u002B) — file dễ đọc, so khớp chuỗi ổn định
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public string Serialize() => JsonSerializer.Serialize(new Dto
    {
        Version = 1, Algorithm = AlgorithmId, Iterations = Iterations,
        Salt = Convert.ToBase64String(_salt), Hash = Convert.ToBase64String(_hash),
    }, JsonOpts) + Environment.NewLine;

    private static int Int(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : 0;

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Đọc nội dung file băm. Sai định dạng / thuật toán lạ / số vòng thấp / salt-hash sai độ dài → InvalidDataException.</summary>
    public static AppLockHash Parse(string text)
    {
        try
        {
            // JsonDocument (không dùng reflection-serializer): khởi động nguội nhanh hơn nhiều.
            using var doc = JsonDocument.Parse(text.TrimStart('\uFEFF'));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("File băm sai định dạng.");
            var dto = new Dto
            {
                Version = Int(doc.RootElement, "version"),
                Algorithm = Str(doc.RootElement, "algorithm"),
                Iterations = Int(doc.RootElement, "iterations"),
                Salt = Str(doc.RootElement, "salt"),
                Hash = Str(doc.RootElement, "hash"),
            };
            if (dto.Version != 1) throw new InvalidDataException("Phiên bản file băm không hỗ trợ.");
            if (!string.Equals(dto.Algorithm, AlgorithmId, StringComparison.Ordinal)) throw new InvalidDataException("Thuật toán băm không hỗ trợ.");
            if (dto.Iterations < MinIterations || dto.Iterations > MaxIterations) throw new InvalidDataException("Số vòng PBKDF2 không hợp lệ.");
            if (string.IsNullOrEmpty(dto.Salt) || string.IsNullOrEmpty(dto.Hash)) throw new InvalidDataException("Thiếu salt/hash.");
            byte[] salt = Convert.FromBase64String(dto.Salt);
            byte[] hash = Convert.FromBase64String(dto.Hash);
            if (salt.Length < MinSaltBytes || salt.Length > MaxSaltBytes) throw new InvalidDataException("Độ dài salt không hợp lệ.");
            if (hash.Length != HashBytes) throw new InvalidDataException("Độ dài hash không hợp lệ.");
            return new AppLockHash(dto.Iterations, salt, hash);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or NotSupportedException)
        {
            throw new InvalidDataException("File băm mật khẩu hỏng hoặc sai định dạng.", ex);
        }
    }

    public static bool TryParse(string text, out AppLockHash? hash)
    {
        try { hash = Parse(text); return true; }
        catch (InvalidDataException) { hash = null; return false; }
    }

    /// <summary>Dấu vân tay của băm — ghi vào bản ghi "đã mở khoá" để đổi mật khẩu (exe mới) làm mất hiệu lực các lần nhớ cũ.</summary>
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(Concat("PrinterTool.applock.fp"u8, _salt, _hash)))[..32];

    /// <summary>Entropy phụ cho DPAPI, dẫn xuất từ byte băm.</summary>
    public byte[] StateEntropy => SHA256.HashData(Concat("PrinterTool.applock.entropy"u8, _salt, _hash));

    private static byte[] Concat(ReadOnlySpan<byte> label, byte[] a, byte[] b)
    {
        var r = new byte[label.Length + a.Length + b.Length];
        label.CopyTo(r); a.CopyTo(r, label.Length); b.CopyTo(r, label.Length + a.Length);
        return r;
    }
}

/// <summary>Bộ mã hoá bản ghi trạng thái (tiêm vào để test).</summary>
public interface IAppLockProtector
{
    byte[] Protect(byte[] data, byte[] entropy);
    /// <summary>Ném CryptographicException nếu dữ liệu hỏng/bị sửa.</summary>
    byte[] Unprotect(byte[] data, byte[] entropy);
}

/// <summary>DPAPI phạm vi LocalMachine (mọi tài khoản trên máy đọc được; service/CLI/GUI dùng chung).</summary>
public sealed class DpapiAppLockProtector : IAppLockProtector
{
    public byte[] Protect(byte[] data, byte[] entropy) => ProtectedData.Protect(data, entropy, DataProtectionScope.LocalMachine);
    public byte[] Unprotect(byte[] data, byte[] entropy) => ProtectedData.Unprotect(data, entropy, DataProtectionScope.LocalMachine);
}

/// <summary>Bản ghi trạng thái khoá trên máy.</summary>
public sealed record AppLockState(DateTime? UnlockedUntilUtc, int FailedCount, DateTime? LockoutUntilUtc, string Fingerprint)
{
    public static AppLockState Empty(string fingerprint) => new(null, 0, null, fingerprint);
}

/// <summary>Đọc/ghi applock.state (DPAPI + entropy từ băm). File hỏng/sai dấu vân tay → coi như trạng thái rỗng (khoá), không ném lỗi.</summary>
public sealed class AppLockStateStore
{
    private readonly string _path;
    private readonly IAppLockProtector _protector;
    private readonly byte[] _entropy;
    private readonly string _fingerprint;

    public AppLockStateStore(string path, IAppLockProtector protector, AppLockHash hash)
    {
        _path = path; _protector = protector; _entropy = hash.StateEntropy; _fingerprint = hash.Fingerprint;
    }

    public string Path => _path;

    /// <summary>Đọc trạng thái; mọi lỗi (thiếu file, hỏng, bị sửa, khác mật khẩu) → <see cref="AppLockState.Empty"/>.</summary>
    public AppLockState Load() => TryLoad(out var s) ? s : AppLockState.Empty(_fingerprint);

    public bool TryLoad(out AppLockState state)
    {
        state = AppLockState.Empty(_fingerprint);
        try
        {
            if (!File.Exists(_path)) return false;
            byte[] plain = _protector.Unprotect(File.ReadAllBytes(_path), _entropy);
            var parsed = Decode(plain);
            if (parsed is null || !string.Equals(parsed.Fingerprint, _fingerprint, StringComparison.Ordinal)) return false;
            state = parsed;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or FormatException or ArgumentException or OverflowException)
        {
            return false;
        }
    }

    /// <summary>Ghi nguyên tử (file tạm rồi đổi tên). Trả false nếu không ghi được (không ném).</summary>
    public bool Save(AppLockState state)
    {
        try
        {
            string? dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            byte[] enc = _protector.Protect(Encode(state with { Fingerprint = _fingerprint }), _entropy);
            string tmp = _path + ".tmp";
            File.WriteAllBytes(tmp, enc);
            File.Move(tmp, _path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return false;
        }
    }

    public void Delete()
    {
        try { if (File.Exists(_path)) File.Delete(_path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Định dạng đơn giản "khoá=giá trị" từng dòng (khởi động nhanh, không cần JSON).
    private static byte[] Encode(AppLockState s)
    {
        var sb = new StringBuilder();
        sb.Append("v=1\n");
        sb.Append("fp=").Append(s.Fingerprint).Append('\n');
        sb.Append("failed=").Append(s.FailedCount.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("unlockedUntil=").Append(s.UnlockedUntilUtc?.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "").Append('\n');
        sb.Append("lockoutUntil=").Append(s.LockoutUntilUtc?.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "").Append('\n');
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static AppLockState? Decode(byte[] plain)
    {
        string? fp = null; int failed = 0; DateTime? unlocked = null, lockout = null; bool v1 = false;
        foreach (string line in Encoding.UTF8.GetString(plain).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = line.IndexOf('=');
            if (eq <= 0) return null;
            string k = line[..eq], v = line[(eq + 1)..];
            switch (k)
            {
                case "v": v1 = v == "1"; break;
                case "fp": fp = v; break;
                case "failed": failed = int.Parse(v, System.Globalization.CultureInfo.InvariantCulture); break;
                case "unlockedUntil": unlocked = Ticks(v); break;
                case "lockoutUntil": lockout = Ticks(v); break;
            }
        }
        if (!v1 || fp is null || failed < 0 || failed > 1000) return null;
        return new AppLockState(unlocked, failed, lockout, fp);
    }

    private static DateTime? Ticks(string v)
    {
        if (v.Length == 0) return null;
        long t = long.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
        if (t < DateTime.MinValue.Ticks || t > DateTime.MaxValue.Ticks) throw new FormatException();
        return new DateTime(t, DateTimeKind.Utc);
    }
}

public enum AppLockOutcome { Success, WrongPassword, LockedOut }

/// <param name="RemainingAttempts">Số lần thử còn lại trước khi bị khoá 60 giây.</param>
/// <param name="LockoutRemaining">&gt; 0 nghĩa là đang bị khoá chờ (không được nhập).</param>
public sealed record AppLockAttemptResult(AppLockOutcome Outcome, int RemainingAttempts, TimeSpan LockoutRemaining);

/// <summary>Chính sách mở khoá: nhớ 8 giờ, sai 5 lần → chờ 60 giây (bền qua khởi động lại vì lưu trong applock.state).</summary>
public sealed class AppLockService
{
    public const int MaxAttempts = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan RememberDuration = TimeSpan.FromHours(8);

    private readonly AppLockHash? _hash;
    private readonly AppLockStateStore? _store;
    private readonly Func<DateTime> _utcNow;

    /// <param name="hash">null = bản phát triển chưa đặt mật khẩu (luôn mở).</param>
    public AppLockService(AppLockHash? hash, AppLockStateStore? store, Func<DateTime>? utcNow = null)
    {
        if (hash is not null && store is null) throw new ArgumentNullException(nameof(store));
        _hash = hash; _store = store; _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public bool IsEnabled => _hash is not null;

    /// <summary>Đã mở khoá và còn hạn nhớ? Nhanh: chỉ đọc + giải mã file nhỏ, không PBKDF2.</summary>
    public bool IsUnlocked()
    {
        if (_hash is null) return true;
        if (!_store!.TryLoad(out var s) || s.UnlockedUntilUtc is not { } until) return false;
        DateTime now = _utcNow();
        if (until <= now) return false;                 // hết hạn (đúng 8h là hết)
        if (until - now > RememberDuration) return false; // đồng hồ bị lùi / bản ghi giả: xa hơn 8h trong tương lai
        return true;
    }

    /// <summary>Thời gian còn bị khoá chờ (TimeSpan.Zero nếu không).</summary>
    public TimeSpan LockoutRemaining() => _hash is null ? TimeSpan.Zero : Remaining(Normalize(_store!.Load(), _utcNow()), _utcNow());

    public int RemainingAttempts() => _hash is null ? MaxAttempts : Math.Max(0, MaxAttempts - Normalize(_store!.Load(), _utcNow()).FailedCount);

    public AppLockAttemptResult TryUnlock(string? password)
    {
        if (_hash is null) return new(AppLockOutcome.Success, MaxAttempts, TimeSpan.Zero);
        DateTime now = _utcNow();
        var s = Normalize(_store!.Load(), now);
        var wait = Remaining(s, now);
        if (wait > TimeSpan.Zero) return new(AppLockOutcome.LockedOut, 0, wait); // KHÔNG chạy PBKDF2 khi đang bị khoá

        if (_hash.Verify(password))
        {
            _store.Save(s with { UnlockedUntilUtc = now + RememberDuration, FailedCount = 0, LockoutUntilUtc = null });
            return new(AppLockOutcome.Success, MaxAttempts, TimeSpan.Zero);
        }

        int failed = s.FailedCount + 1;
        DateTime? lockout = null;
        if (failed >= MaxAttempts) lockout = now + LockoutDuration;
        _store.Save(s with { FailedCount = failed, LockoutUntilUtc = lockout });
        return new(AppLockOutcome.WrongPassword, Math.Max(0, MaxAttempts - failed), lockout is null ? TimeSpan.Zero : LockoutDuration);
    }

    /// <summary>Xoá "nhớ 8 giờ" (giữ nguyên bộ đếm sai/khoá chờ để không lách được bằng nút Khoá).</summary>
    public void Lock()
    {
        if (_hash is null) return;
        var s = _store!.Load();
        if (!File.Exists(_store.Path)) return;
        if (s.FailedCount == 0 && s.LockoutUntilUtc is null) _store.Delete();
        else _store.Save(s with { UnlockedUntilUtc = null });
    }

    private static AppLockState Normalize(AppLockState s, DateTime now)
    {
        int failed = Math.Clamp(s.FailedCount, 0, MaxAttempts);
        DateTime? lockout = s.LockoutUntilUtc;
        if (lockout is { } l)
        {
            if (l <= now) { lockout = null; failed = 0; }                    // hết chờ → đếm lại từ đầu
            else if (l - now > LockoutDuration) lockout = now + LockoutDuration; // đồng hồ lùi / giả: không chờ quá 60s
        }
        return s with { FailedCount = failed, LockoutUntilUtc = lockout };
    }

    private static TimeSpan Remaining(AppLockState s, DateTime now) =>
        s.LockoutUntilUtc is { } l && l > now ? l - now : TimeSpan.Zero;

    /// <summary>Dịch vụ dùng thật: băm nhúng trong exe + applock.state trong ProgramData + DPAPI.</summary>
    public static AppLockService CreateDefault(EmbeddedHashResult? embedded = null)
    {
        embedded ??= AppLockEmbedded.Default;
        if (embedded.Hash is null) return new AppLockService(null, null);
        return new AppLockService(embedded.Hash, new AppLockStateStore(Infrastructure.AppPaths.AppLockStatePath, new DpapiAppLockProtector(), embedded.Hash));
    }
}

public enum EmbeddedHashStatus { NotEmbedded, Valid, Invalid }

public sealed record EmbeddedHashResult(EmbeddedHashStatus Status, AppLockHash? Hash, string? Error);

/// <summary>Đọc băm nhúng trong exe (EmbeddedResource "PrinterTool.applock.hash"). Có nhúng nhưng hỏng → Invalid (phải ĐÓNG, không được mở).</summary>
public static class AppLockEmbedded
{
    public const string ResourceName = "PrinterTool.applock.hash";

    private static readonly Lazy<EmbeddedHashResult> _default = new(() => Load(null));
    public static EmbeddedHashResult Default => _default.Value;

    public static EmbeddedHashResult Load(Assembly? asm)
    {
        asm ??= Assembly.GetEntryAssembly();
        if (asm is null) return new(EmbeddedHashStatus.NotEmbedded, null, null);
        try
        {
            using var s = asm.GetManifestResourceStream(ResourceName);
            if (s is null) return new(EmbeddedHashStatus.NotEmbedded, null, null);
            using var r = new StreamReader(s, Encoding.UTF8);
            return new(EmbeddedHashStatus.Valid, AppLockHash.Parse(r.ReadToEnd()), null);
        }
        catch (InvalidDataException ex) { return new(EmbeddedHashStatus.Invalid, null, ex.Message); }
        catch (IOException ex) { return new(EmbeddedHashStatus.Invalid, null, ex.Message); }
    }

    /// <summary>Dòng cho báo cáo lỗi (không bao giờ chứa băm hay nội dung trạng thái).</summary>
    public static string Describe(EmbeddedHashResult? r = null) => (r ?? Default).Status switch
    {
        EmbeddedHashStatus.Valid => "có",
        EmbeddedHashStatus.Invalid => "LỖI: file băm nhúng bị hỏng",
        _ => "không (bản phát triển)",
    };
}

/// <summary>Lệnh nào phải mở khoá: mọi thứ trừ --service và `--cli make-password-hash`.</summary>
public static class AppLockPolicy
{
    public const string MakeHashCommand = "make-password-hash";
    public const string LockCommand = "app-lock";
    public const int ExitLocked = 5;

    public const string NonInteractiveMessage = "PrinterTool đang khoá: mở app và nhập mật khẩu trước, hoặc chạy lệnh trong cửa sổ dòng lệnh có thể nhập";

    /// <summary>Tìm thư mục <c>src\PrinterTool\AppLock</c> từ <paramref name="startDir"/> đi ngược lên; trả đường dẫn file applock.hash trong đó (null nếu không thấy).</summary>
    public static string? FindDefaultHashPath(string startDir)
    {
        DirectoryInfo? d;
        try { d = new DirectoryInfo(startDir); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        for (; d is not null; d = d.Parent)
        {
            string candidate = Path.Combine(d.FullName, "src", "PrinterTool", "AppLock");
            if (Directory.Exists(candidate)) return Path.Combine(candidate, "applock.hash");
        }
        return null;
    }

    /// <param name="args">Toàn bộ đối số dòng lệnh của exe (args[0] có thể là --service / --cli).</param>
    public static bool RequiresUnlock(string[] args)
    {
        if (args.Length > 0 && args[0].Equals(Server.ServerConstants.ServiceArgument, StringComparison.OrdinalIgnoreCase)) return false;
        if (args.Length > 0 && args[0].Equals(Server.ServerConstants.CliArgument, StringComparison.OrdinalIgnoreCase))
            return !(args.Length > 1 && args[1].Equals(MakeHashCommand, StringComparison.OrdinalIgnoreCase));
        return true; // GUI và mọi thứ khác
    }
}
