using System.Globalization;
using System.Management;
using System.Diagnostics;
using PrinterTool.Core.Devices;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.PcDrivers;

/// <summary>Một thiết bị PnP của máy tính (không riêng máy in).</summary>
public sealed record PcDevice(
    string PnpDeviceId,
    string Name,
    string PnpClass,
    uint ErrorCode,
    IReadOnlyList<string> HardwareIds,
    IReadOnlyList<string> CompatibleIds,
    string Manufacturer,
    bool Present,
    string? DriverProvider = null,
    string? DriverVersion = null,
    DateTime? DriverDate = null)
{
    public bool HasProblem => ErrorCode != 0;
    public string ErrorText => PnpErrorCodes.Format(ErrorCode);
    public string PrimaryHardwareId => HardwareIds.FirstOrDefault() ?? CompatibleIds.FirstOrDefault() ?? "";
    public string DisplayClass => string.IsNullOrWhiteSpace(PnpClass) ? "(không rõ)" : PnpClass;

    /// <summary>Chuyển sang kiểu cũ để dùng lại code so khớp INF/Update Catalog của máy in.</summary>
    public UsbPrinterDevice ToUsbDevice() => new(PnpDeviceId, Name, HardwareIds, CompatibleIds, ErrorCode, Present, PnpClass);
}

/// <summary>Dựng danh sách thiết bị từ các hàng WMI (hàng = từ điển tên cột → giá trị; test được bằng dữ liệu giả).</summary>
public static class PcDeviceBuilder
{
    public const string PnpQueryColumns = "PNPDeviceID, Name, PNPClass, ConfigManagerErrorCode, HardwareID, CompatibleID, Manufacturer, Present";

    private static object? Get(IReadOnlyDictionary<string, object?> row, string key) =>
        row.TryGetValue(key, out var v) ? v : null;

    private static IReadOnlyList<string> Strings(object? v) => v switch
    {
        null => Array.Empty<string>(),
        string s => s.Length == 0 ? Array.Empty<string>() : new[] { s },
        IEnumerable<object?> e => e.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToArray(),
        System.Collections.IEnumerable e => e.Cast<object?>().Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToArray(),
        _ => new[] { v.ToString() ?? "" },
    };

    public static PcDevice? FromRow(IReadOnlyDictionary<string, object?> row)
    {
        string? id = Get(row, "PNPDeviceID") as string;
        if (string.IsNullOrWhiteSpace(id)) return null;
        string name = Get(row, "Name") as string ?? "";
        uint code = 0;
        var c = Get(row, "ConfigManagerErrorCode");
        if (c is not null) { try { code = Convert.ToUInt32(c, CultureInfo.InvariantCulture); } catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException) { } }
        return new PcDevice(id, string.IsNullOrWhiteSpace(name) ? id : name.Trim(), (Get(row, "PNPClass") as string ?? "").Trim(), code,
            Strings(Get(row, "HardwareID")), Strings(Get(row, "CompatibleID")),
            (Get(row, "Manufacturer") as string ?? "").Trim(), Get(row, "Present") is not false);
    }

    /// <summary>Lọc: bỏ thiết bị không cắm (Present=false); chỉ lỗi nếu !all; sắp lỗi nặng lên đầu rồi theo tên.</summary>
    public static List<PcDevice> Build(IEnumerable<IReadOnlyDictionary<string, object?>> rows, bool all)
    {
        var list = new List<PcDevice>();
        foreach (var row in rows)
        {
            var d = FromRow(row);
            if (d is null || !d.Present) continue;
            if (!all && !d.HasProblem) continue;
            list.Add(d);
        }
        return list
            .OrderByDescending(d => d.HasProblem)
            .ThenBy(d => d.ErrorCode == 28 ? 0 : 1)
            .ThenBy(d => d.DisplayClass, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>WMI DriverDate dạng "20240315000000.000000-000".</summary>
    public static DateTime? ParseWmiDate(object? v)
    {
        if (v is DateTime dt) return dt;
        if (v is not string s || s.Length < 8) return null;
        return DateTime.TryParseExact(s[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year > 1980 ? d : null;
    }

    /// <summary>Gắn nhà cung cấp/phiên bản/ngày driver (từ Win32_PnPSignedDriver, khoá = DeviceID) vào danh sách.</summary>
    public static List<PcDevice> MergeDriverInfo(IEnumerable<PcDevice> devices, IEnumerable<IReadOnlyDictionary<string, object?>> signedRows)
    {
        var map = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in signedRows)
            if (Get(r, "DeviceID") is string id && id.Length > 0) map.TryAdd(id, r);
        return devices.Select(d =>
        {
            if (!map.TryGetValue(d.PnpDeviceId, out var r)) return d;
            string? prov = (Get(r, "DriverProviderName") as string)?.Trim();
            string? ver = (Get(r, "DriverVersion") as string)?.Trim();
            return d with
            {
                DriverProvider = string.IsNullOrEmpty(prov) ? null : prov,
                DriverVersion = string.IsNullOrEmpty(ver) ? null : ver,
                DriverDate = ParseWmiDate(Get(r, "DriverDate")),
            };
        }).ToList();
    }
}

/// <summary>Quét thiết bị PnP bằng WMI. Quét lỗi chỉ ~0,3–0,5 s; thông tin driver (Win32_PnPSignedDriver) chậm ~3,5 s nên tách riêng.</summary>
public static class PcDeviceScanner
{
    private static List<IReadOnlyDictionary<string, object?>> Query(string wql, string[] columns, CancellationToken ct)
    {
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        using var searcher = new ManagementObjectSearcher(wql);
        using var results = searcher.Get();
        foreach (ManagementBaseObject mo in results)
        {
            ct.ThrowIfCancellationRequested();
            using (mo)
            {
                var d = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (string c in columns) d[c] = mo[c];
                rows.Add(d);
            }
        }
        return rows;
    }

    /// <summary>Quét nhanh: chỉ thiết bị lỗi, hoặc tất cả (chưa có thông tin driver).</summary>
    public static Task<List<PcDevice>> ScanAsync(bool all, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            string where = all ? "" : " WHERE ConfigManagerErrorCode <> 0";
            var rows = Query($"SELECT {PcDeviceBuilder.PnpQueryColumns} FROM Win32_PnPEntity{where}",
                PcDeviceBuilder.PnpQueryColumns.Split(',', StringSplitOptions.TrimEntries), ct);
            var list = PcDeviceBuilder.Build(rows, all);
            Logger.Instance.Info($"Quét thiết bị ({(all ? "tất cả" : "chỉ thiết bị lỗi")}): {list.Count} thiết bị, {sw.ElapsedMilliseconds} ms.");
            return list;
        }, ct);

    /// <summary>Bổ sung nhà cung cấp/phiên bản/ngày driver (chậm ~3,5 s — chạy nền, hiện sau).</summary>
    public static Task<List<PcDevice>> AddDriverInfoAsync(IReadOnlyList<PcDevice> devices, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var rows = Query("SELECT DeviceID, DriverProviderName, DriverVersion, DriverDate FROM Win32_PnPSignedDriver",
                new[] { "DeviceID", "DriverProviderName", "DriverVersion", "DriverDate" }, ct);
            var merged = PcDeviceBuilder.MergeDriverInfo(devices, rows);
            Logger.Instance.Info($"Đọc thông tin driver: {rows.Count} mục, {sw.ElapsedMilliseconds} ms.");
            return merged;
        }, ct);
}
