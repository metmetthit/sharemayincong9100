namespace PrinterTool.Core.Cleanup;

/// <summary>Mọi thứ phụ thuộc hệ thống thật (profile, dịch vụ, tiến trình, thùng rác...) — fake được trong test.</summary>
public interface ICleanupHost
{
    string WindowsDir { get; }
    string ProgramData { get; }
    /// <summary>Thư mục profile của mọi tài khoản người dùng cục bộ (không gồm profile hệ thống).</summary>
    IReadOnlyList<string> GetUserProfileDirs();
    /// <summary>Có tiến trình tên này đang chạy? pathHint (nếu có): chỉ tính tiến trình có đường dẫn exe chứa chuỗi này (không đọc được đường dẫn → coi là đang chạy).</summary>
    bool IsProcessRunning(string processName, string? pathHint = null);
    DateTime UtcNow { get; }

    CleanupServiceState GetServiceState(string serviceName);
    /// <summary>Dừng dịch vụ và chờ Stopped; ném lỗi nếu không dừng được.</summary>
    void StopService(string serviceName, TimeSpan timeout);
    /// <summary>Khởi động dịch vụ và chờ Running; không làm gì nếu đã chạy.</summary>
    void StartService(string serviceName, TimeSpan timeout);

    (long Items, long Bytes) QueryRecycleBin();
    void EmptyRecycleBin();
    /// <summary>true nếu cmdlet Delete-DeliveryOptimizationCache có và chạy xong; false nếu không có/lỗi.</summary>
    Task<bool> TryDeleteDeliveryOptimizationCacheAsync(CancellationToken ct);

    /// <summary>Dung lượng trống của ổ hệ thống (C:), null nếu không đọc được.</summary>
    long? GetSystemDriveFreeBytes();
}
