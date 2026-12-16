namespace PrinterTool.Core.SystemInfo;

/// <summary>Giá trị hiển thị khi không đọc được một trường.</summary>
public static class SysText
{
    public const string Unreadable = "Không đọc được";
}

public sealed record InfoRow(string Key, string Value);

/// <summary>Một mục thông tin (Máy, CPU, RAM...). <see cref="Id"/> cố định để giao diện thay thế thẻ "Đang đọc…".</summary>
public sealed class ReportSection
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public List<InfoRow> Rows { get; init; } = new();
    public long ElapsedMs { get; set; }

    public ReportSection Add(string key, string? value)
    {
        Rows.Add(new InfoRow(key, string.IsNullOrWhiteSpace(value) ? SysText.Unreadable : value.Trim()));
        return this;
    }
}

/// <summary>Bảng phẳng cho Excel (sheet "Ổ đĩa", "RAM").</summary>
public sealed class SimpleTable
{
    public List<string> Headers { get; init; } = new();
    public List<string[]> Rows { get; init; } = new();
}

public sealed class SystemReport
{
    public string MachineName { get; init; } = Environment.MachineName;
    public DateTime CreatedAt { get; init; } = DateTime.Now;
    public List<ReportSection> Sections { get; init; } = new();
    public SimpleTable Disks { get; init; } = new();
    public SimpleTable Ram { get; init; } = new();

    public ReportSection? Find(string id) => Sections.FirstOrDefault(s => s.Id == id);

    /// <summary>Tên file mặc định (không phần mở rộng): CauHinh_&lt;TênMáy&gt;_yyyyMMdd_HHmm.</summary>
    public string DefaultFileName() => $"CauHinh_{SysFormat.SafeFileName(MachineName)}_{CreatedAt:yyyyMMdd_HHmm}";
}
