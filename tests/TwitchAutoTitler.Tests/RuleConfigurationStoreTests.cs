using TwitchAutoTitler.Core;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class RuleConfigurationStoreTests
{
    [Fact]
    public async Task FirstSaveCreatesAValidatedRecoveryCopy()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"titler-store-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "rules.json");
        try
        {
            var store = new RuleConfigurationStore();
            await store.SaveAsync(path, Rules("first.exe", "First"));

            var backup = await store.LoadAsync($"{path}.bak");
            Assert.Equal("first.exe", Assert.Single(backup.Mappings).ExecutableIdentity);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SavingRecoveredRulesKeepsKnownGoodBackupWhenPrimaryIsCorrupt()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"titler-store-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "rules.json");
        try
        {
            var store = new RuleConfigurationStore();
            await store.SaveAsync(path, Rules("first.exe", "First"));
            await store.SaveAsync(path, Rules("second.exe", "Second"));
            await File.WriteAllTextAsync(path, "{ corrupt primary");

            var recovered = await store.LoadAsync($"{path}.bak");
            Assert.Equal("first.exe", Assert.Single(recovered.Mappings).ExecutableIdentity);
            await store.SaveAsync(path, recovered with { AutomationEnabled = false });

            await File.WriteAllTextAsync(path, "{ corrupt again");
            var afterSecondFailure = await store.LoadAsync($"{path}.bak");
            Assert.Equal("first.exe", Assert.Single(afterSecondFailure.Mappings).ExecutableIdentity);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task PrimaryReplacementFailureLeavesAValidBackup()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"titler-store-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "rules.json");
        Directory.CreateDirectory(path);
        try
        {
            var store = new RuleConfigurationStore();

            await Assert.ThrowsAnyAsync<UnauthorizedAccessException>(() => store.SaveAsync(path, Rules("first.exe", "First")));

            var backup = await store.LoadAsync($"{path}.bak");
            Assert.Equal("first.exe", Assert.Single(backup.Mappings).ExecutableIdentity);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static AutomationRules Rules(string identity, string displayName) => new()
    {
        AutomationEnabled = true,
        Mappings = new[] { new GameMapping(identity, displayName, "42", "Category") }
    };
}
