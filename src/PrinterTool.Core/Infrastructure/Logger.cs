using System.Diagnostics;
using System.Text;

namespace PrinterTool.Core.Infrastructure;

public enum LogLevel { Info, Warn, Error }

/// <summary>
/// Ghi log ra %ProgramData%\PrinterTool\logs\yyyy-MM-dd.log và phát sự kiện để UI hiển thị.
/// </summary>
public sealed class Logger
{
    public static Logger Instance { get; } = new();

    private readonly object _gate = new();

    /// <summary>Sự kiện phát ra trên thread bất kỳ — UI phải tự marshal về thread giao diện.</summary>
    public event Action<LogLevel, string>? LineLogged;

    /// <summary>Đặt false khi test để không ghi file.</summary>
    public bool WriteToFile { get; set; } = true;

    public void Info(string message) => Write(LogLevel.Info, message);
    public void Warn(string message) => Write(LogLevel.Warn, message);

    public void Error(string message, Exception? ex = null) =>
        Write(LogLevel.Error, ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");

    public void Write(LogLevel level, string message)
    {
        string line = $"{DateTime.Now:HH:mm:ss} [{level.ToString().ToUpperInvariant(),-5}] {message}";
        if (WriteToFile)
        {
            try
            {
                lock (_gate)
                {
                    Directory.CreateDirectory(AppPaths.LogDirectory);
                    string file = Path.Combine(AppPaths.LogDirectory, $"{DateTime.Now:yyyy-MM-dd}.log");
                    File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd} {line}{Environment.NewLine}", new UTF8Encoding(false));
                }
            }
            catch (Exception ex)
            {
                // Không thể ghi file log thì không còn nơi nào để log lỗi này; chỉ báo ra Debug và UI.
                Debug.WriteLine($"Logger: không ghi được file log: {ex.Message}");
                RaiseSafe(LogLevel.Warn, $"Không ghi được file log: {ex.Message}");
            }
        }
        RaiseSafe(level, line);
    }

    private void RaiseSafe(LogLevel level, string line)
    {
        try { LineLogged?.Invoke(level, line); }
        catch (Exception ex) { Debug.WriteLine($"Logger: handler lỗi: {ex.Message}"); }
    }
}
