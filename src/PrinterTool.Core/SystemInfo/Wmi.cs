using System.Management;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.SystemInfo;

/// <summary>Truy vấn WMI chỉ-đọc, phòng thủ: lỗi/timeout/thiếu quyền → trả null (UI hiển thị "Không đọc được").</summary>
internal static class Wmi
{
    public static List<Dictionary<string, object?>>? Query(string wql, string scope = @"root\cimv2", int timeoutSeconds = 10)
    {
        try
        {
            var options = new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(timeoutSeconds), ReturnImmediately = true, Rewindable = false, EnumerateDeep = false };
            using var searcher = new ManagementObjectSearcher(new ManagementScope(scope), new ObjectQuery(wql), options);
            var list = new List<Dictionary<string, object?>>();
            foreach (ManagementBaseObject mo in searcher.Get())
            {
                using (mo)
                {
                    var d = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (PropertyData p in mo.Properties) d[p.Name] = p.Value;
                    list.Add(d);
                }
            }
            return list;
        }
        catch (Exception ex)
        {
            Logger.Instance.Warn($"SystemInfo: WMI lỗi ({wql}): {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    public static Task<List<Dictionary<string, object?>>?> QueryAsync(string wql, string scope = @"root\cimv2") =>
        Task.Run(() => Query(wql, scope));

    public static string? Str(Dictionary<string, object?> d, string key) =>
        d.TryGetValue(key, out var v) && v is not null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)?.Trim() : null;

    public static long? Long(Dictionary<string, object?> d, string key)
    {
        if (!d.TryGetValue(key, out var v) || v is null) return null;
        try { return Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture); } catch { return null; }
    }

    public static int? Int(Dictionary<string, object?> d, string key) => Long(d, key) is long l ? (int)l : null;

    public static DateTime? Date(Dictionary<string, object?> d, string key)
    {
        if (!d.TryGetValue(key, out var v) || v is null) return null;
        try { return v is DateTime dt ? dt : ManagementDateTimeConverter.ToDateTime(v.ToString()); } catch { return null; }
    }

    public static int[]? IntArray(Dictionary<string, object?> d, string key)
    {
        if (!d.TryGetValue(key, out var v) || v is null) return null;
        try { return ((Array)v).Cast<object>().Select(x => Convert.ToInt32(x)).ToArray(); } catch { return null; }
    }
}
