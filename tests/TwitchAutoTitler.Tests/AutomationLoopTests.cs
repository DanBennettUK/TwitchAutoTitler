using TwitchAutoTitler.Core;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class AutomationLoopTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 16, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TickWithoutRulesDoesNothing()
    {
        var (loop, writer, _) = await CreateLoop(withRules: false);

        await loop.TickOnceAsync();

        Assert.Equal(0, writer.WriteCount);
    }

    [Fact]
    public async Task MissingFirstRunRulesCreateDisarmedConfigurationForPreview()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"titler-first-run-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "rules.json");
        try
        {
            var (loop, writer, _) = await CreateLoop(withRules: false, rulesPathOverride: path);

            await loop.ReloadRulesAsync();
            await loop.TickOnceAsync();

            Assert.NotNull(loop.CurrentRules);
            Assert.False(loop.CurrentRules!.AutomationEnabled);
            Assert.True(File.Exists(path));
            Assert.True(File.Exists($"{path}.bak"));
            Assert.Equal(0, writer.WriteCount);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task TickWithoutSessionDoesNothing()
    {
        var (loop, writer, _) = await CreateLoop(withRules: true, connectedSession: false);
        var ticks = new List<RuntimeTickResult>();
        loop.TickCompleted += (result, _) => ticks.Add(result);

        await loop.TickOnceAsync();

        Assert.Equal(0, writer.WriteCount);
        var tick = Assert.Single(ticks);
        Assert.Equal(DecisionReason.TwitchUnavailable, tick.Evaluation.Decision.Reason);
        Assert.Equal("1", tick.Evaluation.Decision.CategoryId);
        Assert.Single(tick.Evaluation.Candidates);
        Assert.Single(tick.Processes ?? Array.Empty<ProcessObservation>());
    }

    [Fact]
    public async Task SignOutThroughLoopClearsSessionBeforeNextTick()
    {
        var (loop, session) = await CreateSignOutLoop();

        await loop.SignOutAsync();

        Assert.False(session.IsConnected);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("disable")]
    [InlineData("signout")]
    public async Task StopCommandCancelsBlockedObservationBeforeAnyWrite(string command)
    {
        var (loop, writer, twitch, session) = await CreateStopCommandLoop();
        await loop.ReloadRulesAsync();
        twitch.BlockObservation = true;

        var tick = loop.TickOnceAsync();
        await twitch.ObservationStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        switch (command)
        {
            case "pause":
                await loop.SetPausedAsync(true);
                Assert.True(loop.CurrentRules!.Paused);
                break;
            case "disable":
                await loop.SetAutomationEnabledAsync(false);
                Assert.False(loop.CurrentRules!.AutomationEnabled);
                break;
            case "signout":
                await loop.SignOutAsync();
                Assert.False(session.IsConnected);
                break;
        }

        await tick;
        Assert.Equal(0, writer.WriteCount);
    }

    [Fact]
    public async Task FailedDisableSaveLeavesAutomationDisarmedInMemory()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"titler-save-failure-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var rulesPath = Path.Combine(directory, "rules.json");
        await new RuleConfigurationStore().SaveAsync(rulesPath, new AutomationRules
        {
            AutomationEnabled = true
        });
        try
        {
            var (loop, _, _) = await CreateLoop(withRules: false, rulesPathOverride: rulesPath);
            await loop.ReloadRulesAsync();
            File.Delete(rulesPath);
            Directory.CreateDirectory(rulesPath);

            await Assert.ThrowsAnyAsync<UnauthorizedAccessException>(
                () => loop.SetAutomationEnabledAsync(false));

            Assert.False(loop.CurrentRules!.AutomationEnabled);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SafetyToggleDoesNotRetryRejectedCategory()
    {
        var (loop, writer, _) = await CreateLoop(withRules: true, connectedSession: true);
        writer.ThrowInvalidMapping = true;
        var ticks = new List<RuntimeTickResult>();
        loop.TickCompleted += (result, _) => ticks.Add(result);

        await loop.TickOnceAsync();
        ((SettableTime)loopTime!).SetUtcNow(Start.AddSeconds(15));
        await loop.TickOnceAsync();

        Assert.Equal(UpdateOutcome.FailedInvalidMapping, ticks[1].Update?.Outcome);

        await loop.SetPausedAsync(true);
        await loop.SetPausedAsync(false);
        await loop.TickOnceAsync();

        Assert.Equal(DecisionReason.UnknownCategory, ticks[2].Evaluation.Decision.Reason);
        Assert.Equal(1, writer.WriteCount);
    }

    [Fact]
    public async Task TickWithRulesAndSessionRunsAndAdvancesState()
    {
        var (loop, writer, twitch) = await CreateLoop(withRules: true, connectedSession: true);
        var ticks = new List<RuntimeTickResult>();
        loop.TickCompleted += (result, _) => ticks.Add(result);

        await loop.TickOnceAsync();

        var tick = Assert.Single(ticks);
        Assert.Equal(DecisionKind.Pending, tick.Evaluation.Decision.Kind);
        Assert.Equal(0, writer.WriteCount);
        Assert.NotNull(tick.State.Pending);
    }

    [Fact]
    public async Task InvalidRulesFileSurfacesRulesError()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"titler-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var rulesPath = Path.Combine(directory, "rules.json");
            await File.WriteAllTextAsync(rulesPath, "{ not valid json");
            var (loop, _, _) = await CreateLoop(withRules: false, rulesPathOverride: rulesPath);
            var errors = new List<string>();
            loop.RulesError += errors.Add;

            await loop.TickOnceAsync();

            var error = Assert.Single(errors);
            Assert.Contains("Couldn't open your saved rules", error);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CorruptRulesFileRecoversFromBackup()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"titler-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var rulesPath = Path.Combine(directory, "rules.json");
            var backupPath = $"{rulesPath}.bak";
            var rules = new AutomationRules
            {
                AutomationEnabled = true,
                Mappings = new[] { new GameMapping("game-a.exe", "Game A", "1", "Category 1") }
            };
            var store = new RuleConfigurationStore();
            await store.SaveAsync(rulesPath, rules);
            await store.SaveAsync(rulesPath, rules);
            Assert.True(File.Exists(backupPath));
            await File.WriteAllTextAsync(rulesPath, "{ corrupted");

            var (loop, _, _) = await CreateLoop(withRules: false, rulesPathOverride: rulesPath);
            var errors = new List<string>();
            var recoveries = new List<string>();
            loop.RulesError += errors.Add;
            loop.RulesRecovered += recoveries.Add;

            await loop.TickOnceAsync();

            var recovery = Assert.Single(recoveries);
            Assert.Contains("restored from a backup", recovery);
            Assert.Single(errors);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CorruptRulesWithoutBackupStaysUnloaded()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"titler-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var rulesPath = Path.Combine(directory, "rules.json");
            await File.WriteAllTextAsync(rulesPath, "{ corrupted");
            var (loop, _, _) = await CreateLoop(withRules: false, rulesPathOverride: rulesPath);
            var recoveries = new List<string>();
            loop.RulesRecovered += recoveries.Add;

            await loop.TickOnceAsync();

            Assert.Empty(recoveries);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CorruptBackupReportsBothFailures()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"titler-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var rulesPath = Path.Combine(directory, "rules.json");
            await File.WriteAllTextAsync(rulesPath, "{ corrupted");
            await File.WriteAllTextAsync($"{rulesPath}.bak", "{ also corrupted");
            var (loop, _, _) = await CreateLoop(withRules: false, rulesPathOverride: rulesPath);
            var errors = new List<string>();
            var recoveries = new List<string>();
            loop.RulesError += errors.Add;
            loop.RulesRecovered += recoveries.Add;

            await loop.TickOnceAsync();

            Assert.Empty(recoveries);
            Assert.Equal(2, errors.Count);
            Assert.Contains("the backup", errors[1]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task LoopSurvivesUnexpectedTickFailure()
    {
        var (loop, writer, _) = await CreateLoop(withRules: true, connectedSession: true, throwOnTick: true);
        var ticks = new List<RuntimeTickResult>();
        loop.TickCompleted += (result, _) => ticks.Add(result);

        await loop.TickOnceAsync();
        Assert.Equal(DecisionKind.Pending, ticks[0].Evaluation.Decision.Kind);

        ((SettableTime)loopTime!).SetUtcNow(Start.AddSeconds(15));
        await loop.TickOnceAsync();

        Assert.Equal(2, ticks.Count);
        var tick = ticks[1];
        Assert.Equal(DecisionKind.Blocked, tick.Evaluation.Decision.Kind);
        Assert.Contains("The category update failed", tick.Evaluation.Decision.Explanation);
        Assert.Equal(1, writer.WriteCount);
    }

    private static async Task<(AutomationLoop Loop, FakeWriter Writer, FakeTwitchSource Twitch)> CreateLoop(
        bool withRules,
        bool connectedSession = false,
        bool throwOnTick = false,
        string? rulesPathOverride = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"titler-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var rulesPath = rulesPathOverride ?? Path.Combine(directory, "rules.json");
        if (withRules)
        {
            var rules = new AutomationRules
            {
                AutomationEnabled = true,
                Mappings = new[] { new GameMapping("game-a.exe", "Game A", "1", "Category 1") }
            };
            await new RuleConfigurationStore().SaveAsync(rulesPath, rules);
        }

        var twitch = new FakeTwitchSource();
        var writer = new FakeWriter { ThrowOnWrite = throwOnTick };
        var session = new FakeSession(connectedSession);
        loopTime = new SettableTime(Start);
        var runtime = new AutomationRuntime(
            new FakeProcessSource(),
            new FakeObsSource(),
            twitch,
            new CategoryUpdateCoordinator(twitch, writer, RefreshNever),
            loopTime);
        var loop = new AutomationLoop(
            runtime, session, new RuleConfigurationStore(), rulesPath, TimeSpan.FromSeconds(2), loopTime);
        return (loop, writer, twitch);
    }

    private static async Task<(AutomationLoop Loop, FakeSession Session)> CreateSignOutLoop()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"titler-signout-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var rulesPath = Path.Combine(directory, "rules.json");
        await new RuleConfigurationStore().SaveAsync(rulesPath, new AutomationRules
        {
            AutomationEnabled = false
        });

        var session = new FakeSession(connected: true);
        var twitch = new FakeTwitchSource();
        var runtime = new AutomationRuntime(
            new FakeProcessSource(),
            new FakeObsSource(),
            twitch,
            new CategoryUpdateCoordinator(twitch, new FakeWriter(), RefreshNever));
        return (new AutomationLoop(runtime, session, new RuleConfigurationStore(), rulesPath), session);
    }

    private static async Task<(AutomationLoop Loop, FakeWriter Writer, FakeTwitchSource Twitch, FakeSession Session)> CreateStopCommandLoop()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"titler-stop-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var rulesPath = Path.Combine(directory, "rules.json");
        await new RuleConfigurationStore().SaveAsync(rulesPath, new AutomationRules
        {
            AutomationEnabled = true,
            Mappings = new[] { new GameMapping("game-a.exe", "Game A", "1", "Category 1") }
        });

        var twitch = new FakeTwitchSource();
        var writer = new FakeWriter();
        var session = new FakeSession(connected: true);
        var runtime = new AutomationRuntime(
            new FakeProcessSource(), new FakeObsSource(), twitch,
            new CategoryUpdateCoordinator(twitch, writer, RefreshNever));
        var loop = new AutomationLoop(runtime, session, new RuleConfigurationStore(), rulesPath);
        return (loop, writer, twitch, session);
    }

    private static Task<string?> RefreshNever(string _, CancellationToken __) =>
        Task.FromResult<string?>(null);

    private static SettableTime? loopTime;

    private sealed class SettableTime(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public void SetUtcNow(DateTimeOffset value) => _now = value;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class FakeSession : TwitchSession
    {
        public FakeSession(bool connected = false) : base(
            new FakeOAuth(), new FakeStore(), new TwitchTokenRefreshCoordinator(new FakeOAuth(), new FakeStore()),
            new[] { "channel:manage:broadcast" })
        {
            if (connected)
            {
                SetConnected("token", "42");
            }
        }

        public void SetConnected(string token, string broadcasterId)
        {
            AccessToken = token;
            BroadcasterId = broadcasterId;
        }
    }

    private sealed class FakeOAuth : ITwitchOAuthClient
    {
        public Task<TwitchDeviceCode> RequestDeviceCodeAsync(
            IReadOnlyCollection<string> scopes, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<TwitchTokenSet> ExchangeDeviceCodeAsync(string deviceCode, IReadOnlyCollection<string> scopes, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<TwitchTokenSet> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<TwitchTokenValidation> ValidateAsync(string accessToken, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeStore : ITwitchTokenStore
    {
        public Task<TwitchTokenSet?> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<TwitchTokenSet?>(null);

        public Task SaveAsync(TwitchTokenSet tokenSet, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task DeleteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeProcessSource : IProcessObservationProvider
    {
        private readonly ProcessInstanceKey _instance = new("game-a.exe", 10, Start.AddSeconds(-1));

        public ValueTask<IReadOnlyList<ProcessObservation>> ObserveAsync(
            DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<ProcessObservation>>(
                new[] { new ProcessObservation(_instance, observedAtUtc, true, true) });
    }

    private sealed class FakeObsSource : IObsObservationProvider
    {
        public ValueTask<ObsObservation> ObserveAsync(
            DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ObsObservation(
                observedAtUtc, true, true, false, "Program", null,
                new[] { new ObsSceneObservation("Program", true, false, Array.Empty<ObsSourceObservation>()) }));
    }

    private sealed class FakeTwitchSource : ITwitchObservationProvider, ITwitchApiReader
    {
        public bool BlockObservation { get; set; }

        public TaskCompletionSource ObservationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<TwitchObservation> ObserveAsync(
            DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default) =>
            ObserveCoreAsync(observedAtUtc, cancellationToken);

        private async ValueTask<TwitchObservation> ObserveCoreAsync(
            DateTimeOffset observedAtUtc, CancellationToken cancellationToken)
        {
            if (BlockObservation)
            {
                ObservationStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return new TwitchObservation(observedAtUtc, true, true, true, "old", "Old Category");
        }

        public Task<TwitchChannel?> GetChannelAsync(
            string accessToken, string broadcasterId, CancellationToken cancellationToken = default) =>
            Task.FromResult<TwitchChannel?>(new TwitchChannel(
                broadcasterId, "streamer", "Streamer", "old", "Old Category", "T", "en", 0, null));

        public Task<TwitchLiveStream?> GetLiveStreamAsync(
            string accessToken, string broadcasterId, CancellationToken cancellationToken = default) =>
            Task.FromResult<TwitchLiveStream?>(new TwitchLiveStream(
                "s", broadcasterId, "old", "Old", "live", "T", 1, Start, "en"));

        public Task<IReadOnlyList<TwitchCategory>> SearchCategoriesAsync(
            string accessToken, string query, int first = 20, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TwitchCategory>>(Array.Empty<TwitchCategory>());
    }

    private sealed class FakeWriter : ITwitchCategoryWriter
    {
        public int WriteCount { get; private set; }

        public bool ThrowOnWrite { get; init; }

        public bool ThrowInvalidMapping { get; set; }

        public Task UpdateCategoryAsync(
            string accessToken, string broadcasterId, string categoryId,
            CancellationToken cancellationToken = default)
        {
            WriteCount++;
            if (ThrowOnWrite)
            {
                throw new InvalidOperationException("simulated coordinator failure");
            }

            if (ThrowInvalidMapping)
            {
                throw new TwitchHttpException(400, "invalid category", null);
            }

            return Task.CompletedTask;
        }
    }
}
