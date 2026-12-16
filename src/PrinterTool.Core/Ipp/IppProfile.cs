using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Printing;
using PrinterTool.Core.Server;

namespace PrinterTool.Core.Ipp;

/// <summary>Khả năng thật của một hàng đợi Windows (đọc từ driver). Kích thước giấy theo 0,1 mm như DeviceCapabilities.</summary>
public sealed record PrinterCaps(
    string DriverName,
    bool Color,
    bool Duplex,
    IReadOnlyList<PaperSizeInfo> PaperSizes,
    short? DefaultPaperId,
    double HardMarginMm);

/// <summary>Một máy in IPP (1 hàng đợi đang phát). Bất biến; được dựng lại khi danh sách / khả năng thay đổi.</summary>
public sealed record IppPrinterProfile(
    ServerEntry Entry,
    string Slug,
    string DisplayName,
    string DriverName,
    string Location,
    Guid Uuid,
    bool Color,
    bool Duplex,
    IReadOnlyList<IppMediaSize> Media,
    IppMediaSize DefaultMedia,
    int MarginHundredthsMm)
{
    public string PrinterName => Entry.PrinterName;
    public string Path => "/ipp/print/" + Slug;
    public string UuidUrn => "urn:uuid:" + Uuid.ToString("D");
}

public static class IppProfileBuilder
{
    public const string NameSuffix = " (PrinterTool)";
    public const int MaxInstanceBytes = 63;
    public const int MaxMediaCount = 30;
    public const int DefaultMarginHundredthsMm = 423;
    public const int MinMarginHundredthsMm = 300;

    /// <summary>Tên hiển thị / tên instance DNS-SD: "&lt;tên máy in&gt; (PrinterTool)" ≤ 63 byte UTF-8; không còn dấu '.', '\' và ký tự điều khiển.</summary>
    public static string InstanceName(string printerName)
    {
        var sb = new System.Text.StringBuilder();
        foreach (char c in printerName)
        {
            if (char.IsControl(c) || c == '\\') continue;
            sb.Append(c == '.' ? '-' : c);
        }
        string clean = sb.ToString().Trim();
        int room = MaxInstanceBytes - System.Text.Encoding.UTF8.GetByteCount(NameSuffix);
        string head = IppText.Truncate(clean, room).TrimEnd();
        return head.Length == 0 ? "PrinterTool" : head + NameSuffix;
    }

    /// <summary>
    /// Dựng danh sách khổ giấy IPP từ danh sách của driver: bỏ cỡ vô lý, bỏ trùng tên, khổ mặc định đứng đầu,
    /// tên chuẩn trước tên tuỳ chọn, tối đa <see cref="MaxMediaCount"/>. Luôn có ít nhất 1 khổ (không có thì A4).
    /// </summary>
    public static (IReadOnlyList<IppMediaSize> Media, IppMediaSize Default) BuildMedia(IReadOnlyList<PaperSizeInfo> sizes, short? defaultId)
    {
        var all = new List<(IppMediaSize M, bool IsDefault)>();
        foreach (var s in sizes)
        {
            if (s.WidthMm < 30 || s.HeightMm < 30 || s.WidthMm > 1500 || s.HeightMm > 1500) continue;
            var m = IppMediaNames.FromMm(s.WidthMm, s.HeightMm, s.Name);
            all.Add((m, defaultId is not null && s.Id == defaultId));
        }
        var distinct = new List<(IppMediaSize M, bool IsDefault)>();
        foreach (var e in all)
        {
            int i = distinct.FindIndex(d => d.M.Name == e.M.Name);
            if (i < 0) distinct.Add(e);
            else if (e.IsDefault && !distinct[i].IsDefault) distinct[i] = (distinct[i].M, true);
        }
        if (distinct.Count == 0)
        {
            var a4 = new IppMediaSize("iso_a4_210x297mm", 21000, 29700);
            return (new[] { a4 }, a4);
        }
        // Mặc định: khổ trùng id mặc định của hàng đợi; không có thì A4 nếu có; không thì khổ đầu tiên.
        int di = distinct.FindIndex(d => d.IsDefault);
        if (di < 0) di = distinct.FindIndex(d => d.M.Name == "iso_a4_210x297mm");
        if (di < 0) di = 0;
        var def = distinct[di].M;
        var rest = distinct.Where((_, i) => i != di).Select(d => d.M).ToList();
        var standard = rest.Where(m => !m.Name.StartsWith("custom_", StringComparison.Ordinal));
        var custom = rest.Where(m => m.Name.StartsWith("custom_", StringComparison.Ordinal));
        var list = new List<IppMediaSize> { def };
        list.AddRange(standard);
        list.AddRange(custom);
        if (list.Count > MaxMediaCount) list = list.Take(MaxMediaCount).ToList();
        return (list, def);
    }

    /// <summary>Lề (1/100 mm) quảng bá: lề cứng của máy in nhưng không dưới 3 mm (không quảng bá in tràn viền).</summary>
    public static int MarginFor(double hardMarginMm)
    {
        if (hardMarginMm <= 0 || double.IsNaN(hardMarginMm)) return DefaultMarginHundredthsMm;
        int m = (int)Math.Ceiling(hardMarginMm * 100);
        return Math.Clamp(m, MinMarginHundredthsMm, 2500);
    }

    /// <summary>
    /// Dựng profile cho các mục server.json đang bật. <paramref name="readCaps"/> trả null nếu hàng đợi không đọc được
    /// (khi đó máy in bị bỏ qua — không quảng bá máy in mà Windows không có).
    /// </summary>
    public static IReadOnlyList<IppPrinterProfile> Build(IEnumerable<ServerEntry> entries, Func<string, PrinterCaps?> readCaps, string machineName)
    {
        var enabled = entries.Where(e => e.Enabled && !string.IsNullOrWhiteSpace(e.PrinterName))
            .GroupBy(e => e.PrinterName, StringComparer.Ordinal).Select(g => g.First()).ToList();
        var slugs = IppSlug.AssignUnique(enabled.Select(e => e.PrinterName));
        var result = new List<IppPrinterProfile>();
        foreach (var e in enabled.OrderBy(e => e.PrinterName, StringComparer.Ordinal))
        {
            PrinterCaps? caps;
            try { caps = readCaps(e.PrinterName); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Instance.Warn($"AirPrint: không đọc được khả năng của '{e.PrinterName}': {ex.Message}");
                caps = null;
            }
            if (caps is null)
            {
                Logger.Instance.Warn($"AirPrint: bỏ qua '{e.PrinterName}' (hàng đợi Windows không đọc được).");
                continue;
            }
            var (media, def) = BuildMedia(caps.PaperSizes, caps.DefaultPaperId);
            result.Add(new IppPrinterProfile(
                e, slugs[e.PrinterName], InstanceName(e.PrinterName),
                string.IsNullOrWhiteSpace(caps.DriverName) ? e.PrinterName : caps.DriverName,
                "Máy chủ " + machineName,
                IppSlug.StableUuid(machineName, e.PrinterName),
                caps.Color, caps.Duplex, media, def, MarginFor(caps.HardMarginMm)));
        }
        return result;
    }
}

/// <summary>Đọc khả năng thật từ Windows (winspool + PrinterSettings). Chạy được trên luồng nền / dưới SYSTEM.</summary>
public static class PrinterCapsReader
{
    // Khả năng máy in gần như không đổi nhưng đọc rất tốn (winspool + PrinterSettings: 1–2 s/máy với driver host-based) và vòng làm mới
    // quảng bá chạy mỗi 10 s — đọc lại liên tục cạnh tranh với lệnh in đang chạy trên cùng driver. Nhớ 60 s (lỗi/null không nhớ).
    private static readonly PrinterTool.Core.Infrastructure.TtlCache<string, PrinterCaps?> Cache = new(TimeSpan.FromSeconds(60));

    /// <summary>Như <see cref="Read"/> nhưng nhớ kết quả 60 giây (dùng cho vòng làm mới nền).</summary>
    public static PrinterCaps? ReadCached(string printerName) => Cache.GetOrAdd(printerName, Read, c => c is not null);

    public static PrinterCaps? Read(string printerName)
    {
        var info = PrinterQueueInfo.Read(printerName);
        if (info is null) return null;
        IReadOnlyList<PaperSizeInfo> sizes;
        try { sizes = WinspoolPaper.GetPaperSizes(printerName); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Logger.Instance.Warn($"AirPrint: không đọc được khổ giấy của '{printerName}': {ex.Message}");
            sizes = Array.Empty<PaperSizeInfo>();
        }
        short? def = null;
        try { def = WinspoolPaper.ReadEffectivePaperSize(printerName); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }

        bool color = false, duplex = false;
        double hard = 0;
        try
        {
            var ps = new System.Drawing.Printing.PrinterSettings { PrinterName = printerName };
            if (ps.IsValid)
            {
                color = ps.SupportsColor;
                duplex = ps.CanDuplex;
                var d = ps.DefaultPageSettings;
                hard = Math.Max(d.HardMarginX, d.HardMarginY) * 0.254; // 1/100 inch → mm
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or System.Drawing.Printing.InvalidPrinterException)
        {
            Logger.Instance.Warn($"AirPrint: PrinterSettings lỗi cho '{printerName}': {ex.Message}");
        }
        return new PrinterCaps(info.DriverName, color, duplex, sizes, def, hard);
    }
}
