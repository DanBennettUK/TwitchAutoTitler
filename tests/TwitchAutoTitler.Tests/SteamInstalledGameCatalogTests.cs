using TwitchAutoTitler.Infrastructure;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class SteamInstalledGameCatalogTests
{
    [Fact]
    public void FindsExecutableInsideInstalledSteamGameAndUsesManifestTitle()
    {
        using var steamLibrary = new TemporaryDirectory();
        var gameDirectory = Path.Combine(steamLibrary.Path, "steamapps", "common", "Example Game");
        Directory.CreateDirectory(Path.Combine(gameDirectory, "Binaries", "Win64"));
        File.WriteAllText(Path.Combine(steamLibrary.Path, "steamapps", "appmanifest_12345.acf"), """
            "AppState"
            {
                "appid" "12345"
                "name" "Trusted Steam Title"
                "installdir" "Example Game"
            }
            """);

        var catalog = new SteamInstalledGameCatalog([steamLibrary.Path]);
        var game = catalog.FindGameForExecutable(Path.Combine(gameDirectory, "Binaries", "Win64", "game.exe"));

        Assert.NotNull(game);
        Assert.Equal("12345", game.AppId);
        Assert.Equal("Trusted Steam Title", game.Name);
    }

    [Fact]
    public void DoesNotMatchAnExecutableBesideAGameInstallDirectory()
    {
        using var steamLibrary = new TemporaryDirectory();
        var gameDirectory = Path.Combine(steamLibrary.Path, "steamapps", "common", "PUBG");
        Directory.CreateDirectory(gameDirectory);
        Directory.CreateDirectory(Path.Combine(steamLibrary.Path, "steamapps", "common", "PUBG2"));
        File.WriteAllText(Path.Combine(steamLibrary.Path, "steamapps", "appmanifest_578080.acf"), """
            "AppState"
            {
                "appid" "578080"
                "name" "PUBG: BATTLEGROUNDS"
                "installdir" "PUBG"
            }
            """);

        var catalog = new SteamInstalledGameCatalog([steamLibrary.Path]);
        var game = catalog.FindGameForExecutable(Path.Combine(steamLibrary.Path, "steamapps", "common", "PUBG2", "browser.exe"));

        Assert.Null(game);
    }

    [Fact]
    public void IgnoresSteamManifestWithInstallTraversal()
    {
        using var steamLibrary = new TemporaryDirectory();
        var outsideDirectory = Path.Combine(steamLibrary.Path, "steamapps", "outside");
        Directory.CreateDirectory(outsideDirectory);
        Directory.CreateDirectory(Path.Combine(steamLibrary.Path, "outside"));
        File.WriteAllText(Path.Combine(steamLibrary.Path, "steamapps", "appmanifest_9.acf"), """
            "AppState"
            {
                "appid" "9"
                "name" "Invalid"
                "installdir" "..\\outside"
            }
            """);

        var catalog = new SteamInstalledGameCatalog([steamLibrary.Path]);

        Assert.Null(catalog.FindGameForExecutable(Path.Combine(outsideDirectory, "unrelated.exe")));
    }

    [Fact]
    public void DiscoversSteamGameInstalledAfterStartupOnceRefreshCooldownElapses()
    {
        using var steamLibrary = new TemporaryDirectory();
        Directory.CreateDirectory(Path.Combine(steamLibrary.Path, "steamapps", "common"));
        var clock = new FakeClock();
        var catalog = new SteamInstalledGameCatalog([steamLibrary.Path], clock);

        var newGameDir = Path.Combine(steamLibrary.Path, "steamapps", "common", "New Install");
        var newGameExe = Path.Combine(newGameDir, "NewInstall.exe");
        Assert.Null(catalog.FindGameForExecutable(newGameExe));

        Directory.CreateDirectory(newGameDir);
        File.WriteAllText(Path.Combine(steamLibrary.Path, "steamapps", "appmanifest_77777.acf"), """
            "AppState"
            {
                "appid" "77777"
                "name" "Newly Installed Game"
                "installdir" "New Install"
            }
            """);

        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Null(catalog.FindGameForExecutable(newGameExe));

        clock.Advance(TimeSpan.FromSeconds(6));
        var discovered = catalog.FindGameForExecutable(newGameExe);
        Assert.NotNull(discovered);
        Assert.Equal("77777", discovered.AppId);
        Assert.Equal("Newly Installed Game", discovered.Name);
    }

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan delta) => _now += delta;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "twitch-auto-titler-steam-test", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
