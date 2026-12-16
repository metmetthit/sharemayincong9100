using System.Net.Sockets;
using System.Text.Json;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Server;

namespace PrinterTool.Core.Client;

public sealed record RemotePrinter(string PrinterName, string DriverName, int Port, bool IsReceipt);

/// <summary>Máy trạm nói chuyện với cổng thông tin 9180 của máy chủ.</summary>
public static class ServerClient
{
    public static readonly TimeSpan PrintersTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DriverHeaderTimeout = TimeSpan.FromSeconds(180);

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Parse JSON /printers; ném InvalidDataException khi sai.</summary>
    public static List<RemotePrinter> ParsePrinters(string json)
    {
        try
        {
            var list = JsonSerializer.Deserialize<List<RemotePrinter>>(json, JsonOpts) ?? new();
            foreach (var p in list)
                if (string.IsNullOrWhiteSpace(p.PrinterName) || p.Port is < 1 or > 65535)
                    throw new InvalidDataException("Danh sách máy in từ máy chủ có mục không hợp lệ.");
            return list;
        }
        catch (JsonException ex) { throw new InvalidDataException($"Phản hồi /printers không phải JSON hợp lệ: {ex.Message}", ex); }
    }

    public static string PrintersUrl(string host, int infoPort) => $"http://{host}:{infoPort}/printers";

    public static string DriverUrl(string host, int infoPort, string printerName, string arch) =>
        $"http://{host}:{infoPort}/driver/{Uri.EscapeDataString(printerName)}?arch={arch}";

    public static async Task<List<RemotePrinter>> GetPrintersAsync(string host, int infoPort, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(PrintersTimeout);
        try
        {
            using var resp = await http.GetAsync(PrintersUrl(host, infoPort), cts.Token).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidDataException($"Máy chủ trả HTTP {(int)resp.StatusCode}: {ProcessRunner.Truncate(body, 200)}");
            return ParsePrinters(body);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Máy chủ {host}:{infoPort} không phản hồi trong 30 giây.");
        }
    }

    /// <summary>Tải gói driver (zip) về <paramref name="destZip"/>. false nếu máy chủ không có (404) — đã log.</summary>
    public static async Task<bool> DownloadDriverAsync(string host, int infoPort, string printerName, string arch, string destZip, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destZip)!);
        string part = destZip + ".part";
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            // Máy chủ cần thời gian xuất + nén driver trước khi trả header: cho tối đa 180 s.
            using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hdrCts.CancelAfter(DriverHeaderTimeout);
            using var resp = await http.GetAsync(DriverUrl(host, infoPort, printerName, arch), HttpCompletionOption.ResponseHeadersRead, hdrCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Logger.Instance.Warn($"Máy chủ không cấp driver (HTTP {(int)resp.StatusCode}).");
                return false;
            }
            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = File.Create(part))
                await src.CopyToAsync(dst, 81920, ct).ConfigureAwait(false);
            File.Move(part, destZip, overwrite: true);
            Logger.Instance.Info($"Đã tải gói driver từ máy chủ: {new FileInfo(destZip).Length / 1024} KB.");
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            Logger.Instance.Error("Tải driver từ máy chủ lỗi", ex);
            try { File.Delete(part); } catch (IOException) { }
            return false;
        }
    }

    public static async Task<bool> CanConnectAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (SocketException) { return false; }
    }
}
