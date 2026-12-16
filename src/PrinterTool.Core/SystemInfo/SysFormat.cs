using System.Globalization;
using System.Text;

namespace PrinterTool.Core.SystemInfo;

/// <summary>Hàm thuần (không I/O) để định dạng/ánh xạ dữ liệu cấu hình máy — dễ kiểm thử.</summary>
public static class SysFormat
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>1536 → "1.5 KB"; 0 → "0 B"; âm → "—".</summary>
    public static string Bytes(long bytes)
    {
        if (bytes < 0) return "—";
        string[] u = { "B", "KB", "MB", "GB", "TB", "PB" };
        double v = bytes; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : v >= 100 ? $"{v.ToString("0", Inv)} {u[i]}" : $"{v.ToString("0.#", Inv)} {u[i]}";
    }

    /// <summary>Dung lượng ổ đĩa theo cách người dùng quen: 1000204886016 → "931.5 GB" (nhị phân).</summary>
    public static string Gb(long bytes) => bytes < 0 ? "—" : $"{(bytes / 1073741824.0).ToString("0.#", Inv)} GB";

    /// <summary>Tốc độ mạng: byte/giây → "512 KB/s", "1.2 MB/s".</summary>
    public static string Rate(double bytesPerSec)
    {
        if (bytesPerSec < 0 || double.IsNaN(bytesPerSec)) return "—";
        if (bytesPerSec < 1024) return $"{bytesPerSec.ToString("0", Inv)} B/s";
        if (bytesPerSec < 1024 * 1024) return $"{(bytesPerSec / 1024).ToString("0", Inv)} KB/s";
        return $"{(bytesPerSec / 1048576).ToString("0.0", Inv)} MB/s";
    }

    public static string Duration(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalDays >= 1 ? $"{(int)t.TotalDays} ngày {t.Hours} giờ {t.Minutes} phút" : $"{t.Hours} giờ {t.Minutes} phút";
    }

    /// <summary>SMBIOS ChassisTypes → Desktop/Laptop/khác. Trả "Laptop", "Desktop", "Máy tính bảng", "Máy chủ", "All-in-One", "Khác"…</summary>
    public static string ChassisKind(IEnumerable<int>? types)
    {
        if (types is null) return SysText.Unreadable;
        foreach (int t in types)
        {
            switch (t)
            {
                case 8: case 9: case 10: case 14: case 31: case 32: return "Laptop";
                case 30: return "Máy tính bảng";
                case 11: return "Thiết bị cầm tay";
                case 3: case 4: case 5: case 6: case 7: case 15: case 16: case 24: return "Desktop";
                case 13: return "All-in-One";
                case 17: case 23: case 25: case 28: return "Máy chủ";
                case 34: case 35: case 36: return "Mini PC";
            }
        }
        return types.Any() ? "Khác" : SysText.Unreadable;
    }

    /// <summary>
    /// VRAM: Win32_VideoController.AdapterRAM là uint32 nên tràn với card ≥ 4 GB (hiện 4 GB hoặc nhỏ hơn).
    /// Ưu tiên giá trị registry qwMemorySize (64-bit) nếu có và lớn hơn; không có gì → -1.
    /// </summary>
    public static long SelectVram(long? adapterRam, long? registryQw)
    {
        long a = adapterRam is > 0 ? adapterRam.Value : 0;
        long r = registryQw is > 0 ? registryQw.Value : 0;
        if (r > 0 && (a == 0 || r >= a || a >= 0xFFFFFFFFL - 1048576)) return r;
        return a > 0 ? a : -1;
    }

    /// <summary>LicenseStatus của SoftwareLicensingProduct → chữ tiếng Việt (chỉ đọc).</summary>
    public static string ActivationText(int? licenseStatus) => licenseStatus switch
    {
        0 => "Chưa cấp phép (Unlicensed)",
        1 => "Đã kích hoạt (Licensed)",
        2 => "Hết hạn thời gian ân hạn ban đầu (OOB Grace)",
        3 => "Trong thời gian ân hạn (OOT Grace)",
        4 => "Hết hạn thời gian ân hạn do phần cứng đổi (Non-genuine Grace)",
        5 => "Chưa kích hoạt — thông báo (Notification)",
        6 => "Ân hạn mở rộng (Extended Grace)",
        null => SysText.Unreadable,
        _ => $"Không rõ ({licenseStatus})",
    };

    public static string DiskKind(int? mediaType, int? busType, string? friendlyName = null)
    {
        if (busType == 17) return "SSD NVMe";
        return mediaType switch
        {
            3 => "HDD",
            4 => busType == 17 ? "SSD NVMe" : "SSD",
            5 => "SCM",
            _ => friendlyName is not null && friendlyName.Contains("SSD", StringComparison.OrdinalIgnoreCase) ? "SSD" : "Không xác định",
        };
    }

    public static string BusName(int? busType) => busType switch
    {
        1 => "SCSI", 2 => "ATAPI", 3 => "ATA", 4 => "IEEE 1394", 5 => "SSA", 6 => "Fibre Channel", 7 => "USB",
        8 => "RAID", 9 => "iSCSI", 10 => "SAS", 11 => "SATA", 12 => "SD", 13 => "MMC", 14 => "Virtual", 15 => "File-backed virtual",
        16 => "Storage Spaces", 17 => "NVMe", null => SysText.Unreadable, _ => $"Khác ({busType})",
    };

    /// <summary>SMBIOSMemoryType → DDR2/DDR3/DDR4/DDR5.</summary>
    public static string MemoryType(int? smbios) => smbios switch
    {
        20 => "DDR", 21 => "DDR2", 24 => "DDR3", 26 => "DDR4", 34 => "DDR5", 35 => "DDR5", 0 or null => "", _ => $"Loại {smbios}",
    };

    /// <summary>Số hiệu file không có ký tự cấm.</summary>
    public static string SafeFileName(string s)
    {
        var sb = new StringBuilder();
        var bad = Path.GetInvalidFileNameChars();
        foreach (char c in s) sb.Append(Array.IndexOf(bad, c) >= 0 || c == ' ' ? '_' : c);
        return sb.Length == 0 ? "May" : sb.ToString();
    }

    /// <summary>Che bớt chuỗi dạng khoá (an toàn: chỉ để phòng hờ, KHÔNG bao giờ hiển thị khoá sản phẩm đầy đủ).</summary>
    public static string MaskKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "";
        string k = key.Trim();
        return k.Length <= 5 ? "*****" : "*****-*****-*****-*****-" + k[^5..];
    }

    public static string Clean(string? s) => string.IsNullOrWhiteSpace(s) ? SysText.Unreadable : string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
