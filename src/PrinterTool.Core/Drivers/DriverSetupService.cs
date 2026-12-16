using PrinterTool.Core.Devices;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Printing;

namespace PrinterTool.Core.Drivers;

public enum DriverSource { None, AlreadyInstalled, DriverStore, OfflineLibrary, OnlineCatalog, WindowsUpdate, UpdateCatalog }

public sealed record DriverSetupResult(
    bool Success, DriverSource Source, string? QueueName, string? DriverName, bool RebootRequired, string Message);

/// <summary>Chuỗi tìm driver theo SPEC A2: có sẵn → scan-devices → thư viện offline → danh mục online.</summary>
public sealed class DriverSetupService
{
    public TimeSpan QueueWaitTimeout { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan ScanWait { get; set; } = TimeSpan.FromSeconds(10);
    public bool AllowOnline { get; set; } = true;
    public bool AllowWindowsUpdate { get; set; } = true;
    public bool AllowUpdateCatalog { get; set; } = true;
    public string MachineArch { get; set; } = InfParser.MachineArchitecture;

    private readonly Logger _log = Logger.Instance;

    public async Task<DriverSetupResult> SetupAsync(UsbPrinterDevice device, CancellationToken ct = default)
    {
        _log.Info($"=== Cài driver cho: {device.Name} [{device.PnpDeviceId}] ===");
        _log.Info($"Hardware ID: {string.Join(" | ", device.HardwareIds)}");

        var current = await UsbPrinterWatcher.RefreshAsync(device.PnpDeviceId, ct).ConfigureAwait(false) ?? device;
        var before = await PrinterOps.ListPrintersAsync(ct).ConfigureAwait(false);

        // 1. Đã có
        var queue = DeviceQueueMatcher.FindQueue(current, before);
        if (current.ConfigManagerErrorCode == 0 && queue is not null)
        {
            _log.Info($"Đã có driver và hàng đợi '{queue.Name}' — bỏ qua bước cài.");
            return new DriverSetupResult(true, DriverSource.AlreadyInstalled, queue.Name, queue.DriverName, false,
                $"Máy in đã có driver ('{queue.DriverName}') và hàng đợi '{queue.Name}'.");
        }

        // 2. Driver Store (pnputil /scan-devices)
        _log.Info("Bước 2: pnputil /scan-devices (tìm trong Driver Store / Windows Update có sẵn)...");
        await DriverInstaller.ScanDevicesAsync(ct).ConfigureAwait(false);
        var (scanDev, scanQueue) = await PollAsync(current, ScanWait, requireQueue: true, ct).ConfigureAwait(false);
        if (scanDev is { ConfigManagerErrorCode: 0 } && scanQueue is not null)
        {
            return new DriverSetupResult(true, DriverSource.DriverStore, scanQueue.Name, scanQueue.DriverName, false,
                $"Windows đã tự cài driver '{scanQueue.DriverName}' (hàng đợi '{scanQueue.Name}').");
        }
        current = scanDev ?? current;

        // 3. Thư viện offline
        _log.Info($"Bước 3: tìm trong thư viện offline '{AppPaths.DriversDirectory}'...");
        var offline = await TryInstallFromDirectoryAsync(current, AppPaths.DriversDirectory, before, ct).ConfigureAwait(false);
        if (offline is not null)
            return offline with { Source = DriverSource.OfflineLibrary };

        // 4. Windows Update
        if (AllowWindowsUpdate)
        {
            _log.Info("Bước 4: tìm driver trên Windows Update (có thể mất vài phút)...");
            var wu = await TryInstallFromWindowsUpdateAsync(current, before, ct).ConfigureAwait(false);
            if (wu is not null) { _log.Info("Nguồn driver: Windows Update."); return wu; }
        }

        // 5. Microsoft Update Catalog (độc lập với dịch vụ/chính sách Windows Update cục bộ)
        if (AllowUpdateCatalog)
        {
            _log.Info("Bước 5: tìm trên Microsoft Update Catalog...");
            var cat = await TryInstallFromUpdateCatalogAsync(current, before, ct).ConfigureAwait(false);
            if (cat is not null) { _log.Info("Nguồn driver: Microsoft Update Catalog."); return cat with { Source = DriverSource.UpdateCatalog }; }
        }

        // 6. Danh mục online
        if (AllowOnline)
        {
            _log.Info("Bước 6: tìm trong danh mục online drivers.json...");
            var online = await TryInstallFromCatalogAsync(current, before, ct).ConfigureAwait(false);
            if (online is not null)
                return online with { Source = DriverSource.OnlineCatalog };
        }

        string msg = "Không tìm được driver phù hợp. Hãy bỏ driver của hãng (thư mục chứa file .inf) vào thư mục 'Drivers' cạnh PrinterTool.exe " +
                     "hoặc thêm link tải vào drivers.json, rồi bấm 'Cài driver' lại.";
        _log.Error(msg);
        return new DriverSetupResult(false, DriverSource.None, null, null, false, msg);
    }

    // ------------------------------------------------------------ offline

    private async Task<DriverSetupResult?> TryInstallFromDirectoryAsync(UsbPrinterDevice device, string directory,
        IReadOnlyList<PrinterInfo> before, CancellationToken ct)
    {
        var models = await DriverLibrary.ScanAsync(directory, ct).ConfigureAwait(false);
        var matches = DriverLibrary.Match(models, device, MachineArch);
        if (matches.Count == 0)
        {
            _log.Info("Không có INF nào khớp thiết bị này.");
            return null;
        }

        foreach (var match in matches.DistinctBy(m => (m.Model.InfPath, m.Model.ModelName)).Take(5))
        {
            ct.ThrowIfCancellationRequested();
            _log.Info($"Thử INF: {match.Model.InfPath} — model '{match.Model.ModelName}' (khớp {match.Kind}: {match.MatchedOn}, {match.Model.Architecture})");
            var inst = await DriverInstaller.InstallInfAsync(match.Model.InfPath, ct).ConfigureAwait(false);
            if (!inst.Success)
            {
                _log.Warn(inst.Message);
                continue;
            }
            _log.Info(inst.Message);
            var res = await FinishAfterInstallAsync(device, match.Model.ModelName, inst, before, ct).ConfigureAwait(false);
            if (res.Success) return res;
            _log.Warn(res.Message);
        }
        return null;
    }

    // ------------------------------------------------------------ Windows Update

    private async Task<DriverSetupResult?> TryInstallFromWindowsUpdateAsync(UsbPrinterDevice device, IReadOnlyList<PrinterInfo> before, CancellationToken ct)
    {
        var found = await WindowsUpdateDriverSource.FindAsync(device, ct).ConfigureAwait(false);
        _log.Info("Windows Update: " + found.Message);
        foreach (var upd in found.Updates.Take(3))
        {
            ct.ThrowIfCancellationRequested();
            _log.Info($"Cài từ Windows Update: '{upd.Title}' (HardwareID {upd.HardwareId})...");
            var inst = await WindowsUpdateDriverSource.InstallAsync(upd, ct).ConfigureAwait(false);
            _log.Info(inst.Message);
            if (!inst.Success) continue;
            await DriverInstaller.ScanDevicesAsync(ct).ConfigureAwait(false);
            var (dev, queue) = await PollAsync(device, QueueWaitTimeout, requireQueue: true, ct, upd.DriverModel, before).ConfigureAwait(false);
            if (queue is null && upd.DriverModel.Length > 0)
                queue = await CreateQueueManuallyAsync(dev ?? device, upd.DriverModel, ct).ConfigureAwait(false);
            if (queue is not null)
                return new DriverSetupResult(true, DriverSource.WindowsUpdate, queue.Name, queue.DriverName, inst.RebootRequired,
                    $"Đã cài driver từ Windows Update, hàng đợi '{queue.Name}' đã sẵn sàng." + (inst.RebootRequired ? " CẦN KHỞI ĐỘNG LẠI Windows." : ""));
            _log.Warn("Đã cài driver từ Windows Update nhưng chưa có hàng đợi máy in.");
        }
        return null;
    }

    // ------------------------------------------------------------ Update Catalog

    private async Task<DriverSetupResult?> TryInstallFromUpdateCatalogAsync(UsbPrinterDevice device, IReadOnlyList<PrinterInfo> before, CancellationToken ct)
    {
        List<CatalogUpdate> hits;
        try { hits = await UpdateCatalogDriverSource.FindAsync(device, MachineArch, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _log.Warn("Update Catalog không truy cập được: " + ex.Message);
            return null;
        }
        if (hits.Count == 0) { _log.Info("Update Catalog: không có driver phù hợp."); return null; }
        foreach (var upd in hits.Take(5))
        {
            ct.ThrowIfCancellationRequested();
            _log.Info($"Update Catalog: thử '{upd.Title}' ({upd.Version}, {upd.Size}, {upd.LastUpdated:yyyy-MM-dd})...");
            string? dir;
            try { dir = await UpdateCatalogDriverSource.DownloadAndExpandAsync(upd, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
            {
                _log.Warn("Tải thất bại: " + ex.Message);
                continue;
            }
            if (dir is null) continue;
            var res = await TryInstallFromDirectoryAsync(device, dir, before, ct).ConfigureAwait(false);
            if (res is not null) return res;
        }
        return null;
    }

    // ------------------------------------------------------------ online

    private async Task<DriverSetupResult?> TryInstallFromCatalogAsync(UsbPrinterDevice device,
        IReadOnlyList<PrinterInfo> before, CancellationToken ct)
    {
        DriverCatalog catalog;
        try
        {
            if (!File.Exists(AppPaths.CatalogPath))
            {
                _log.Info($"Không có {AppPaths.CatalogPath} — bỏ qua bước online.");
                return null;
            }
            catalog = DriverCatalog.Load(AppPaths.CatalogPath);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _log.Error("Không đọc được drivers.json", ex);
            return null;
        }

        var entries = catalog.FindForDevice(device, MachineArch);
        if (entries.Count == 0)
        {
            _log.Info("drivers.json không có mục nào khớp thiết bị này.");
            return null;
        }

        var downloader = new DriverDownloader();
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            _log.Info($"Mục catalog khớp: '{entry.Id}'");
            string? dir = await downloader.DownloadAndExtractAsync(entry, ct).ConfigureAwait(false);
            if (dir is null) continue;
            var res = await TryInstallFromDirectoryAsync(device, dir, before, ct).ConfigureAwait(false);
            if (res is not null) return res;
        }
        return null;
    }

    // ------------------------------------------------------------ sau khi cài

    private async Task<DriverSetupResult> FinishAfterInstallAsync(UsbPrinterDevice device, string modelName,
        InstallResult inst, IReadOnlyList<PrinterInfo> before, CancellationToken ct)
    {
        var (dev, queue) = await PollAsync(device, QueueWaitTimeout, requireQueue: true, ct, modelName, before).ConfigureAwait(false);
        if (queue is not null)
        {
            return new DriverSetupResult(true, DriverSource.OfflineLibrary, queue.Name, queue.DriverName, inst.RebootRequired,
                $"Đã cài driver, hàng đợi '{queue.Name}' đã sẵn sàng." + (inst.RebootRequired ? " CẦN KHỞI ĐỘNG LẠI Windows." : ""));
        }

        // Không tự sinh hàng đợi → tự tạo.
        _log.Warn($"Sau {QueueWaitTimeout.TotalSeconds:0}s chưa có hàng đợi, tự tạo bằng Add-PrinterDriver/Add-Printer...");
        var created = await CreateQueueManuallyAsync(dev ?? device, modelName, ct).ConfigureAwait(false);
        if (created is null)
            return new DriverSetupResult(false, DriverSource.None, null, modelName, inst.RebootRequired,
                $"Đã nạp driver '{modelName}' nhưng không tạo được hàng đợi máy in (xem log)." +
                (inst.NoMatchingDevice ? " Windows chưa thấy thiết bị khớp — thử rút/cắm lại cáp USB." : ""));

        return new DriverSetupResult(true, DriverSource.OfflineLibrary, created.Name, modelName, inst.RebootRequired,
            $"Đã cài driver và tạo hàng đợi '{created.Name}'." + (inst.RebootRequired ? " CẦN KHỞI ĐỘNG LẠI Windows." : ""));
    }

    private async Task<PrinterInfo?> CreateQueueManuallyAsync(UsbPrinterDevice device, string driverName, CancellationToken ct)
    {
        var drv = await PrinterOps.AddPrinterDriverAsync(driverName, ct).ConfigureAwait(false);
        if (!drv.Success) return null;

        var printers = await PrinterOps.ListPrintersAsync(ct).ConfigureAwait(false);
        var used = printers.Select(p => p.PortName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        string? port = DeviceQueueMatcher.GetPortName(device);
        if (port is null || used.Contains(port)) port = await PrinterOps.FindFreeUsbPortAsync(ct).ConfigureAwait(false);
        if (port is null)
        {
            _log.Error("Không tìm thấy cổng USBnnn trống để gắn máy in.");
            return null;
        }

        string name = driverName;
        var names = printers.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = 2; names.Contains(name); i++) name = $"{driverName} ({i})";

        var add = await PrinterOps.AddPrinterAsync(name, driverName, port, ct).ConfigureAwait(false);
        if (!add.Success) return null;

        var after = await PrinterOps.ListPrintersAsync(ct).ConfigureAwait(false);
        return after.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Đợi tới khi thiết bị hết lỗi và có hàng đợi (hoặc hết giờ).</summary>
    private async Task<(UsbPrinterDevice? Device, PrinterInfo? Queue)> PollAsync(UsbPrinterDevice device, TimeSpan timeout,
        bool requireQueue, CancellationToken ct, string? modelName = null, IReadOnlyList<PrinterInfo>? before = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        UsbPrinterDevice? dev = device;
        PrinterInfo? queue = null;
        var beforeKeys = before?.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            dev = await UsbPrinterWatcher.RefreshAsync(device.PnpDeviceId, ct).ConfigureAwait(false) ?? dev;
            var printers = await PrinterOps.ListPrintersAsync(ct).ConfigureAwait(false);
            queue = DeviceQueueMatcher.FindQueue(dev, printers);

            // Hàng đợi mới xuất hiện với driver đúng tên model cũng được chấp nhận.
            if (queue is null && modelName is not null && beforeKeys is not null)
            {
                queue = printers.FirstOrDefault(p => p.IsUsbPort && !beforeKeys.Contains(p.Name) &&
                    string.Equals(p.DriverName, modelName, StringComparison.OrdinalIgnoreCase));
            }

            if (queue is not null && dev.ConfigManagerErrorCode == 0) break;
            if (!requireQueue && dev.ConfigManagerErrorCode == 0) break;
            if (DateTime.UtcNow >= deadline) break;
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        return (dev, queue);
    }
}
