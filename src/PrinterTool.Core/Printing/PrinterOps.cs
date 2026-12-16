using System.Management;
using System.Text.Json;
using PrinterTool.Core.Infrastructure;

namespace PrinterTool.Core.Printing;

/// <summary>
/// Thao tác máy in dùng chung cho cả tab Cài Driver, RawPrintServer và máy trạm 1-Click:
/// liệt kê máy in, khổ giấy, set A4, in thử, thêm driver / máy in theo tên.
/// </summary>
public static class PrinterOps
{
    public static readonly TimeSpan PowerShellTimeout = TimeSpan.FromMinutes(3);

    // ---------------------------------------------------------------- liệt kê

    public static Task<IReadOnlyList<PrinterInfo>> ListPrintersAsync(CancellationToken ct = default, bool includeInternal = false) =>
        Task.Run<IReadOnlyList<PrinterInfo>>(() =>
        {
            var list = new List<PrinterInfo>();
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, DriverName, PortName, Default, WorkOffline, PrinterStatus, Local, Network FROM Win32_Printer");
            using var results = searcher.Get();
            foreach (ManagementBaseObject mo in results)
            {
                ct.ThrowIfCancellationRequested();
                using (mo)
                {
                    // Hàng đợi trung chuyển của PrinterTool không bao giờ được liệt kê cho người dùng / matcher.
                    if (!includeInternal && Server.Passthrough.IsPassthroughName(mo["Name"] as string)) continue;
                    list.Add(new PrinterInfo(
                        Name: mo["Name"] as string ?? "",
                        DriverName: mo["DriverName"] as string ?? "",
                        PortName: mo["PortName"] as string ?? "",
                        IsDefault: mo["Default"] is true,
                        WorkOffline: mo["WorkOffline"] is true,
                        PrinterStatus: mo["PrinterStatus"] is null ? 0 : Convert.ToUInt32(mo["PrinterStatus"]),
                        IsLocal: mo["Local"] is true,
                        IsNetwork: mo["Network"] is true));
                }
            }
            return list;
        }, ct);

    /// <summary>Tên driver đã cài (Win32_PrinterDriver.Name dạng "Tên,3,Windows x64").</summary>
    public static Task<IReadOnlyList<string>> ListInstalledDriverNamesAsync(CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<string>>(() =>
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_PrinterDriver");
            using var results = searcher.Get();
            foreach (ManagementBaseObject mo in results)
            {
                using (mo)
                {
                    string full = mo["Name"] as string ?? "";
                    int comma = full.IndexOf(',');
                    string n = comma > 0 ? full[..comma] : full;
                    if (n.Length > 0) names.Add(n);
                }
            }
            return names.ToList();
        }, ct);

    public static async Task<bool> IsDriverInstalledAsync(string driverName, CancellationToken ct = default)
    {
        var all = await ListInstalledDriverNamesAsync(ct).ConfigureAwait(false);
        return all.Contains(driverName, StringComparer.OrdinalIgnoreCase);
    }

    public static Task<IReadOnlyList<PaperSizeInfo>> GetPaperSizesAsync(string printerName, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            try { return WinspoolPaper.GetPaperSizes(printerName); }
            catch (Exception ex)
            {
                Logger.Instance.Warn($"Không đọc được danh sách khổ giấy của '{printerName}': {ex.Message}");
                return (IReadOnlyList<PaperSizeInfo>)Array.Empty<PaperSizeInfo>();
            }
        }, ct);

    // ---------------------------------------------------------------- khổ giấy A4

    /// <summary>
    /// Đặt A4 theo F1: (1) DEVMODE chung (Set-PrintConfiguration, dự phòng winspool level 2); (2) LUÔN đặt thêm DEVMODE riêng
    /// của user hiện tại (SetPrinter level 9); (3) xác minh bằng DEVMODE HIỆU LỰC (DocumentProperties) — thứ Word/Excel dùng.
    /// </summary>
    public static async Task<PaperSetResult> SetA4Async(string printerName, string? driverName, CancellationToken ct = default)
    {
        var sizes = await GetPaperSizesAsync(printerName, ct).ConfigureAwait(false);

        if (PaperPolicy.IsReceiptOrLabel(printerName, driverName, sizes))
        {
            string m = $"'{printerName}' là máy in bill/tem: giữ nguyên khổ giấy gốc.";
            Logger.Instance.Info(m);
            return new PaperSetResult(PaperSetOutcome.SkippedReceiptLabel, m);
        }

        var a4 = PaperLogic.ResolveA4(sizes);
        if (a4 is null)
        {
            string m = $"Driver của '{printerName}' không hỗ trợ khổ A4 (khả dụng: {string.Join(", ", sizes.Take(8).Select(s => s.Name))}).";
            Logger.Instance.Warn(m);
            return new PaperSetResult(PaperSetOutcome.Failed, m);
        }
        (short a4Id, string formName) = a4.Value;

        short? current = await ReadEffectivePaperAsync(printerName, ct).ConfigureAwait(false);
        if (PaperLogic.IsEffectiveA4(current, a4Id))
        {
            string m = $"'{printerName}' đã đặt sẵn A4 (DEVMODE hiệu lực).";
            Logger.Instance.Info(m);
            return new PaperSetResult(PaperSetOutcome.AlreadyA4, m);
        }
        Logger.Instance.Info($"Khổ giấy hiệu lực hiện tại của '{printerName}' = {current?.ToString() ?? "không đọc được"}; đặt A4 (id {a4Id}).");

        // (1) DEVMODE chung
        bool globalOk = false;
        bool byPowerShell = false;
        var ps = await PowerShellRunner.RunAsync(
            $"Set-PrintConfiguration -PrinterName {PowerShellRunner.Quote(printerName)} -PaperSize A4",
            PowerShellTimeout, ct).ConfigureAwait(false);
        if (ps.Success) { globalOk = true; byPowerShell = true; }
        else
        {
            Logger.Instance.Warn($"Set-PrintConfiguration lỗi (exit {ps.ExitCode}): {ProcessRunner.Truncate(ps.Combined, 300)}; thử winspool level 2.");
            try
            {
                await Task.Run(() => WinspoolPaper.SetDefaultPaperSize(printerName, a4Id, formName), ct).ConfigureAwait(false);
                globalOk = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.Instance.Warn($"Đặt DEVMODE chung (level 2) lỗi: {ex.Message}");
            }
        }

        // (2) DEVMODE riêng của user hiện tại — luôn làm, vì nó ghi đè DEVMODE chung (F1)
        string? userError = null;
        try
        {
            await Task.Run(() => WinspoolPaper.SetUserPaperSize(printerName, a4Id, formName), ct).ConfigureAwait(false);
            Logger.Instance.Info("Đã đặt DEVMODE riêng của user hiện tại (SetPrinter level 9).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            userError = ex.Message;
            Logger.Instance.Warn($"Đặt DEVMODE riêng của user (level 9) lỗi: {ex.Message}");
        }

        // (3) xác minh bằng DEVMODE hiệu lực
        short? verify = await ReadEffectivePaperAsync(printerName, ct).ConfigureAwait(false);
        if (PaperLogic.IsEffectiveA4(verify, a4Id))
        {
            string how = byPowerShell ? "Set-PrintConfiguration" : globalOk ? "winspool" : "chỉ DEVMODE riêng của user";
            string m = $"Đã đặt khổ A4 cho '{printerName}' ({how} + DEVMODE user), đã đọc lại DEVMODE hiệu lực xác nhận.";
            Logger.Instance.Info(m);
            return new PaperSetResult(byPowerShell ? PaperSetOutcome.SetByPowerShell : PaperSetOutcome.SetByWinspool, m);
        }
        string fail = $"Đã đặt A4 cho '{printerName}' nhưng đọc lại DEVMODE hiệu lực = {verify?.ToString() ?? "không đọc được"} (mong đợi {a4Id})." +
                      (userError is null ? "" : $" Lỗi DEVMODE user: {userError}");
        Logger.Instance.Error(fail);
        return new PaperSetResult(PaperSetOutcome.Failed, fail);
    }

    /// <summary>
    /// Khổ giấy HIỆU LỰC mà ứng dụng (Word/Excel) thật sự dùng: DocumentProperties(hWnd=0, DM_OUT_BUFFER).
    /// Get-PrintConfiguration và PRINTER_INFO_2 KHÔNG hợp lệ để xác minh (F1). Null nếu không đọc được.
    /// </summary>
    public static short? ReadEffectivePaperSize(string printerName)
    {
        try { return WinspoolPaper.ReadEffectivePaperSize(printerName); }
        catch (Exception ex)
        {
            Logger.Instance.Warn($"Không đọc được khổ giấy hiệu lực của '{printerName}': {ex.Message}");
            return null;
        }
    }

    public static Task<short?> ReadEffectivePaperAsync(string printerName, CancellationToken ct = default) =>
        Task.Run(() => ReadEffectivePaperSize(printerName), ct);

    /// <summary>Tên cũ — nay trả khổ giấy hiệu lực.</summary>
    public static Task<short?> ReadPaperAsync(string printerName, CancellationToken ct = default) =>
        ReadEffectivePaperAsync(printerName, ct);

    // ---------------------------------------------------------------- trang thử

    public static async Task<TestPageResult> PrintTestPageAsync(string printerName, CancellationToken ct = default)
    {
        bool invoked = false;
        try
        {
            invoked = await Task.Run(() => InvokeWmiTestPage(printerName), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Instance.Warn($"PrintTestPage (WMI) lỗi: {ex.Message}");
        }

        if (!invoked)
        {
            Logger.Instance.Info("Thử cách dự phòng: rundll32 printui.dll,PrintUIEntry /k");
            var r = await ProcessRunner.RunAsync("rundll32.exe",
                new[] { "printui.dll,PrintUIEntry", "/k", "/n", printerName },
                TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            if (!r.Success)
                return new TestPageResult(TestPageOutcome.Failed, $"Không gửi được trang thử tới '{printerName}' (rundll32 exit {r.ExitCode}).");
        }

        return await MonitorJobsAsync(printerName, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
    }

    private static bool InvokeWmiTestPage(string printerName)
    {
        using var searcher = new ManagementObjectSearcher(
            $"SELECT * FROM Win32_Printer WHERE Name='{Wql.Escape(printerName)}'");
        using var results = searcher.Get();
        foreach (ManagementBaseObject b in results)
        {
            using var mo = (ManagementObject)b;
            using var outParams = mo.InvokeMethod("PrintTestPage", null, null);
            uint rv = outParams?["ReturnValue"] is null ? uint.MaxValue : Convert.ToUInt32(outParams["ReturnValue"]);
            Logger.Instance.Info($"Win32_Printer.PrintTestPage('{printerName}') → ReturnValue={rv}");
            return rv == 0;
        }
        Logger.Instance.Warn($"Không tìm thấy máy in '{printerName}' trong WMI.");
        return false;
    }

    private static async Task<TestPageResult> MonitorJobsAsync(string printerName, TimeSpan window, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + window;
        bool seen = false;
        string lastStatus = "";
        string prefix = printerName + ",";
        DateTime firstPoll = DateTime.UtcNow;

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var jobs = await Task.Run(() => QueryJobs(prefix), ct).ConfigureAwait(false);

            if (jobs.Count > 0)
            {
                seen = true;
                foreach (var j in jobs)
                {
                    lastStatus = j.Status;
                    Logger.Instance.Info($"  Job #{j.Id} '{j.Document}': {j.Status}");
                    if (j.IsError)
                        return new TestPageResult(TestPageOutcome.JobError,
                            $"Job in thử bị lỗi/kẹt: {j.Status}. Kiểm tra giấy, nắp, cáp USB, máy in có đang Offline/Tạm dừng không.");
                }
            }
            else if (seen)
            {
                return new TestPageResult(TestPageOutcome.Printed,
                    "Trang thử đã rời hàng đợi (đã gửi xong tới máy in). Hãy kiểm tra tờ in thực tế.");
            }
            else if (DateTime.UtcNow - firstPoll > TimeSpan.FromSeconds(8))
            {
                return new TestPageResult(TestPageOutcome.NoJobSeen,
                    "Không thấy job trong hàng đợi (có thể đã in xong rất nhanh). Hãy kiểm tra tờ in thực tế.");
            }
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }

        return seen
            ? new TestPageResult(TestPageOutcome.Spooling,
                $"Sau 30 giây job vẫn nằm trong hàng đợi (trạng thái: {lastStatus}). Có thể máy in đang bận, hết giấy hoặc kẹt.")
            : new TestPageResult(TestPageOutcome.NoJobSeen, "Không thấy job trong hàng đợi. Hãy kiểm tra tờ in thực tế.");
    }

    private sealed record JobState(uint Id, string Document, string Status, bool IsError);

    private static List<JobState> QueryJobs(string namePrefix)
    {
        var list = new List<JobState>();
        using var searcher = new ManagementObjectSearcher("SELECT JobId, Name, Document, Status, JobStatus FROM Win32_PrintJob");
        using var results = searcher.Get();
        foreach (ManagementBaseObject mo in results)
        {
            using (mo)
            {
                string name = mo["Name"] as string ?? "";
                if (!name.StartsWith(namePrefix, StringComparison.OrdinalIgnoreCase)) continue;
                string status = ((mo["JobStatus"] as string) ?? (mo["Status"] as string) ?? "").Trim();
                bool error = status.Contains("error", StringComparison.OrdinalIgnoreCase)
                             || status.Contains("offline", StringComparison.OrdinalIgnoreCase)
                             || status.Contains("paper", StringComparison.OrdinalIgnoreCase)
                             || status.Contains("blocked", StringComparison.OrdinalIgnoreCase)
                             || status.Contains("intervention", StringComparison.OrdinalIgnoreCase);
                list.Add(new JobState(mo["JobId"] is null ? 0 : Convert.ToUInt32(mo["JobId"]),
                    mo["Document"] as string ?? "", status.Length == 0 ? "(không rõ)" : status, error));
            }
        }
        return list;
    }

    // ---------------------------------------------------------------- driver / máy in theo tên (dùng chung phase 2)

    /// <summary>Add-PrinterDriver -Name (driver phải đã stage trong Driver Store, vd bằng pnputil /add-driver).</summary>
    public static async Task<ProcessResult> AddPrinterDriverAsync(string driverName, CancellationToken ct = default)
    {
        var r = await PowerShellRunner.RunAsync($"Add-PrinterDriver -Name {PowerShellRunner.Quote(driverName)}",
            PowerShellTimeout, ct).ConfigureAwait(false);
        LogResult($"Add-PrinterDriver '{driverName}'", r);
        return r;
    }

    public static async Task<ProcessResult> AddPrinterAsync(string name, string driverName, string portName, CancellationToken ct = default, string? comment = null)
    {
        string c = comment is null ? "" : $" -Comment {PowerShellRunner.Quote(comment)}";
        var r = await PowerShellRunner.RunAsync(
            $"Add-Printer -Name {PowerShellRunner.Quote(name)} -DriverName {PowerShellRunner.Quote(driverName)} -PortName {PowerShellRunner.Quote(portName)}{c}",
            PowerShellTimeout, ct).ConfigureAwait(false);
        LogResult($"Add-Printer '{name}'", r);
        return r;
    }

    /// <summary>Set-Printer: đổi cổng + driver của máy in đã có.</summary>
    public static async Task<ProcessResult> SetPrinterAsync(string name, string driverName, string portName, CancellationToken ct = default)
    {
        var r = await PowerShellRunner.RunAsync(
            $"Set-Printer -Name {PowerShellRunner.Quote(name)} -DriverName {PowerShellRunner.Quote(driverName)} -PortName {PowerShellRunner.Quote(portName)}",
            PowerShellTimeout, ct).ConfigureAwait(false);
        LogResult($"Set-Printer '{name}'", r);
        return r;
    }

    /// <summary>Set-Printer -PortName (giữ nguyên driver).</summary>
    public static async Task<ProcessResult> SetPrinterPortAsync(string name, string portName, CancellationToken ct = default)
    {
        var r = await PowerShellRunner.RunAsync(
            $"Set-Printer -Name {PowerShellRunner.Quote(name)} -PortName {PowerShellRunner.Quote(portName)}",
            PowerShellTimeout, ct).ConfigureAwait(false);
        LogResult($"Set-Printer -PortName '{name}' → '{portName}'", r);
        return r;
    }

    public static async Task<ProcessResult> RemovePrinterAsync(string name, CancellationToken ct = default)
    {
        var r = await PowerShellRunner.RunAsync($"Remove-Printer -Name {PowerShellRunner.Quote(name)}", PowerShellTimeout, ct).ConfigureAwait(false);
        LogResult($"Remove-Printer '{name}'", r);
        return r;
    }

    public sealed record TcpPortInfo(bool Exists, int Protocol, bool SnmpEnabled);

    /// <summary>Đọc cổng Standard TCP/IP (Win32_TCPIPPrinterPort): tồn tại? Protocol (1=RAW, 2=LPR)? SNMP?</summary>
    public static async Task<TcpPortInfo> GetTcpPortAsync(string portName, CancellationToken ct = default)
    {
        var r = await PowerShellRunner.RunAsync(
            $"$p = Get-CimInstance -ClassName Win32_TCPIPPrinterPort | Where-Object {{ $_.Name -eq {PowerShellRunner.Quote(portName)} }} | Select-Object -First 1;" +
            "if ($null -eq $p) { 'NONE' } else { ($p | Select-Object Protocol,SNMPEnabled | ConvertTo-Json -Compress) }",
            PowerShellTimeout, ct).ConfigureAwait(false);
        if (!r.Success) { LogResult($"Get-CimInstance Win32_TCPIPPrinterPort '{portName}'", r); return new TcpPortInfo(false, 0, false); }
        return ParseTcpPort(r.StdOut);
    }

    /// <summary>Phân tích output của GetTcpPortAsync ('NONE' hoặc JSON {"Protocol":1,"SNMPEnabled":false}).</summary>
    public static TcpPortInfo ParseTcpPort(string output)
    {
        string t = output.Trim();
        if (t.Length == 0 || t.Equals("NONE", StringComparison.OrdinalIgnoreCase)) return new TcpPortInfo(false, 0, false);
        using var doc = JsonDocument.Parse(t);
        var root = doc.RootElement;
        int proto = root.TryGetProperty("Protocol", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;
        bool snmp = root.TryGetProperty("SNMPEnabled", out var s) && s.ValueKind == JsonValueKind.True;
        return new TcpPortInfo(true, proto, snmp);
    }

    /// <summary>Add-PrinterPort -Name -PrinterHostAddress -PortNumber (Standard TCP/IP, RAW).</summary>
    /// <summary>Cổng LPR (Standard TCP/IP, giao thức LPR) cho máy in chỉ có cổng 515.</summary>
    public static async Task<ProcessResult> AddLprPortAsync(string portName, string host, string queue = "lp", CancellationToken ct = default)
    {
        var r = await PowerShellRunner.RunAsync(
            $"Add-PrinterPort -Name {PowerShellRunner.Quote(portName)} -LprHostAddress {PowerShellRunner.Quote(host)} -LprQueueName {PowerShellRunner.Quote(queue)} -LprByteCounting",
            PowerShellTimeout, ct).ConfigureAwait(false);
        LogResult($"Add-PrinterPort LPR '{portName}'", r);
        return r;
    }

    public static async Task<ProcessResult> AddTcpPortAsync(string portName, string host, int port, CancellationToken ct = default)
    {
        var r = await PowerShellRunner.RunAsync(
            $"Add-PrinterPort -Name {PowerShellRunner.Quote(portName)} -PrinterHostAddress {PowerShellRunner.Quote(host)} -PortNumber {port}",
            PowerShellTimeout, ct).ConfigureAwait(false);
        LogResult($"Add-PrinterPort '{portName}'", r);
        return r;
    }

    /// <summary>
    /// Tắt hỗ trợ hai chiều (bidirectional) của hàng đợi: Win32_Printer.EnableBIDI = false rồi đọc lại.
    /// (printui /Xs -EnableBidi không có tác dụng.) Tránh chờ ~10 s cuối mỗi job.
    /// </summary>
    public static async Task<ProcessResult> DisableBidiAsync(string printerName, CancellationToken ct = default)
    {
        string filter = PowerShellRunner.Quote($"Name='{Wql.Escape(printerName)}'");
        string get = $"Get-CimInstance -ClassName Win32_Printer -Filter {filter}";
        var r = await PowerShellRunner.RunAsync(
            $"$p = {get}; if ($null -eq $p) {{ throw 'Không thấy máy in trong WMI' }}; $p.EnableBIDI = $false; Set-CimInstance -InputObject $p; " +
            $"$q = {get}; 'EnableBIDI=' + $q.EnableBIDI",
            PowerShellTimeout, ct).ConfigureAwait(false);
        LogResult($"Tắt BIDI '{printerName}'", r);
        if (r.Success)
        {
            bool? bidi = ParseBidiOutput(r.StdOut);
            Logger.Instance.Info($"EnableBIDI của '{printerName}' sau khi đặt = {bidi?.ToString() ?? "không đọc được"}.");
            if (bidi == true) Logger.Instance.Warn("Windows vẫn báo EnableBIDI=True — job có thể chờ thêm ~10 s ở cuối.");
        }
        return r;
    }

    /// <summary>"EnableBIDI=False" → false; "EnableBIDI=True" → true; khác → null.</summary>
    public static bool? ParseBidiOutput(string output)
    {
        foreach (string line in output.Split('\n'))
        {
            string t = line.Trim();
            if (t.StartsWith("EnableBIDI=", StringComparison.OrdinalIgnoreCase))
                return bool.TryParse(t["EnableBIDI=".Length..], out bool b) ? b : null;
        }
        return null;
    }

    /// <summary>Cổng USBnnn đang tồn tại nhưng chưa máy in nào dùng; chọn số lớn nhất ("mới nhất"). null nếu không có.</summary>
    public static async Task<string?> FindFreeUsbPortAsync(CancellationToken ct = default)
    {
        var r = await PowerShellRunner.RunAsync(
            "@(Get-PrinterPort | Where-Object { $_.Name -match '^USB\\d+$' } | ForEach-Object { $_.Name }) | ConvertTo-Json -Compress",
            PowerShellTimeout, ct).ConfigureAwait(false);
        if (!r.Success) { LogResult("Get-PrinterPort", r); return null; }

        var ports = ParseJsonStringList(r.StdOut);
        var used = (await ListPrintersAsync(ct).ConfigureAwait(false)).Select(p => p.PortName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ports.Where(p => !used.Contains(p))
                    .OrderByDescending(p => int.TryParse(p.AsSpan(3), out int n) ? n : -1)
                    .FirstOrDefault();
    }

    /// <summary>Parse output ConvertTo-Json của mảng chuỗi (có thể là "x", ["x","y"] hoặc rỗng).</summary>
    public static List<string> ParseJsonStringList(string json)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.String)
            result.Add(doc.RootElement.GetString()!);
        else if (doc.RootElement.ValueKind == JsonValueKind.Array)
            foreach (var e in doc.RootElement.EnumerateArray())
                if (e.ValueKind == JsonValueKind.String) result.Add(e.GetString()!);
        return result;
    }

    private static void LogResult(string what, ProcessResult r)
    {
        if (r.Success) Logger.Instance.Info($"{what}: OK");
        else Logger.Instance.Warn($"{what}: lỗi (exit {r.ExitCode}) {ProcessRunner.Truncate(r.Combined, 400)}");
    }
}
