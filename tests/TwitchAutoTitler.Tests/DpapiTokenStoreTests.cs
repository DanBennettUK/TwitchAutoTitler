using System.Text;
using TwitchAutoTitler.Core;
using TwitchAutoTitler.Infrastructure;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class DpapiTokenStoreTests
{
    [Fact]
    public async Task TokensRoundTripWithoutPlaintextOnDisk()
    {
        await WithStore(async (store, directory) =>
        {
            var fixture = Fixture();
            await store.SaveAsync(fixture);
            var restored = await store.LoadAsync();
            Assert.NotNull(restored);
            Assert.Equal(fixture.AccessToken, restored.AccessToken);
            Assert.Equal(fixture.RefreshToken, restored.RefreshToken);
            Assert.Equal(fixture.Scopes, restored.Scopes);
            var ciphertext = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Path.Combine(directory, "twitch.tokens.bin")));
            Assert.DoesNotContain(fixture.AccessToken, ciphertext);
            Assert.DoesNotContain(fixture.RefreshToken!, ciphertext);
        });
    }

    [Fact]
    public async Task SignOutDeletesBothTokenCopies()
    {
        await WithStore(async (store, directory) =>
        {
            await store.SaveAsync(Fixture());
            await store.SaveAsync(Fixture() with { AccessToken = "second-fixture-token" });
            Assert.True(File.Exists(Path.Combine(directory, "twitch.tokens.bin.bak")));
            await store.DeleteAsync();
            Assert.Null(await store.LoadAsync());
            Assert.Empty(Directory.GetFiles(directory));
        });
    }

    [Fact]
    public async Task CorruptCiphertextDoesNotBecomeAConnectedSession()
    {
        await WithStore(async (store, directory) =>
        {
            await File.WriteAllBytesAsync(Path.Combine(directory, "twitch.tokens.bin"), [1, 2, 3, 4]);
            Assert.Null(await store.LoadAsync());
        });
    }

    [Fact]
    public async Task CorruptPrimaryTokenFileRecoversFromValidBackup()
    {
        await WithStore(async (store, directory) =>
        {
            var initial = Fixture();
            var updated = initial with { AccessToken = "second-fixture-token-not-a-credential" };
            await store.SaveAsync(initial);
            await store.SaveAsync(updated);

            await File.WriteAllBytesAsync(Path.Combine(directory, "twitch.tokens.bin"), [1, 2, 3, 4]);
            var recovered = await store.LoadAsync();

            Assert.NotNull(recovered);
            Assert.Equal(initial.AccessToken, recovered.AccessToken);
            Assert.Equal(initial.RefreshToken, recovered.RefreshToken);
        });
    }

    private static TwitchTokenSet Fixture() => new("fixture-access-token-not-a-credential", "fixture-refresh-token-not-a-credential",
        3600, ["channel:manage:broadcast"], DateTimeOffset.UtcNow);
    private static async Task WithStore(Func<DpapiTokenStore, string, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "titler-token-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try { await test(new DpapiTokenStore(directory), directory); }
        finally { Directory.Delete(directory, true); }
    }
}
