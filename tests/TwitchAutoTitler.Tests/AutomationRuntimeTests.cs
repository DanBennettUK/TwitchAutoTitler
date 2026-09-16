using TwitchAutoTitler.Core;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class AutomationRuntimeTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 16, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task BlockedDecisionPerformsNoWrite()
    {
        var twitch = new FakeTwitchProvider(currentCategoryId: "old");
        var runtime = CreateRuntime(twitch, out var writer, out _);
        var rules = Rules(Mapping("game-a", "A", "1")) with { Paused = true };

        var result = await runtime.TickAsync(rules, DecisionState.Empty, "access", "42");

        Assert.Equal(DecisionKind.Blocked, result.Evaluation.Decision.Kind);
        Assert.Equal(DecisionReason.Paused, result.Evaluation.Decision.Reason);
        Assert.Null(result.Update);
        Assert.Equal(0, writer.WriteCount);
    }

    [Fact]
    public async Task RecommendChangeExecutesWriteAndRecordsAutomaticChange()
    {
        // The fake server applies the write: readback after the write reports "1".
        var twitch = new FakeTwitchProvider(currentCategoryId: "old") { PostWriteCategoryId = "1" };
        var runtime = CreateRuntime(twitch, out var writer, out var time);
        var rules = Rules(Mapping("game-a", "A", "1"));
        var state = DecisionState.Empty with { LastObservedCategoryId = "old" };

        var pending = await runtime.TickAsync(rules, state, "access", "42");
        Assert.Equal(DecisionKind.Pending, pending.Evaluation.Decision.Kind);
        Assert.Null(pending.Update);

        time.SetUtcNow(Start.AddSeconds(15));
        var result = await runtime.TickAsync(rules, pending.State, "access", "42");

        Assert.Equal(DecisionKind.RecommendChange, result.Evaluation.Decision.Kind);
        Assert.NotNull(result.Update);
        Assert.Equal(UpdateOutcome.Confirmed, result.Update!.Outcome);
        Assert.Equal(1, writer.WriteCount);
        Assert.Equal("1", result.State.LastAutomaticCategoryId);
        Assert.Equal(Start.AddSeconds(15), result.State.LastAutomaticChangeAtUtc);
        Assert.Equal("1", result.State.LastObservedCategoryId);
        Assert.False(result.State.OwnWriteInFlight);
        Assert.False(result.State.ManualHold);
    }

    [Fact]
    public async Task ConfirmedWriteStartsCooldownForNextTick()
    {
        // The fake server applies the write: readback after the write reports "1".
        var twitch = new FakeTwitchProvider(currentCategoryId: "old") { PostWriteCategoryId = "1" };
        var processProvider = new FakeProcessProvider();
        var writer = new FakeCategoryWriter();
        var time = new FakeTimeProvider(Start);
        writer.Observer = twitch;
        var runtime = new AutomationRuntime(
            processProvider, new FakeObsProvider(), twitch,
            new CategoryUpdateCoordinator(twitch, writer, RefreshNever, time), time);
        var rules = Rules(Mapping("game-a", "A", "1"), Mapping("game-b", "B", "2", priority: 1));
        var state = DecisionState.Empty with { LastObservedCategoryId = "old" };

        var pending = await runtime.TickAsync(rules, state, "access", "42");
        time.SetUtcNow(Start.AddSeconds(15));
        var confirmed = await runtime.TickAsync(rules, pending.State, "access", "42");
        Assert.Equal(UpdateOutcome.Confirmed, confirmed.Update!.Outcome);

        // Game B (higher priority) launches after the write: it now wins and wants
        // category "2", so the next tick must be blocked by the cooldown, not skipped.
        processProvider.IncludeGameB = true;
        time.SetUtcNow(Start.AddSeconds(16));
        var second = await runtime.TickAsync(rules, confirmed.State, "access", "42");

        Assert.Equal(DecisionKind.Blocked, second.Evaluation.Decision.Kind);
        Assert.Equal(DecisionReason.Cooldown, second.Evaluation.Decision.Reason);
        Assert.Null(second.Update);
        Assert.Equal(1, writer.WriteCount);
    }

    [Fact]
    public async Task ProviderFailureBlocksAndDropsPendingWithoutWrite()
    {
        var twitch = new FakeTwitchProvider(currentCategoryId: "old") { ThrowOnObserve = true };
        var runtime = CreateRuntime(twitch, out var writer, out _);
        var pending = new PendingCandidate("1", "A", new ProcessInstanceKey("game-a", 10, Start), Start);
        var state = DecisionState.Empty with { Pending = pending, LastObservedCategoryId = "old" };

        var result = await runtime.TickAsync(Rules(Mapping("game-a", "A", "1")), state, "access", "42");

        Assert.Equal(DecisionKind.Blocked, result.Evaluation.Decision.Kind);
        Assert.Null(result.Update);
        Assert.Null(result.State.Pending);
        Assert.False(result.State.OwnWriteInFlight);
        Assert.Equal(0, writer.WriteCount);
    }

    [Fact]
    public async Task WriteInFlightPreventsStaleFollowUpWrite()
    {
        var twitch = new FakeTwitchProvider(currentCategoryId: "old");
        var runtime = CreateRuntime(twitch, out var writer, out var time);
        var rules = Rules(Mapping("game-a", "A", "1"));
        var state = DecisionState.Empty with { LastObservedCategoryId = "old" };

        var pending = await runtime.TickAsync(rules, state, "access", "42");
        var inFlightState = pending.State with { OwnWriteInFlight = true };
        time.SetUtcNow(Start.AddSeconds(15));

        var result = await runtime.TickAsync(rules, inFlightState, "access", "42");

        Assert.Equal(DecisionKind.Blocked, result.Evaluation.Decision.Kind);
        Assert.Null(result.Update);
        Assert.Equal(0, writer.WriteCount);
        // The in-flight marker is preserved so the engine's external-change
        // detection does not misread our own write as a manual edit.
        Assert.True(result.State.OwnWriteInFlight);
    }

    [Fact]
    public async Task UncertainWriteEntersManualHoldInRuntimeState()
    {
        var twitch = new FakeTwitchProvider(currentCategoryId: "old") { PostWriteCategoryId = "999" };
        var runtime = CreateRuntime(twitch, out var writer, out var time);
        var rules = Rules(Mapping("game-a", "A", "1"));
        var state = DecisionState.Empty with { LastObservedCategoryId = "old" };
        writer.ThrowTransportOnWrite = true;

        var pending = await runtime.TickAsync(rules, state, "access", "42");
        time.SetUtcNow(Start.AddSeconds(15));
        var result = await runtime.TickAsync(rules, pending.State, "access", "42");

        Assert.NotNull(result.Update);
        Assert.Equal(UpdateOutcome.FailedHoldRequired, result.Update!.Outcome);
        Assert.True(result.State.ManualHold);
        Assert.False(result.State.OwnWriteInFlight);
        Assert.Equal(1, writer.WriteCount);
    }

    [Fact]
    public async Task AlreadyCurrentRefreshesBaselineWithoutCooldown()
    {
        var twitch = new FakeTwitchProvider(currentCategoryId: "1");
        var runtime = CreateRuntime(twitch, out var writer, out _);
        var rules = Rules(Mapping("game-a", "A", "1"));
        var state = DecisionState.Empty with { LastObservedCategoryId = "1" };

        var result = await runtime.TickAsync(rules, state, "access", "42");

        Assert.Equal(DecisionKind.NoAction, result.Evaluation.Decision.Kind);
        Assert.Equal(DecisionReason.AlreadyCurrent, result.Evaluation.Decision.Reason);
        Assert.Null(result.Update);
        Assert.Equal(0, writer.WriteCount);
        Assert.Null(result.State.LastAutomaticChangeAtUtc);
    }

    [Fact]
    public async Task CoordinatorExceptionClearsInFlightAndBlocks()
    {
        var twitch = new FakeTwitchProvider(currentCategoryId: "old");
        var runtime = CreateRuntime(twitch, out var writer, out var time);
        var rules = Rules(Mapping("game-a", "A", "1"));
        var state = DecisionState.Empty with { LastObservedCategoryId = "old" };
        writer.ThrowOnWrite = true;

        var pending = await runtime.TickAsync(rules, state, "access", "42");
        time.SetUtcNow(Start.AddSeconds(15));
        var result = await runtime.TickAsync(rules, pending.State, "access", "42");

        Assert.Equal(DecisionKind.Blocked, result.Evaluation.Decision.Kind);
        Assert.Null(result.Update);
        Assert.False(result.State.OwnWriteInFlight);
        Assert.Null(result.State.Pending);
    }

    private static AutomationRuntime CreateRuntime(
        FakeTwitchProvider twitch,
        out FakeCategoryWriter writer,
        out FakeTimeProvider time)
    {
        writer = new FakeCategoryWriter();
        time = new FakeTimeProvider(Start);
        // Writes must be visible to the fake Twitch provider so the coordinator's
        // readback observes the new category, like a real server would.
        writer.Observer = twitch;
        return new AutomationRuntime(
            new FakeProcessProvider(),
            new FakeObsProvider(),
            twitch,
            new CategoryUpdateCoordinator(twitch, writer, RefreshNever, time),
            time);
    }

    private static Task<string?> RefreshNever(string _, CancellationToken __) =>
        Task.FromResult<string?>(null);

    private static AutomationRules Rules(params GameMapping[] mappings) => new()
    {
        AutomationEnabled = true,
        StabilityDelay = TimeSpan.FromSeconds(15),
        Cooldown = TimeSpan.FromSeconds(60),
        MaxProcessAge = TimeSpan.FromSeconds(5),
        MaxProviderAge = TimeSpan.FromSeconds(45),
        Mappings = mappings
    };

    private static GameMapping Mapping(string identity, string name, string? categoryId, int priority = 0) =>
        new(identity, name, categoryId, categoryId is null ? null : $"Category {categoryId}", priority);

    private sealed class FakeTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public void SetUtcNow(DateTimeOffset value) => _now = value;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class FakeProcessProvider : IProcessObservationProvider
    {
        // A stable instance key so the engine's pending candidate survives across ticks.
        private readonly ProcessInstanceKey _instance = new("game-a", 10, Start.AddSeconds(-1));
        private readonly ProcessInstanceKey _gameBInstance = new("game-b", 11, Start.AddSeconds(-1));

        /// <summary>Simulates game B launching mid-test with a higher priority.</summary>
        public bool IncludeGameB { get; set; }

        public ValueTask<IReadOnlyList<ProcessObservation>> ObserveAsync(
            DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default)
        {
            var observations = new List<ProcessObservation>
            {
                new(_instance, observedAtUtc, true, true)
            };
            if (IncludeGameB)
            {
                observations.Add(new ProcessObservation(_gameBInstance, observedAtUtc, true, true));
            }

            return ValueTask.FromResult<IReadOnlyList<ProcessObservation>>(observations);
        }
    }

    private sealed class FakeObsProvider : IObsObservationProvider
    {
        public ValueTask<ObsObservation> ObserveAsync(
            DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ObsObservation(
                observedAtUtc, true, true, false, "Program", null,
                new[] { new ObsSceneObservation("Program", true, false, Array.Empty<ObsSourceObservation>()) }));
    }

    private sealed class FakeTwitchProvider : ITwitchObservationProvider, ITwitchApiReader
    {
        public FakeTwitchProvider(string currentCategoryId)
        {
            CurrentCategoryId = currentCategoryId;
        }

        public bool ThrowOnObserve { get; init; }

        /// <summary>Category reported after the first write; simulates propagation or an external edit.</summary>
        public string? PostWriteCategoryId { get; init; }

        private bool WriteObserved { get; set; }

        public string CurrentCategoryId { get; }

        public ValueTask<TwitchObservation> ObserveAsync(
            DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default)
        {
            if (ThrowOnObserve)
            {
                throw new InvalidOperationException("simulated provider outage");
            }

            var categoryId = WriteObserved && PostWriteCategoryId is not null
                ? PostWriteCategoryId
                : CurrentCategoryId;
            return ValueTask.FromResult(new TwitchObservation(
                observedAtUtc, true, true, true, categoryId, "Category " + categoryId));
        }

        public Task<TwitchChannel?> GetChannelAsync(
            string accessToken, string broadcasterId, CancellationToken cancellationToken = default)
        {
            var categoryId = WriteObserved && PostWriteCategoryId is not null
                ? PostWriteCategoryId
                : CurrentCategoryId;
            return Task.FromResult<TwitchChannel?>(new TwitchChannel(
                broadcasterId, "streamer", "Streamer", categoryId,
                "Category " + categoryId, "Live", "en", 0, null));
        }

        public Task<TwitchLiveStream?> GetLiveStreamAsync(
            string accessToken, string broadcasterId, CancellationToken cancellationToken = default) =>
            Task.FromResult<TwitchLiveStream?>(null);

        public Task<IReadOnlyList<TwitchCategory>> SearchCategoriesAsync(
            string accessToken, string query, int first = 20, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TwitchCategory>>(Array.Empty<TwitchCategory>());

        public void MarkWritten() => WriteObserved = true;
    }

    private sealed class FakeCategoryWriter : ITwitchCategoryWriter
    {
        public int WriteCount { get; private set; }

        public bool ThrowTransportOnWrite { get; set; }

        public bool ThrowOnWrite { get; set; }

        public FakeTwitchProvider? Observer { get; set; }

        public Task UpdateCategoryAsync(
            string accessToken, string broadcasterId, string categoryId,
            CancellationToken cancellationToken = default)
        {
            WriteCount++;
            Observer?.MarkWritten();
            if (ThrowOnWrite)
            {
                throw new InvalidOperationException("simulated coordinator failure");
            }

            if (ThrowTransportOnWrite)
            {
                throw new TwitchTransportException("simulated timeout", new TimeoutException());
            }

            return Task.CompletedTask;
        }
    }
}
