using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Microsoft.Win32;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Cleanup;

/// <summary>Triển khai thật. Chỉ ĐỌC registry; không đổi chính sách Windows nào.</summary>
public sealed class SystemCleanupHost : ICleanupHost
{
    public string WindowsDir { get; } = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    public string ProgramData { get; } = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    public DateTime UtcNow => DateTime.UtcNow;

    public IReadOnlyList<string> GetUserProfileDirs()
    {
        var list = new List<string>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
            if (key is null) return list;
            foreach (string sid in key.GetSubKeyNames())
            {
                // Chỉ tài khoản người dùng thật (S-1-5-21-...); bỏ S-1-5-18/19/20 (SYSTEM, LocalService, NetworkService)...
                if (!sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase)) continue;
                using var sub = key.OpenSubKey(sid);
                string? path = sub?.GetValue("ProfileImagePath") as string;
                if (string.IsNullOrWhiteSpace(path)) continue;
                path = Environment.ExpandEnvironmentVariables(path);
                if (Directory.Exists(path)) list.Add(path);
            }
        }
        catch (Exception ex) { Logger.Instance.Warn($"Đọc ProfileList lỗi: {ex.Message}"); }
        return list;
    }

    public bool IsProcessRunning(string processName, string? pathHint = null)
    {
        Process[] ps = Process.GetProcessesByName(processName);
        try
        {
            if (pathHint is null) return ps.Length > 0;
            foreach (var p in ps)
            {
                try
                {
                    string? exe = p.MainModule?.FileName;
                    if (exe is null || exe.Contains(pathHint, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch (Exception) { return true; } // không đọc được đường dẫn → thận trọng: coi là đang chạy
            }
            return false;
        }
        finally { foreach (var p in ps) p.Dispose(); }
    }

    public CleanupServiceState GetServiceState(string serviceName)
    {
        try
        {
            using var sc = new ServiceController(serviceName);
            switch (sc.Status)
            {
                case ServiceControllerStatus.Stopped: return CleanupServiceState.Stopped;
                case ServiceControllerStatus.StopPending:
                    try { sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15)); } catch (System.ServiceProcess.TimeoutException) { }
                    return CleanupServiceState.Stopped;
                default: return CleanupServiceState.Running; // Running, StartPending, Paused...
            }
        }
        catch (InvalidOperationException) { return CleanupServiceState.NotInstalled; }
    }

    public void StopService(string serviceName, TimeSpan timeout)
    {
        using var sc = new ServiceController(serviceName);
        if (sc.Status == ServiceControllerStatus.Stopped) return;
        if (sc.Status != ServiceControllerStatus.StopPending) sc.Stop();
        sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout);
    }

    public void StartService(string serviceName, TimeSpan timeout)
    {
        using var sc = new ServiceController(serviceName);
        if (sc.Status == ServiceControllerStatus.Running) return;
        if (sc.Status == ServiceControllerStatus.StopPending) sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout);
        if (sc.Status != ServiceControllerStatus.StartPending) sc.Start();
        sc.WaitForStatus(ServiceControllerStatus.Running, timeout);
    }

    // ---- Thùng rác (CHỈ qua API Shell)
    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO { public uint cbSize; public long i64Size; public long i64NumItems; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    private const uint SHERB_NOCONFIRMATION = 1, SHERB_NOPROGRESSUI = 2, SHERB_NOSOUND = 4;

    public (long Items, long Bytes) QueryRecycleBin()
    {
        var info = new SHQUERYRBINFO { cbSize = (uint)Marshal.SizeOf<SHQUERYRBINFO>() };
        int hr = SHQueryRecycleBin(null, ref info);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        return (info.i64NumItems, info.i64Size);
    }

    public void EmptyRecycleBin()
    {
        int hr = SHEmptyRecycleBin(IntPtr.Zero, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    }

    public async Task<bool> TryDeleteDeliveryOptimizationCacheAsync(CancellationToken ct)
    {
        const string script = "if(-not (Get-Command Delete-DeliveryOptimizationCache -ErrorAction SilentlyContinue)){throw 'missing'}; Delete-DeliveryOptimizationCache -Force";
        var r = await PowerShellRunner.RunAsync(script, TimeSpan.FromSeconds(90), ct);
        if (!r.Success) Logger.Instance.Info($"Delete-DeliveryOptimizationCache không dùng được ({ProcessRunner.Truncate(r.Combined.Trim(), 120)}) — dọn trực tiếp thư mục Cache.");
        return r.Success;
    }

    public long? GetSystemDriveFreeBytes()
    {
        try { return new DriveInfo(Path.GetPathRoot(WindowsDir) ?? "C:\\").AvailableFreeSpace; }
        catch (Exception) { return null; }
    }
}
