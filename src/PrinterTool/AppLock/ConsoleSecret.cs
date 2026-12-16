using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PrinterTool.AppLockUi;

/// <summary>Nhập mật khẩu ẩn (hiện '*') trên console, kể cả khi exe là WinExe (đọc trực tiếp CONIN$).</summary>
internal static class ConsoleSecret
{
    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetConsoleMode(IntPtr h, out uint mode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetConsoleMode(IntPtr h, uint mode);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool FlushConsoleInputBuffer(SafeFileHandle h);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ReadConsoleW(SafeFileHandle h, [Out] char[] buf, uint toRead, out uint read, IntPtr reserved);

    private const int StdInput = -10;
    private const uint FileTypeChar = 2;
    private const uint EchoInput = 0x4, LineInput = 0x2, ProcessedInput = 0x1;

    /// <summary>Có người ngồi gõ được không (stdin là console thật)? <paramref name="consoleWasAllocated"/> = chính ta vừa tự tạo cửa sổ console (không ai nhìn).</summary>
    public static bool IsInteractive(bool consoleWasAllocated)
    {
        IntPtr h = GetStdHandle(StdInput);
        if (h != IntPtr.Zero && h != new IntPtr(-1))
            return GetFileType(h) == FileTypeChar && GetConsoleMode(h, out _);
        if (consoleWasAllocated) return false;
        using var conin = OpenConIn();
        return conin is not null && GetConsoleMode(conin.DangerousGetHandle(), out _);
    }

    private static SafeFileHandle? OpenConIn()
    {
        var h = CreateFileW("CONIN$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); return null; }
        return h;
    }

    /// <summary>Đọc một dòng ẩn. Trả null nếu bị huỷ (Ctrl+C) hoặc không đọc được.</summary>
    public static string? ReadHidden(string prompt)
    {
        using var conin = OpenConIn();
        if (conin is null) return null;
        IntPtr raw = conin.DangerousGetHandle();
        if (!GetConsoleMode(raw, out uint oldMode)) return null;
        // Bỏ phím còn sót trong bộ đệm (vd. Enter của lệnh vừa gõ) — nếu không, lần đọc đầu nhận ngay dòng rỗng.
        FlushConsoleInputBuffer(conin);
        Console.Error.Write(prompt);
        var sb = new StringBuilder();
        var one = new char[1];
        try
        {
            SetConsoleMode(raw, oldMode & ~(EchoInput | LineInput | ProcessedInput));
            while (true)
            {
                if (!ReadConsoleW(conin, one, 1, out uint n, IntPtr.Zero) || n == 0) { Console.Error.WriteLine(); return null; }
                char c = one[0];
                if (c == '\r' || c == '\n') break;
                if (c == '\x03') { Console.Error.WriteLine(); return null; } // Ctrl+C
                if (c == '\b' || c == '\x7f')
                {
                    if (sb.Length > 0) { sb.Length--; Console.Error.Write("\b \b"); }
                    continue;
                }
                if (c < ' ') continue;
                sb.Append(c);
                if (!char.IsLowSurrogate(c)) Console.Error.Write('*');
            }
            Console.Error.WriteLine();
            return sb.ToString();
        }
        finally { SetConsoleMode(raw, oldMode); }
    }
}
