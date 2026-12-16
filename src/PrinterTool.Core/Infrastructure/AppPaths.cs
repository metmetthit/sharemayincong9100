namespace PrinterTool.Core.Infrastructure;

/// <summary>Các đường dẫn dùng chung. Có thể đổi gốc để test.</summary>
public static class AppPaths
{
    /// <summary>Thư mục chứa file exe (nơi để Drivers\ và drivers.json).</summary>
    public static string ExeDirectory { get; set; } = ResolveExeDirectory();

    public static string DataDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PrinterTool");

    public static string LogDirectory => Path.Combine(DataDirectory, "logs");
    public static string CacheDirectory => Path.Combine(DataDirectory, "cache");
    public static string DriversDirectory => Path.Combine(ExeDirectory, "Drivers");
    public static string ServerConfigPath => Path.Combine(DataDirectory, "server.json");
    public static string WebPrintConfigPath => Path.Combine(DataDirectory, "webprint.json");
    /// <summary>Thư mục tạm của "In qua QR" (file upload từ điện thoại); xoá sạch khi service khởi động.</summary>
    public static string WebPrintTempDirectory => Path.Combine(DataDirectory, "webprint", "tmp");
    /// <summary>Cấu hình AirPrint / Mopria (D31): {"enabled":false}.</summary>
    public static string AirPrintConfigPath => Path.Combine(DataDirectory, "airprint.json");
    /// <summary>Kết quả quảng bá mDNS gần nhất (service ghi, CLI/UI/báo cáo đọc).</summary>
    public static string AirPrintStatusPath => Path.Combine(DataDirectory, "airprint-status.json");
    /// <summary>Thư mục tạm của AirPrint (tài liệu nhận từ điện thoại); xoá sạch khi service khởi động.</summary>
    public static string AirPrintTempDirectory => Path.Combine(DataDirectory, "airprint", "tmp");
    /// <summary>Bản ghi "đã mở khoá" + bộ đếm sai mật khẩu (D32), mã hoá DPAPI.</summary>
    public static string AppLockStatePath => Path.Combine(DataDirectory, "applock.state");
    public static string ExportDirectory => Path.Combine(DataDirectory, "export");
    public static string CatalogPath => Path.Combine(ExeDirectory, "drivers.json");

    private static string ResolveExeDirectory()
    {
        string? p = Environment.ProcessPath;
        string? dir = p is null ? null : Path.GetDirectoryName(p);
        return string.IsNullOrEmpty(dir) ? AppContext.BaseDirectory : dir;
    }
}
