using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.WebPrint;

/// <summary>
/// %ProgramData%\PrinterTool\webprint.json — { "enabled": false, "pin": "123456" } (D30).
/// Mặc định TẮT. Khi enabled=true thì pin PHẢI là đúng 6 chữ số (không bao giờ chạy với PIN rỗng/yếu).
/// </summary>
public sealed class WebPrintConfig
{
    public bool Enabled { get; set; }
    public string Pin { get; set; } = "";

    public WebPrintConfig Clone() => new() { Enabled = Enabled, Pin = Pin };
}

public static class WebPrintConfigStore
{
    public const int PinLength = 6;

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>PIN hợp lệ: đúng 6 ký tự '0'–'9'.</summary>
    public static bool IsValidPin(string? pin)
    {
        if (pin is null || pin.Length != PinLength) return false;
        foreach (char c in pin) if (c is < '0' or > '9') return false;
        return true;
    }

    /// <summary>PIN ngẫu nhiên 6 số, dùng RandomNumberGenerator (đồng đều 000000–999999).</summary>
    public static string GeneratePin() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Ném InvalidDataException (tiếng Việt) khi JSON sai hoặc enabled=true mà PIN không phải 6 số.</summary>
    public static WebPrintConfig Parse(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
        catch (JsonException ex) { throw new InvalidDataException($"webprint.json không hợp lệ: {ex.Message}", ex); }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("webprint.json phải là một đối tượng { \"enabled\": ..., \"pin\": ... }.");
            var cfg = new WebPrintConfig();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Name.Equals("enabled", StringComparison.OrdinalIgnoreCase))
                {
                    if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new InvalidDataException("webprint.json: 'enabled' phải là true hoặc false.");
                    cfg.Enabled = p.Value.GetBoolean();
                }
                else if (p.Name.Equals("pin", StringComparison.OrdinalIgnoreCase))
                {
                    if (p.Value.ValueKind == JsonValueKind.Null) { cfg.Pin = ""; continue; }
                    if (p.Value.ValueKind != JsonValueKind.String)
                        throw new InvalidDataException("webprint.json: 'pin' phải là chuỗi 6 chữ số (đặt trong dấu nháy).");
                    cfg.Pin = p.Value.GetString() ?? "";
                }
                // Trường lạ (vd "tokens" của bản sau) bị bỏ qua.
            }
            if (cfg.Enabled && !IsValidPin(cfg.Pin))
                throw new InvalidDataException("webprint.json: 'pin' phải đúng 6 chữ số khi 'enabled' = true.");
            return cfg;
        }
    }

    public static string Serialize(WebPrintConfig cfg) =>
        JsonSerializer.Serialize(new { enabled = cfg.Enabled, pin = cfg.Pin }, WriteOptions);

    /// <summary>File chưa có → cấu hình mặc định (TẮT, chưa có PIN).</summary>
    public static WebPrintConfig Load(string? path = null)
    {
        path ??= AppPaths.WebPrintConfigPath;
        if (!File.Exists(path)) return new WebPrintConfig();
        return Parse(File.ReadAllText(path));
    }

    /// <summary>Như Load nhưng không ném: lỗi → log WARN và trả mặc định (TẮT).</summary>
    public static WebPrintConfig LoadOrDefault(string? path = null)
    {
        try { return Load(path); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Logger.Instance.Warn($"Không đọc được webprint.json (coi như TẮT): {ex.Message}");
            return new WebPrintConfig();
        }
    }

    /// <summary>Ghi nguyên tử (file tạm rồi đổi tên). Enabled=true mà PIN sai → ném InvalidDataException.</summary>
    public static void Save(WebPrintConfig cfg, string? path = null)
    {
        path ??= AppPaths.WebPrintConfigPath;
        if (cfg.Enabled && !IsValidPin(cfg.Pin)) throw new InvalidDataException("PIN phải đúng 6 chữ số.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, Serialize(cfg), new System.Text.UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Đảm bảo có PIN hợp lệ (tạo mới nếu thiếu/sai). Trả true nếu đã tạo mới.</summary>
    public static bool EnsurePin(WebPrintConfig cfg)
    {
        if (IsValidPin(cfg.Pin)) return false;
        cfg.Pin = GeneratePin();
        return true;
    }
}
