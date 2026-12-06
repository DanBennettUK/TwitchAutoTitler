using System.Text.Json;
using TwitchAutoTitler.Bridge;
using TwitchAutoTitler.Core;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class NativePluginTests
{
    [Fact]
    public async Task NativeObservationExpiresEvenWhenWallClockMovesBackwards()
    {
        var clock = new Clock();
        var provider = new NativeObsProvider(clock);
        provider.Push(Frame());
        Assert.True((await provider.ObserveAsync(clock.GetUtcNow())).IsStreaming);
        clock.Elapsed = TimeSpan.FromSeconds(4);
        clock.UtcOffset = TimeSpan.FromHours(-1);
        var stale = await provider.ObserveAsync(clock.GetUtcNow());
        Assert.False(stale.IsConnected);
        Assert.False(stale.IsStreaming);
    }

    [Fact]
    public async Task ProfileSwitchAndMalformedFrameCloseTheObservationGate()
    {
        var provider = new NativeObsProvider();
        provider.Push(Frame());
        provider.Push(Frame() with { Suspended = true });
        Assert.False((await provider.ObserveAsync(DateTimeOffset.UtcNow)).IsConnected);
        provider.Push(Frame() with { Sources = null! });
        Assert.False((await provider.ObserveAsync(DateTimeOffset.UtcNow)).IsConnected);
    }

    [Fact]
    public async Task QueuedStopCannotBeReopenedByAnObsHeartbeat()
    {
        var provider = new NativeObsProvider();
        provider.Push(Frame());
        provider.HoldForCommand();
        provider.Push(Frame());
        Assert.False((await provider.ObserveAsync(DateTimeOffset.UtcNow)).IsStreaming);
        provider.ReleaseCommandHold();
        Assert.True((await provider.ObserveAsync(DateTimeOffset.UtcNow)).IsStreaming);
    }

    [Fact]
    public void IdenticalHeartbeatDoesNotResetGameStability()
    {
        var provider = new NativeObsProvider();
        Assert.True(provider.Push(Frame()));
        Assert.False(provider.Push(Frame()));
        Assert.True(provider.Push(Frame() with { ProgramScene = "Intermission" }));
        Assert.True(provider.Push(Frame() with { Sources = [new("capture", "game.exe", true, true, true, false)] }));
    }

    [Fact]
    public async Task CommandQueuePreservesOrderAndPersistsPause()
    {
        await WithHost(async host =>
        {
            Assert.True(host.Submit(new("pause", true)));
            Assert.True(host.Submit(new("pause", false)));
            Assert.True(host.Submit(new("pause", true)));
            await Wait(() => !host.Snapshot().Busy && host.Snapshot().Rules.Paused);
            Assert.True(host.Snapshot().Rules.Paused);
        });
    }

    [Fact]
    public async Task RulesEditsCannotArmAutomationAndInvalidRulesDoNotReplaceSavedRules()
    {
        await WithHost(async host =>
        {
            var rules = new AutomationRules { AutomationEnabled = true, Mappings = [new("game.exe", "Game", "42", "Game")] };
            host.Submit(new("rules", Rules: rules));
            await Wait(() => !host.Snapshot().Busy && host.Snapshot().Rules.Mappings.Count == 1);
            Assert.False(host.Snapshot().Rules.AutomationEnabled);
            host.Submit(new("rules", Rules: rules with { Mappings = [rules.Mappings[0], rules.Mappings[0]] }));
            await Wait(() => !host.Snapshot().Busy && host.Snapshot().Error.Length > 0);
            Assert.Single(host.Snapshot().Rules.Mappings);
        });
    }

    [Fact]
    public async Task RestartDisarmsAutomationAndClearsSessionPin()
    {
        var directory = NewDirectory();
        try
        {
            var first = new PluginHost(directory); first.Start();
            await Ready(first, directory);
            first.Submit(new("enable", true));
            first.Submit(new("pin", Id: "42", Name: "Game"));
            await Wait(() => !first.Snapshot().Busy && first.Snapshot().Rules.Pin is not null);
            Assert.True(first.Snapshot().Rules.AutomationEnabled);
            await first.StopAsync();
            var second = new PluginHost(directory); second.Start();
            try
            {
                await Ready(second, directory);
                Assert.False(second.Snapshot().Rules.AutomationEnabled);
                Assert.Null(second.Snapshot().Rules.Pin);
            }
            finally { await second.StopAsync(); }
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task BrokenRulesArePreservedForRepair()
    {
        var directory = NewDirectory();
        var path = Path.Combine(directory, "rules.json");
        await File.WriteAllTextAsync(path, "{ broken");
        var host = new PluginHost(directory); host.Start();
        try
        {
            await Wait(() => host.Snapshot().Error.Length > 0);
            Assert.Equal("{ broken", await File.ReadAllTextAsync(path));
            Assert.False(host.Snapshot().Rules.AutomationEnabled);
        }
        finally { await host.StopAsync(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task UnconnectedSearchFailsWithoutCredentialsAndSnapshotContainsNoTokens()
    {
        await WithHost(async host =>
        {
            host.Submit(new("search", Text: "Game"));
            await Wait(() => !host.Snapshot().Busy && host.Snapshot().Error.Length > 0);
            Assert.Contains("Connect your Twitch account", host.Snapshot().Error);
            var json = JsonSerializer.Serialize(host.Snapshot(), BridgeJsonContext.Default.PluginSnapshot);
            Assert.DoesNotContain("AccessToken", json);
            Assert.DoesNotContain("RefreshToken", json);
            Assert.DoesNotContain("DeviceCode", json);
        });
    }

    [Fact]
    public async Task UserSettingsCannotOverridePublisherTwitchRegistration()
    {
        var directory = NewDirectory();
        var oldSetting = Path.Combine(directory, "client-id.txt");
        await File.WriteAllTextAsync(oldSetting, "user-supplied-client-id");
        var host = new PluginHost(directory);
        host.Start();
        try
        {
            await Ready(host, directory);
            Assert.False(host.Snapshot().TwitchConfigured);
            host.Submit(new("sign_in"));
            await Wait(() => !host.Snapshot().Busy && host.Snapshot().Error.Length > 0);
            Assert.Contains("isn't available in this build", host.Snapshot().Error);
            Assert.Equal("user-supplied-client-id", await File.ReadAllTextAsync(oldSetting));
        }
        finally { await host.StopAsync(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task PublisherClientIdConfiguresTwitchWithoutUserSettings()
    {
        var directory = NewDirectory();
        var host = new PluginHost(directory, "publisherclient123");
        host.Start();
        try
        {
            await Ready(host, directory);
            Assert.True(host.Snapshot().TwitchConfigured);
            Assert.False(File.Exists(Path.Combine(directory, "client-id.txt")));
        }
        finally { await host.StopAsync(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task ShutdownRejectsNewCommands()
    {
        var directory = NewDirectory();
        var host = new PluginHost(directory); host.Start();
        await Ready(host, directory);
        await host.StopAsync();
        Assert.False(host.Submit(new("enable", true)));
        await host.StopAsync();
        Directory.Delete(directory, true);
    }

    [Fact]
    public async Task SnapshotEvaluatesInjectedProcessWithoutSerializingSystemProcessPaths()
    {
        var directory = NewDirectory();
        const string gameExe = @"C:\Games\Example\ExampleGame.exe";
        var systemExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "svchost.exe");
        var fakeProcesses = new FakeProcessProvider([gameExe, systemExe]);
        var host = new PluginHost(directory, processProvider: fakeProcesses);
        host.Start();
        try
        {
            await Ready(host, directory);
            host.Observe(Frame());
            var rules = new AutomationRules
            {
                Mappings = [new(gameExe, "Example Game", "42", "Example Category")]
            };
            Assert.True(host.Submit(new("rules", Rules: rules)));
            await Wait(() =>
            {
                host.Observe(Frame());
                return !host.Snapshot().Busy && host.Snapshot().ProposedCategory == "Example Category";
            });

            var snapshot = host.Snapshot();
            Assert.Equal([gameExe], snapshot.Processes);
            Assert.DoesNotContain(snapshot.Processes, path => path.Contains("svchost", StringComparison.OrdinalIgnoreCase));
            Assert.NotEmpty(snapshot.History);
        }
        finally
        {
            await host.StopAsync();
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ManualNonSteamMappingRemainsEnabledAcrossRestartWhileDisabledStaysDisabled()
    {
        var directory = NewDirectory();
        try
        {
            var first = new PluginHost(directory);
            first.Start();
            await Ready(first, directory);
            var manualRules = new AutomationRules
            {
                Mappings =
                [
                    new(@"C:\Games\Rockstar\GTA6.exe", "Grand Theft Auto VI", "999", "Grand Theft Auto VI", Enabled: true),
                    new(@"C:\Tools\Utility.exe", "Utility", "100", "Software and Game Development", Enabled: false)
                ]
            };
            Assert.True(first.Submit(new("rules", Rules: manualRules)));
            await Wait(() => !first.Snapshot().Busy && first.Snapshot().Rules.Mappings.Count == 2);
            await first.StopAsync();

            var second = new PluginHost(directory);
            second.Start();
            try
            {
                await Ready(second, directory);
                var reloaded = second.Snapshot().Rules.Mappings;
                Assert.Equal(2, reloaded.Count);
                Assert.True(reloaded.Single(m => m.DisplayName == "Grand Theft Auto VI").Enabled);
                Assert.False(reloaded.Single(m => m.DisplayName == "Utility").Enabled);
            }
            finally
            {
                await second.StopAsync();
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData("Grand Theft Auto V Enhanced", "Grand Theft Auto V")]
    [InlineData("Cyberpunk 2077: Ultimate Edition", "Cyberpunk 2077")]
    [InlineData("Horizon Zero Dawn™ Remastered", "Horizon Zero Dawn")]
    [InlineData("DEATH STRANDING DIRECTOR'S CUT", "DEATH STRANDING")]
    [InlineData("ELDEN RING™", "ELDEN RING")]
    [InlineData("PUBG: BATTLEGROUNDS", "PUBG: BATTLEGROUNDS")]
    public void StripEditionSuffixResolvesBaseTitleWithoutOverstripping(string rawTitle, string expectedBase)
    {
        Assert.Equal(expectedBase, PluginHost.StripEditionSuffix(rawTitle));
    }

    private static ObsInput Frame() => new(true, true, "Game", "Preview", []);
    private static string NewDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "titler-plugin-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path); return path;
    }
    private static async Task WithHost(Func<PluginHost, Task> test)
    {
        var directory = NewDirectory(); var host = new PluginHost(directory); host.Start();
        try { await Ready(host, directory); await test(host); }
        finally { await host.StopAsync(); Directory.Delete(directory, true); }
    }
    private static Task Ready(PluginHost host, string directory) => Wait(() => File.Exists(Path.Combine(directory, "rules.json"))
        && host.Snapshot().Status != "Starting local preview…");
    private static async Task Wait(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!condition()) await Task.Delay(20, timeout.Token);
    }
    private sealed class Clock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public TimeSpan UtcOffset { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 9, 24, 0, 0, 0, TimeSpan.Zero) + UtcOffset;
    }

    private sealed class FakeProcessProvider(IReadOnlyList<string> executablePaths) : IProcessObservationProvider
    {
        private static readonly DateTimeOffset StartedAt = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

        public ValueTask<IReadOnlyList<ProcessObservation>> ObserveAsync(
            DateTimeOffset observedAtUtc,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<ProcessObservation>>(
                executablePaths.Select((path, idx) => new ProcessObservation(
                    new ProcessInstanceKey(path, 4242 + idx, StartedAt),
                    observedAtUtc,
                    IsRunning: true,
                    IsForeground: idx == 0,
                    DisplayName: Path.GetFileNameWithoutExtension(path))).ToArray());
    }
}
