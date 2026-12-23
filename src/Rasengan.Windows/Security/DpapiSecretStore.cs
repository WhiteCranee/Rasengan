using System.IO;
using System.Security.Cryptography;
using System.Text;
using Rasengan.Core.Abstractions;

namespace Rasengan.Windows.Security;

public sealed class DpapiSecretStore : ISecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Rasengan::WinDPAPI::v1");
    private readonly string _secretFilePath;

    public DpapiSecretStore(string? directoryPath = null)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string baseDir = directoryPath ?? Path.Combine(localAppData, "Rasengan");
        Directory.CreateDirectory(baseDir);
        _secretFilePath = Path.Combine(baseDir, "mistral-api-key.dpapi");
    }

    public string? LoadApiKey()
    {
        try
        {
            if (File.Exists(_secretFilePath))
            {
                byte[] encrypted = File.ReadAllBytes(_secretFilePath);
                byte[] plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
                string key = Encoding.UTF8.GetString(plain).Trim();
                if (!string.IsNullOrWhiteSpace(key))
                {
                    return key;
                }
            }
        }
        catch
        {
        }

        string? envKey = Environment.GetEnvironmentVariable("MISTRAL_API_KEY");
        return string.IsNullOrWhiteSpace(envKey) ? null : envKey.Trim();
    }

    public void SaveApiKey(string apiKey)
    {
        string trimmed = apiKey.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            ClearApiKey();
            return;
        }

        byte[] plain = Encoding.UTF8.GetBytes(trimmed);
        byte[] encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_secretFilePath, encrypted);
    }

    public void ClearApiKey()
    {
        if (File.Exists(_secretFilePath))
        {
            File.Delete(_secretFilePath);
        }
    }
}
