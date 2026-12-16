using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Network;

public enum NetworkCategory { Unknown, Public, Private, DomainAuthenticated }

public sealed record NetworkProfileResult(bool Success, NetworkCategory Category, string Message);

/// <summary>Loại mạng Windows (Public/Private/Domain). Rule firewall của tool chỉ áp dụng cho private,domain (D20).</summary>
public static class NetworkProfile
{
    /// <summary>Parse đầu ra PowerShell (một dòng hoặc bảng có chữ Public/Private/DomainAuthenticated).</summary>
    public static NetworkCategory Parse(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return NetworkCategory.Unknown;
        foreach (string raw in output.Split('\n', '\r'))
        {
            string l = raw.Trim();
            if (l.Length == 0) continue;
            int colon = l.IndexOf(':');
            if (colon >= 0 && l[..colon].Trim().Equals("NetworkCategory", StringComparison.OrdinalIgnoreCase)) l = l[(colon + 1)..].Trim();
            if (l.Equals("Public", StringComparison.OrdinalIgnoreCase)) return NetworkCategory.Public;
            if (l.Equals("Private", StringComparison.OrdinalIgnoreCase)) return NetworkCategory.Private;
            if (l.Equals("DomainAuthenticated", StringComparison.OrdinalIgnoreCase) || l.Equals("Domain", StringComparison.OrdinalIgnoreCase)) return NetworkCategory.DomainAuthenticated;
        }
        return NetworkCategory.Unknown;
    }

    /// <summary>Public → client không vào được. Unknown coi như không chặn (không báo sai).</summary>
    public static bool BlocksClients(NetworkCategory c) => c == NetworkCategory.Public;

    public static string Describe(NetworkCategory c) => c switch
    {
        NetworkCategory.Private => "Private (OK)",
        NetworkCategory.DomainAuthenticated => "Domain (OK)",
        NetworkCategory.Public => "Public — máy trạm sẽ KHÔNG kết nối được",
        _ => "không xác định",
    };

    public static async Task<NetworkCategory> GetAsync(int interfaceIndex, CancellationToken ct = default)
    {
        var r = await PowerShellRunner.RunAsync($"(Get-NetConnectionProfile -InterfaceIndex {interfaceIndex}).NetworkCategory", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return r.ExitCode == 0 ? Parse(r.StdOut) : NetworkCategory.Unknown;
    }

    public enum SetDecision { NoChange, Apply, NotAllowed }

    /// <summary>Quyết định khi đặt loại mạng: chỉ Private/Public là đích hợp lệ; Domain không đổi được (coi là OK).</summary>
    public static SetDecision DecideSet(NetworkCategory current, NetworkCategory target)
    {
        if (target is not (NetworkCategory.Private or NetworkCategory.Public)) return SetDecision.NotAllowed;
        if (current == NetworkCategory.DomainAuthenticated) return SetDecision.NoChange;
        return current == target ? SetDecision.NoChange : SetDecision.Apply;
    }

    /// <summary>Đạt khi đọc lại bằng đích; mạng Domain luôn được coi là OK.</summary>
    public static bool Verify(NetworkCategory target, NetworkCategory after) =>
        after == target || after == NetworkCategory.DomainAuthenticated;

    /// <summary>Tên mạng (ví dụ "tin hoc an phu"); null nếu không đọc được.</summary>
    public static async Task<string?> GetNameAsync(int interfaceIndex, CancellationToken ct = default)
    {
        var r = await PowerShellRunner.RunAsync($"(Get-NetConnectionProfile -InterfaceIndex {interfaceIndex}).Name", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        string n = r.StdOut.Trim();
        return r.ExitCode == 0 && n.Length > 0 ? n : null;
    }

    /// <summary>Đặt loại mạng Private hoặc Public, đọc lại để xác minh.</summary>
    public static async Task<NetworkProfileResult> SetCategoryAsync(int interfaceIndex, NetworkCategory target, CancellationToken ct = default)
    {
        var before = await GetAsync(interfaceIndex, ct).ConfigureAwait(false);
        switch (DecideSet(before, target))
        {
            case SetDecision.NotAllowed: return new(false, before, "Chỉ đặt được Private hoặc Public.");
            case SetDecision.NoChange: return new(true, before, $"Mạng đã là {Describe(before)}, không cần đổi.");
        }
        var r = await PowerShellRunner.RunAsync($"Set-NetConnectionProfile -InterfaceIndex {interfaceIndex} -NetworkCategory {target}", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        if (r.ExitCode != 0)
            return new(false, before, "Không đổi được loại mạng: " + r.Combined.Trim());
        var after = await GetAsync(interfaceIndex, CancellationToken.None).ConfigureAwait(false);
        bool ok = Verify(target, after);
        Logger.Instance.Info($"Loại mạng: {before} -> {after}");
        return new(ok, after, ok ? $"Đã chuyển mạng sang {target}." : $"Đã chạy lệnh nhưng loại mạng vẫn là {after}.");
    }

    public static Task<NetworkProfileResult> SetPrivateAsync(int interfaceIndex, CancellationToken ct = default) =>
        SetCategoryAsync(interfaceIndex, NetworkCategory.Private, ct);
}

/// <summary>Dòng tóm tắt mạng cho tab Máy chủ.</summary>
public static class NetworkSummary
{
    public enum Level { Ok, Warn, Bad, Unknown }

    public static (string Text, Level Level) Format(AdapterInfo? a, NetworkCategory cat)
    {
        if (a is null) return ("IP máy này: không đọc được card mạng · chỉnh ở tab Mạng", Level.Unknown);
        string ip = $"{a.Ip} ({(a.DhcpEnabled ? "DHCP" : "IP tĩnh")})";
        string net = cat switch
        {
            NetworkCategory.Public => "Public",
            NetworkCategory.Private => "Private",
            NetworkCategory.DomainAuthenticated => "Domain",
            _ => "không xác định",
        };
        string text = $"IP máy này: {ip} · Loại mạng: {net} — chỉnh ở tab Mạng";
        var level = cat == NetworkCategory.Public ? Level.Bad : a.DhcpEnabled ? Level.Warn : Level.Ok;
        return (text, level);
    }
}
