using System.Security.Cryptography;
using System.Text;

namespace TwitchAutoTitler.Infrastructure;

/// <summary>Small current-user DPAPI store for local connection secrets.</summary>
public sealed class DpapiSecretStore
{
    private readonly string _filePath;
    private readonly byte[] _entropy;

    public DpapiSecretStore(string filePath, string entropyPurpose)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("A secret file path is required.", nameof(filePath));
        }

        if (string.IsNullOrWhiteSpace(entropyPurpose))
        {
            throw new ArgumentException("An entropy purpose is required.", nameof(entropyPurpose));
        }

        _filePath = Path.GetFullPath(filePath);
        _entropy = Encoding.UTF8.GetBytes(entropyPurpose);
    }

    public string? Load()
    {
        if (!File.Exists(_filePath))
        {
            return null;
        }

        try
        {
            var cipherText = File.ReadAllBytes(_filePath);
            var plainText = ProtectedData.Unprotect(cipherText, _entropy, DataProtectionScope.CurrentUser);
            var value = Encoding.UTF8.GetString(plainText);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Save(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            Delete();
            return;
        }

        var fullPath = Path.GetFullPath(_filePath);
        var directory = Path.GetDirectoryName(fullPath)
                        ?? throw new ArgumentException("Secret path has no directory.", nameof(_filePath));
        Directory.CreateDirectory(directory);
        var cipherText = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(value), _entropy, DataProtectionScope.CurrentUser);
        var temporaryPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       4096,
                       FileOptions.WriteThrough))
            {
                stream.Write(cipherText, 0, cipherText.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public void Delete()
    {
        if (File.Exists(_filePath))
        {
            File.Delete(_filePath);
        }
    }
}
