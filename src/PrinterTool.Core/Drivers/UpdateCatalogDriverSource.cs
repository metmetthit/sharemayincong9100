using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using PrinterTool.Core.Devices;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.NetPrinters;

namespace PrinterTool.Core.Drivers;

/// <summary>Một dòng kết quả của Microsoft Update Catalog.</summary>
public sealed record CatalogUpdate(string UpdateId, string Title, string Products, string Classification, DateTime? LastUpdated, string Version, string Size);

/// <summary>
/// Microsoft Update Catalog (https://www.catalog.update.microsoft.com): nguồn driver độc lập với dịch vụ/chính sách Windows Update cục bộ.
/// Chỉ HTTPS, chỉ tải từ *.windowsupdate.com; chữ ký driver do Windows/pnputil kiểm tra (không bỏ qua).
/// </summary>
public static class UpdateCatalogDriverSource
{
    public const string BaseUrl = "https://www.catalog.update.microsoft.com";
    public static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);
    public const string UserAgent = "PrinterTool/1.1";

    // ------------------------------------------------------------ thuần (test được)

    /// <summary>Hardware ID trước (cụ thể nhất trước), compatible ID sau; bỏ ID quá chung chung; tối đa 6.</summary>
    public static List<string> SearchTerms(IEnumerable<string> hardwareIds, IEnumerable<string> compatibleIds)
    {
        bool Generic(string id) => id.StartsWith("USB\\Class_", StringComparison.OrdinalIgnoreCase) || id.StartsWith("USB\\COMPAT", StringComparison.OrdinalIgnoreCase)
                                   || id.Equals("USBPRINT\\Printer", StringComparison.OrdinalIgnoreCase) || id.Length < 6;
        return hardwareIds.Concat(compatibleIds).Select(i => i.Trim()).Where(i => i.Length > 0 && !Generic(i))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToList();
    }

    private static string Strip(string html) => WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " ")).Replace('\u00A0', ' ').Trim();

    /// <summary>Parse bảng kết quả Search.aspx (chịu được thay đổi nhỏ về thuộc tính/dấu nháy).</summary>
    public static List<CatalogUpdate> ParseSearchResults(string html)
    {
        var list = new List<CatalogUpdate>();
        var rowRx = new Regex(@"<tr[^>]*\bid\s*=\s*[""']([0-9a-fA-F\-]{36})_R\d+[""'][^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match row in rowRx.Matches(html))
        {
            string id = row.Groups[1].Value;
            var cells = Regex.Matches(row.Groups[2].Value, @"<td[^>]*>(.*?)</td>", RegexOptions.Singleline | RegexOptions.IgnoreCase)
                .Select(m => m.Groups[1].Value).ToList();
            if (cells.Count < 7) continue; // [0]=icon, [1]=tiêu đề, [2]=sản phẩm, [3]=phân loại, [4]=ngày, [5]=phiên bản, [6]=dung lượng
            string title = Strip(cells[1]);
            if (title.Length == 0) continue;
            var sizeSpan = Regex.Match(cells[6], @"<span[^>]*>(.*?)</span>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            DateTime? when = DateTime.TryParse(Strip(cells[4]), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d : null;
            list.Add(new CatalogUpdate(id, title, Regex.Replace(Strip(cells[2]), @"\s+", " "), Strip(cells[3]), when, Strip(cells[5]), sizeSpan.Success ? Strip(sizeSpan.Groups[1].Value) : Strip(cells[6])));
        }
        return list;
    }

    public static string BuildDownloadForm(string updateId) =>
        "updateIDs=" + Uri.EscapeDataString($"[{{\"size\":0,\"languages\":\"\",\"uidInfo\":\"{updateId}\",\"updateID\":\"{updateId}\"}}]");

    /// <summary>downloadInformation[0].files[0].url = '...' (mọi url trong phản hồi).</summary>
    public static List<string> ParseDownloadUrls(string js) =>
        Regex.Matches(js, @"downloadInformation\[\d+\]\.files\[\d+\]\.url\s*=\s*'([^']+)'").Select(m => m.Groups[1].Value).ToList();

    /// <summary>Chỉ https và host là windowsupdate.com hoặc *.windowsupdate.com.</summary>
    public static bool IsAllowedDownloadUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps || u.Port != 443) return false;
        string h = u.Host.ToLowerInvariant();
        return h == "windowsupdate.com" || h.EndsWith(".windowsupdate.com", StringComparison.Ordinal);
    }

    /// <summary>Chọn bản phù hợp nhất: lớp Driver, tên khớp thiết bị, đúng hệ điều hành/kiến trúc, mới nhất.</summary>
    public static List<CatalogUpdate> Rank(IEnumerable<CatalogUpdate> rows, string deviceName, string machineArch, int osMajorBuild)
    {
        bool x64 = machineArch is "amd64" or "x64";
        bool win11 = osMajorBuild >= 22000;
        int Score(CatalogUpdate u)
        {
            int s = 0;
            string t = (u.Title + " " + u.Products).ToLowerInvariant();
            if (!u.Classification.Contains("Driver", StringComparison.OrdinalIgnoreCase)) return int.MinValue; // chỉ nhận driver
            int titleScore = DriverRanking.Score(deviceName, u.Title);
            if (titleScore <= 0 && !u.Classification.Contains("Printer", StringComparison.OrdinalIgnoreCase)) return int.MinValue;
            s += 50;
            s += Math.Min(150, Math.Max(0, DriverRanking.Score(deviceName, u.Title)));
            if (x64) { if (t.Contains("x86") && !t.Contains("x64")) s -= 80; }
            else { if (t.Contains("x64") || t.Contains("amd64")) s -= 80; }
            if (t.Contains("windows 11")) s += win11 ? 20 : -40;
            else if (t.Contains("windows 10")) s += 15;
            else if (t.Contains("and later")) s += 10;
            else if (t.Contains("windows 8") || t.Contains("windows 7") || t.Contains("vista")) s -= 10;
            return s;
        }
        return rows.Select(u => (u, s: Score(u))).Where(x => x.s > 0 && x.s != int.MinValue)
            .OrderByDescending(x => x.s).ThenByDescending(x => x.u.LastUpdated ?? DateTime.MinValue).Select(x => x.u).ToList();
    }

    // ------------------------------------------------------------ mạng

    private static HttpClient NewClient(TimeSpan timeout, bool redirect = true)
    {
        var h = new HttpClient(new HttpClientHandler { AllowAutoRedirect = redirect }) { Timeout = timeout };
        h.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return h;
    }

    /// <summary>Tìm theo một chuỗi (hardware ID...). Chỉ đọc.</summary>
    public static async Task<List<CatalogUpdate>> SearchAsync(string term, CancellationToken ct = default)
    {
        using var http = NewClient(SearchTimeout);
        string html = await http.GetStringAsync($"{BaseUrl}/Search.aspx?q={Uri.EscapeDataString(term)}", ct).ConfigureAwait(false);
        return ParseSearchResults(html);
    }

    /// <summary>Lấy URL tải (đã lọc theo whitelist). Chỉ đọc: không tải file.</summary>
    public static async Task<List<string>> GetDownloadUrlsAsync(string updateId, CancellationToken ct = default)
    {
        using var http = NewClient(SearchTimeout);
        using var content = new StringContent(BuildDownloadForm(updateId), Encoding.UTF8, "application/x-www-form-urlencoded");
        using var resp = await http.PostAsync($"{BaseUrl}/DownloadDialog.aspx", content, ct).ConfigureAwait(false);
        string js = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var all = ParseDownloadUrls(js);
        foreach (string bad in all.Where(u => !IsAllowedDownloadUrl(u))) Logger.Instance.Warn("Bỏ URL không nằm trong whitelist: " + bad);
        return all.Where(IsAllowedDownloadUrl).ToList();
    }

    /// <summary>Tìm cho thiết bị: lần lượt từng ID, ghép kết quả, xếp hạng.</summary>
    public static async Task<List<CatalogUpdate>> FindAsync(UsbPrinterDevice device, string machineArch, CancellationToken ct = default)
    {
        var rows = new Dictionary<string, CatalogUpdate>(StringComparer.OrdinalIgnoreCase);
        foreach (string term in SearchTerms(device.HardwareIds, device.CompatibleIds))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var r = await SearchAsync(term, ct).ConfigureAwait(false);
                Logger.Instance.Info($"Update Catalog '{term}': {r.Count} kết quả.");
                foreach (var u in r) rows.TryAdd(u.UpdateId, u);
                if (rows.Count > 0 && Rank(rows.Values, device.Name, machineArch, Environment.OSVersion.Version.Build).Count > 0) break; // ID cụ thể đã có kết quả
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                Logger.Instance.Warn($"Update Catalog '{term}': {ex.Message}");
            }
        }
        return Rank(rows.Values, device.Name, machineArch, Environment.OSVersion.Version.Build);
    }

    /// <summary>Tải (HTTPS, whitelist, có kiểm tra khi chuyển hướng) và giải nén .cab vào thư mục riêng; trả thư mục chứa file đã giải nén.</summary>
    public static async Task<string?> DownloadAndExpandAsync(CatalogUpdate update, CancellationToken ct = default)
    {
        var urls = await GetDownloadUrlsAsync(update.UpdateId, ct).ConfigureAwait(false);
        if (urls.Count == 0) { Logger.Instance.Warn("Update Catalog: không có URL tải hợp lệ."); return null; }
        string dir = Path.Combine(AppPaths.DataDirectory, "catalog", update.UpdateId);
        Directory.CreateDirectory(dir);
        using var http = NewClient(DownloadTimeout, redirect: false);
        foreach (string url in urls.Take(3))
        {
            string file = Path.Combine(dir, SafeFileName(url));
            string cur = url;
            for (int hop = 0; hop < 3; hop++)
            {
                using var resp = await http.GetAsync(cur, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is { } loc)
                {
                    string next = new Uri(new Uri(cur), loc).ToString();
                    if (!IsAllowedDownloadUrl(next)) { Logger.Instance.Warn("Chuyển hướng tới host không cho phép: " + next); cur = ""; break; }
                    cur = next; continue;
                }
                resp.EnsureSuccessStatusCode();
                await using (var fs = File.Create(file)) await resp.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
                break;
            }
            if (cur.Length == 0 || !File.Exists(file)) continue;
            Logger.Instance.Info($"Đã tải {Path.GetFileName(file)} ({new FileInfo(file).Length / 1024} KB).");
            await ExpandAsync(file, Path.Combine(dir, "x"), 0, ct).ConfigureAwait(false);
        }
        string root = Path.Combine(dir, "x");
        return Directory.Exists(root) ? root : null;
    }

    private static string SafeFileName(string url)
    {
        string n = Path.GetFileName(new Uri(url).AbsolutePath);
        foreach (char c in Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
        return n.Length == 0 ? "download.cab" : n;
    }

    private static async Task ExpandAsync(string cab, string outDir, int depth, CancellationToken ct)
    {
        Directory.CreateDirectory(outDir);
        if (!cab.EndsWith(".cab", StringComparison.OrdinalIgnoreCase)) { File.Copy(cab, Path.Combine(outDir, Path.GetFileName(cab)), true); return; }
        var r = await ProcessRunner.RunAsync("expand.exe", new[] { cab, "-F:*", outDir }, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        if (!r.Success || depth >= 3) return;
        foreach (string inner in Directory.GetFiles(outDir, "*.cab", SearchOption.AllDirectories).Where(f => !f.Equals(cab, StringComparison.OrdinalIgnoreCase)))
        {
            string sub = Path.Combine(Path.GetDirectoryName(inner)!, Path.GetFileNameWithoutExtension(inner) + "_x");
            if (!Directory.Exists(sub)) await ExpandAsync(inner, sub, depth + 1, ct).ConfigureAwait(false);
        }
    }
}
