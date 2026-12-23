using System.IO;

namespace Rasengan.Windows.Storage;

public sealed class RollingFileLogger
{
    private const long MaxBytes = 512 * 1024;
    private readonly string _logPath;
    private readonly object _lock = new();

    public string LogPath => _logPath;

    public RollingFileLogger(string? directoryPath = null)
    {
        string baseDir = directoryPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Rasengan");
        Directory.CreateDirectory(baseDir);
        _logPath = Path.Combine(baseDir, "rasengan.log");
    }

    public void Write(string message)
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_logPath) && new FileInfo(_logPath).Length > MaxBytes)
                {
                    string backup = _logPath + ".old";
                    File.Move(_logPath, backup, overwrite: true);
                }

                File.AppendAllText(_logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
            }
            catch
            {
            }
        }
    }
}
