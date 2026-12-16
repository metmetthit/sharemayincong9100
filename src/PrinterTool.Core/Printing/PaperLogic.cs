namespace PrinterTool.Core.Printing;

/// <summary>Logic thuần về khổ A4 (không gọi hệ thống) để test được.</summary>
public static class PaperLogic
{
    /// <summary>
    /// Chọn id + tên form A4 từ danh sách khổ giấy driver hỗ trợ: ưu tiên id 9 (DMPAPER_A4) với tên từ DC_PAPERNAMES,
    /// sau đó khổ khác nhận dạng là A4; danh sách rỗng (không đọc được) → (9, "A4"); có danh sách nhưng không A4 → null.
    /// </summary>
    public static (short Id, string FormName)? ResolveA4(IReadOnlyList<PaperSizeInfo> sizes)
    {
        if (sizes.Count == 0) return (Native.DevModeBuffer.DMPAPER_A4, "A4");
        var byId = sizes.FirstOrDefault(s => s.Id == Native.DevModeBuffer.DMPAPER_A4);
        var pick = byId ?? sizes.FirstOrDefault(s => s.IsA4);
        if (pick is null) return null;
        return (pick.Id, string.IsNullOrWhiteSpace(pick.Name) ? "A4" : pick.Name.Trim());
    }

    /// <summary>Khổ giấy HIỆU LỰC (DocumentProperties) có đúng A4 không. Không đọc được (null) = chưa xác nhận.</summary>
    public static bool IsEffectiveA4(short? effectivePaper, short a4Id) => effectivePaper.HasValue && effectivePaper.Value == a4Id;
}
