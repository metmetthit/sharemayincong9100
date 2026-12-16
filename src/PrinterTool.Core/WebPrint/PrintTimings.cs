using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace PrinterTool.Core.WebPrint;

/// <summary>
/// Thời gian từng khâu của MỘT lệnh in (QR / AirPrint / bench-print). Cộng dồn an toàn đa luồng
/// (render có thể chạy nền, song song với vẽ). Đơn vị bên trong: tick của <see cref="Stopwatch"/>.
/// </summary>
public sealed class PrintTimings
{
    private long _open, _render, _renderWait, _draw, _gdi, _endDoc, _total, _setup;

    /// <summary>Số trang đã dựng/in (không tính số bản).</summary>
    public int Pages { get; set; }
    /// <summary>Kích thước lệnh in trong spooler (byte) lúc EndDoc; -1 = không đo được (đã in xong / hàng đợi ảo / không có quyền).</summary>
    public long SpoolBytes { get; set; } = -1;
    /// <summary>Máy in có in màu không (đường xám 8bpp được dùng khi false).</summary>
    public bool Gray { get; set; }
    /// <summary>Thời gian nhận tài liệu từ điện thoại (do bên nhận ghi vào).</summary>
    public TimeSpan Receive { get; set; }
    /// <summary>Thời gian lệnh nằm chờ trong hàng đợi trước khi bắt đầu in.</summary>
    public TimeSpan QueueWait { get; set; }

    public static long Now() => Stopwatch.GetTimestamp();
    public static TimeSpan ToSpan(long ticks) => TimeSpan.FromSeconds(ticks / (double)Stopwatch.Frequency);

    public void AddOpen(long ticks) => Interlocked.Add(ref _open, ticks);
    /// <summary>Tổng thời gian CPU dựng trang (có thể chạy nền, nên không bằng thời gian chờ của luồng in).</summary>
    public void AddRender(long ticks) => Interlocked.Add(ref _render, ticks);
    /// <summary>Thời gian luồng in phải ĐỨNG CHỜ trang dựng xong (phần dựng không được che bởi pipeline).</summary>
    public void AddRenderWait(long ticks) => Interlocked.Add(ref _renderWait, ticks);
    /// <summary>Thời gian StretchDIBits (đưa bitmap cho driver).</summary>
    public void AddDraw(long ticks) => Interlocked.Add(ref _draw, ticks);
    /// <summary>Thời gian StartDoc + ResetDC + StartPage + EndPage (driver, ghi EMF spool).</summary>
    public void AddGdi(long ticks) => Interlocked.Add(ref _gdi, ticks);
    /// <summary>Mở máy in, đọc DEVMODE, khả năng máy in, CreateDC, kế hoạch trang — mọi lời gọi driver trước khi in.</summary>
    public void AddSetup(long ticks) => Interlocked.Add(ref _setup, ticks);
    public void AddEndDoc(long ticks) => Interlocked.Add(ref _endDoc, ticks);
    public void SetTotal(long ticks) => Interlocked.Exchange(ref _total, ticks);

    public TimeSpan Open => ToSpan(Interlocked.Read(ref _open));
    public TimeSpan Render => ToSpan(Interlocked.Read(ref _render));
    public TimeSpan RenderWait => ToSpan(Interlocked.Read(ref _renderWait));
    public TimeSpan Draw => ToSpan(Interlocked.Read(ref _draw));
    public TimeSpan Setup => ToSpan(Interlocked.Read(ref _setup));
    public TimeSpan Gdi => ToSpan(Interlocked.Read(ref _gdi));
    public TimeSpan EndDoc => ToSpan(Interlocked.Read(ref _endDoc));
    /// <summary>Tổng thời gian xử lý trong bộ in (mở + dựng + vẽ + spool), KHÔNG gồm nhận file và chờ hàng đợi.</summary>
    public TimeSpan Total => ToSpan(Interlocked.Read(ref _total));

    /// <summary>Từ lúc bắt đầu nhận file tới khi xong việc ở bộ in (nhận + chờ hàng đợi + xử lý).</summary>
    public TimeSpan EndToEnd => Receive + QueueWait + Total;

    /// <summary>Số giây dạng "0,4" (dấu phẩy, 1 chữ số lẻ; dưới 0,1 s hiện 2 chữ số).</summary>
    public static string Sec(TimeSpan t)
    {
        double s = t.TotalSeconds;
        string f = s < 0.095 ? "0.00" : "0.0";
        return s.ToString(f, CultureInfo.InvariantCulture).Replace('.', ',');
    }

    /// <summary>Một dòng ngắn cho nhật ký, ví dụ: "nhận 0,4 s, mở 0,1 s, dựng 2 trang 0,9 s (chờ 0,5 s), vẽ 0,2 s, spool 0,3 s + EndDoc 0,1 s, tổng 1,7 s, spool 123 KB".</summary>
    public string Describe()
    {
        var sb = new StringBuilder();
        if (Receive > TimeSpan.Zero) sb.Append($"nhận {Sec(Receive)} s, ");
        if (QueueWait >= TimeSpan.FromMilliseconds(50)) sb.Append($"chờ hàng đợi {Sec(QueueWait)} s, ");
        sb.Append($"mở {Sec(Open)} s, dựng {Pages} trang {Sec(Render)} s (đứng chờ {Sec(RenderWait)} s)");
        sb.Append($", vẽ {Sec(Draw)} s, khởi tạo {Sec(Setup)} s, StartDoc/Page {Sec(Gdi)} s, EndDoc {Sec(EndDoc)} s, tổng {Sec(Total)} s");
        if (Receive > TimeSpan.Zero || QueueWait >= TimeSpan.FromMilliseconds(50)) sb.Append($", từ lúc nhận tới xong {Sec(EndToEnd)} s");
        if (SpoolBytes >= 0) sb.Append($", lệnh in {Kb(SpoolBytes)} KB");
        if (Gray) sb.Append(", xám 8bpp");
        return sb.ToString();
    }

    private static string Kb(long bytes) => ((bytes + 512) / 1024).ToString("N0", CultureInfo.InvariantCulture);
}
