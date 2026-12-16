using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Server;

/// <summary>Tạo/xoá rule Windows Firewall qua netsh. Các hàm Build* là chuỗi thuần để test.</summary>
public static class Firewall
{
    public const string Profiles = "private,domain";

    public static string RawRuleName(int port) => $"PrinterTool RAW {port}";
    public static string InfoRuleName => $"PrinterTool INFO {ServerConstants.InfoPort}";
    public static string SnmpRuleName => $"PrinterTool SNMP {ServerConstants.SnmpPort}";
    public static string DiscoveryRuleName => $"PrinterTool DISCOVER {ServerConstants.DiscoveryPort}";
    public static string WebPrintRuleName => $"PrinterTool WEBPRINT {ServerConstants.WebPrintPort}";
    public static string IppRuleName => $"PrinterTool IPP {ServerConstants.IppPort}";
    public static string MdnsRuleName => $"PrinterTool MDNS {ServerConstants.MdnsPort}";

    public static string BuildAddArgs(string ruleName, string protocol, int port)
    {
        if (ruleName.Contains('"')) throw new ArgumentException("Tên rule không được chứa dấu nháy kép.", nameof(ruleName));
        if (protocol is not ("TCP" or "UDP")) throw new ArgumentException("Giao thức phải là TCP hoặc UDP.", nameof(protocol));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        return $"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow protocol={protocol} localport={port} profile={Profiles}";
    }

    public const string AppRuleName = "PrinterTool App";

    /// <summary>Rule theo chương trình (exe hiện tại) — tránh hộp thoại "Windows Defender Firewall has blocked some features" khi bind UDP/TCP.</summary>
    public static string BuildAddProgramArgs(string ruleName, string exePath)
    {
        if (ruleName.Contains('"') || exePath.Contains('"')) throw new ArgumentException("Tên rule / đường dẫn không được chứa dấu nháy kép.");
        if (string.IsNullOrWhiteSpace(exePath)) throw new ArgumentException("Thiếu đường dẫn exe.", nameof(exePath));
        return $"advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow program=\"{exePath}\" enable=yes profile={Profiles}";
    }

    private static string? _appRuleFor;

    /// <summary>Đảm bảo có rule cho exe đang chạy (xoá-rồi-thêm, chỉ làm một lần mỗi đường dẫn mỗi tiến trình). Lỗi chỉ log.</summary>
    public static async Task<bool> EnsureAppRuleAsync(CancellationToken ct = default)
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return false;
        if (string.Equals(_appRuleFor, exe, StringComparison.OrdinalIgnoreCase)) return true;
        var del = await ProcessRunner.RunAsync("netsh.exe", BuildDeleteArgs(AppRuleName), TimeSpan.FromSeconds(30), ct, expectedExitCodes: new[] { 1 }).ConfigureAwait(false);
        Logger.Instance.Info($"Firewall: xoá rule cũ '{AppRuleName}' → exit {del.ExitCode} (khác 0 = chưa có).");
        var add = await ProcessRunner.RunAsync("netsh.exe", BuildAddProgramArgs(AppRuleName, exe), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        if (!add.Success)
        {
            Logger.Instance.Warn($"Không thêm được rule firewall cho '{exe}' (exit {add.ExitCode}): {ProcessRunner.Truncate(add.Combined, 300)}");
            return false;
        }
        _appRuleFor = exe;
        return true;
    }

    public static string BuildDeleteArgs(string ruleName)
    {
        if (ruleName.Contains('"')) throw new ArgumentException("Tên rule không được chứa dấu nháy kép.", nameof(ruleName));
        return $"advfirewall firewall delete rule name=\"{ruleName}\"";
    }

    /// <summary>Xoá rule trùng tên (không có rule = không sao) rồi thêm lại. Trả false + message khi thêm lỗi.</summary>
    public static async Task<(bool Ok, string Message)> EnsureRuleAsync(string ruleName, string protocol, int port, CancellationToken ct = default)
    {
        var del = await ProcessRunner.RunAsync("netsh.exe", BuildDeleteArgs(ruleName), TimeSpan.FromSeconds(30), ct, expectedExitCodes: new[] { 1 }).ConfigureAwait(false);
        Logger.Instance.Info($"Firewall: xoá rule cũ '{ruleName}' → exit {del.ExitCode} (khác 0 nghĩa là chưa có rule — bình thường).");
        var add = await ProcessRunner.RunAsync("netsh.exe", BuildAddArgs(ruleName, protocol, port), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        if (!add.Success)
            return (false, $"Không thêm được rule firewall '{ruleName}' (exit {add.ExitCode}): {ProcessRunner.Truncate(add.Combined, 300)}");
        return (true, $"Đã mở firewall {protocol} {port} (profile {Profiles}).");
    }

    /// <summary>Có rule tên này không (chỉ đọc: netsh show rule; exit 1 = không có).</summary>
    public static async Task<bool> RuleExistsAsync(string ruleName, CancellationToken ct = default)
    {
        if (ruleName.Contains('"')) throw new ArgumentException("Tên rule không được chứa dấu nháy kép.", nameof(ruleName));
        var r = await ProcessRunner.RunAsync("netsh.exe", $"advfirewall firewall show rule name=\"{ruleName}\"", TimeSpan.FromSeconds(30), ct, expectedExitCodes: new[] { 1 }).ConfigureAwait(false);
        return r.ExitCode == 0;
    }

    public static async Task<(bool Ok, string Message)> RemoveRuleAsync(string ruleName, CancellationToken ct = default)
    {
        var del = await ProcessRunner.RunAsync("netsh.exe", BuildDeleteArgs(ruleName), TimeSpan.FromSeconds(30), ct, expectedExitCodes: new[] { 1 }).ConfigureAwait(false);
        // netsh trả exit 1 khi không có rule nào khớp: coi là đã xoá.
        return (true, del.ExitCode == 0 ? $"Đã xoá rule '{ruleName}'." : $"Rule '{ruleName}' không tồn tại (exit {del.ExitCode}).");
    }

    /// <summary>Mở TCP 9190 (In qua QR) cho mạng Private/Domain.</summary>
    public static Task<(bool Ok, string Message)> EnsureWebPrintRuleAsync(CancellationToken ct = default) =>
        EnsureRuleAsync(WebPrintRuleName, "TCP", ServerConstants.WebPrintPort, ct);

    public static Task<(bool Ok, string Message)> RemoveWebPrintRuleAsync(CancellationToken ct = default) =>
        RemoveRuleAsync(WebPrintRuleName, ct);

    /// <summary>D31: mở TCP 631 (IPP) và UDP 5353 (mDNS) cho mạng Private/Domain. Gọi khi bật AirPrint.</summary>
    public static async Task<List<string>> EnsureAirPrintRulesAsync(CancellationToken ct = default)
    {
        var errors = new List<string>();
        var a = await EnsureRuleAsync(IppRuleName, "TCP", ServerConstants.IppPort, ct).ConfigureAwait(false);
        Logger.Instance.Info(a.Message); if (!a.Ok) errors.Add(a.Message);
        var b = await EnsureRuleAsync(MdnsRuleName, "UDP", ServerConstants.MdnsPort, ct).ConfigureAwait(false);
        Logger.Instance.Info(b.Message); if (!b.Ok) errors.Add(b.Message);
        return errors;
    }

    /// <summary>D31: xoá 2 rule AirPrint (khi tắt / gỡ cài đặt / dừng phát).</summary>
    public static async Task RemoveAirPrintRulesAsync(CancellationToken ct = default)
    {
        Logger.Instance.Info((await RemoveRuleAsync(IppRuleName, ct).ConfigureAwait(false)).Message);
        Logger.Instance.Info((await RemoveRuleAsync(MdnsRuleName, ct).ConfigureAwait(false)).Message);
    }

    /// <summary>Mở TCP cho mọi cổng RAW + TCP 9180 + UDP 9181 + UDP 161 (SNMP).</summary>
    public static async Task<List<string>> OpenForAsync(IEnumerable<int> rawPorts, CancellationToken ct = default)
    {
        var errors = new List<string>();
        foreach (int p in rawPorts.Distinct())
        {
            var r = await EnsureRuleAsync(RawRuleName(p), "TCP", p, ct).ConfigureAwait(false);
            Logger.Instance.Info(r.Message);
            if (!r.Ok) errors.Add(r.Message);
        }
        var i = await EnsureRuleAsync(InfoRuleName, "TCP", ServerConstants.InfoPort, ct).ConfigureAwait(false);
        Logger.Instance.Info(i.Message); if (!i.Ok) errors.Add(i.Message);
        var d = await EnsureRuleAsync(DiscoveryRuleName, "UDP", ServerConstants.DiscoveryPort, ct).ConfigureAwait(false);
        Logger.Instance.Info(d.Message); if (!d.Ok) errors.Add(d.Message);
        var n = await EnsureRuleAsync(SnmpRuleName, "UDP", ServerConstants.SnmpPort, ct).ConfigureAwait(false);
        Logger.Instance.Info(n.Message); if (!n.Ok) errors.Add(n.Message);
        // D30: cổng In qua QR chỉ mở khi người dùng đã bật (webprint.json); bật/tắt riêng bằng EnsureWebPrintRuleAsync.
        if (WebPrint.WebPrintConfigStore.LoadOrDefault().Enabled)
        {
            var w = await EnsureWebPrintRuleAsync(ct).ConfigureAwait(false);
            Logger.Instance.Info(w.Message); if (!w.Ok) errors.Add(w.Message);
        }
        // D31: AirPrint chỉ mở TCP 631 + UDP 5353 khi đã bật (airprint.json).
        if (Ipp.AirPrintConfigStore.LoadOrDefault().Enabled)
            errors.AddRange(await EnsureAirPrintRulesAsync(ct).ConfigureAwait(false));
        return errors;
    }

    public static async Task CloseForAsync(IEnumerable<int> rawPorts, CancellationToken ct = default)
    {
        foreach (int p in rawPorts.Distinct())
            Logger.Instance.Info((await RemoveRuleAsync(RawRuleName(p), ct).ConfigureAwait(false)).Message);
        Logger.Instance.Info((await RemoveRuleAsync(InfoRuleName, ct).ConfigureAwait(false)).Message);
        Logger.Instance.Info((await RemoveRuleAsync(DiscoveryRuleName, ct).ConfigureAwait(false)).Message);
        Logger.Instance.Info((await RemoveRuleAsync(SnmpRuleName, ct).ConfigureAwait(false)).Message);
        Logger.Instance.Info((await RemoveRuleAsync(WebPrintRuleName, ct).ConfigureAwait(false)).Message);
        await RemoveAirPrintRulesAsync(ct).ConfigureAwait(false);
    }
}
