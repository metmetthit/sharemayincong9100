namespace PrinterTool.Core.PcDrivers;

/// <summary>Bảng mã lỗi Device Manager (ConfigManagerErrorCode / CM_PROB_*) → tiếng Việt.</summary>
public static class PnpErrorCodes
{
    private static readonly Dictionary<uint, string> Table = new()
    {
        [1] = "Thiết bị chưa được cấu hình đúng",
        [3] = "Driver bị hỏng hoặc hệ thống thiếu bộ nhớ",
        [9] = "Windows không nhận ra mã phần cứng của thiết bị",
        [10] = "Thiết bị không khởi động được",
        [12] = "Không đủ tài nguyên trống cho thiết bị",
        [14] = "Cần khởi động lại máy để thiết bị hoạt động",
        [16] = "Windows không xác định hết tài nguyên của thiết bị",
        [18] = "Cần cài lại driver của thiết bị",
        [19] = "Cấu hình thiết bị trong registry bị hỏng",
        [21] = "Windows đang gỡ thiết bị",
        [22] = "Thiết bị đang bị tắt (disabled)",
        [24] = "Thiết bị không có mặt, chạy sai hoặc chưa cài đủ driver",
        [28] = "Chưa có driver cho thiết bị",
        [29] = "Thiết bị bị tắt bởi firmware/BIOS",
        [31] = "Windows không nạp được driver của thiết bị",
        [32] = "Dịch vụ driver của thiết bị đang bị tắt",
        [33] = "Windows không xác định được tài nguyên cần cho thiết bị",
        [34] = "Cần cấu hình thiết bị thủ công",
        [35] = "Firmware của máy thiếu thông tin để cấp tài nguyên",
        [36] = "Thiết bị bị xung đột ngắt (IRQ)",
        [37] = "Driver báo lỗi khi khởi tạo thiết bị",
        [38] = "Không nạp được driver vì bản cũ vẫn còn trong bộ nhớ",
        [39] = "Không nạp được driver (driver hỏng hoặc thiếu)",
        [40] = "Khoá dịch vụ của driver trong registry bị sai",
        [41] = "Đã nạp driver nhưng không tìm thấy thiết bị",
        [42] = "Trùng thiết bị (đã có thiết bị giống hệt)",
        [43] = "Windows đã dừng thiết bị vì thiết bị báo có sự cố",
        [44] = "Một ứng dụng hoặc dịch vụ đã tắt thiết bị",
        [45] = "Thiết bị hiện không được kết nối",
        [46] = "Windows không truy cập được thiết bị (máy đang tắt)",
        [47] = "Thiết bị đã được chuẩn bị để gỡ an toàn",
        [48] = "Phần mềm của thiết bị bị chặn vì không tương thích với Windows",
        [49] = "Registry quá lớn, không thêm được thiết bị mới",
        [50] = "Không áp dụng được các thuộc tính của thiết bị",
        [51] = "Thiết bị đang chờ một thiết bị khác khởi động",
        [52] = "Windows không xác minh được chữ ký số của driver",
    };

    /// <summary>Mã lỗi mà việc cài/cập nhật driver có thể khắc phục (không gồm: bị tắt, không kết nối, đang gỡ...).</summary>
    private static readonly HashSet<uint> DriverFixable = new() { 1, 3, 10, 18, 19, 28, 31, 32, 37, 38, 39, 40, 41, 43, 48, 52 };

    public static string Describe(uint code) =>
        code == 0 ? "Hoạt động bình thường"
        : Table.TryGetValue(code, out var t) ? t : "Lỗi thiết bị không xác định";

    /// <summary>"Mã 28 — Chưa có driver cho thiết bị" (hoặc "OK" khi 0).</summary>
    public static string Format(uint code) => code == 0 ? "OK" : $"Mã {code} — {Describe(code)}";

    public static bool IsDriverFixable(uint code) => DriverFixable.Contains(code);
}
