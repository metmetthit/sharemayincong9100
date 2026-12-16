namespace PrinterTool.Core.WebPrint;

/// <summary>Urf/PwgRaster chỉ do cổng IPP (AirPrint) tạo ra; FileSniffer.Detect của In qua QR không bao giờ trả về chúng.</summary>
public enum WebFileKind { Unknown, Pdf, Jpeg, Png, Bmp, Gif, Heic, Urf, PwgRaster }

/// <summary>Nhận dạng file upload theo "magic bytes" (KHÔNG tin tên file / Content-Type do điện thoại gửi).</summary>
public static class FileSniffer
{
    /// <summary>Số byte đầu cần để nhận dạng chắc chắn.</summary>
    public const int HeaderBytes = 1024;

    public const string HeicMessage =
        "Ảnh HEIC: trên iPhone chọn Cài đặt > Camera > Định dạng > Tương thích nhất, hoặc chụp màn hình rồi in.";

    public const string UnsupportedMessage = "Định dạng không hỗ trợ. Chỉ in được ảnh JPG, PNG, BMP, GIF và file PDF.";

    // Các "brand" HEIF/HEIC thường gặp ở byte 8..11 của hộp ftyp.
    private static readonly string[] HeicBrands = { "heic", "heix", "hevc", "hevx", "heim", "heis", "hevm", "hevs", "mif1", "msf1" };

    public static WebFileKind Detect(ReadOnlySpan<byte> h)
    {
        if (h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF) return WebFileKind.Jpeg;
        if (h.Length >= 8 && h[0] == 0x89 && h[1] == 0x50 && h[2] == 0x4E && h[3] == 0x47 && h[4] == 0x0D && h[5] == 0x0A && h[6] == 0x1A && h[7] == 0x0A) return WebFileKind.Png;
        if (h.Length >= 6 && h[0] == (byte)'G' && h[1] == (byte)'I' && h[2] == (byte)'F' && h[3] == (byte)'8' && (h[4] == (byte)'7' || h[4] == (byte)'9') && h[5] == (byte)'a') return WebFileKind.Gif;
        if (IsBmp(h)) return WebFileKind.Bmp;
        if (IsPdf(h)) return WebFileKind.Pdf;
        if (h.Length >= 12 && h[4] == (byte)'f' && h[5] == (byte)'t' && h[6] == (byte)'y' && h[7] == (byte)'p')
        {
            string brand = System.Text.Encoding.ASCII.GetString(h.Slice(8, 4));
            if (Array.IndexOf(HeicBrands, brand) >= 0) return WebFileKind.Heic;
        }
        return WebFileKind.Unknown;
    }

    /// <summary>"%PDF-" ở đầu file (Adobe cho phép vài byte rác phía trước: chấp nhận trong 1024 byte đầu nếu có đủ dữ liệu).</summary>
    private static bool IsPdf(ReadOnlySpan<byte> h)
    {
        ReadOnlySpan<byte> sig = "%PDF-"u8;
        return h[..Math.Min(h.Length, HeaderBytes)].IndexOf(sig) >= 0;
    }

    /// <summary>"BM" + 4 byte dành riêng = 0 (offset 6..9) + kích thước DIB header hợp lệ (offset 14) — tránh nhầm file chữ bắt đầu bằng "BM".</summary>
    private static bool IsBmp(ReadOnlySpan<byte> h)
    {
        if (h.Length < 18 || h[0] != (byte)'B' || h[1] != (byte)'M') return false;
        if (h[6] != 0 || h[7] != 0 || h[8] != 0 || h[9] != 0) return false;
        uint dib = (uint)(h[14] | h[15] << 8 | h[16] << 16 | h[17] << 24);
        return dib is 12 or 40 or 52 or 56 or 64 or 108 or 124;
    }

    /// <summary>Thông báo lỗi tiếng Việt cho loại không in được; null nếu in được.</summary>
    public static string? RejectMessage(WebFileKind kind) => kind switch
    {
        WebFileKind.Heic => HeicMessage,
        WebFileKind.Unknown => UnsupportedMessage,
        _ => null,
    };
}
