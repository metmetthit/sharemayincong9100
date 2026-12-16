using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Printing;

namespace PrinterTool.Core.Server;

public enum EffectiveMode { Queue, Passthrough }

/// <summary>Logic thuần của hàng đợi trung chuyển (D16): đặt tên, chọn chế độ, quyết định đồng bộ cổng.</summary>
public static class Passthrough
{
    public const string NamePrefix = "PrinterTool RAW - ";
    public const string GenericDriver = "Generic / Text Only";
    public const string Comment = "PrinterTool: hàng đợi trung chuyển, không in trực tiếp";
    public const int MaxNameLength = 220;

    /// <summary>"PrinterTool RAW - &lt;tên gốc&gt;", cắt để không vượt 220 ký tự và bỏ ký tự cấm (\ ,).</summary>
    public static string BuildName(string originalName)
    {
        var sb = new System.Text.StringBuilder(NamePrefix.Length + originalName.Length);
        sb.Append(NamePrefix);
        foreach (char c in originalName) sb.Append(c < 0x20 || c is '\\' or ',' ? '_' : c);
        string n = sb.ToString();
        return n.Length <= MaxNameLength ? n : n[..MaxNameLength].TrimEnd();
    }

    public static bool IsPassthroughName(string? name) =>
        name is not null && name.StartsWith(NamePrefix, StringComparison.OrdinalIgnoreCase);

    private static readonly System.Text.RegularExpressions.Regex PipelineConfig =
        new(@"pipelineconfig.*\.xml$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Đặc điểm driver (Win32_PrinterDriver) dùng để chọn chế độ auto.</summary>
    public sealed record DriverTraits(string MonitorName, IReadOnlyList<string> DependentFiles, int Version);

    /// <summary>Tên file (không kèm đường dẫn) khớp pipelineconfig*.xml / *-pipelineconfig.xml (driver XPSDrv).</summary>
    public static bool IsPipelineConfigFile(string path)
    {
        string name = path.Replace('/', '\\');
        int i = name.LastIndexOf('\\');
        if (i >= 0) name = name[(i + 1)..];
        return PipelineConfig.IsMatch(name.Trim());
    }

    /// <summary>
    /// Quy tắc chế độ (Opus): chế độ tay thắng. Auto: (1) có file pipelineconfig*.xml trong DependentFiles hoặc Version==4 → TRUNG CHUYỂN;
    /// (2) MonitorName khác rỗng → HÀNG ĐỢI GỐC; (3) còn lại hoặc không tra được (traits = null) → TRUNG CHUYỂN. Trả kèm lý do.
    /// </summary>
    public static (EffectiveMode Mode, string Reason) Decide(ShareMode mode, DriverTraits? t)
    {
        if (mode == ShareMode.Passthrough) return (EffectiveMode.Passthrough, "chọn tay: Trung chuyển");
        if (mode == ShareMode.Queue) return (EffectiveMode.Queue, "chọn tay: Hàng đợi gốc");
        if (t is null) return (EffectiveMode.Passthrough, "không tra được driver → mặc định trung chuyển");
        string? px = t.DependentFiles.FirstOrDefault(IsPipelineConfigFile);
        if (px is not null) return (EffectiveMode.Passthrough, $"driver XPSDrv (có {System.IO.Path.GetFileName(px)}) → trung chuyển");
        if (t.Version == 4) return (EffectiveMode.Passthrough, "driver v4 → trung chuyển");
        if (!string.IsNullOrWhiteSpace(t.MonitorName)) return (EffectiveMode.Queue, $"có language monitor '{t.MonitorName}' → hàng đợi gốc");
        return (EffectiveMode.Passthrough, "không có language monitor → trung chuyển");
    }

    /// <summary>Tương thích: chỉ có MonitorName (không có thông tin XPSDrv).</summary>
    public static EffectiveMode Resolve(ShareMode mode, string? monitorName) =>
        Decide(mode, monitorName is null ? null : new DriverTraits(monitorName, Array.Empty<string>(), 3)).Mode;

    /// <summary>Cổng của hàng đợi trung chuyển phải bằng cổng hàng đợi gốc (cắm USB sang khe khác → USBxxx đổi).</summary>
    public static bool NeedsPortSync(string? passthroughPort, string? originalPort) =>
        !string.IsNullOrWhiteSpace(originalPort) &&
        !string.Equals(PrinterQueueInfo.FirstPort(passthroughPort), PrinterQueueInfo.FirstPort(originalPort), StringComparison.OrdinalIgnoreCase);

    public static string DisplayName(ShareMode m) => m switch
    {
        ShareMode.Passthrough => "Trung chuyển",
        ShareMode.Queue => "Hàng đợi gốc",
        _ => "Tự động",
    };

    public static ShareMode ParseDisplay(string? s) => s switch
    {
        "Trung chuyển" => ShareMode.Passthrough,
        "Hàng đợi gốc" => ShareMode.Queue,
        _ => ShareMode.Auto,
    };
}

/// <summary>Tạo / đồng bộ / xoá hàng đợi trung chuyển (Generic / Text Only trên cùng cổng với máy in gốc).</summary>
public sealed class PassthroughManager
{
    private readonly Logger _log = Logger.Instance;

    /// <summary>"Tên,3,Windows x64" → "Tên". Pure.</summary>
    public static string DriverBaseName(string win32DriverName)
    {
        int c = win32DriverName.IndexOf(',');
        return (c > 0 ? win32DriverName[..c] : win32DriverName).Trim();
    }

    /// <summary>
    /// Đặc điểm mọi driver theo Win32_PrinterDriver (root\cimv2), khoá = tên trước dấu phẩy đầu, ưu tiên bản x64.
    /// Liệt kê hết và so khớp trong code (tránh escape WQL). Ném khi WMI lỗi.
    /// </summary>
    public static Dictionary<string, Passthrough.DriverTraits> QueryAllTraits()
    {
        var dict = new Dictionary<string, Passthrough.DriverTraits>(StringComparer.OrdinalIgnoreCase);
        var x64 = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var s = new System.Management.ManagementObjectSearcher("SELECT Name, MonitorName, DependentFiles, Version FROM Win32_PrinterDriver");
        using var res = s.Get();
        foreach (System.Management.ManagementBaseObject mo in res)
        {
            using (mo)
            {
                string full = mo["Name"] as string ?? "";
                string key = DriverBaseName(full);
                bool is64 = full.Contains("x64", StringComparison.OrdinalIgnoreCase);
                if (dict.ContainsKey(key) && (x64.Contains(key) || !is64)) continue;
                var files = (mo["DependentFiles"] as string[]) ?? Array.Empty<string>();
                int ver = mo["Version"] is null ? 0 : Convert.ToInt32(mo["Version"]);
                dict[key] = new Passthrough.DriverTraits(mo["MonitorName"] as string ?? "", files, ver);
                if (is64) x64.Add(key);
            }
        }
        return dict;
    }

    public static Passthrough.DriverTraits? QueryTraits(string driverName)
    {
        try { return QueryAllTraits().GetValueOrDefault(driverName); }
        catch (Exception ex) when (ex is System.Management.ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            Logger.Instance.Warn($"Không tra được thông tin driver '{driverName}' (dùng trung chuyển): {ex.Message}");
            return null;
        }
    }

    public async Task<EffectiveMode> ResolveAsync(ServerEntry entry, CancellationToken ct = default)
    {
        if (entry.Mode != ShareMode.Auto) return Passthrough.Decide(entry.Mode, null).Mode;
        var basics = PrinterQueueInfo.Read(entry.PrinterName);
        var traits = basics is null ? null : await Task.Run(() => QueryTraits(basics.DriverName), ct).ConfigureAwait(false);
        var (mode, reason) = Passthrough.Decide(ShareMode.Auto, traits);
        _log.Info($"'{entry.PrinterName}' (driver '{basics?.DriverName}'): auto → {mode}: {reason}.");
        return mode;
    }

    /// <summary>Tạo hàng đợi trung chuyển nếu chưa có, hoặc chỉnh cổng cho khớp. Kiểm tra exit code từng lệnh.</summary>
    public async Task<(bool Ok, string Message)> EnsureAsync(string originalName, CancellationToken ct = default)
    {
        var orig = PrinterQueueInfo.Read(originalName);
        if (orig is null || orig.PortName.Length == 0)
            return (false, $"Không đọc được cổng của máy in '{originalName}'.");
        string pname = Passthrough.BuildName(originalName);

        var cur = PrinterQueueInfo.Read(pname);
        if (cur is not null)
        {
            if (!Passthrough.NeedsPortSync(cur.PortName, orig.PortName)) return (true, $"Hàng đợi trung chuyển '{pname}' đã khớp cổng {orig.PortName}.");
            _log.Info($"Cổng của '{originalName}' đã đổi sang {orig.PortName} (trung chuyển đang {cur.PortName}) — cập nhật.");
            var set = await PrinterOps.SetPrinterPortAsync(pname, orig.PortName, ct).ConfigureAwait(false);
            return set.Success ? (true, $"Đã đổi cổng '{pname}' → {orig.PortName}.")
                               : (false, $"Không đổi được cổng '{pname}': {ProcessRunner.Truncate(set.Combined, 300)}");
        }

        if (!await PrinterOps.IsDriverInstalledAsync(Passthrough.GenericDriver, ct).ConfigureAwait(false))
        {
            var d = await PrinterOps.AddPrinterDriverAsync(Passthrough.GenericDriver, ct).ConfigureAwait(false);
            if (!d.Success) return (false, $"Không cài được driver '{Passthrough.GenericDriver}': {ProcessRunner.Truncate(d.Combined, 300)}");
        }
        var add = await PrinterOps.AddPrinterAsync(pname, Passthrough.GenericDriver, orig.PortName, ct, Passthrough.Comment).ConfigureAwait(false);
        if (!add.Success) return (false, $"Không tạo được hàng đợi trung chuyển '{pname}': {ProcessRunner.Truncate(add.Combined, 300)}");
        return (true, $"Đã tạo hàng đợi trung chuyển '{pname}' (cổng {orig.PortName}).");
    }

    /// <summary>Gọi trước MỖI job (đồng bộ, nhanh): hàng đợi biến mất hoặc cổng đổi thì sửa lại.</summary>
    public void EnsureForJob(string originalName)
    {
        string pname = Passthrough.BuildName(originalName);
        var orig = PrinterQueueInfo.Read(originalName);
        var cur = PrinterQueueInfo.Read(pname);
        if (cur is not null && orig is not null && !Passthrough.NeedsPortSync(cur.PortName, orig.PortName)) return;
        var r = EnsureAsync(originalName).GetAwaiter().GetResult();
        if (r.Ok) _log.Info(r.Message); else throw new IOException(r.Message);
    }

    public async Task RemoveAsync(string originalName, CancellationToken ct = default)
    {
        string pname = Passthrough.BuildName(originalName);
        if (!PrinterQueueInfo.Exists(pname)) return;
        var r = await PrinterOps.RemovePrinterAsync(pname, ct).ConfigureAwait(false);
        if (r.Success) _log.Info($"Đã xoá hàng đợi trung chuyển '{pname}'.");
    }

    public async Task RemoveAllAsync(IEnumerable<ServerEntry> entries, CancellationToken ct = default)
    {
        foreach (var e in entries.DistinctBy(e => e.PrinterName, StringComparer.OrdinalIgnoreCase))
            await RemoveAsync(e.PrinterName, ct).ConfigureAwait(false);
    }
}

/// <summary>Sink ghi vào hàng đợi trung chuyển; trước mỗi job kiểm tra / đồng bộ cổng.</summary>
public sealed class PassthroughPrintJobSink : IPrintJobSink
{
    private readonly PassthroughManager _mgr;
    private readonly string _original;
    private readonly WinspoolPrintJobSink _inner;

    public PassthroughPrintJobSink(PassthroughManager mgr, string originalName)
    {
        _mgr = mgr;
        _original = originalName;
        _inner = new WinspoolPrintJobSink(Passthrough.BuildName(originalName));
    }

    public IPrintJob StartJob(string documentName)
    {
        _mgr.EnsureForJob(_original);
        return _inner.StartJob(documentName);
    }
}
