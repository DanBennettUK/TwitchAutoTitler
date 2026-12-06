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
    public async Task FreshLiveCheckStopsWriteWhenChannelWentOffline()
    {
        var twitch = new FakeTwitchProvider("old") { FreshIsLive = false };
        var runtime = CreateRuntime(twitch, out var writer, out var time);
        var rules = Rules(Mapping("game-a", "A", "1"));
        var pending = await runtime.TickAsync(rules,
            DecisionState.Empty with { LastObservedCategoryId = "old" }, "access", "42");
        time.SetUtcNow(Start.AddSeconds(15));

        var result = await runtime.TickAsync(rules, pending.State, "access", "42");

        Assert.Equal(DecisionKind.RecommendChange, result.Evaluation.Decision.Kind);
        Assert.Equal(UpdateOutcome.SkippedDecisionChanged, result.Update?.Outcome);
        Assert.Equal(1, twitch.FreshObservationCount);
        Assert.Equal(0, writer.WriteCount);
    }

    [Fact]
    public async Task RevalidationRejectsReplacementProcessInstance()
    {
        var twitch = new FakeTwitchProvider("old");
        var process = new RacingProcessProvider();
        var writer = new FakeCategoryWriter();
        var time = new FakeTimeProvider(Start);
        writer.Observer = twitch;
        var runtime = new AutomationRuntime(
            process, new FakeObsProvider(), twitch,
            new CategoryUpdateCoordinator(twitch, writer, RefreshNever, time), time);
        var rules = Rules(Mapping("game-a", "A", "1"));
        var pending = await runtime.TickAsync(rules,
            DecisionState.Empty with { LastObservedCategoryId = "old" }, "access", "42");
        process.ReplaceInstanceOnObservation = 3;
        time.SetUtcNow(Start.AddSeconds(15));

        var result = await runtime.TickAsync(rules, pending.State, "access", "42");

        Assert.Equal(DecisionKind.RecommendChange, result.Evaluation.Decision.Kind);
        Assert.Equal(UpdateOutcome.SkippedDecisionChanged, result.Update?.Outcome);
        Assert.Equal(1, twitch.FreshObservationCount);
        Assert.Equal(0, writer.WriteCount);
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
        private readonly ProcessInstanceKey _instance = new("game-a", 10, Start.AddSeconds(-1));
        private readonly ProcessInstanceKey _gameBInstance = new("game-b", 11, Start.AddSeconds(-1));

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

    private sealed class FakeTwitchProvider : ITwitchObservationProvider, ITwitchFreshObservationProvider, ITwitchApiReader
    {
        public FakeTwitchProvider(string currentCategoryId)
        {
            CurrentCategoryId = currentCategoryId;
        }

        public bool ThrowOnObserve { get; init; }

        public bool FreshIsLive { get; init; } = true;

        public int FreshObservationCount { get; private set; }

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

        public ValueTask<TwitchObservation> ObserveFreshAsync(
            DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default)
        {
            FreshObservationCount++;
            return ValueTask.FromResult(new TwitchObservation(
                observedAtUtc, true, true, FreshIsLive, CurrentCategoryId, "Category " + CurrentCategoryId));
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

    private sealed class RacingProcessProvider : IProcessObservationProvider
    {
        private int _observationCount;

        public int ReplaceInstanceOnObservation { get; set; } = int.MaxValue;

        public ValueTask<IReadOnlyList<ProcessObservation>> ObserveAsync(
            DateTimeOffset observedAtUtc, CancellationToken cancellationToken = default)
        {
            _observationCount++;
            var processId = _observationCount >= ReplaceInstanceOnObservation ? 99 : 10;
            var process = new ProcessObservation(
                new ProcessInstanceKey("game-a", processId, Start.AddSeconds(-1)),
                observedAtUtc, true, true);
            return ValueTask.FromResult<IReadOnlyList<ProcessObservation>>(new[] { process });
        }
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
