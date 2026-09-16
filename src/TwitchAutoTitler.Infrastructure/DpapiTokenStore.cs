using TwitchAutoTitler.Core;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TwitchAutoTitler.Infrastructure;

/// <summary>
/// DPAPI-protected token storage for the current Windows user. The file on disk
/// contains only ciphertext; the plaintext token set never touches the disk and
/// is excluded from any export. Replacement is atomic with a recoverable backup.
/// </summary>
public sealed class DpapiTokenStore : ITwitchTokenStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General)
    {
        WriteIndented = false
    };

    private readonly string _filePath;
    private readonly byte[] _entropy;

    public DpapiTokenStore(string directory, byte[]? additionalEntropy = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("A token store directory is required.", nameof(directory));
        }

        _filePath = Path.Combine(Path.GetFullPath(directory), "twitch.tokens.bin");
        // Per-user, per-store entropy supplements DPAPI's user scope.
        _entropy = additionalEntropy ?? Encoding.UTF8.GetBytes("TwitchAutoTitler/v1/tokens");
    }

    public async Task<TwitchTokenSet?> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_filePath))
        {
            return null;
        }

        byte[] cipherText;
        await using (var stream = File.OpenRead(_filePath))
        {
            cipherText = await ReadAllAsync(stream, cancellationToken);
        }

        try
        {
            var plainText = ProtectedData.Unprotect(cipherText, _entropy, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<TwitchTokenSet>(plainText, JsonOptions);
        }
        catch (CryptographicException)
        {
            // Unreadable ciphertext (different user, corrupted file): treat as no token.
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task SaveAsync(TwitchTokenSet tokenSet, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tokenSet);
        var plainText = JsonSerializer.SerializeToUtf8Bytes(tokenSet, JsonOptions);
        var cipherText = ProtectedData.Protect(plainText, _entropy, DataProtectionScope.CurrentUser);

        var fullPath = Path.GetFullPath(_filePath);
        var directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);

        var temporaryPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        var backupPath = $"{fullPath}.bak";
        try
        {
            await using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                           FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await stream.WriteAsync(cipherText, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            if (File.Exists(fullPath))
            {
                File.Copy(fullPath, backupPath, overwrite: true);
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

    public Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        if (File.Exists(_filePath))
        {
            File.Delete(_filePath);
        }

        if (File.Exists($"{_filePath}.bak"))
        {
            File.Delete($"{_filePath}.bak");
        }

        return Task.CompletedTask;
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }
}
