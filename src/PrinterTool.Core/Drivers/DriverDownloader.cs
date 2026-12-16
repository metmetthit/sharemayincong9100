using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Drivers;

/// <summary>Tải và giải nén gói driver từ danh mục online vào %ProgramData%\PrinterTool\cache\&lt;id&gt;\.</summary>
public sealed class DriverDownloader
{
    private readonly HttpClient _http;

    public DriverDownloader(HttpClient? http = null)
    {
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Trả thư mục đã giải nén; null nếu không giải nén được (đã log lý do).</summary>
    public async Task<string?> DownloadAndExtractAsync(CatalogEntry entry, CancellationToken ct = default)
    {
        if (!entry.HasUrl)
        {
            Logger.Instance.Warn($"Mục '{entry.Id}' trong drivers.json chưa có url — bỏ qua.");
            return null;
        }
        if (!Uri.TryCreate(entry.Url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            Logger.Instance.Error($"Mục '{entry.Id}': url phải là https hợp lệ ('{entry.Url}').");
            return null;
        }

        string dir = Path.Combine(AppPaths.CacheDirectory, SafeName(entry.Id));
        Directory.CreateDirectory(dir);
        string ext = "." + entry.FileType;
        string file = Path.Combine(dir, "package" + ext);

        bool haveValid = File.Exists(file) && entry.Sha256.Length > 0 && await HashMatchesAsync(file, entry.Sha256, ct).ConfigureAwait(false);
        if (haveValid)
        {
            Logger.Instance.Info($"Dùng lại gói đã tải trong cache: {file}");
        }
        else
        {
            if (!await DownloadAsync(uri, file, ct).ConfigureAwait(false)) return null;
            if (entry.Sha256.Length > 0)
            {
                if (!await HashMatchesAsync(file, entry.Sha256, ct).ConfigureAwait(false))
                {
                    Logger.Instance.Error($"SHA-256 của gói '{entry.Id}' KHÔNG khớp danh mục — xoá file, không cài.");
                    TryDelete(file);
                    return null;
                }
                Logger.Instance.Info("SHA-256 khớp.");
            }
            else
            {
                Logger.Instance.Warn($"Mục '{entry.Id}' không có sha256 — không kiểm tra được toàn vẹn gói tải về.");
            }
        }

        string dest = Path.Combine(dir, "extracted");
        if (Directory.Exists(dest)) Directory.Delete(dest, recursive: true);
        Directory.CreateDirectory(dest);

        bool ok = entry.FileType switch
        {
            "zip" => ExtractZip(file, dest),
            "cab" => await ExtractCabAsync(file, dest, ct).ConfigureAwait(false),
            "exe" => await ExtractExeAsync(entry, file, dest, ct).ConfigureAwait(false),
            _ => false,
        };
        return ok ? dest : null;
    }

    private async Task<bool> DownloadAsync(Uri uri, string file, CancellationToken ct)
    {
        string part = file + ".part";
        try
        {
            Logger.Instance.Info($"Đang tải: {uri}");
            using var resp = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Logger.Instance.Error($"Tải thất bại: HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
                return false;
            }
            long? total = resp.Content.Headers.ContentLength;
            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = File.Create(part))
            {
                var buf = new byte[81920];
                long done = 0;
                int lastPct = -10;
                int n;
                while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    done += n;
                    if (total is > 0)
                    {
                        int pct = (int)(done * 100 / total.Value);
                        if (pct >= lastPct + 10) { lastPct = pct; Logger.Instance.Info($"  Đã tải {pct}% ({done / 1024 / 1024} MB)"); }
                    }
                }
            }
            File.Move(part, file, overwrite: true);
            Logger.Instance.Info($"Đã tải xong: {new FileInfo(file).Length / 1024} KB");
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Logger.Instance.Error("Tải driver lỗi (kiểm tra kết nối mạng / link)", ex);
            TryDelete(part);
            return false;
        }
    }

    public static async Task<bool> HashMatchesAsync(string file, string expectedHex, CancellationToken ct)
    {
        await using var fs = File.OpenRead(file);
        byte[] hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), expectedHex.Replace(" ", "").Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Giải nén zip kèm chống zip-slip.</summary>
    public static bool ExtractZip(string zipFile, string dest)
    {
        try
        {
            string root = Path.GetFullPath(dest).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            using var zip = ZipFile.OpenRead(zipFile);
            foreach (var entry in zip.Entries)
            {
                string target = Path.GetFullPath(Path.Combine(dest, entry.FullName));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    Logger.Instance.Error($"Zip chứa đường dẫn nguy hiểm '{entry.FullName}' — dừng giải nén.");
                    return false;
                }
                if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(target); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
            }
            Logger.Instance.Info($"Đã giải nén zip vào {dest}");
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Logger.Instance.Error("Giải nén zip lỗi", ex);
            return false;
        }
    }

    private static async Task<bool> ExtractCabAsync(string cab, string dest, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync("expand.exe", new[] { "-F:*", cab, dest }, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
        return r.Success;
    }

    private static async Task<bool> ExtractExeAsync(CatalogEntry entry, string exe, string dest, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(entry.ExtractArgs))
        {
            Logger.Instance.Warn($"Mục '{entry.Id}' là .exe nhưng không có extractArgs — bỏ qua.");
            return false;
        }
        if (entry.Sha256.Length == 0)
        {
            Logger.Instance.Error($"Mục '{entry.Id}': từ chối chạy file .exe tải về vì danh mục không có sha256.");
            return false;
        }
        var args = SplitArgs(entry.ExtractArgs.Replace("{dest}", dest, StringComparison.OrdinalIgnoreCase)
                                              .Replace("{file}", exe, StringComparison.OrdinalIgnoreCase));
        var r = await ProcessRunner.RunAsync(exe, args, TimeSpan.FromMinutes(10), ct).ConfigureAwait(false);
        if (!r.Success) return false;
        if (!Directory.EnumerateFileSystemEntries(dest).Any())
        {
            Logger.Instance.Error("Chạy .exe xong nhưng thư mục giải nén trống — kiểm tra extractArgs.");
            return false;
        }
        return true;
    }

    /// <summary>Tách chuỗi tham số theo khoảng trắng, giữ nguyên nội dung trong dấu nháy kép.</summary>
    public static List<string> SplitArgs(string s)
    {
        var args = new List<string>();
        var sb = new StringBuilder();
        bool inQuote = false, has = false;
        foreach (char c in s)
        {
            if (c == '"') { inQuote = !inQuote; has = true; }
            else if (char.IsWhiteSpace(c) && !inQuote)
            {
                if (has) { args.Add(sb.ToString()); sb.Clear(); has = false; }
            }
            else { sb.Append(c); has = true; }
        }
        if (has) args.Add(sb.ToString());
        return args;
    }

    public static string SafeName(string id)
    {
        var sb = new StringBuilder(id.Length);
        foreach (char c in id) sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        string s = sb.ToString().Trim('.');
        return s.Length == 0 ? "pkg" : s;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) { Logger.Instance.Warn($"Không xoá được '{path}': {ex.Message}"); }
    }
}
