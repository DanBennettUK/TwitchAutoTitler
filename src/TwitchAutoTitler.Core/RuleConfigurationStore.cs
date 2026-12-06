using System.Text.Json;

namespace TwitchAutoTitler.Core;

public sealed class RuleConfigurationStore
{
    public async Task<AutomationRules> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(path);
        var rules = await JsonSerializer.DeserializeAsync(stream, CoreJsonContext.Default.AutomationRules, cancellationToken)
                    ?? throw new InvalidDataException("Configuration is empty.");
        var errors = RuleValidation.Validate(rules);
        if (errors.Count > 0)
        {
            throw new InvalidDataException(string.Join(" ", errors));
        }

        return rules with { Pin = null };
    }

    public async Task SaveAsync(
        string path,
        AutomationRules rules,
        CancellationToken cancellationToken = default)
    {
        var errors = RuleValidation.Validate(rules);
        if (errors.Count > 0)
        {
            throw new InvalidDataException(string.Join(" ", errors));
        }

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)
                        ?? throw new ArgumentException("Configuration path has no directory.", nameof(path));
        Directory.CreateDirectory(directory);

        var temporaryPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        var backupPath = $"{fullPath}.bak";
        var temporaryBackupPath = $"{backupPath}.{Guid.NewGuid():N}.tmp";
        var persistedRules = rules with { Pin = null };
        try
        {
            await WriteRulesAsync(temporaryPath, persistedRules, cancellationToken);

            var primaryIsValid = await IsValidConfigurationAsync(fullPath, cancellationToken);
            var backupIsValid = await IsValidConfigurationAsync(backupPath, cancellationToken);
            if (primaryIsValid)
            {
                File.Copy(fullPath, temporaryBackupPath, overwrite: false);
                if (!await IsValidConfigurationAsync(temporaryBackupPath, cancellationToken))
                {
                    throw new InvalidDataException("The existing rules file could not be copied as a valid backup.");
                }

                File.Move(temporaryBackupPath, backupPath, overwrite: true);
            }
            else if (!backupIsValid)
            {
                await WriteRulesAsync(temporaryBackupPath, persistedRules, cancellationToken);
                if (!await IsValidConfigurationAsync(temporaryBackupPath, cancellationToken))
                {
                    throw new InvalidDataException("The new rules could not be staged as a valid backup.");
                }

                File.Move(temporaryBackupPath, backupPath, overwrite: true);
            }

            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }

            if (File.Exists(temporaryBackupPath))
            {
                File.Delete(temporaryBackupPath);
            }
        }
    }

    private static async Task WriteRulesAsync(
        string path,
        AutomationRules rules,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 4096, FileOptions.WriteThrough);
        await JsonSerializer.SerializeAsync(stream, rules, CoreJsonContext.Default.AutomationRules, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private async Task<bool> IsValidConfigurationAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            _ = await LoadAsync(path, cancellationToken);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return false;
        }
    }
}

