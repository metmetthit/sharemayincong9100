using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PrinterTool.AppLockUi;
using PrinterTool.Core.Infrastructure;
using PrinterTool.Core.Server;

namespace PrinterTool;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (ArchGuard.ShouldRefuse())
        {
            bool cli = args.Length > 0 && (args[0].Equals(ServerConstants.CliArgument, StringComparison.OrdinalIgnoreCase) || args[0].Equals(ServerConstants.ServiceArgument, StringComparison.OrdinalIgnoreCase));
            if (cli) { try { Console.Error.WriteLine(ArchGuard.Message); } catch (IOException) { } Logger.Instance.Error(ArchGuard.Message); return 3; }
            MessageBox.Show(ArchGuard.Message, "PrinterTool", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 3;
        }

        if (args.Length > 0 && args[0].Equals(ServerConstants.ServiceArgument, StringComparison.OrdinalIgnoreCase))
            return RunService(args);

        if (args.Length > 0 && args[0].Equals(ServerConstants.CliArgument, StringComparison.OrdinalIgnoreCase))
            return Cli.Run(args.Skip(1).ToArray());

        Logger.Instance.Info($"PrinterTool {AppInfo.Current} khởi động (GUI).");
        ApplicationConfiguration.Initialize();

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            Logger.Instance.Error("Lỗi không xử lý trên luồng giao diện", e.Exception);
            MessageBox.Show($"Đã xảy ra lỗi:\n{e.Exception.Message}\n\nChi tiết xem trong file log ({AppPaths.LogDirectory}).",
                "PrinterTool", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Logger.Instance.Error("Lỗi không xử lý", e.ExceptionObject as Exception);

        // D32: khoá mật khẩu — trước khi hiện MainForm (service --service ở trên đã return, không bị khoá).
        if (!AppLockRuntime.EnsureUnlockedGui()) return 0;

        Application.Run(new MainForm());
        return 0;
    }

    /// <summary>Chế độ Windows Service (--service): UseWindowsService + RawServerService.</summary>
    private static int RunService(string[] args)
    {
        try
        {
            Logger.Instance.Info($"PrinterTool {AppInfo.Current} khởi động (service).");
            Directory.SetCurrentDirectory(AppContext.BaseDirectory); // service mặc định chạy ở System32
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                Logger.Instance.Error("Service: lỗi không xử lý", e.ExceptionObject as Exception);

            Host.CreateDefaultBuilder(args)
                .UseWindowsService(o => o.ServiceName = ServerConstants.ServiceName)
                .ConfigureServices(s => s.AddHostedService<RawServerService>())
                .Build()
                .Run();
            return 0;
        }
        catch (Exception ex)
        {
            Logger.Instance.Error("Service dừng do lỗi", ex);
            return 1;
        }
    }
}
