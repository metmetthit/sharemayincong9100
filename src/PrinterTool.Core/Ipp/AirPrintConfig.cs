using System.Text.Encodings.Web;
using System.Text.Json;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Ipp;

/// <summary>
/// %ProgramData%\PrinterTool\airprint.json — { "enabled": false } (D31). Mặc định TẮT (không có PIN nên phải bật chủ động).
/// "subtypes" (mặc định true): có đăng ký thêm instance subtype _universal/_print hay không (xem <see cref="DnsSd"/>).
/// </summary>
public sealed class AirPrintConfig
{
    public bool Enabled { get; set; }
    public bool Subtypes { get; set; } = true;

    public AirPrintConfig Clone() => new() { Enabled = Enabled, Subtypes = Subtypes };
}

public static class AirPrintConfigStore
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Ném InvalidDataException (tiếng Việt) khi JSON sai.</summary>
    public static AirPrintConfig Parse(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
        catch (JsonException ex) { throw new InvalidDataException($"airprint.json không hợp lệ: {ex.Message}", ex); }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("airprint.json phải là một đối tượng { \"enabled\": ... }.");
            var cfg = new AirPrintConfig();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Name.Equals("enabled", StringComparison.OrdinalIgnoreCase))
                {
                    if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new InvalidDataException("airprint.json: 'enabled' phải là true hoặc false.");
                    cfg.Enabled = p.Value.GetBoolean();
                }
                else if (p.Name.Equals("subtypes", StringComparison.OrdinalIgnoreCase))
                {
                    if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new InvalidDataException("airprint.json: 'subtypes' phải là true hoặc false.");
                    cfg.Subtypes = p.Value.GetBoolean();
                }
            }
            return cfg;
        }
    }

    public static string Serialize(AirPrintConfig cfg) =>
        JsonSerializer.Serialize(new { enabled = cfg.Enabled, subtypes = cfg.Subtypes }, WriteOptions);

    /// <summary>File chưa có → mặc định (TẮT).</summary>
    public static AirPrintConfig Load(string? path = null)
    {
        path ??= AppPaths.AirPrintConfigPath;
        if (!File.Exists(path)) return new AirPrintConfig();
        return Parse(File.ReadAllText(path));
    }

    /// <summary>Như Load nhưng không ném: lỗi → log WARN và trả mặc định (TẮT).</summary>
    public static AirPrintConfig LoadOrDefault(string? path = null)
    {
        try { return Load(path); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Logger.Instance.Warn($"Không đọc được airprint.json (coi như TẮT): {ex.Message}");
            return new AirPrintConfig();
        }
    }

    /// <summary>Ghi nguyên tử (file tạm rồi đổi tên).</summary>
    public static void Save(AirPrintConfig cfg, string? path = null)
    {
        path ??= AppPaths.AirPrintConfigPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, Serialize(cfg), new System.Text.UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>Kết quả quảng bá gần nhất, service ghi vào airprint-status.json để CLI / giao diện / báo cáo đọc (khác tiến trình).</summary>
public sealed class AirPrintStatus
{
    public DateTime UpdatedUtc { get; set; }
    public bool IppListening { get; set; }
    /// <summary>Số máy in IPP đang phát (theo danh sách).</summary>
    public int Printers { get; set; }
    /// <summary>Số máy in đã quảng bá mDNS thành công (bộ trả lời mDNS tự viết).</summary>
    public int Advertised { get; set; }
    public string? Address { get; set; }
    /// <summary>Cổng IPP đang quảng bá (0 = chưa biết → coi như 631).</summary>
    public int Port { get; set; }
    public List<string> Instances { get; set; } = new();
    /// <summary>Lỗi tổng (bind 631 hỏng, mDNS không đăng ký được…). null = ổn.</summary>
    public string? Error { get; set; }
    /// <summary>Không còn dùng (giữ để đọc được file cũ).</summary>
    public string? SubtypeNote { get; set; }
}

public static class AirPrintStatusStore
{
    private static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static void Save(AirPrintStatus s, string? path = null)
    {
        path ??= AppPaths.AirPrintStatusPath;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s, Opts), new System.Text.UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Instance.Warn($"AirPrint: không ghi được trạng thái: {ex.Message}");
        }
    }

    /// <summary>null nếu chưa có / hỏng.</summary>
    public static AirPrintStatus? Load(string? path = null)
    {
        path ??= AppPaths.AirPrintStatusPath;
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<AirPrintStatus>(File.ReadAllText(path), Opts);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void Delete(string? path = null)
    {
        path ??= AppPaths.AirPrintStatusPath;
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
