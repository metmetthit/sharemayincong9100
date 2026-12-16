using System.Management;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Devices;

/// <summary>Theo dõi cắm máy in USB (WMI __InstanceCreationEvent trên Win32_PnPEntity) và quét thiết bị hiện có.</summary>
public sealed class UsbPrinterWatcher : IDisposable
{
    private const string WatchQuery =
        "SELECT * FROM __InstanceCreationEvent WITHIN 2 WHERE TargetInstance ISA 'Win32_PnPEntity'";

    private ManagementEventWatcher? _watcher;

    /// <summary>Phát khi có thiết bị máy in mới xuất hiện (thread-pool; UI tự marshal).</summary>
    public event Action<UsbPrinterDevice>? DeviceArrived;

    public bool IsRunning => _watcher is not null;

    public void Start()
    {
        if (_watcher is not null) return;
        var w = new ManagementEventWatcher(new WqlEventQuery(WatchQuery));
        w.EventArrived += OnEventArrived;
        w.Stopped += (_, e) => Logger.Instance.Info($"Watcher dừng: {e.Status}");
        w.Start();
        _watcher = w;
        Logger.Instance.Info("Đã bật theo dõi cắm máy in USB.");
    }

    public void Stop()
    {
        var w = _watcher;
        _watcher = null;
        if (w is null) return;
        try
        {
            w.EventArrived -= OnEventArrived;
            w.Stop();
        }
        catch (Exception ex)
        {
            Logger.Instance.Warn($"Dừng watcher lỗi: {ex.Message}");
        }
        finally
        {
            w.Dispose();
        }
        Logger.Instance.Info("Đã tắt theo dõi cắm máy in USB.");
    }

    private void OnEventArrived(object sender, EventArrivedEventArgs e)
    {
        try
        {
            if (e.NewEvent["TargetInstance"] is not ManagementBaseObject target) return;
            using (target)
            {
                var dev = FromManagementObject(target);
                if (dev is not null && IsPrinterDevice(dev))
                {
                    Logger.Instance.Info($"Phát hiện thiết bị: {dev.Name} [{dev.PnpDeviceId}] - {dev.StatusText}");
                    DeviceArrived?.Invoke(dev);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Instance.Error("Xử lý sự kiện cắm USB lỗi", ex);
        }
    }

    /// <summary>
    /// Lọc theo SPEC: PNPDeviceID bắt đầu USBPRINT\ hoặc PNPClass = Printer.
    /// Bỏ các hàng đợi ảo (SWD\, ROOT\, WSD...) vì không phải máy in USB cắm vào máy.
    /// </summary>
    public static bool IsPrinterDevice(UsbPrinterDevice d)
    {
        if (d.IsUsbPrint) return true;
        bool isPrinterClass = string.Equals(d.PnpClass, "Printer", StringComparison.OrdinalIgnoreCase);
        if (!isPrinterClass) return false;
        string id = d.PnpDeviceId;
        return !(id.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase)
                 || id.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase)
                 || id.StartsWith(@"PRINTENUM\", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Quét toàn bộ Win32_PnPEntity hiện có, trả các thiết bị máy in.</summary>
    public static Task<IReadOnlyList<UsbPrinterDevice>> ScanAsync(CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<UsbPrinterDevice>>(() =>
        {
            var list = new List<UsbPrinterDevice>();
            using var searcher = new ManagementObjectSearcher(
                "SELECT PNPDeviceID, Name, HardwareID, CompatibleID, ConfigManagerErrorCode, Present, PNPClass " +
                "FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'USBPRINT%' OR PNPClass = 'Printer'");
            using var results = searcher.Get();
            foreach (ManagementBaseObject mo in results)
            {
                ct.ThrowIfCancellationRequested();
                using (mo)
                {
                    var dev = FromManagementObject(mo);
                    if (dev is not null && IsPrinterDevice(dev)) list.Add(dev);
                }
            }
            return list;
        }, ct);

    /// <summary>Đọc lại một thiết bị theo PNPDeviceID (null nếu không còn).</summary>
    public static Task<UsbPrinterDevice?> RefreshAsync(string pnpDeviceId, CancellationToken ct = default) =>
        Task.Run<UsbPrinterDevice?>(() =>
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT PNPDeviceID, Name, HardwareID, CompatibleID, ConfigManagerErrorCode, Present, PNPClass " +
                $"FROM Win32_PnPEntity WHERE PNPDeviceID = '{Wql.Escape(pnpDeviceId)}'");
            using var results = searcher.Get();
            foreach (ManagementBaseObject mo in results)
            {
                using (mo) return FromManagementObject(mo);
            }
            return null;
        }, ct);

    private static UsbPrinterDevice? FromManagementObject(ManagementBaseObject mo)
    {
        string? id = mo["PNPDeviceID"] as string;
        if (string.IsNullOrEmpty(id)) return null;
        return new UsbPrinterDevice(
            PnpDeviceId: id,
            Name: mo["Name"] as string ?? id,
            HardwareIds: (mo["HardwareID"] as string[]) ?? Array.Empty<string>(),
            CompatibleIds: (mo["CompatibleID"] as string[]) ?? Array.Empty<string>(),
            ConfigManagerErrorCode: mo["ConfigManagerErrorCode"] is null ? 0u : Convert.ToUInt32(mo["ConfigManagerErrorCode"]),
            Present: mo["Present"] is not false,
            PnpClass: mo["PNPClass"] as string ?? "");
    }

    public void Dispose() => Stop();
}
