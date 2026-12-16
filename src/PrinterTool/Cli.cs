using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PrinterTool.Core.Cleanup;
using PrinterTool.Core.Client;
using PrinterTool.Core.Diagnostics;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Network;
using PrinterTool.Core.NetPrinters;
using PrinterTool.Core.Drivers;
using PrinterTool.Core.Devices;
using PrinterTool.Core.Power;
using PrinterTool.Core.Setup;
using PrinterTool.Core.Troubleshoot;
using PrinterTool.Core.Printing;
using PrinterTool.Core.Server;
using PrinterTool.Core.WebPrint;
using PrinterTool.Core.Ipp;
using PrinterTool.Core.Security;
using PrinterTool.Core.SystemInfo;
using PrinterTool.AppLockUi;

namespace PrinterTool;

/// <summary>
/// CLI nội bộ cho kiểm thử tích hợp: PrinterTool.exe --cli &lt;lệnh&gt; ... (không UI).
/// Exit code: 0 = OK, 1 = thao tác thất bại, 2 = tham số sai, 3 = lỗi không mong đợi, 130 = bị hủy (Ctrl+C).
/// </summary>
internal static class Cli
{
    public const int ExitOk = 0, ExitFail = 1, ExitUsage = 2, ExitError = 3, ExitLocked = AppLockPolicy.ExitLocked, ExitCancelled = 130;

    private static bool _consoleAllocated;

    private const string Usage = """
        PrinterTool.exe --cli <lệnh> [tham số]
          list-printers
          sysinfo [--json | --xlsx <file>]        (chỉ đọc: cấu hình máy — CPU/RAM/GPU/ổ cứng/mạng/OS...)
          power-show                              (xem cấu hình nguồn điện; exit 1 nếu chưa tối ưu)
          uninstall [--server] [--client] [--power] [--data] [--all] [--yes]   (không --yes = chỉ liệt kê, không gỡ)
          jobs | job-delete <printer> <id> | printer-clear <printer> | printer-online <printer>
          spooler-restart --yes | spool-clear --yes   (spool-clear xoá MỌI lệnh in đang chờ)
          net-scan | net-add <ip> [--driver "<name>"] [--no-a4] [--test]   (máy in mạng LAN/WiFi)
          catalog-search <hardwareId> [tên]       (chỉ đọc: Microsoft Update Catalog, không tải)
          wu-search                               (chỉ đọc: driver máy in trên Windows Update)
          webprint-on | webprint-off | webprint-pin | webprint-status [--show-pin]   (In qua QR từ điện thoại, TCP 9190)
          airprint-on | airprint-off | airprint-status | airprint-list   (AirPrint/Mopria: in bằng nút In của điện thoại, TCP 631 + mDNS; list = quét mDNS để kiểm tra)
          bench-print <file> [printerName] [--to-file <out.pdf>] [--mono] [--copies N] [--repeat N] [--media <rộng>x<cao> (1/100 mm, vd 14800x21000)] [--duplex 1|2]   (đo thời gian từng khâu đường in GDI; mặc định "Microsoft Print to PDF", máy in ảo bắt buộc --to-file)
          power-restore                           (tắt tất cả: khôi phục giá trị sao lưu/mặc định Windows)
          power-fix                               (tối ưu: không ngủ khi cắm điện)
          net-profile                             (xem loại mạng Public/Private/Domain; exit 1 nếu Public)
          net-public                              (đổi mạng sang Public — máy trạm sẽ không kết nối được)
          net-private                             (đổi mạng sang Private)
          report [thư mục]                        (tạo zip báo cáo lỗi, in đường dẫn)
          set-a4 <printer>
          read-paper <printer>
          test-page <printer>
          serve <printer> <port>                  (chạy tới khi Ctrl+C; sink winspool thật)
          client-add <ip> <port> <driverName> <printerName> [--hostname <tên>] [--use-hostname] [--no-a4] [--test] [--receipt]
          fw-add <port>                           (rule "PrinterTool RAW <port>")
          fw-remove <port>
          fw-add-all / fw-remove-all              (mọi cổng trong server.json + TCP 9180 + UDP 9181)
          config-show | config-add <printer> <port> [auto|passthrough|queue] | passthrough-ensure <printer> | config-remove <printer>
          service-install | service-uninstall | service-status
          ip-show | ip-static <ip> <mask> <gateway> [dns1] [dns2] | ip-dhcp | ip-free
          discover | list-remote <ip>
          install-driver <infPath> [modelName]    (pnputil /add-driver, tuỳ chọn Add-PrinterDriver)
          cleanup-scan                            (chỉ đọc: quét các danh mục dọn dẹp, in số file + dung lượng)
          cleanup-run <id...|default> [--yes]     (dọn các danh mục đã chọn; hỏi y/N nếu không có --yes; id lấy từ cleanup-scan)
          make-password-hash [đường dẫn]          (tạo applock.hash: nhập mật khẩu 2 lần, ẩn; KHÔNG cần mở khoá; mặc định ghi vào src\PrinterTool\AppLock\)
          app-lock                                (xoá "nhớ mở khoá 8 giờ" trên máy này)
          pc-drivers [--all]                      (Driver máy tính: liệt kê thiết bị lỗi driver; --all = mọi thiết bị kèm nhà cung cấp/phiên bản/ngày; exit 1 nếu có lỗi)
          pc-drivers-backup [thư mục]             (xuất mọi driver bên thứ ba: pnputil /export-driver, dự phòng dism; mặc định D:\DriverBackup_<MÁY>_<ngày> hoặc Desktop)
          pc-drivers-restore <thư mục> [--yes]    (pnputil /add-driver *.inf /subdirs /install; hỏi y/N trừ khi --yes)
        """;

    // ---------------------------------------------------------------- console

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AllocConsole();
    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

    /// <summary>Gắn console cho WinExe. Nếu stdout đã được redirect (pipe/file) thì dùng luôn handle đó.</summary>
    private static void AttachConsoleIfNeeded(string[] args)
    {
        IntPtr h = GetStdHandle(-11); // STD_OUTPUT_HANDLE
        bool valid = h != IntPtr.Zero && h != new IntPtr(-1);
        if (!valid)
        {
            if (!AttachConsole(-1)) { AllocConsole(); _consoleAllocated = true; }
            var enc = new UTF8Encoding(false);
            var outH = CreateFileW("CONOUT$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            var errH = CreateFileW("CONOUT$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (!outH.IsInvalid)
            {
                Console.SetOut(new StreamWriter(new FileStream(outH, FileAccess.Write), enc) { AutoFlush = true });
                Console.SetError(new StreamWriter(new FileStream(errH, FileAccess.Write), enc) { AutoFlush = true });
            }
        }
        else
        {
            // Stdout đã redirect (pipe/file) và có thể không có console: KHÔNG set Console.OutputEncoding
            // (gọi SetConsoleOutputCP → IOException "handle is invalid"). Bọc stream bằng UTF-8.
            var enc = new UTF8Encoding(false);
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), enc) { AutoFlush = true });
            Console.SetError(new StreamWriter(Console.OpenStandardError(), enc) { AutoFlush = true });
        }
        // --json: log ra stderr để stdout chỉ có JSON sạch.
        var logOut = args.Contains("--json", StringComparer.OrdinalIgnoreCase) ? Console.Error : Console.Out;
        Logger.Instance.LineLogged += (_, line) => { try { logOut.WriteLine(line); } catch (IOException) { } };
    }

    // ---------------------------------------------------------------- chạy

    public static int Run(string[] args)
    {
        AttachConsoleIfNeeded(args);
        // D32: khoá mật khẩu — mọi lệnh --cli trừ make-password-hash (tự gọi lại exe KHÔNG tồn tại: service chạy bằng --service, không qua đây).
        if (AppLockPolicy.RequiresUnlock(args.Prepend(ServerConstants.CliArgument).ToArray()))
        {
            int gate = AppLockRuntime.EnsureUnlockedCli(_consoleAllocated);
            if (gate != 0) return gate;
        }
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        try
        {
            return RunAsync(args, cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { Console.WriteLine("Đã hủy."); return ExitCancelled; }
        catch (Exception ex)
        {
            Logger.Instance.Error("CLI lỗi không mong đợi", ex);
            Console.Error.WriteLine($"LỖI: {ex.Message}");
            return ExitError;
        }
    }

    private static int UsageError(string msg)
    {
        Console.Error.WriteLine(msg);
        Console.Error.WriteLine(Usage);
        return ExitUsage;
    }

    private static List<string> SafeSharedPrinters()
    {
        try { return ServerConfig.Load().Where(e => e.Enabled).Select(e => e.PrinterName).ToList(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException) { return new List<string>(); }
    }

    private static List<ServerEntry> SafeSharedEntries()
    {
        try { return ServerConfig.Load().Where(e => e.Enabled).ToList(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException) { return new List<ServerEntry>(); }
    }

    private static bool TryPort(string s, out int port) =>
        int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;

    /// <summary>--cli make-password-hash [đường dẫn]: tạo file applock.hash. Mật khẩu KHÔNG bao giờ được log hay in ra.</summary>
    private static int MakePasswordHash(string[] rest)
    {
        if (rest.Length > 1) return UsageError("make-password-hash [đường dẫn]");
        string? outPath = rest.Length == 1 ? rest[0] : AppLockPolicy.FindDefaultHashPath(Directory.GetCurrentDirectory());
        if (outPath is null)
        {
            Console.Error.WriteLine("Không tìm thấy thư mục src\\PrinterTool\\AppLock\\ từ thư mục hiện tại. Hãy chạy trong thư mục dự án, hoặc ghi rõ đường dẫn: --cli make-password-hash <đường dẫn\\applock.hash>");
            return ExitUsage;
        }
        if (Directory.Exists(outPath)) outPath = Path.Combine(outPath, "applock.hash");

        bool interactive = ConsoleSecret.IsInteractive(_consoleAllocated);
        string? p1, p2;
        if (interactive)
        {
            p1 = ConsoleSecret.ReadHidden("Mật khẩu mới (tối thiểu 6 ký tự): ");
            if (p1 is null) { Console.Error.WriteLine("Đã hủy."); return ExitCancelled; }
            if (!AppLockHash.IsAcceptablePassword(p1)) { Console.Error.WriteLine($"Mật khẩu phải có ít nhất {AppLockHash.MinPasswordLength} ký tự."); return ExitFail; }
            p2 = ConsoleSecret.ReadHidden("Nhập lại mật khẩu: ");
            if (p2 is null) { Console.Error.WriteLine("Đã hủy."); return ExitCancelled; }
        }
        else
        {
            // stdin bị chuyển hướng (script/kiểm thử): đọc 2 dòng.
            try { p1 = Console.In.ReadLine(); p2 = Console.In.ReadLine(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { p1 = p2 = null; }
            if (p1 is null || p2 is null) { Console.Error.WriteLine("Cần chạy trong cửa sổ dòng lệnh để nhập mật khẩu (hoặc chuyển hướng 2 dòng vào stdin)."); return ExitUsage; }
            if (!AppLockHash.IsAcceptablePassword(p1)) { Console.Error.WriteLine($"Mật khẩu phải có ít nhất {AppLockHash.MinPasswordLength} ký tự."); return ExitFail; }
        }
        if (!string.Equals(p1, p2, StringComparison.Ordinal)) { Console.Error.WriteLine("Hai lần nhập không khớp. Không ghi file."); return ExitFail; }

        bool existed = File.Exists(outPath);
        var hash = AppLockHash.Create(p1);
        string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(outPath, hash.Serialize(), new UTF8Encoding(false));
        Logger.Instance.Info($"Đã tạo file băm mật khẩu: {Path.GetFullPath(outPath)}{(existed ? " (ghi đè file cũ)" : "")}");
        Console.WriteLine($"Đã ghi file băm mật khẩu: {Path.GetFullPath(outPath)}{(existed ? " (đã ghi đè file cũ)" : "")}");
        Console.WriteLine("Build lại (dotnet publish) để nhúng mật khẩu này vào exe. File này đã được gitignore — KHÔNG đưa lên GitHub.");
        return ExitOk;
    }

    private static async Task<int> RunAsync(string[] a, CancellationToken ct)
    {
        if (a.Length == 0) return UsageError("Thiếu lệnh.");
        string cmd = a[0].ToLowerInvariant();
        var rest = a.Skip(1).ToArray();

        switch (cmd)
        {
            case AppLockPolicy.MakeHashCommand:
                return MakePasswordHash(rest);

            case AppLockPolicy.LockCommand:
            {
                if (AppLockRuntime.IsDevBuild) { Console.WriteLine("Bản phát triển chưa đặt mật khẩu — không có gì để khoá."); return ExitOk; }
                AppLockRuntime.Service.Lock();
                Logger.Instance.Info("Đã xoá trạng thái mở khoá (CLI app-lock).");
                Console.WriteLine("Đã khoá app: lần sau phải nhập lại mật khẩu.");
                return ExitOk;
            }

            case "sysinfo":
            {
                var rep = await SystemInfoCollector.ScanAsync(null, ct);
                int xi = Array.IndexOf(rest, "--xlsx");
                if (xi >= 0)
                {
                    if (xi + 1 >= rest.Length) return UsageError("sysinfo --xlsx <file.xlsx>");
                    ReportWriters.ToExcel(rep, rest[xi + 1]);
                    Console.WriteLine($"Đã xuất Excel: {Path.GetFullPath(rest[xi + 1])}");
                    return ExitOk;
                }
                Console.WriteLine(rest.Contains("--json") ? ReportWriters.ToJson(rep) : ReportWriters.ToText(rep));
                return ExitOk;
            }

            case "list-printers":
            {
                foreach (var p in await PrinterOps.ListPrintersAsync(ct))
                    Console.WriteLine($"{p.Name}\t{p.DriverName}\t{p.PortName}");
                return ExitOk;
            }

            case "set-a4":
            {
                if (rest.Length != 1) return UsageError("set-a4 <printer>");
                string name = rest[0];
                string? driver = (await PrinterOps.ListPrintersAsync(ct)).FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.DriverName;
                var r = await PrinterOps.SetA4Async(name, driver, ct);
                short? eff = PrinterOps.ReadEffectivePaperSize(name);
                Console.WriteLine($"RESULT {r.Outcome}: {r.Message}");
                Console.WriteLine($"EFFECTIVE_PAPER {eff?.ToString() ?? "unreadable"}");
                return r.Ok ? ExitOk : ExitFail;
            }

            case "read-paper":
            {
                if (rest.Length != 1) return UsageError("read-paper <printer>");
                short? eff = PrinterOps.ReadEffectivePaperSize(rest[0]);
                short? glob = null;
                try { glob = WinspoolPaper.GetDefaultPaperSize(rest[0]); } catch (Exception ex) { Logger.Instance.Warn($"Không đọc DEVMODE chung: {ex.Message}"); }
                Console.WriteLine($"EFFECTIVE_PAPER {eff?.ToString() ?? "unreadable"}");
                Console.WriteLine($"GLOBAL_PAPER {glob?.ToString() ?? "unreadable"}");
                return eff.HasValue ? ExitOk : ExitFail;
            }

            case "test-page":
            {
                if (rest.Length != 1) return UsageError("test-page <printer>");
                var r = await PrinterOps.PrintTestPageAsync(rest[0], ct);
                Console.WriteLine($"RESULT {r.Outcome}: {r.Message}");
                return r.Ok ? ExitOk : ExitFail;
            }

            case "serve":
            {
                if (rest.Length != 2 || !TryPort(rest[1], out int port)) return UsageError("serve <printer> <port>");
                var entry = new ServerEntry { PrinterName = rest[0], Port = port, Enabled = true };
                await using var srv = new RawPrintServer(new[] { entry }, n => new WinspoolPrintJobSink(n));
                srv.Start();
                if (srv.ListeningEntries.Count == 0) return ExitFail;
                Console.WriteLine($"SERVING '{rest[0]}' on TCP {port}. Ctrl+C để dừng.");
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { }
                await srv.StopAsync();
                Console.WriteLine("STOPPED");
                return ExitOk;
            }

            case "client-add":
            {
                if (rest.Length < 4) return UsageError("client-add <ip> <port> <driverName> <printerName> [--hostname X] [--no-a4] [--test] [--receipt]");
                if (!TryPort(rest[1], out int port)) return UsageError("Cổng không hợp lệ.");
                string host = rest[0];
                bool a4 = true, test = false, receipt = false, useHost = false;
                for (int i = 4; i < rest.Length; i++)
                {
                    switch (rest[i])
                    {
                        case "--no-a4": a4 = false; break;
                        case "--test": test = true; break;
                        case "--receipt": receipt = true; break;
                        case "--use-hostname": useHost = true; break;
                        case "--hostname" when i + 1 < rest.Length: host = rest[++i]; break;
                        default: return UsageError($"Tham số lạ: {rest[i]}");
                    }
                }
                var res = await new ClientSetupService().SetupAsync(
                    new ClientSetupRequest(rest[0], port, rest[3], rest[2], host, receipt, ServerConstants.InfoPort, useHost), new ClientSetupOptions(a4, test), ct);
                Console.WriteLine($"RESULT {(res.Success ? "OK" : "FAIL")}: {res.Message}");
                if (res.LocalPrinterName is not null) Console.WriteLine($"LOCAL_PRINTER {res.LocalPrinterName}");
                if (res.PortName is not null) Console.WriteLine($"PORT {res.PortName}");
                return res.Success ? ExitOk : ExitFail;
            }

            case "fw-add":
            {
                if (rest.Length != 1 || !TryPort(rest[0], out int port)) return UsageError("fw-add <port>");
                var r = await Firewall.EnsureRuleAsync(Firewall.RawRuleName(port), "TCP", port, ct);
                Console.WriteLine($"RESULT {(r.Ok ? "OK" : "FAIL")}: {r.Message}");
                return r.Ok ? ExitOk : ExitFail;
            }
            case "fw-remove":
            {
                if (rest.Length != 1 || !TryPort(rest[0], out int port)) return UsageError("fw-remove <port>");
                var r = await Firewall.RemoveRuleAsync(Firewall.RawRuleName(port), ct);
                Console.WriteLine($"RESULT {(r.Ok ? "OK" : "FAIL")}: {r.Message}");
                return r.Ok ? ExitOk : ExitFail;
            }
            case "fw-add-all":
            {
                var errs = await Firewall.OpenForAsync(ServerConfig.Load().Where(e => e.Enabled).Select(e => e.Port), ct);
                foreach (var e in errs) Console.WriteLine("FAIL: " + e);
                return errs.Count == 0 ? ExitOk : ExitFail;
            }
            case "fw-remove-all":
            {
                await Firewall.CloseForAsync(ServerConfig.Load().Select(e => e.Port), ct);
                return ExitOk;
            }

            case "config-show":
                Console.WriteLine(File.Exists(AppPaths.ServerConfigPath) ? ServerConfig.Serialize(ServerConfig.Load()) : "[]");
                return ExitOk;
            case "config-add":
            {
                if (rest.Length is < 2 or > 3 || !TryPort(rest[1], out int port)) return UsageError("config-add <printer> <port> [auto|passthrough|queue]");
                var mode = ShareMode.Auto;
                if (rest.Length == 3 && !Enum.TryParse(rest[2], true, out mode)) return UsageError("Chế độ phải là auto|passthrough|queue.");
                var list = ServerConfig.Load();
                list.RemoveAll(e => e.PrinterName.Equals(rest[0], StringComparison.OrdinalIgnoreCase));
                list.Add(new ServerEntry { PrinterName = rest[0], Port = port, Enabled = true, Mode = mode });
                ServerConfig.Save(list);
                Console.WriteLine($"Đã ghi {AppPaths.ServerConfigPath}");
                return ExitOk;
            }
            case "passthrough-ensure":
            {
                if (rest.Length != 1) return UsageError("passthrough-ensure <printer>");
                var r = await new PassthroughManager().EnsureAsync(rest[0], ct);
                Console.WriteLine($"RESULT {(r.Ok ? "OK" : "FAIL")}: {r.Message}  (queue: {Passthrough.BuildName(rest[0])})");
                return r.Ok ? ExitOk : ExitFail;
            }
            case "config-remove":
            {
                if (rest.Length != 1) return UsageError("config-remove <printer>");
                var list = ServerConfig.Load();
                int n = list.RemoveAll(e => e.PrinterName.Equals(rest[0], StringComparison.OrdinalIgnoreCase));
                ServerConfig.Save(list);
                Console.WriteLine($"Đã xoá {n} mục.");
                return ExitOk;
            }

            case "service-install":
            {
                var r = await new ServiceManager().InstallAsync(ct);
                Console.WriteLine($"RESULT {(r.Success ? "OK" : "FAIL")}: {r.Message}");
                return r.Success ? ExitOk : ExitFail;
            }
            case "service-uninstall":
            {
                var r = await new ServiceManager().UninstallAsync(ct);
                try { await new PassthroughManager().RemoveAllAsync(ServerConfig.Load(), ct); }
                catch (InvalidDataException ex) { Logger.Instance.Warn($"server.json lỗi, không dọn hàng đợi trung chuyển: {ex.Message}"); }
                Console.WriteLine($"RESULT {(r.Success ? "OK" : "FAIL")}: {r.Message}");
                return r.Success ? ExitOk : ExitFail;
            }
            case "service-status":
            {
                var s = await ServiceManager.GetStatusAsync(ct);
                Console.WriteLine($"STATUS {(s?.ToString() ?? "NotInstalled")}: {ServiceManager.DescribeStatus(s)}");
                return ExitOk;
            }

            case "ip-show":
            {
                var ad = await StaticIpManager.GetPrimaryAdapterAsync(ct);
                if (ad is null) { Console.Error.WriteLine("Không thấy card mạng IPv4 có gateway."); return ExitFail; }
                Console.WriteLine($"ALIAS {ad.Alias}\nINDEX {ad.Index}\nMAC {ad.Mac}\nIP {ad.Ip}\nMASK {ad.Mask} (/{ad.PrefixLength})\nGATEWAY {ad.Gateway}\nDNS {string.Join(",", ad.DnsServers)}\nMODE {(ad.DhcpEnabled ? "DHCP" : "STATIC")}");
                return ExitOk;
            }
            case "ip-static":
            {
                if (rest.Length is < 3 or > 5) return UsageError("ip-static <ip> <mask> <gateway> [dns1] [dns2]");
                var ad = await StaticIpManager.GetPrimaryAdapterAsync(ct);
                if (ad is null) { Console.Error.WriteLine("Không thấy card mạng chính."); return ExitFail; }
                var r = await new StaticIpManager().ApplyStaticAsync(new StaticIpConfig(ad.Alias, rest[0], rest[1], rest[2], rest.Skip(3).ToList()), ct);
                Console.WriteLine($"RESULT {(r.Success ? "OK" : "FAIL")}: {r.Message}");
                return r.Success ? ExitOk : ExitFail;
            }
            case "ip-dhcp":
            {
                var ad = await StaticIpManager.GetPrimaryAdapterAsync(ct);
                if (ad is null) { Console.Error.WriteLine("Không thấy card mạng chính."); return ExitFail; }
                var r = await new StaticIpManager().RevertToDhcpAsync(ad.Alias, ct);
                Console.WriteLine($"RESULT {(r.Success ? "OK" : "FAIL")}: {r.Message}");
                return r.Success ? ExitOk : ExitFail;
            }
            case "ip-free":
            {
                var ad = await StaticIpManager.GetPrimaryAdapterAsync(ct);
                if (ad is null) { Console.Error.WriteLine("Không thấy card mạng chính."); return ExitFail; }
                var free = await new StaticIpManager().FindFreeIpsAsync(ad, 10, ct);
                foreach (string f in free) Console.WriteLine(f);
                Console.WriteLine($"FREE {free.Count}");
                return free.Count > 0 ? ExitOk : ExitFail;
            }

            case "report":
            {
                if (rest.Length > 1) return UsageError("report [thư mục]");
                string path = await new ReportBuilder().BuildAsync(rest.Length == 1 ? rest[0] : null, ct);
                Console.WriteLine(path);
                return ExitOk;
            }
            case "power-show":
            {
                var st = await PowerOptimizer.ReadAsync(ct);
                foreach (var i in st.Items) Console.WriteLine($"{(i.Applicable ? (i.Ok ? "OK" : "FIX") : "N/A")}\t{i.Label}\t{i.Detail}");
                Console.WriteLine(PowerOptimizer.Summary(st));
                return st.IsOptimized ? ExitOk : ExitFail;
            }
            case "power-fix":
            {
                var res = await PowerOptimizer.OptimizeAsync(ct);
                foreach (string s in res.Steps) Console.WriteLine(s);
                foreach (var i in res.After.Items) Console.WriteLine($"{(i.Applicable ? (i.Ok ? "OK" : "FIX") : "N/A")}\t{i.Label}\t{i.Detail}");
                return res.AllOk ? ExitOk : ExitFail;
            }
            case "uninstall":
            {
                bool yes = rest.Contains("--yes"), all = rest.Contains("--all");
                var flags = rest.Where(x => x != "--yes").ToList();
                var bad = flags.Where(x => x is not ("--server" or "--client" or "--power" or "--data" or "--all")).ToList();
                if (bad.Count > 0) return UsageError("uninstall [--server] [--client] [--power] [--data] [--all] [--yes]");
                bool none = flags.Count == 0;
                var opts = new UninstallOptions(all || none || flags.Contains("--server"), all || flags.Contains("--client"), all || flags.Contains("--power"), all || flags.Contains("--data"));
                var det = await Uninstaller.DetectAsync(ct);
                Console.WriteLine($"Phát hiện: service={det.ServiceInstalled}; rule tường lửa={det.FirewallRules.Count}; hàng đợi trung chuyển={det.PassthroughQueues.Count}; thư mục cài đặt={det.InstallDirExists}; máy in 1-Click={det.ClientPrinters.Count}; mục nguồn điện đã đổi={det.PowerItemsChanged.Count}; dữ liệu={det.DataDirExists}");
                var plan = Uninstaller.DescribePlan(opts, det);
                if (plan.Count == 0) { Console.WriteLine("Không có gì để gỡ."); return ExitOk; }
                foreach (string p in plan) Console.WriteLine((yes ? "GỠ  " : "SẼ GỠ ") + p);
                var results = await Uninstaller.ExecuteAsync(opts, det, new SystemUninstallExecutor(), yes, null, ct);
                if (results is null) { Console.WriteLine("(chạy thử — thêm --yes để thực sự gỡ)"); return ExitOk; }
                foreach (var r in results) Console.WriteLine($"{(r.Ok ? "OK  " : "LỖI")} {r.Title}{(r.Ok ? "" : ": " + r.Message)}");
                return results.All(r => r.Ok) ? ExitOk : ExitFail;
            }
            case "jobs":
            {
                var health = await PrintQueueService.ListPrinterHealthAsync(ct);
                foreach (var p in health) Console.WriteLine($"PRINTER\t{p.Name}\t{p.Status}");
                var jobs = await PrintQueueService.ListJobsAsync(ct);
                foreach (var j in jobs) Console.WriteLine($"JOB\t{j.PrinterName}\t{j.JobId}\t{j.Document}\t{j.Sender}\t{j.SizeBytes / 1024}KB\t{j.Status}");
                Console.WriteLine($"JOBS {jobs.Count}");
                return ExitOk;
            }
            case "job-delete":
            {
                if (rest.Length != 2 || !int.TryParse(rest[1], out int id)) return UsageError("job-delete <printer> <id>");
                var r = await PrintQueueService.DeleteJobAsync(rest[0], id, ct);
                Console.WriteLine(r.Message);
                return r.Ok ? ExitOk : ExitFail;
            }
            case "printer-clear":
            {
                if (rest.Length != 1) return UsageError("printer-clear <printer>");
                var r = await PrintQueueService.ClearPrinterAsync(rest[0], ct);
                Console.WriteLine(r.Message);
                return r.Ok ? ExitOk : ExitFail;
            }
            case "printer-online":
            {
                if (rest.Length != 1) return UsageError("printer-online <printer>");
                var r = await PrintQueueService.SetOnlineAsync(rest[0], ct);
                Console.WriteLine(r.Message);
                return r.Ok ? ExitOk : ExitFail;
            }
            case "spooler-restart":
            case "spool-clear":
            {
                if (!rest.Contains("--yes"))
                {
                    Console.WriteLine(cmd == "spool-clear"
                        ? "Sẽ dừng Spooler, xoá MỌI lệnh in đang chờ rồi chạy lại. Thêm --yes để thực hiện."
                        : "Sẽ khởi động lại Spooler. Thêm --yes để thực hiện.");
                    return ExitUsage;
                }
                var res = cmd == "spool-clear" ? await PrintQueueService.ClearSpoolAsync(ct) : await PrintQueueService.RestartSpoolerAsync(ct);
                foreach (string s in res.Steps) Console.WriteLine(s);
                return res.Ok ? ExitOk : ExitFail;
            }
            case "net-scan":
            {
                var prog = new Progress<(int Done, int Total)>(_ => { });
                var found = await NetworkPrinterScanner.ScanAsync(prog, ct);
                foreach (var p in found) Console.WriteLine($"NETPRINTER\t{p.Ip}\t{p.PortsText}\t{p.Model}\t{p.HostName}\t{p.Note}");
                Console.WriteLine($"FOUND {found.Count}");
                return found.Count > 0 ? ExitOk : ExitFail;
            }
            case "net-add":
            {
                if (rest.Length < 1 || !System.Net.IPAddress.TryParse(rest[0], out var nip)) return UsageError("net-add <ip> [--driver \"<name>\"] [--no-a4] [--test]");
                string? drv = null; bool a4 = true, test = false;
                for (int i = 1; i < rest.Length; i++)
                {
                    switch (rest[i])
                    {
                        case "--driver" when i + 1 < rest.Length: drv = rest[++i]; break;
                        case "--no-a4": a4 = false; break;
                        case "--test": test = true; break;
                        default: return UsageError($"Tham số lạ: {rest[i]}");
                    }
                }
                var installed = await NetworkPrinterScanner.ReadInstalledByIpAsync(ct);
                var info = await NetworkPrinterScanner.ProbeAsync(nip, installed, ct);
                if (info is null) { Console.WriteLine($"RESULT FAIL: {nip} không mở cổng 9100/631/515."); return ExitFail; }
                Console.WriteLine($"DEVICE {info.Ip} cổng {info.PortsText} model '{info.Model}' {info.Note}");
                var cands = await NetworkPrinterInstaller.FindCandidatesAsync(info.Model, ct);
                foreach (var c in cands.Take(5)) Console.WriteLine($"CANDIDATE\t{c.Score}\t{c.Source}\t{c.Name}");
                drv ??= cands.FirstOrDefault()?.Name;
                if (drv is null) { Console.WriteLine("RESULT FAIL: không có driver gợi ý; dùng --driver \"<tên>\"."); return ExitFail; }
                string? inf = cands.FirstOrDefault(c => c.Name == drv && c.Source == CandidateSource.Library)?.InfPath;
                var res = await NetworkPrinterInstaller.InstallAsync(new NetPrinterInstallRequest(info.Ip, info.Ports, info.Model, drv, inf, a4, test), ct);
                Console.WriteLine($"RESULT {(res.Success ? "OK" : "FAIL")}: {res.Message}");
                return res.Success ? ExitOk : ExitFail;
            }
            case "wu-search":
            {
                var all = await WindowsUpdateDriverSource.SearchAllAsync(ct);
                Console.WriteLine(all.Message);
                if (!all.Ok) return ExitFail;
                var devs = await UsbPrinterWatcher.ScanAsync(ct);
                foreach (var d in devs)
                {
                    var hit = WindowsUpdateDriverSource.Filter(all.Updates, d.HardwareIds.Concat(d.CompatibleIds).ToList(), d.Name);
                    Console.WriteLine($"DEVICE\t{d.Name}\t{(hit.Count == 0 ? "không có driver WU" : hit.Count + " driver WU")}");
                    foreach (var u in hit) Console.WriteLine($"  UPDATE\t{u.Title}\t{u.HardwareId}\t{u.DriverModel}\t{u.VerDate}");
                }
                foreach (var u in all.Updates.Where(x => x.DriverClass.Equals("Printer", StringComparison.OrdinalIgnoreCase)))
                    Console.WriteLine($"PRINTER_DRIVER_ON_WU\t{u.Title}\t{u.DriverModel}");
                return ExitOk;
            }
            case "catalog-search":
            {
                if (rest.Length < 1) return UsageError("catalog-search <hardwareId> [tên thiết bị]");
                string term = rest[0], name = rest.Length > 1 ? string.Join(' ', rest.Skip(1)) : term;
                var rows = await UpdateCatalogDriverSource.SearchAsync(term, ct);
                Console.WriteLine($"RESULTS {rows.Count}");
                var ranked = UpdateCatalogDriverSource.Rank(rows, name, InfParser.MachineArchitecture, Environment.OSVersion.Version.Build);
                foreach (var u in ranked.Take(5))
                {
                    Console.WriteLine($"CANDIDATE\t{u.UpdateId}\t{u.Title}\t{u.Products}\t{u.Classification}\t{u.LastUpdated:yyyy-MM-dd}\t{u.Version}\t{u.Size}");
                    foreach (string url in (await UpdateCatalogDriverSource.GetDownloadUrlsAsync(u.UpdateId, ct)).Take(2)) Console.WriteLine($"  URL\t{url}");
                }
                return rows.Count > 0 ? ExitOk : ExitFail;
            }
            case "power-restore":
            {
                var res = await PowerOptimizer.RestoreAllAsync(ct);
                foreach (string s in res.Steps) Console.WriteLine(s);
                foreach (var i in res.After.Items) Console.WriteLine($"{(i.Applicable ? (i.Ok ? "ON" : "OFF") : "N/A")}\t{i.Label}\t{i.Detail}");
                return res.AllOk ? ExitOk : ExitFail;
            }
            case "net-profile":
            {
                var ad = await StaticIpManager.GetPrimaryAdapterAsync(ct);
                if (ad is null) { Console.WriteLine("Không thấy card mạng."); return ExitFail; }
                var cat = await NetworkProfile.GetAsync(ad.Index, ct);
                Console.WriteLine($"{ad.Alias}\t{cat}\t{NetworkProfile.Describe(cat)}");
                return NetworkProfile.BlocksClients(cat) ? ExitFail : ExitOk;
            }
            case "net-public":
            {
                var ad = await StaticIpManager.GetPrimaryAdapterAsync(ct);
                if (ad is null) { Console.WriteLine("Không thấy card mạng."); return ExitFail; }
                var res = await NetworkProfile.SetCategoryAsync(ad.Index, NetworkCategory.Public, ct);
                Console.WriteLine($"{(res.Success ? "OK" : "FAIL")} {res.Category} {res.Message}");
                return res.Success ? ExitOk : ExitFail;
            }
            case "net-private":
            {
                var ad = await StaticIpManager.GetPrimaryAdapterAsync(ct);
                if (ad is null) { Console.WriteLine("Không thấy card mạng."); return ExitFail; }
                var res = await NetworkProfile.SetPrivateAsync(ad.Index, ct);
                Console.WriteLine($"{(res.Success ? "OK" : "FAIL")} {res.Category} {res.Message}");
                return res.Success ? ExitOk : ExitFail;
            }
            case "webprint-on":
            {
                var r = await WebPrintAdmin.EnableAsync(ct);
                Console.WriteLine($"RESULT {(r.Ok ? "OK" : "FAIL")}: {r.Message}");
                if (r.Pin is not null) Console.WriteLine($"PIN {r.Pin}");
                foreach (var lan in NetworkInfo.GetLanAddresses()) Console.WriteLine($"URL {WebPrintAdmin.BuildUrl(lan.Address)}  ({lan.Interface})");
                return r.Ok ? ExitOk : ExitFail;
            }
            case "webprint-off":
            {
                var r = await WebPrintAdmin.DisableAsync(ct);
                Console.WriteLine($"RESULT {(r.Ok ? "OK" : "FAIL")}: {r.Message}");
                return r.Ok ? ExitOk : ExitFail;
            }
            case "webprint-pin":
            {
                var r = WebPrintAdmin.NewPin();
                Console.WriteLine($"RESULT OK: {r.Message}");
                Console.WriteLine($"PIN {r.Pin}");
                return ExitOk;
            }
            case "webprint-status":
            {
                bool showPin = rest.Contains("--show-pin", StringComparer.OrdinalIgnoreCase);
                var st = await WebPrintAdmin.GetStatusAsync(ct);
                Console.WriteLine($"ENABLED {(st.Enabled ? "yes" : "no")}");
                Console.WriteLine($"LISTENING_{ServerConstants.WebPrintPort} {(st.Listening ? "yes" : "no")}");
                Console.WriteLine($"FIREWALL_RULE {(st.FirewallRule ? "yes" : "no")}");
                Console.WriteLine($"PIN {(showPin ? WebPrintConfigStore.LoadOrDefault().Pin : st.HasPin ? "(đã đặt — dùng --show-pin để hiện)" : "(chưa có)")}");
                if (st.ConfigError is not null) Console.WriteLine($"CONFIG_ERROR {st.ConfigError}");
                foreach (var lan in NetworkInfo.GetLanAddresses()) Console.WriteLine($"URL {WebPrintAdmin.BuildUrl(lan.Address)}  ({lan.Interface})");
                var shared = SafeSharedPrinters();
                Console.WriteLine($"PRINTERS {(shared.Count == 0 ? "(server.json chưa có máy in bật)" : string.Join(" | ", shared))}");
                return ExitOk;
            }

            case "bench-print":
            {
                if (rest.Length == 0) return UsageError("Thiếu <file>.");
                string file = rest[0], printer = "Microsoft Print to PDF", toFile = ""; bool mono = false; int copies = 1, repeat = 3, mediaW = 0, mediaH = 0, duplex = 0;
                bool printerGiven = false;
                for (int i = 1; i < rest.Length; i++)
                {
                    switch (rest[i])
                    {
                        case "--to-file" when i + 1 < rest.Length: toFile = rest[++i]; break;
                        case "--mono": mono = true; break;
                        case "--copies" when i + 1 < rest.Length && int.TryParse(rest[i + 1], out int c) && c is >= 1 and <= 99: copies = c; i++; break;
                        case "--repeat" when i + 1 < rest.Length && int.TryParse(rest[i + 1], out int r) && r is >= 1 and <= 50: repeat = r; i++; break;
                        case "--duplex" when i + 1 < rest.Length && int.TryParse(rest[i + 1], out int dp) && dp is 1 or 2: duplex = dp; i++; break;
                        case "--media" when i + 1 < rest.Length:
                        {
                            var mp = rest[++i].Split('x');
                            if (mp.Length != 2 || !int.TryParse(mp[0], out mediaW) || !int.TryParse(mp[1], out mediaH) || mediaW <= 0 || mediaH <= 0) return UsageError("--media cần dạng <rộng>x<cao> (1/100 mm).");
                            break;
                        }
                        default:
                            if (!rest[i].StartsWith("--", StringComparison.Ordinal) && !printerGiven) { printer = rest[i]; printerGiven = true; break; }
                            return UsageError($"Tham số lạ: {rest[i]}");
                    }
                }
                if (!File.Exists(file)) { Console.Error.WriteLine($"Không thấy file: {file}"); return ExitUsage; }
                bool virtualQueue = printer.Contains("PDF", StringComparison.OrdinalIgnoreCase) || printer.Contains("XPS", StringComparison.OrdinalIgnoreCase) || printer.Contains("OneNote", StringComparison.OrdinalIgnoreCase);
                if (virtualQueue && toFile.Length == 0)
                {
                    Console.Error.WriteLine("Máy in ảo (PDF/XPS/OneNote) bắt buộc kèm --to-file <out.pdf> để không hiện hộp thoại lưu file.");
                    return ExitUsage;
                }
                if (!virtualQueue && toFile.Length == 0)
                    Console.WriteLine("CANH_BAO Đang in THẬT ra máy in '" + printer + "' (tốn giấy). Dùng Ctrl+C để dừng nếu nhầm.");
                var runs = await PrintBench.RunAsync(file, printer, toFile.Length == 0 ? null : toFile, mono, copies, repeat, ct, mediaW, mediaH, duplex);
                Console.WriteLine($"BENCH file={Path.GetFileName(file)} size={new FileInfo(file).Length:N0}B printer='{printer}' mono={mono} copies={copies}");
                bool ok = true;
                foreach (var run in runs)
                {
                    var rs = run.Result;
                    ok &= rs.Ok;
                    string tag = run.Index == 1 ? "lạnh" : "ấm";
                    Console.WriteLine($"RUN {run.Index} ({tag}) {(rs.Ok ? "OK" : "LỖI " + rs.Message)} wall {PrintTimings.Sec(run.Wall)} s" + (rs.Timings is { } t ? " | " + t.Describe() : ""));
                }
                var warm = runs.Where(x => x.Index > 1 && x.Result.Ok).Select(x => x.Wall.TotalSeconds).OrderBy(x => x).ToList();
                if (warm.Count > 0) Console.WriteLine($"WARM_MEDIAN_WALL {warm[warm.Count / 2].ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} s (n={warm.Count})");
                if (toFile.Length > 0 && File.Exists(toFile)) Console.WriteLine($"OUTPUT {Path.GetFullPath(toFile)} {new FileInfo(toFile).Length:N0}B");
                return ok ? ExitOk : ExitFail;
            }

            case "airprint-on":
            {
                var r = await AirPrintAdmin.EnableAsync(ct);
                Console.WriteLine($"RESULT {(r.Ok ? "OK" : "FAIL")}: {r.Message}");
                Console.WriteLine("CANH_BAO Không có PIN: ai cùng mạng cũng in được.");
                return r.Ok ? ExitOk : ExitFail;
            }
            case "airprint-off":
            {
                var r = await AirPrintAdmin.DisableAsync(ct);
                Console.WriteLine($"RESULT {(r.Ok ? "OK" : "FAIL")}: {r.Message}");
                return r.Ok ? ExitOk : ExitFail;
            }
            case "airprint-status":
            {
                var st = await AirPrintAdmin.GetStatusAsync(ct);
                Console.WriteLine($"ENABLED {(st.Enabled ? "yes" : "no")}");
                Console.WriteLine($"LISTENING_{ServerConstants.IppPort} {(st.Listening ? "yes" : "no")}");
                Console.WriteLine($"FIREWALL_RULE_IPP {(st.IppRule ? "yes" : "no")}");
                Console.WriteLine($"FIREWALL_RULE_MDNS {(st.MdnsRule ? "yes" : "no")}");
                Console.WriteLine($"SUMMARY {st.Summary}");
                if (st.ConfigError is not null) Console.WriteLine($"CONFIG_ERROR {st.ConfigError}");
                if (st.Mdns is { } m)
                {
                    Console.WriteLine($"MDNS_UPDATED {m.UpdatedUtc:u}");
                    Console.WriteLine($"MDNS_ADVERTISED {m.Advertised}/{m.Printers} at {m.Address ?? "(không có IP)"}");
                    foreach (string i in m.Instances) Console.WriteLine($"MDNS_INSTANCE {i}");
                    if (m.Error is not null) Console.WriteLine($"MDNS_ERROR {m.Error}");
                }
                var profiles = IppProfileBuilder.Build(SafeSharedEntries(), PrinterCapsReader.Read, Environment.MachineName);
                foreach (var p in profiles)
                    foreach (var lan in NetworkInfo.GetLanAddresses())
                        Console.WriteLine($"URL ipp://{lan.Address}:{ServerConstants.IppPort}{p.Path}  ({p.PrinterName}; {lan.Interface})");
                return ExitOk;
            }
            case "airprint-list":
            {
                // Chỉ ĐỌC: gửi câu hỏi mDNS và liệt kê dịch vụ IPP đang quảng bá (kiểm tra PTR/subtype trên mạng thật).
                var found = await MdnsProbe.ProbeAsync(TimeSpan.FromSeconds(4), ct, System.Net.IPAddress.TryParse(PrinterTool.Core.Ipp.DnsSd.PickAdvertiseAddress(PrinterTool.Core.Server.NetworkInfo.GetLanAddresses().Select(a => a.Address))?.ToString(), out var lan) ? lan : null);
                foreach (var f in found)
                    Console.WriteLine($"{f.QueryName}\t{f.Instance}\t{f.Host}:{f.Port}\t{string.Join(",", f.Addresses)}\t{string.Join(" ", f.Txt.Where(t => t.StartsWith("rp=") || t.StartsWith("UUID=") || t.StartsWith("URF=")))}");
                Console.WriteLine($"FOUND {found.Count}");
                return found.Count > 0 ? ExitOk : ExitFail;
            }

            case "discover":
            {
                await Firewall.EnsureAppRuleAsync(ct);
                var found = await DiscoveryClient.FindServersAsync(TimeSpan.FromSeconds(2), ct);
                foreach (var f in found) Console.WriteLine($"{f.Address}\t{f.Host}\t{f.InfoPort}");
                Console.WriteLine($"FOUND {found.Count}");
                return found.Count > 0 ? ExitOk : ExitFail;
            }
            case "list-remote":
            {
                if (rest.Length != 1) return UsageError("list-remote <ip>");
                var list = await ServerClient.GetPrintersAsync(rest[0], ServerConstants.InfoPort, ct);
                foreach (var p in list) Console.WriteLine($"{p.PrinterName}\t{p.DriverName}\t{p.Port}\t{(p.IsReceipt ? "receipt" : "normal")}");
                return ExitOk;
            }

            case "install-driver":
            {
                if (rest.Length is < 1 or > 2) return UsageError("install-driver <infPath> [modelName]");
                if (!File.Exists(rest[0])) { Console.Error.WriteLine("Không thấy file INF."); return ExitFail; }
                foreach (var m in InfParser.TryParseFile(rest[0]).Where(m => m.MatchesArchitecture(InfParser.MachineArchitecture)).Take(20))
                    Console.WriteLine($"MODEL {m.ModelName}");
                var st = await DriverInstaller.StageInfAsync(Path.GetFullPath(rest[0]), ct);
                Console.WriteLine($"STAGE {(st.Success ? "OK" : "FAIL")}: {st.Message}");
                if (!st.Success) return ExitFail;
                if (rest.Length == 2)
                {
                    var r = await PrinterOps.AddPrinterDriverAsync(rest[1], ct);
                    Console.WriteLine($"ADD-PRINTERDRIVER {(r.Success ? "OK" : "FAIL")}: {ProcessRunner.Truncate(r.Combined, 300)}");
                    return r.Success ? ExitOk : ExitFail;
                }
                return ExitOk;
            }

            case "pc-drivers":
            case "pc-drivers-backup":
            case "pc-drivers-restore":
                return await PcDriverCli.RunAsync(cmd, rest, ct);
            case "cleanup-scan":
            {
                var svc = new CleanupService();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var cats = svc.BuildCategories();
                var res = await svc.ScanAsync(cats, null, ct);
                foreach (var r in res)
                    Console.WriteLine($"{r.Category.Id}\t{(r.Category.DefaultChecked ? "[x]" : "[ ]")}\t{r.Category.Name}\t{r.FileCount} file\t{CleanupFormat.Bytes(r.Bytes)}\t{r.Elapsed.TotalMilliseconds:0} ms{(r.Note is null ? "" : "\t" + r.Note)}{(r.Error is null ? "" : "\tLỖI: " + r.Error)}");
                Console.WriteLine($"TỔNG {res.Sum(r => r.FileCount)} file, {CleanupFormat.Bytes(res.Sum(r => r.Bytes))}; quét xong sau {sw.ElapsedMilliseconds} ms");
                return ExitOk;
            }
            case "cleanup-run":
            {
                bool yes = rest.Contains("--yes");
                var ids = rest.Where(x => x != "--yes").ToList();
                if (ids.Count == 0) return UsageError("cleanup-run <id...|default> [--yes]");
                var svc = new CleanupService();
                var cats = svc.BuildCategories();
                var known = cats.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var badId = ids.FirstOrDefault(i => !i.Equals("default", StringComparison.OrdinalIgnoreCase) && !known.Contains(i));
                if (badId is not null) return UsageError($"Không có danh mục '{badId}'. Có: {string.Join(", ", cats.Select(c => c.Id))}");
                bool useDefault = ids.Any(i => i.Equals("default", StringComparison.OrdinalIgnoreCase));
                var chosen = cats.Where(c => (useDefault && c.DefaultChecked) || ids.Contains(c.Id, StringComparer.OrdinalIgnoreCase)).ToList();
                var scan = (await svc.ScanAsync(chosen, null, ct)).Where(r => r.Bytes > 0 || r.FileCount > 0 || r.Category.Kind != CleanupKind.Files).ToList();
                foreach (var r in scan) Console.WriteLine($"SẼ DỌN {r.Category.Name}: {r.FileCount} file, {CleanupFormat.Bytes(r.Bytes)}{(r.Note is null ? "" : " (" + r.Note + ")")}");
                if (scan.Count == 0) { Console.WriteLine("Không có gì để dọn."); return ExitOk; }
                if (!yes)
                {
                    Console.Write($"Xoá {CleanupFormat.Bytes(scan.Sum(r => r.Bytes))} ở {scan.Count} danh mục? (y/N): ");
                    string? ans = Console.IsInputRedirected ? Console.In.ReadLine() : Console.ReadLine();
                    if (!string.Equals(ans?.Trim(), "y", StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("Đã huỷ, không xoá gì."); return ExitOk; }
                }
                var rep = await svc.RunAsync(scan, null, ct);
                foreach (var r in rep.Categories)
                    Console.WriteLine($"{(r.Error is null ? "OK  " : "LỖI")} {r.Name}: giải phóng {CleanupFormat.Bytes(r.FreedBytes)}, xoá {r.DeletedFiles} file, bỏ qua (đang dùng) {r.SkippedFiles}{(r.Cancelled ? " [đã huỷ giữa chừng]" : "")}{(r.Error is null ? "" : " — " + r.Error)}");
                Console.WriteLine($"TỔNG giải phóng {CleanupFormat.Bytes(rep.FreedBytes)}; dung lượng trống ổ hệ thống thay đổi {(rep.DriveDelta is long d ? CleanupFormat.Bytes(Math.Abs(d)) + (d < 0 ? " (giảm)" : " (tăng)") : "?")}; {rep.Elapsed.TotalSeconds:0.0} s");
                return rep.Categories.All(r => r.Error is null) && !rep.Cancelled ? ExitOk : ExitFail;
            }

            default:
                return UsageError($"Lệnh không biết: {a[0]}");
        }
    }
}
