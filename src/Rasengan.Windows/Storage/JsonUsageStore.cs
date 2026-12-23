using System.IO;
using System.Text.Json;
using Rasengan.Core.Abstractions;
using Rasengan.Core.Models;

namespace Rasengan.Windows.Storage;

public sealed class JsonUsageStore : IUsageStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly object _fileLock = new();

    public JsonUsageStore(string? directoryPath = null)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string baseDir = directoryPath ?? Path.Combine(localAppData, "Rasengan");
        Directory.CreateDirectory(baseDir);
        _filePath = Path.Combine(baseDir, "usage.json");
    }

    public UsageSnapshot Load()
    {
        lock (_fileLock)
        {
            try
            {
                if (File.Exists(_filePath))
                {
                    string json = File.ReadAllText(_filePath);
                    UsageSnapshot? loaded = JsonSerializer.Deserialize<UsageSnapshot>(json, JsonOptions);
                    if (loaded is not null)
                    {
                        return loaded;
                    }
                }
            }
            catch
            {
            }

            return new UsageSnapshot();
        }
    }

    public void Save(UsageSnapshot snapshot)
    {
        lock (_fileLock)
        {
            try
            {
                string json = JsonSerializer.Serialize(snapshot, JsonOptions);
                string tempPath = _filePath + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, _filePath, overwrite: true);
            }
            catch
            {
            }
        }
    }
}
