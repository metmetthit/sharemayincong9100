using PrinterTool.Core.Devices;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.NetPrinters;

namespace PrinterTool.Core.Drivers;

/// <summary>Một bản cập nhật driver trên Windows Update (dữ liệu thô đã rút ra từ IWindowsDriverUpdate).</summary>
public sealed record WuDriverInfo(string Title, string HardwareId, string DriverClass, string DriverModel, string Manufacturer, string VerDate)
{
    /// <summary>Đối tượng COM gốc (null trong test).</summary>
    public object? Raw { get; init; }
}

public sealed record WuFindResult(bool Ok, IReadOnlyList<WuDriverInfo> Updates, string Message);
public sealed record WuInstallResult(bool Success, bool RebootRequired, string Message);

/// <summary>Driver từ Windows Update qua WUA COM (Microsoft.Update.Session). Tìm = chỉ đọc; cài = tải + cài (cần admin).</summary>
public static class WindowsUpdateDriverSource
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    /// <summary>Lọc thuần: HardwareID khớp (không phân biệt hoa/thường) một ID của thiết bị, hoặc lớp Printer mà model khớp mờ tên thiết bị.</summary>
    public static List<WuDriverInfo> Filter(IEnumerable<WuDriverInfo> updates, IReadOnlyCollection<string> deviceIds, string deviceName)
    {
        var ids = new HashSet<string>(deviceIds.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()), StringComparer.OrdinalIgnoreCase);
        var result = new List<WuDriverInfo>();
        foreach (var u in updates)
        {
            bool idMatch = !string.IsNullOrWhiteSpace(u.HardwareId) && ids.Contains(u.HardwareId.Trim());
            bool modelMatch = u.DriverClass.Equals("Printer", StringComparison.OrdinalIgnoreCase) && u.DriverModel.Length > 0 &&
                              DriverRanking.Score(deviceName, u.DriverModel) >= 100;
            if (idMatch || modelMatch) result.Add(u);
        }
        return result;
    }

    public static string FriendlyError(Exception ex) => ex switch
    {
        System.Runtime.InteropServices.COMException c when (uint)c.HResult is 0x80240437 or 0x80240438 or 0x8024402C or 0x80072EE7 or 0x80072EFD or 0x80240024
            => $"Không kết nối được Windows Update (offline hoặc bị chặn): {c.Message.Trim()}",
        System.Runtime.InteropServices.COMException c when (uint)c.HResult is 0x80070422 or 0x80240001
            => "Dịch vụ Windows Update đang tắt. Bật dịch vụ 'Windows Update' rồi thử lại.",
        System.Runtime.InteropServices.COMException c when (uint)c.HResult is 0x80240020 or 0x80070005
            => "Cần chạy PrinterTool với quyền Administrator để dùng Windows Update.",
        System.Runtime.InteropServices.COMException c => $"Windows Update báo lỗi 0x{(uint)c.HResult:X8}: {c.Message.Trim()} (có thể do chính sách WSUS/Group Policy).",
        _ => "Lỗi khi dùng Windows Update: " + ex.Message,
    };

    private static Task<T> OnStaAsync<T>(Func<T> work, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() =>
        {
            try { tcs.TrySetResult(work()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }) { IsBackground = true, Name = "WUA" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return WaitAsync(tcs.Task, Timeout, ct);
    }

    private static async Task<T> WaitAsync<T>(Task<T> task, TimeSpan timeout, CancellationToken ct)
    {
        var delay = Task.Delay(timeout, ct);
        var done = await Task.WhenAny(task, delay).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (done != task) throw new TimeoutException($"Windows Update không trả lời sau {timeout.TotalMinutes:0} phút.");
        return await task.ConfigureAwait(false);
    }

    /// <summary>Tìm mọi driver chưa cài trên WU (chỉ đọc, không tải).</summary>
    public static async Task<WuFindResult> SearchAllAsync(CancellationToken ct = default)
    {
        try
        {
            var all = await OnStaAsync(() =>
            {
                var type = Type.GetTypeFromProgID("Microsoft.Update.Session") ?? throw new InvalidOperationException("Máy không có Windows Update Agent.");
                dynamic session = Activator.CreateInstance(type)!;
                dynamic searcher = session.CreateUpdateSearcher();
                searcher.ServerSelection = 2; // ssWindowsUpdate: bỏ qua WSUS/chính sách cục bộ
                dynamic result = searcher.Search("IsInstalled=0 and Type='Driver' and IsHidden=0");
                var list = new List<WuDriverInfo>();
                foreach (dynamic u in result.Updates)
                {
                    list.Add(new WuDriverInfo((string)u.Title, (string)(u.DriverHardwareID ?? ""), (string)(u.DriverClass ?? ""),
                        (string)(u.DriverModel ?? ""), (string)(u.DriverManufacturer ?? ""), Convert.ToString(u.DriverVerDate) ?? "") { Raw = (object)u });
                }
                return list;
            }, ct).ConfigureAwait(false);
            return new WuFindResult(true, all, $"Windows Update có {all.Count} driver chưa cài.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            string msg = FriendlyError(ex);
            Logger.Instance.Warn(msg);
            return new WuFindResult(false, Array.Empty<WuDriverInfo>(), msg);
        }
    }

    /// <summary>Tìm driver WU cho một thiết bị USB (chỉ đọc).</summary>
    public static async Task<WuFindResult> FindAsync(UsbPrinterDevice device, CancellationToken ct = default)
    {
        string? blocked = DetectBlockedReason();
        if (blocked is not null)
            return new WuFindResult(false, Array.Empty<WuDriverInfo>(), "Bỏ qua Windows Update: " + blocked + " — chuyển sang Microsoft Update Catalog.");
        var all = await SearchAllAsync(ct).ConfigureAwait(false);
        if (!all.Ok) return all;
        var ids = device.HardwareIds.Concat(device.CompatibleIds).ToList();
        var hit = Filter(all.Updates, ids, device.Name);
        return new WuFindResult(true, hit, hit.Count == 0 ? "Windows Update không có driver cho thiết bị này." : $"Windows Update có {hit.Count} driver phù hợp.");
    }

    /// <summary>Tải + cài một driver (cần admin). Chỉ chấp nhận EULA của bản cập nhật driver.</summary>
    public static async Task<WuInstallResult> InstallAsync(WuDriverInfo update, CancellationToken ct = default)
    {
        if (update.Raw is null) return new(false, false, "Thiếu đối tượng cập nhật.");
        try
        {
            return await OnStaAsync(() =>
            {
                dynamic u = update.Raw;
                if (!(bool)u.EulaAccepted) u.AcceptEula();
                dynamic coll = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.UpdateColl")!)!;
                coll.Add(u);
                dynamic session = Activator.CreateInstance(Type.GetTypeFromProgID("Microsoft.Update.Session")!)!;
                dynamic dl = session.CreateUpdateDownloader();
                dl.Updates = coll;
                dynamic dr = dl.Download();
                if ((int)dr.ResultCode != 2) return new WuInstallResult(false, false, $"Tải driver thất bại (mã {(int)dr.ResultCode}).");
                dynamic inst = session.CreateUpdateInstaller();
                inst.Updates = coll;
                dynamic ir = inst.Install();
                bool ok = (int)ir.ResultCode == 2;
                bool reboot = (bool)ir.RebootRequired;
                return new WuInstallResult(ok, reboot, ok ? $"Đã cài '{update.Title}' từ Windows Update." + (reboot ? " CẦN KHỞI ĐỘNG LẠI Windows." : "") : $"Cài driver thất bại (mã {(int)ir.ResultCode}).");
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return new WuInstallResult(false, false, FriendlyError(ex)); }
    }

    /// <summary>
    /// F13: nhiều máy khách "chặn update" bằng policy (WUServer=127.0.0.1, DoNotConnectToWindowsUpdateInternetLocations=1)
    /// hoặc tắt wuauserv. Khi đó tìm WU chỉ tốn thời gian tới timeout → bỏ qua ngay (KHÔNG sửa policy của khách).
    /// </summary>
    public static string? DetectBlockedReason()
    {
        try
        {
            using var wu = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate");
            using var au = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU");
            using var svc = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\wuauserv");
            return DecideBlocked(
                Convert.ToInt32(wu?.GetValue("DoNotConnectToWindowsUpdateInternetLocations") ?? 0),
                Convert.ToInt32(wu?.GetValue("DisableWindowsUpdateAccess") ?? 0),
                Convert.ToInt32(au?.GetValue("UseWUServer") ?? 0),
                wu?.GetValue("WUServer") as string,
                Convert.ToInt32(svc?.GetValue("Start") ?? 3));
        }
        catch { return null; }
    }

    /// <summary>Quyết định thuần (test được). wuauserv Start=4 = Disabled.</summary>
    public static string? DecideBlocked(int doNotConnect, int disableAccess, int useWuServer, string? wuServer, int serviceStart)
    {
        if (serviceStart == 4) return "dịch vụ Windows Update bị tắt";
        if (doNotConnect == 1) return "Windows Update bị chặn bằng chính sách (DoNotConnectToWindowsUpdateInternetLocations)";
        if (disableAccess == 1) return "Windows Update bị chặn bằng chính sách (DisableWindowsUpdateAccess)";
        if (useWuServer == 1 && wuServer is { Length: > 0 } &&
            (wuServer.Contains("127.0.0.1") || wuServer.Contains("localhost", StringComparison.OrdinalIgnoreCase) || wuServer.Contains("0.0.0.0")))
            return "Windows Update bị trỏ về " + wuServer;
        return null;
    }
}
