using PrinterTool.Core.Devices;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Drivers;

public enum MatchKind { HardwareId = 0, CompatibleId = 1, ModelName = 2 }

public sealed record DriverMatch(InfModel Model, MatchKind Kind, string MatchedOn);

/// <summary>Thư viện driver offline: quét Drivers\**\*.inf và khớp với thiết bị.</summary>
public static class DriverLibrary
{
    public static Task<IReadOnlyList<InfModel>> ScanAsync(string root, CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<InfModel>>(() =>
        {
            var models = new List<InfModel>();
            if (!Directory.Exists(root))
            {
                Logger.Instance.Info($"Thư mục driver không tồn tại: {root}");
                return models;
            }
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
            int files = 0;
            foreach (string inf in Directory.EnumerateFiles(root, "*.inf", opts))
            {
                ct.ThrowIfCancellationRequested();
                files++;
                models.AddRange(InfParser.TryParseFile(inf));
            }
            Logger.Instance.Info($"Đã quét {files} file INF trong '{root}', tìm thấy {models.Count} model.");
            return models;
        }, ct);

    /// <summary>
    /// Khớp thiết bị với các model INF hợp kiến trúc. Thứ tự: HardwareID, rồi CompatibleID, rồi tên model.
    /// Mỗi INF chỉ trả kết quả tốt nhất; kết quả sắp theo độ ưu tiên.
    /// </summary>
    public static IReadOnlyList<DriverMatch> Match(IEnumerable<InfModel> models, UsbPrinterDevice device, string machineArch)
    {
        var matches = new List<DriverMatch>();
        string devName = DeviceQueueMatcher.Normalize(device.Name);

        foreach (var m in models)
        {
            if (!m.MatchesArchitecture(machineArch)) continue;

            string? hit = m.HardwareIds.FirstOrDefault(id => device.HardwareIds.Any(d => HardwareIdMatcher.ExactMatch(id, d)));
            if (hit is not null) { matches.Add(new DriverMatch(m, MatchKind.HardwareId, hit)); continue; }

            hit = m.HardwareIds.FirstOrDefault(id => device.CompatibleIds.Any(d => HardwareIdMatcher.ExactMatch(id, d)));
            if (hit is not null) { matches.Add(new DriverMatch(m, MatchKind.CompatibleId, hit)); continue; }

            string mn = DeviceQueueMatcher.Normalize(m.ModelName);
            if (mn.Length >= 5 && devName.Length >= 5 && (mn == devName || devName.Contains(mn, StringComparison.Ordinal)))
                matches.Add(new DriverMatch(m, MatchKind.ModelName, m.ModelName));
        }

        return matches
            .OrderBy(x => x.Kind)
            .ThenBy(x => x.Model.Architecture == InfParser.Any ? 1 : 0)
            .ToList();
    }

    /// <summary>Tìm model theo đúng tên (máy trạm 1-Click: driverName từ máy chủ).</summary>
    public static IReadOnlyList<DriverMatch> MatchByModelName(IEnumerable<InfModel> models, string modelName, string machineArch) =>
        models.Where(m => m.MatchesArchitecture(machineArch) &&
                          string.Equals(m.ModelName.Trim(), modelName.Trim(), StringComparison.OrdinalIgnoreCase))
              .Select(m => new DriverMatch(m, MatchKind.ModelName, m.ModelName))
              .ToList();
}
