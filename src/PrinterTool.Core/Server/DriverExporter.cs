using System.IO.Compression;
using System.Management;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Server;

/// <summary>Xuất gói driver của một máy in (pnputil /export-driver) thành file zip để máy trạm tải về.</summary>
public static class DriverExporter
{
    public sealed record InstalledDriver(string Name, string InfName, string SupportedPlatform);

    private static readonly Regex OemInf = new(@"^oem\d+\.inf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsOemInfName(string fileName) => OemInf.IsMatch(fileName);

    /// <summary>"x64" ↔ "Windows x64"; "x86" ↔ "Windows NT x86" / "Windows x86". Pure.</summary>
    public static bool PlatformMatches(string supportedPlatform, string arch) => arch switch
    {
        "x64" => supportedPlatform.Contains("x64", StringComparison.OrdinalIgnoreCase),
        "x86" => supportedPlatform.Contains("x86", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>
    /// Driver cài trên máy tên <paramref name="driverName"/>. Nguồn chính: MSFT_PrinterDriver (root\StandardCimv2:
    /// Name, InfPath, PrinterEnvironment) — Win32_PrinterDriver.InfName thường RỖNG. Win32_PrinterDriver chỉ là dự phòng.
    /// </summary>
    public static IReadOnlyList<InstalledDriver> QueryDrivers(string driverName)
    {
        var list = new List<InstalledDriver>();
        try
        {
            using var searcher = new ManagementObjectSearcher(new ManagementScope(@"\\.\root\StandardCimv2"),
                new ObjectQuery("SELECT Name, InfPath, PrinterEnvironment FROM MSFT_PrinterDriver"));
            using var results = searcher.Get();
            foreach (ManagementBaseObject mo in results)
            {
                using (mo)
                {
                    string n = mo["Name"] as string ?? "";
                    if (!string.Equals(n, driverName, StringComparison.OrdinalIgnoreCase)) continue;
                    list.Add(new InstalledDriver(n, mo["InfPath"] as string ?? "", mo["PrinterEnvironment"] as string ?? ""));
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            Logger.Instance.Warn($"MSFT_PrinterDriver lỗi, dùng Win32_PrinterDriver: {ex.Message}");
        }
        if (list.Any(d => d.InfName.Length > 0)) return list;

        using var s2 = new ManagementObjectSearcher("SELECT Name, InfName, SupportedPlatform FROM Win32_PrinterDriver");
        using var r2 = s2.Get();
        foreach (ManagementBaseObject mo in r2)
        {
            using (mo)
            {
                string full = mo["Name"] as string ?? "";
                int comma = full.IndexOf(',');
                string n = comma > 0 ? full[..comma] : full;
                if (!string.Equals(n, driverName, StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(new InstalledDriver(full, mo["InfName"] as string ?? "", mo["SupportedPlatform"] as string ?? ""));
            }
        }
        return list;
    }

    /// <summary>Tìm oem#.inf trong %WINDIR%\INF có nội dung trùng file INF trong Driver Store (không phụ thuộc ngôn ngữ pnputil).</summary>
    public static string? FindOemName(string infPath, string? infDirectory = null)
    {
        string dir = infDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
        if (!File.Exists(infPath) || !Directory.Exists(dir)) return null;
        long len = new FileInfo(infPath).Length;
        byte[]? hash = null;
        foreach (string f in Directory.EnumerateFiles(dir, "oem*.inf"))
        {
            if (!IsOemInfName(Path.GetFileName(f))) continue;
            try
            {
                if (new FileInfo(f).Length != len) continue;
                hash ??= SHA256.HashData(File.ReadAllBytes(infPath));
                if (SHA256.HashData(File.ReadAllBytes(f)).AsSpan().SequenceEqual(hash)) return Path.GetFileName(f);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    /// <summary>Trả đường dẫn zip tạm (người gọi xoá sau khi gửi) hoặc null (đã log lý do).</summary>
    public static async Task<string?> ExportZipAsync(string driverName, string arch, CancellationToken ct)
    {
        var drivers = await Task.Run(() => QueryDrivers(driverName), ct).ConfigureAwait(false);
        var d = drivers.FirstOrDefault(x => PlatformMatches(x.SupportedPlatform, arch) && x.InfName.Length > 0);
        if (d is null)
        {
            Logger.Instance.Warn($"Xuất driver: không có driver '{driverName}' kiến trúc {arch} (có INF) trên máy chủ.");
            return null;
        }

        string inf = d.InfName;
        if (!Path.IsPathRooted(inf))
            inf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", inf);
        string? oem = IsOemInfName(Path.GetFileName(inf)) ? Path.GetFileName(inf) : await Task.Run(() => FindOemName(inf), ct).ConfigureAwait(false);

        string id = Guid.NewGuid().ToString("N");
        string work = Path.Combine(AppPaths.ExportDirectory, id);
        string pkg = Path.Combine(work, "pkg");
        Directory.CreateDirectory(pkg);
        try
        {
            bool exported = false;
            if (oem is not null)
            {
                var r = await ProcessRunner.RunAsync("pnputil.exe", new[] { "/export-driver", oem, pkg }, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
                exported = r.Success;
                if (!exported) Logger.Instance.Warn($"pnputil /export-driver {oem} lỗi (exit {r.ExitCode}) — thử copy thư mục Driver Store.");
            }
            else
            {
                Logger.Instance.Warn($"Không xác định được oem#.inf của '{inf}' — thử copy thư mục Driver Store.");
            }

            if (!exported)
            {
                string? srcDir = Path.GetDirectoryName(inf);
                if (srcDir is null || !srcDir.Contains("FileRepository", StringComparison.OrdinalIgnoreCase) || !Directory.Exists(srcDir))
                {
                    Logger.Instance.Error($"Không xuất được driver '{driverName}': INF '{inf}' không nằm trong Driver Store.");
                    return null;
                }
                await Task.Run(() => CopyDir(srcDir, pkg, ct), ct).ConfigureAwait(false);
            }

            if (!Directory.EnumerateFiles(pkg, "*.inf", SearchOption.AllDirectories).Any())
            {
                Logger.Instance.Error($"Gói driver xuất ra không có file .inf ('{driverName}').");
                return null;
            }

            string zip = Path.Combine(AppPaths.ExportDirectory, id + ".zip");
            await Task.Run(() => ZipFile.CreateFromDirectory(pkg, zip, CompressionLevel.Fastest, includeBaseDirectory: false), ct).ConfigureAwait(false);
            Logger.Instance.Info($"Đã tạo gói driver '{driverName}' ({arch}): {new FileInfo(zip).Length / 1024} KB.");
            return zip;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Instance.Warn($"Không xoá được thư mục tạm '{work}': {ex.Message}");
            }
        }
    }

    private static void CopyDir(string from, string to, CancellationToken ct)
    {
        foreach (string f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            string dest = Path.Combine(to, Path.GetRelativePath(from, f));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(f, dest, overwrite: true);
        }
    }

    /// <summary>Dọn các file/thư mục xuất còn sót (vd service bị kill giữa chừng).</summary>
    public static void CleanupStale(TimeSpan olderThan)
    {
        try
        {
            if (!Directory.Exists(AppPaths.ExportDirectory)) return;
            foreach (string p in Directory.EnumerateFileSystemEntries(AppPaths.ExportDirectory))
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(p) < olderThan) continue;
                try { if (Directory.Exists(p)) Directory.Delete(p, true); else File.Delete(p); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
