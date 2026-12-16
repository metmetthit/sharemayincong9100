using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Server;
using PrinterTool.Core.WebPrint;

namespace PrinterTool.Core.Ipp;

public sealed record AirPrintAdminResult(bool Ok, string Message);

public sealed record AirPrintStatusInfo(bool Enabled, bool Listening, bool IppRule, bool MdnsRule, string? ConfigError, AirPrintStatus? Mdns)
{
    /// <summary>Một dòng tóm tắt cho giao diện: "Đang quảng bá N máy in trên mạng" hoặc lỗi.</summary>
    public string Summary
    {
        get
        {
            if (ConfigError is not null) return "Lỗi airprint.json: " + ConfigError;
            if (!Enabled) return "Đang tắt";
            if (!Listening) return Mdns?.Error ?? "Đang bật nhưng service chưa mở cổng 631 (chờ vài giây hoặc kiểm tra service).";
            if (Mdns is null) return "Đang bật, đang chờ service quảng bá…";
            if (Mdns.Error is not null) return "Lỗi quảng bá: " + Mdns.Error;
            if (Mdns.Printers == 0) return "Đang bật nhưng chưa có máy in nào đang chia sẻ.";
            string where = Mdns.Address is null ? "" : $" tại {Mdns.Address}:{(Mdns.Port > 0 ? Mdns.Port : 631)}";
            return $"Đang quảng bá {Mdns.Advertised} máy in (mDNS tự quảng bá){where}";
        }
    }
}

/// <summary>Bật/tắt AirPrint từ giao diện và CLI: ghi airprint.json + firewall (TCP 631, UDP 5353). Service tự nhận thay đổi.</summary>
public static class AirPrintAdmin
{
    public static async Task<AirPrintAdminResult> EnableAsync(CancellationToken ct = default, string? configPath = null, bool touchFirewall = true)
    {
        var cfg = AirPrintConfigStore.LoadOrDefault(configPath);
        cfg.Enabled = true;
        AirPrintConfigStore.Save(cfg, configPath);
        Logger.Instance.Info("AirPrint: đã BẬT trong airprint.json.");
        if (!touchFirewall) return new AirPrintAdminResult(true, "Đã bật.");
        var errs = await Firewall.EnsureAirPrintRulesAsync(ct).ConfigureAwait(false);
        return errs.Count == 0 ? new AirPrintAdminResult(true, "Đã bật AirPrint / Mopria.") : new AirPrintAdminResult(false, string.Join(" ", errs));
    }

    public static async Task<AirPrintAdminResult> DisableAsync(CancellationToken ct = default, string? configPath = null, bool touchFirewall = true)
    {
        var cfg = AirPrintConfigStore.LoadOrDefault(configPath);
        cfg.Enabled = false;
        AirPrintConfigStore.Save(cfg, configPath);
        Logger.Instance.Info("AirPrint: đã TẮT trong airprint.json.");
        if (!touchFirewall) return new AirPrintAdminResult(true, "Đã tắt.");
        await Firewall.RemoveAirPrintRulesAsync(ct).ConfigureAwait(false);
        return new AirPrintAdminResult(true, "Đã tắt AirPrint / Mopria.");
    }

    public static async Task<AirPrintStatusInfo> GetStatusAsync(CancellationToken ct = default, string? configPath = null, string? statusPath = null, int? port = null, bool checkFirewall = true)
    {
        AirPrintConfig cfg = new();
        string? err = null;
        try { cfg = AirPrintConfigStore.Load(configPath); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { err = ex.Message; }
        bool listening = await WebPrintAdmin.IsListeningAsync(port ?? ServerConstants.IppPort, ct).ConfigureAwait(false);
        bool ipp = false, mdns = false;
        if (checkFirewall)
        {
            try
            {
                ipp = await Firewall.RuleExistsAsync(Firewall.IppRuleName, ct).ConfigureAwait(false);
                mdns = await Firewall.RuleExistsAsync(Firewall.MdnsRuleName, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Logger.Instance.Warn("Không đọc được rule firewall AirPrint: " + ex.Message); }
        }
        return new AirPrintStatusInfo(cfg.Enabled, listening, ipp, mdns, err, AirPrintStatusStore.Load(statusPath));
    }

    public static Task<bool> WaitListeningAsync(TimeSpan timeout, bool wantListening = true, CancellationToken ct = default, int? port = null) =>
        WebPrintAdmin.WaitListeningAsync(timeout, wantListening, ct, port ?? ServerConstants.IppPort);
}
