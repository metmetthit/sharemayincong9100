using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Security;

namespace PrinterTool.AppLockUi;

/// <summary>D32: cổng khoá mật khẩu cho GUI và CLI (service --service KHÔNG đi qua đây).</summary>
internal static class AppLockRuntime
{
    public const string DevTitleSuffix = " (chưa đặt mật khẩu — bản phát triển)";

    private static AppLockService? _svc;
    public static AppLockService Service => _svc ??= AppLockService.CreateDefault();
    public static EmbeddedHashResult Embedded => AppLockEmbedded.Default;
    public static bool IsDevBuild => Embedded.Status == EmbeddedHashStatus.NotEmbedded;

    /// <summary>Gọi trước khi hiện MainForm. false = phải thoát app.</summary>
    public static bool EnsureUnlockedGui()
    {
        var e = Embedded;
        if (e.Status == EmbeddedHashStatus.Invalid)
        {
            Logger.Instance.Error("File băm mật khẩu nhúng trong exe bị hỏng: " + e.Error);
            MessageBox.Show("File mật khẩu nhúng trong PrinterTool.exe bị hỏng, app không thể mở. Hãy dùng lại bản exe gốc.",
                "PrinterTool", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        if (e.Status == EmbeddedHashStatus.NotEmbedded)
        {
            Logger.Instance.Warn("Bản phát triển: chưa đặt mật khẩu (không có băm nhúng) — app chạy KHÔNG khoá.");
            return true;
        }
        if (Service.IsUnlocked()) return true;
        using var f = new UnlockForm(Service);
        bool ok = f.ShowDialog() == DialogResult.OK;
        if (!ok) Logger.Instance.Info("Người dùng thoát ở màn hình nhập mật khẩu.");
        return ok;
    }

    /// <summary>Cổng cho --cli (đã gắn console). 0 = cho chạy tiếp; khác 0 = thoát với mã đó.</summary>
    public static int EnsureUnlockedCli(bool consoleWasAllocated)
    {
        var e = Embedded;
        if (e.Status == EmbeddedHashStatus.Invalid)
        {
            Console.Error.WriteLine("LỖI: file mật khẩu nhúng trong PrinterTool.exe bị hỏng. Hãy dùng lại bản exe gốc.");
            Logger.Instance.Error("File băm mật khẩu nhúng trong exe bị hỏng: " + e.Error);
            return AppLockPolicy.ExitLocked;
        }
        if (e.Status == EmbeddedHashStatus.NotEmbedded)
        {
            Logger.Instance.Warn("Bản phát triển: chưa đặt mật khẩu (không có băm nhúng) — lệnh chạy KHÔNG khoá.");
            return 0;
        }
        var svc = Service;
        if (svc.IsUnlocked()) return 0;

        if (!ConsoleSecret.IsInteractive(consoleWasAllocated))
        {
            Console.Error.WriteLine(AppLockPolicy.NonInteractiveMessage);
            return AppLockPolicy.ExitLocked;
        }

        while (true)
        {
            var wait = svc.LockoutRemaining();
            if (wait > TimeSpan.Zero)
            {
                Console.Error.WriteLine($"Nhập sai quá {AppLockService.MaxAttempts} lần. Thử lại sau {Math.Ceiling(wait.TotalSeconds):0} giây.");
                return AppLockPolicy.ExitLocked;
            }
            string? pw = ConsoleSecret.ReadHidden("Mật khẩu PrinterTool: ");
            if (pw is null) { Console.Error.WriteLine("Đã hủy."); return AppLockPolicy.ExitLocked; }
            var r = svc.TryUnlock(pw);
            if (r.Outcome == AppLockOutcome.Success)
            {
                Logger.Instance.Info("Mở khoá bằng mật khẩu thành công (CLI), nhớ 8 giờ.");
                return 0;
            }
            Logger.Instance.Warn("Nhập sai mật khẩu (CLI).");
            if (r.LockoutRemaining > TimeSpan.Zero)
            {
                Console.Error.WriteLine($"Sai mật khẩu. Đã sai {AppLockService.MaxAttempts} lần — chờ {Math.Ceiling(r.LockoutRemaining.TotalSeconds):0} giây rồi thử lại.");
                return AppLockPolicy.ExitLocked;
            }
            Console.Error.WriteLine($"Sai mật khẩu (còn {r.RemainingAttempts} lần).");
        }
    }
}
