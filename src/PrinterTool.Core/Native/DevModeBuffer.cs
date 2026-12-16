using System.Text;

namespace PrinterTool.Core.Native;

/// <summary>
/// Thao tác trực tiếp trên buffer DEVMODEW (Unicode) dạng byte[] — gồm cả phần dmDriverExtra
/// của driver (không marshal struct cố định). Offset theo wingdi.h (DEVMODEW, 220 byte):
/// dmDeviceName[32 WCHAR]@0, dmSpecVersion@64, dmDriverVersion@66, dmSize@68, dmDriverExtra@70,
/// dmFields@72, dmOrientation@76, dmPaperSize@78, dmPaperLength@80, dmPaperWidth@82, ...,
/// dmFormName[32 WCHAR]@102.
/// </summary>
public static class DevModeBuffer
{
    public const int OffsetDeviceName = 0;
    public const int OffsetSize = 68;
    public const int OffsetDriverExtra = 70;
    public const int OffsetFields = 72;
    public const int OffsetOrientation = 76;
    public const int OffsetPaperSize = 78;
    public const int OffsetPaperLength = 80;
    public const int OffsetPaperWidth = 82;
    public const int OffsetCopies = 86;
    public const int OffsetColor = 92;
    public const int OffsetDuplex = 94;
    public const int OffsetCollate = 100;
    public const int OffsetFormName = 102;
    public const int FormNameChars = 32;
    public const int DeviceNameChars = 32;
    public const int MinimumSize = 220;

    public const uint DM_ORIENTATION = 0x00000001;
    public const uint DM_PAPERSIZE = 0x00000002;
    public const uint DM_PAPERLENGTH = 0x00000004;
    public const uint DM_PAPERWIDTH = 0x00000008;
    public const uint DM_COPIES = 0x00000100;
    public const uint DM_COLOR = 0x00000800;
    public const uint DM_DUPLEX = 0x00001000;
    public const uint DM_COLLATE = 0x00008000;
    public const uint DM_FORMNAME = 0x00010000;

    public const short DMORIENT_PORTRAIT = 1;
    public const short DMORIENT_LANDSCAPE = 2;
    public const short DMCOLOR_MONOCHROME = 1;
    public const short DMDUP_VERTICAL = 2;    // hai mặt, lật theo cạnh dài
    public const short DMDUP_HORIZONTAL = 3;  // hai mặt, lật theo cạnh ngắn
    public const short DMCOLLATE_TRUE = 1;

    public const short DMPAPER_A4 = 9;

    public static bool IsValid(byte[] dm) => dm.Length >= MinimumSize && GetSize(dm) >= MinimumSize;

    public static ushort GetSize(byte[] dm) => BitConverter.ToUInt16(dm, OffsetSize);
    public static ushort GetDriverExtra(byte[] dm) => BitConverter.ToUInt16(dm, OffsetDriverExtra);
    public static uint GetFields(byte[] dm) => BitConverter.ToUInt32(dm, OffsetFields);
    public static short GetPaperSize(byte[] dm) => BitConverter.ToInt16(dm, OffsetPaperSize);

    public static void SetFields(byte[] dm, uint fields) => BitConverter.TryWriteBytes(dm.AsSpan(OffsetFields), fields);

    public static string GetFormName(byte[] dm) => ReadWide(dm, OffsetFormName, FormNameChars);
    public static string GetDeviceName(byte[] dm) => ReadWide(dm, OffsetDeviceName, DeviceNameChars);

    /// <summary>
    /// Đặt khổ giấy chuẩn (ví dụ A4=9): dmPaperSize + DM_PAPERSIZE, xoá DM_PAPERLENGTH/WIDTH
    /// (để không đè kích thước tuỳ chọn) và, nếu có <paramref name="formName"/>, ghi dmFormName + DM_FORMNAME.
    /// </summary>
    public static void SetPaperSize(byte[] dm, short paperSize, string? formName)
    {
        if (!IsValid(dm)) throw new ArgumentException("DEVMODE không hợp lệ (quá ngắn).", nameof(dm));
        BitConverter.TryWriteBytes(dm.AsSpan(OffsetPaperSize), paperSize);
        uint f = GetFields(dm);
        f |= DM_PAPERSIZE;
        f &= ~(DM_PAPERLENGTH | DM_PAPERWIDTH);
        if (formName is not null)
        {
            WriteWide(dm, OffsetFormName, FormNameChars, formName);
            f |= DM_FORMNAME;
        }
        else
        {
            f &= ~DM_FORMNAME;
        }
        SetFields(dm, f);
    }

    public static short GetOrientation(byte[] dm) => BitConverter.ToInt16(dm, OffsetOrientation);

    /// <summary>Đặt hướng giấy dọc/ngang (dmOrientation + DM_ORIENTATION).</summary>
    public static void SetOrientation(byte[] dm, bool landscape) =>
        SetShort(dm, OffsetOrientation, landscape ? DMORIENT_LANDSCAPE : DMORIENT_PORTRAIT, DM_ORIENTATION);

    /// <summary>Đặt in đơn sắc (dmColor = DMCOLOR_MONOCHROME + DM_COLOR).</summary>
    public static void SetMonochrome(byte[] dm) => SetShort(dm, OffsetColor, DMCOLOR_MONOCHROME, DM_COLOR);

    /// <summary>Đặt số bản và (khi &gt; 1) bật sắp theo bản.</summary>
    public static void SetCopies(byte[] dm, short copies, bool collate)
    {
        SetShort(dm, OffsetCopies, copies, DM_COPIES);
        if (collate) SetShort(dm, OffsetCollate, DMCOLLATE_TRUE, DM_COLLATE);
    }

    /// <summary>Đặt in hai mặt: <see cref="DMDUP_VERTICAL"/> (cạnh dài) hoặc <see cref="DMDUP_HORIZONTAL"/> (cạnh ngắn).</summary>
    public static void SetDuplex(byte[] dm, short duplex) => SetShort(dm, OffsetDuplex, duplex, DM_DUPLEX);

    private static void SetShort(byte[] dm, int offset, short value, uint field)
    {
        if (!IsValid(dm)) throw new ArgumentException("DEVMODE không hợp lệ (quá ngắn).", nameof(dm));
        BitConverter.TryWriteBytes(dm.AsSpan(offset), value);
        SetFields(dm, GetFields(dm) | field);
    }

    private static string ReadWide(byte[] dm, int offset, int chars)
    {
        string s = Encoding.Unicode.GetString(dm, offset, chars * 2);
        int z = s.IndexOf('\0');
        return z >= 0 ? s[..z] : s;
    }

    private static void WriteWide(byte[] dm, int offset, int chars, string value)
    {
        Array.Clear(dm, offset, chars * 2);
        byte[] bytes = Encoding.Unicode.GetBytes(value);
        int n = Math.Min(bytes.Length, (chars - 1) * 2);
        Buffer.BlockCopy(bytes, 0, dm, offset, n);
    }
}
