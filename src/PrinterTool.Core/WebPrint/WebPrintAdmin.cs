using System.Net;
using System.Net.Sockets;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Server;

namespace PrinterTool.Core.WebPrint;

public sealed record WebPrintAdminResult(bool Ok, string Message, string? Pin = null);

public sealed record WebPrintStatus(bool Enabled, bool HasPin, bool Listening, bool FirewallRule, string? ConfigError);

/// <summary>Bật/tắt/đổi PIN In qua QR từ giao diện và CLI: ghi webprint.json + firewall. Service tự nhận thay đổi (không cần cài lại).</summary>
public static class WebPrintAdmin
{
    public static string BuildUrl(string ip) => $"http://{ip}:{ServerConstants.WebPrintPort}/";

    /// <summary>Bật: ghi enabled=true (tạo PIN nếu thiếu — PIN cũ giữ nguyên), mở firewall 9190.</summary>
    public static async Task<WebPrintAdminResult> EnableAsync(CancellationToken ct = default, string? configPath = null, bool touchFirewall = true)
    {
        var cfg = WebPrintConfigStore.LoadOrDefault(configPath);
        bool newPin = WebPrintConfigStore.EnsurePin(cfg);
        cfg.Enabled = true;
        WebPrintConfigStore.Save(cfg, configPath);
        Logger.Instance.Info($"In qua QR: đã BẬT trong webprint.json{(newPin ? " (tạo PIN mới)" : "")}.");
        if (!touchFirewall) return new WebPrintAdminResult(true, "Đã bật.", cfg.Pin);
        var fw = await Firewall.EnsureWebPrintRuleAsync(ct).ConfigureAwait(false);
        Logger.Instance.Info(fw.Message);
        return new WebPrintAdminResult(fw.Ok, fw.Ok ? "Đã bật In qua QR." : fw.Message, cfg.Pin);
    }

    /// <summary>Tắt: enabled=false (giữ PIN để bật lại), đóng firewall 9190.</summary>
    public static async Task<WebPrintAdminResult> DisableAsync(CancellationToken ct = default, string? configPath = null, bool touchFirewall = true)
    {
        var cfg = WebPrintConfigStore.LoadOrDefault(configPath);
        cfg.Enabled = false;
        WebPrintConfigStore.Save(cfg, configPath);
        Logger.Instance.Info("In qua QR: đã TẮT trong webprint.json.");
        if (!touchFirewall) return new WebPrintAdminResult(true, "Đã tắt.");
        var fw = await Firewall.RemoveWebPrintRuleAsync(ct).ConfigureAwait(false);
        Logger.Instance.Info(fw.Message);
        return new WebPrintAdminResult(fw.Ok, fw.Ok ? "Đã tắt In qua QR." : fw.Message);
    }

    /// <summary>PIN mới (giữ nguyên trạng thái bật/tắt). Mọi điện thoại đang đăng nhập bị đăng xuất (service tự huỷ phiên).</summary>
    public static WebPrintAdminResult NewPin(string? configPath = null)
    {
        var cfg = WebPrintConfigStore.LoadOrDefault(configPath);
        string old = cfg.Pin;
        do { cfg.Pin = WebPrintConfigStore.GeneratePin(); } while (cfg.Pin == old);
        WebPrintConfigStore.Save(cfg, configPath);
        Logger.Instance.Info("In qua QR: đã đổi PIN.");
        return new WebPrintAdminResult(true, "Đã đổi PIN.", cfg.Pin);
    }

    public static async Task<WebPrintStatus> GetStatusAsync(CancellationToken ct = default, string? configPath = null, int? port = null)
    {
        WebPrintConfig cfg = new();
        string? err = null;
        try { cfg = WebPrintConfigStore.Load(configPath); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { err = ex.Message; }
        bool listening = await IsListeningAsync(port ?? ServerConstants.WebPrintPort, ct).ConfigureAwait(false);
        bool rule = false;
        if (configPath is null)
        {
            try { rule = await Firewall.RuleExistsAsync(Firewall.WebPrintRuleName, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Logger.Instance.Warn("Không đọc được rule firewall: " + ex.Message); }
        }
        return new WebPrintStatus(cfg.Enabled, WebPrintConfigStore.IsValidPin(cfg.Pin), listening, rule, err);
    }

    /// <summary>Có ai nhận kết nối TCP trên 127.0.0.1:<paramref name="port"/> không (timeout ngắn).</summary>
    public static async Task<bool> IsListeningAsync(int port, CancellationToken ct = default)
    {
        try
        {
            using var c = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(1));
            await c.ConnectAsync(IPAddress.Loopback, port, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    /// <summary>Chờ tối đa <paramref name="timeout"/> cho tới khi cổng 9190 nghe (service poll file mỗi 2 s).</summary>
    public static async Task<bool> WaitListeningAsync(TimeSpan timeout, bool wantListening = true, CancellationToken ct = default, int? port = null)
    {
        var end = DateTime.UtcNow + timeout;
        do
        {
            if (await IsListeningAsync(port ?? ServerConstants.WebPrintPort, ct).ConfigureAwait(false) == wantListening) return true;
            await Task.Delay(500, ct).ConfigureAwait(false);
        } while (DateTime.UtcNow < end);
        return await IsListeningAsync(port ?? ServerConstants.WebPrintPort, ct).ConfigureAwait(false) == wantListening;
    }
}
