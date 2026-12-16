using System.Text.Json;
using PrinterTool.Core.Devices;

namespace PrinterTool.Core.Drivers;

public sealed class CatalogEntry
{
    public string Id { get; set; } = "";
    public string? Note { get; set; }
    public List<string> Models { get; set; } = new();
    public List<string> HardwareIds { get; set; } = new();
    public string Arch { get; set; } = "";
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string FileType { get; set; } = "zip";
    public string ExtractArgs { get; set; } = "";

    /// <summary>Chuẩn hoá: x64/amd64 → amd64; x86; arm64; rỗng/any → any.</summary>
    public string NormalizedArch => (Arch ?? "").Trim().ToLowerInvariant() switch
    {
        "x64" or "amd64" or "x86_64" => "amd64",
        "x86" or "i386" or "win32" => "x86",
        "arm64" or "aarch64" => "arm64",
        "" or "any" or "all" => InfParser.Any,
        var other => other,
    };

    public bool ArchMatches(string machineArch) => InfParser.ArchitectureMatches(NormalizedArch, machineArch);
    public bool HasUrl => !string.IsNullOrWhiteSpace(Url);
}

/// <summary>Danh mục tải online (drivers.json cạnh exe).</summary>
public sealed class DriverCatalog
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private sealed class Root
    {
        public int Version { get; set; }
        public List<CatalogEntry>? Drivers { get; set; }
    }

    public int Version { get; private init; }
    public IReadOnlyList<CatalogEntry> Entries { get; private init; } = Array.Empty<CatalogEntry>();

    public static readonly string[] AllowedFileTypes = { "zip", "cab", "exe" };

    /// <summary>Ném InvalidDataException (thông báo tiếng Việt) khi JSON sai.</summary>
    public static DriverCatalog Parse(string json)
    {
        Root? root;
        try { root = JsonSerializer.Deserialize<Root>(json, JsonOptions); }
        catch (JsonException ex) { throw new InvalidDataException($"drivers.json không hợp lệ: {ex.Message}", ex); }
        if (root is null) throw new InvalidDataException("drivers.json rỗng.");
        if (root.Version != 1) throw new InvalidDataException($"drivers.json: version {root.Version} không được hỗ trợ (cần 1).");

        var entries = root.Drivers ?? new List<CatalogEntry>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            if (string.IsNullOrWhiteSpace(e.Id)) throw new InvalidDataException("drivers.json: có mục thiếu 'id'.");
            if (!ids.Add(e.Id)) throw new InvalidDataException($"drivers.json: id trùng '{e.Id}'.");
            e.FileType = (e.FileType ?? "").Trim().ToLowerInvariant();
            if (!AllowedFileTypes.Contains(e.FileType))
                throw new InvalidDataException($"drivers.json: mục '{e.Id}' có fileType '{e.FileType}' không hợp lệ (zip|cab|exe).");
            e.Models ??= new List<string>();
            e.HardwareIds ??= new List<string>();
            e.Url ??= "";
            e.Sha256 = (e.Sha256 ?? "").Trim();
            e.ExtractArgs ??= "";
        }
        return new DriverCatalog { Version = root.Version, Entries = entries };
    }

    public static DriverCatalog Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>Khớp theo hardwareIds (wildcard) với HardwareIDs/CompatibleIDs của thiết bị, hoặc theo models với tên thiết bị.</summary>
    public IReadOnlyList<CatalogEntry> FindForDevice(UsbPrinterDevice device, string machineArch)
    {
        var ids = device.HardwareIds.Concat(device.CompatibleIds).ToList();
        string devName = DeviceQueueMatcher.Normalize(device.Name);
        return Entries.Where(e => e.ArchMatches(machineArch) &&
            (HardwareIdMatcher.AnyWildcardMatch(e.HardwareIds, ids)
             || e.Models.Any(m => ModelEquals(m, devName)))).ToList();
    }

    /// <summary>Khớp theo tên model/driver (máy trạm 1-Click).</summary>
    public IReadOnlyList<CatalogEntry> FindByModel(string modelName, string machineArch)
    {
        string n = DeviceQueueMatcher.Normalize(modelName);
        return Entries.Where(e => e.ArchMatches(machineArch) && e.Models.Any(m => ModelEquals(m, n))).ToList();
    }

    private static bool ModelEquals(string model, string normalizedOther)
    {
        string m = DeviceQueueMatcher.Normalize(model);
        if (m.Length < 4 || normalizedOther.Length < 4) return false;
        return m == normalizedOther || normalizedOther.Contains(m, StringComparison.Ordinal) || m.Contains(normalizedOther, StringComparison.Ordinal);
    }
}
