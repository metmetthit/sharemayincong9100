using System.Text.Json;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Server;

/// <summary>Cách đẩy job RAW vào máy in (D16).</summary>
public enum ShareMode { Auto, Passthrough, Queue }

public sealed class ShareModeConverter : System.Text.Json.Serialization.JsonStringEnumConverter<ShareMode>
{
    public ShareModeConverter() : base(JsonNamingPolicy.CamelCase, allowIntegerValues: false) { }
}

/// <summary>Một máy in được phát: { "printerName": "...", "port": 9100, "enabled": true }.</summary>
public sealed class ServerEntry
{
    public string PrinterName { get; set; } = "";
    public int Port { get; set; } = ServerConstants.DefaultRawPort;
    public bool Enabled { get; set; } = true;

    /// <summary>"auto" (mặc định; file cũ không có trường này) | "passthrough" | "queue".</summary>
    [System.Text.Json.Serialization.JsonConverter(typeof(ShareModeConverter))]
    public ShareMode Mode { get; set; } = ShareMode.Auto;
}

/// <summary>Cấu hình %ProgramData%\PrinterTool\server.json — mảng ServerEntry.</summary>
public static class ServerConfig
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Ném InvalidDataException (tiếng Việt) khi JSON hoặc giá trị sai.</summary>
    public static List<ServerEntry> Parse(string json)
    {
        List<ServerEntry>? list;
        try { list = JsonSerializer.Deserialize<List<ServerEntry>>(json, ReadOptions); }
        catch (JsonException ex) { throw new InvalidDataException($"server.json không hợp lệ: {ex.Message}", ex); }
        list ??= new List<ServerEntry>();
        Validate(list);
        return list;
    }

    public static string Serialize(IEnumerable<ServerEntry> entries) => JsonSerializer.Serialize(entries, WriteOptions);

    /// <summary>Kiểm tra: tên không rỗng, cổng 1..65535, không trùng cổng (giữa các mục bật), không đụng 9180/9181/9190/631.</summary>
    public static void Validate(IReadOnlyList<ServerEntry> entries)
    {
        var ports = new HashSet<int>();
        foreach (var e in entries)
        {
            if (e is null || string.IsNullOrWhiteSpace(e.PrinterName))
                throw new InvalidDataException("server.json: có mục thiếu 'printerName'.");
            if (e.Port is < 1 or > 65535)
                throw new InvalidDataException($"server.json: cổng {e.Port} của '{e.PrinterName}' không hợp lệ (1-65535).");
            if (e.Port is ServerConstants.InfoPort or ServerConstants.DiscoveryPort or ServerConstants.WebPrintPort or ServerConstants.IppPort)
                throw new InvalidDataException($"server.json: cổng {e.Port} dành riêng cho cổng thông tin / tìm máy chủ / in qua QR / AirPrint (IPP 631).");
            if (e.Enabled && !ports.Add(e.Port))
                throw new InvalidDataException($"server.json: cổng {e.Port} bị dùng cho nhiều máy in.");
        }
    }

    public static List<ServerEntry> Load(string? path = null)
    {
        path ??= AppPaths.ServerConfigPath;
        if (!File.Exists(path)) return new List<ServerEntry>();
        return Parse(File.ReadAllText(path));
    }

    /// <summary>Ghi nguyên tử (file tạm rồi đổi tên).</summary>
    public static void Save(IReadOnlyList<ServerEntry> entries, string? path = null)
    {
        path ??= AppPaths.ServerConfigPath;
        Validate(entries);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, Serialize(entries), new System.Text.UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Gợi ý cổng trống kế tiếp từ 9100 (bỏ qua cổng đã dùng và 9180/9181/9190/631).</summary>
    public static int SuggestPort(IEnumerable<int> usedPorts)
    {
        var used = new HashSet<int>(usedPorts) { ServerConstants.InfoPort, ServerConstants.DiscoveryPort, ServerConstants.WebPrintPort, ServerConstants.IppPort };
        int p = ServerConstants.DefaultRawPort;
        while (used.Contains(p) && p < 65535) p++;
        return p;
    }
}
