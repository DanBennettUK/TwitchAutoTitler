using TwitchAutoTitler.Core;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TwitchAutoTitler.Infrastructure;

public sealed class DpapiTokenStore : ITwitchTokenStore
{
    private readonly string _filePath;
    private readonly byte[] _entropy;

    public DpapiTokenStore(string directory, byte[]? additionalEntropy = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("A token store directory is required.", nameof(directory));
        }

        _filePath = Path.Combine(Path.GetFullPath(directory), "twitch.tokens.bin");
        _entropy = additionalEntropy ?? Encoding.UTF8.GetBytes("TwitchAutoTitler/v1/tokens");
    }

    public async Task<TwitchTokenSet?> LoadAsync(CancellationToken cancellationToken = default)
    {
        return await TryLoadFileAsync(_filePath, cancellationToken)
            ?? await TryLoadFileAsync($"{_filePath}.bak", cancellationToken);
    }

    private async Task<TwitchTokenSet?> TryLoadFileAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        byte[] cipherText;
        try
        {
            await using var stream = File.OpenRead(path);
            cipherText = await ReadAllAsync(stream, cancellationToken);
        }
        catch (IOException)
        {
            return null;
        }

        try
        {
            var plainText = ProtectedData.Unprotect(cipherText, _entropy, DataProtectionScope.CurrentUser);
            var tokenSet = JsonSerializer.Deserialize(plainText, CoreJsonContext.Default.TwitchTokenSet);
            return tokenSet is { AccessToken.Length: > 0 } ? tokenSet : null;
        }
        catch (CryptographicException)
        {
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
        var plainText = JsonSerializer.SerializeToUtf8Bytes(tokenSet, CoreJsonContext.Default.TwitchTokenSet);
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

