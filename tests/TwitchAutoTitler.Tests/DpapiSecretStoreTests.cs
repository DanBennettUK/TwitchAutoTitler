using System.Text;
using TwitchAutoTitler.Infrastructure;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class DpapiSecretStoreTests
{
    [Fact]
    public void CurrentUserSecretRoundTripsWithoutWritingPlaintext()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"twitch-autotitler-secret-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "secret.bin");
            var store = new DpapiSecretStore(path, "test-purpose");
            store.Save("obs-password-value");

            Assert.Equal("obs-password-value", store.Load());
            Assert.True(File.Exists(path));
            Assert.DoesNotContain("obs-password-value", Encoding.UTF8.GetString(File.ReadAllBytes(path)),
                StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void EmptySecretDeletesStoredValueAndCorruptDataIsIgnored()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"twitch-autotitler-secret-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "secret.bin");
            var store = new DpapiSecretStore(path, "test-purpose");
            store.Save("value");
            store.Save(null);
            Assert.False(File.Exists(path));
            Assert.Null(store.Load());

            File.WriteAllBytes(path, [1, 2, 3, 4]);
            Assert.Null(store.Load());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
