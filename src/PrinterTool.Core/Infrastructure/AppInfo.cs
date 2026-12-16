using System.Reflection;

namespace PrinterTool.Core.Infrastructure;

/// <summary>Phiên bản tool (từ InformationalVersion của exe: "1.0.0-test.1+20261215").</summary>
public static class AppInfo
{
    /// <summary>"1.0.0-test.1+20261215" → ("1.0.0-test.1", "20261215"). Bỏ hậu tố "+commit" lạ (không phải 8 chữ số) khỏi ngày build.</summary>
    public static (string Version, string BuildDate) Parse(string? informational)
    {
        string s = (informational ?? "").Trim();
        if (s.Length == 0) return ("0.0.0", "");
        int plus = s.IndexOf('+');
        if (plus < 0) return (s, "");
        string v = s[..plus], rest = s[(plus + 1)..];
        string date = rest.Length == 8 && rest.All(char.IsAsciiDigit) ? rest : "";
        return (v, date);
    }

    public static string DisplayVersion(string? informational)
    {
        var (v, d) = Parse(informational);
        return d.Length > 0 ? $"v{v} (build {d})" : $"v{v}";
    }

    /// <summary>Phiên bản của exe đang chạy (hoặc assembly Core khi không có exe, ví dụ lúc test).</summary>
    public static string Current
    {
        get
        {
            var asm = Assembly.GetEntryAssembly() ?? typeof(AppInfo).Assembly;
            return DisplayVersion(asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                                  ?? asm.GetName().Version?.ToString());
        }
    }
}

/// <summary>D28: exe 32-bit trên Windows 64-bit sẽ gọi nhầm SysWOW64/WOW64 → từ chối chạy.</summary>
public static class ArchGuard
{
    public const string Message = "Máy này là Windows 64-bit — hãy chạy PrinterTool.exe bản 64-bit (không dùng bản 32-bit).";
    public static bool ShouldRefuse(bool os64, bool process64) => os64 && !process64;
    public static bool ShouldRefuse() => ShouldRefuse(Environment.Is64BitOperatingSystem, Environment.Is64BitProcess);
}
