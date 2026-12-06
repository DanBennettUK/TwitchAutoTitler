namespace TwitchAutoTitler.Core;

public sealed record RuntimeTickResult(
    DecisionEvaluation Evaluation,
    UpdateResult? Update,
    DecisionState State,
    string Explanation,
    IReadOnlyList<ProcessObservation>? Processes = null,
    ObsObservation? Obs = null,
    TwitchObservation? Twitch = null,
    bool IsPinned = false,
    UpdateResult? LastUpdate = null)
{
    public static RuntimeTickResult FromEvaluation(DecisionEvaluation evaluation) =>
        new(evaluation, null, evaluation.NextState, evaluation.Decision.Explanation);
}

public sealed class AutomationRuntime
{
    private readonly IProcessObservationProvider _processProvider;
    private readonly IObsObservationProvider _obsProvider;
    private readonly ITwitchObservationProvider _twitchProvider;
    private readonly CategoryUpdateCoordinator _coordinator;
    private readonly TimeProvider _timeProvider;

    public AutomationRuntime(
        IProcessObservationProvider processProvider,
        IObsObservationProvider obsProvider,
        ITwitchObservationProvider twitchProvider,
        CategoryUpdateCoordinator coordinator,
        TimeProvider? timeProvider = null)
    {
        _processProvider = processProvider ?? throw new ArgumentNullException(nameof(processProvider));
        _obsProvider = obsProvider ?? throw new ArgumentNullException(nameof(obsProvider));
        _twitchProvider = twitchProvider ?? throw new ArgumentNullException(nameof(twitchProvider));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool IsBusy => _coordinator.IsBusy;

    public void InvalidateTwitchObservation()
    {
        if (_twitchProvider is ITwitchObservationCache cache)
        {
            cache.Invalidate();
        }
    }

    public async Task<RuntimeTickResult> PreviewAsync(
        AutomationRules rules,
        DecisionState state,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(state);
        var processes = await _processProvider.ObserveAsync(_timeProvider.GetUtcNow(), cancellationToken);
        var obs = await _obsProvider.ObserveAsync(_timeProvider.GetUtcNow(), cancellationToken);
        var nowUtc = _timeProvider.GetUtcNow();
        var disconnectedTwitch = new TwitchObservation(nowUtc,
            IsConnected: false, IsAuthorized: false, IsLive: false, null, null);
        var evaluation = DecisionEngine.Evaluate(
            rules, state,
            new ProviderSnapshot(nowUtc, processes, obs, disconnectedTwitch),
            nowUtc);
        return new RuntimeTickResult(evaluation, null, evaluation.NextState,
            evaluation.Decision.Explanation, processes, obs, disconnectedTwitch, rules.Pin is not null);
    }

    public async Task<RuntimeTickResult> TickAsync(
        AutomationRules rules,
        DecisionState state,
        string accessToken,
        string broadcasterId,
        CancellationToken cancellationToken = default,
        Func<bool>? isCurrentSession = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(state);

        TwitchObservation twitch;
        ObsObservation obs;
        IReadOnlyList<ProcessObservation> processes;
        try
        {
            twitch = await _twitchProvider.ObserveAsync(_timeProvider.GetUtcNow(), cancellationToken);
            obs = await _obsProvider.ObserveAsync(_timeProvider.GetUtcNow(), cancellationToken);
            processes = await _processProvider.ObserveAsync(_timeProvider.GetUtcNow(), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            var blockedState = state with { Pending = null, OwnWriteInFlight = false };
            var failureEvaluation = new DecisionEvaluation(
                new CategoryDecision(
                    DecisionKind.Blocked, DecisionReason.TwitchUnavailable, _timeProvider.GetUtcNow(),
                    null, null, null, null,
                    "Couldn't check the game and stream status. No category change was made."),
                blockedState,
                Array.Empty<CandidatePreview>());
            return RuntimeTickResult.FromEvaluation(failureEvaluation);
        }

        var nowUtc = _timeProvider.GetUtcNow();
        var snapshot = new ProviderSnapshot(nowUtc, processes, obs, twitch);
        var evaluation = DecisionEngine.Evaluate(rules, state, snapshot, nowUtc);

        if (evaluation.Decision.Kind != DecisionKind.RecommendChange ||
            string.IsNullOrWhiteSpace(evaluation.Decision.CategoryId))
        {
            return new RuntimeTickResult(evaluation, null, evaluation.NextState,
                evaluation.Decision.Explanation, processes, obs, twitch, rules.Pin is not null);
        }

        if (state.OwnWriteInFlight || _coordinator.IsBusy)
        {
            var heldState = evaluation.NextState with { Pending = null, OwnWriteInFlight = state.OwnWriteInFlight };
            var heldEvaluation = new DecisionEvaluation(
                new CategoryDecision(
                    DecisionKind.Blocked, DecisionReason.Cooldown, nowUtc,
                    evaluation.Decision.CategoryId, evaluation.Decision.CategoryName,
                    evaluation.Decision.WinningExecutableIdentity, null,
                    "A category update is already running. The latest game selection will be checked next."),
                heldState,
                evaluation.Candidates);
            return new RuntimeTickResult(heldEvaluation, null, heldState,
                heldEvaluation.Decision.Explanation, processes, obs, twitch, rules.Pin is not null);
        }

        var request = new UpdateRequest(
            evaluation.Decision.CategoryId!,
            evaluation.Decision.CategoryName ?? evaluation.Decision.CategoryId!,
            evaluation.Decision.WinningExecutableIdentity ?? string.Empty,
            evaluation.Decision.Reason,
            evaluation.Decision.Explanation,
            evaluation.Decision.Reason == DecisionReason.Pinned ? null : state.Pending,
            obs.ProgramSceneName);

        var inFlightState = evaluation.NextState with { OwnWriteInFlight = true, Pending = null };
        UpdateResult update;
        try
        {
            update = await _coordinator.ApplyAsync(
                request, accessToken, broadcasterId, inFlightState, rules,
                cancellationToken,
                verifyEligibility: token => RevalidateAsync(
                    request, inFlightState, rules, isCurrentSession, token));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            var failedState = inFlightState with { OwnWriteInFlight = false };
            var failedEvaluation = new DecisionEvaluation(
                new CategoryDecision(
                    DecisionKind.Blocked, DecisionReason.TwitchUnavailable, _timeProvider.GetUtcNow(),
                    request.CategoryId, request.CategoryName, request.WinningExecutableIdentity, null,
                    "The category update failed. Check Twitch before trying again."),
                failedState,
                evaluation.Candidates);
            return new RuntimeTickResult(failedEvaluation, null, failedState,
                failedEvaluation.Decision.Explanation, processes, obs, twitch, rules.Pin is not null);
        }

        var confirmedAtUtc = _timeProvider.GetUtcNow();
        var nextState = update.Outcome switch
        {
            UpdateOutcome.Confirmed => inFlightState with
            {
                OwnWriteInFlight = false,
                LastAutomaticCategoryId = update.CategoryId,
                LastAutomaticChangeAtUtc = confirmedAtUtc,
                LastObservedCategoryId = update.ConfirmedCategoryId ?? update.CategoryId,
                ManualHold = false
            },
            UpdateOutcome.SkippedAlreadyCurrent => inFlightState with
            {
                OwnWriteInFlight = false,
                LastObservedCategoryId = update.ConfirmedCategoryId ?? update.CategoryId
            },
            UpdateOutcome.FailedHoldRequired => inFlightState with
            {
                OwnWriteInFlight = false,
                ManualHold = true,
                LastObservedCategoryId = update.ConfirmedCategoryId
            },
            UpdateOutcome.FailedInvalidMapping => inFlightState with
            {
                OwnWriteInFlight = false,
                InvalidCategoryIds = AddInvalidCategory(inFlightState.InvalidCategoryIds, update.CategoryId)
            },
            _ => inFlightState with { OwnWriteInFlight = false }
        };

        if (update.Outcome == UpdateOutcome.FailedAuthorization &&
            _twitchProvider is ITwitchObservationCache authorizationCache)
        {
            authorizationCache.Invalidate();
        }

        if ((update.Outcome is UpdateOutcome.Confirmed or UpdateOutcome.SkippedAlreadyCurrent) &&
            update.ConfirmedCategoryId is not null &&
            _twitchProvider is ITwitchObservationCache cache)
        {
            cache.RecordCategory(update.ConfirmedCategoryId, request.CategoryName);
        }

        return new RuntimeTickResult(evaluation, update, nextState, update.Explanation,
            processes, obs, twitch, rules.Pin is not null);
    }

    private static IReadOnlySet<string> AddInvalidCategory(
        IReadOnlySet<string>? existing,
        string categoryId)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        if (existing is not null)
        {
            values.UnionWith(existing);
        }

        values.Add(categoryId);
        return values;
    }

    private async Task<bool> RevalidateAsync(
        UpdateRequest request,
        DecisionState state,
        AutomationRules rules,
        Func<bool>? isCurrentSession,
        CancellationToken cancellationToken)
    {
        try
        {
            if (isCurrentSession is not null && !isCurrentSession())
            {
                return false;
            }

            var twitch = await ObserveTwitchAsync(_timeProvider.GetUtcNow(), forceRefresh: true, cancellationToken);
            var obs = await _obsProvider.ObserveAsync(_timeProvider.GetUtcNow(), cancellationToken);
            var processes = await _processProvider.ObserveAsync(_timeProvider.GetUtcNow(), cancellationToken);
            var nowUtc = _timeProvider.GetUtcNow();
            if (request.QualifiedCandidate is { } qualified)
            {
                if (qualified.CategoryId != request.CategoryId ||
                    qualified.EligibleSinceUtc + rules.StabilityDelay > nowUtc ||
                    !string.Equals(qualified.ProgramSceneName, obs.ProgramSceneName, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (qualified.WinnerInstance is { } qualifiedInstance &&
                    !processes.Any(process => process.IsRunning && process.Instance == qualifiedInstance &&
                        process.ObservedAtUtc <= nowUtc && nowUtc - process.ObservedAtUtc <= rules.MaxProcessAge))
                {
                    return false;
                }
            }

            if (!string.Equals(request.ProgramSceneName, obs.ProgramSceneName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var check = DecisionEngine.Evaluate(
                rules with { StabilityDelay = TimeSpan.Zero },
                state with { Pending = null },
                new ProviderSnapshot(nowUtc, processes, obs, twitch),
                nowUtc);

            if (isCurrentSession is not null && !isCurrentSession())
            {
                return false;
            }

            return (check.Decision.Kind == DecisionKind.RecommendChange &&
                    string.Equals(check.Decision.CategoryId, request.CategoryId, StringComparison.Ordinal)) ||
                   (check.Decision.Kind == DecisionKind.NoAction &&
                    check.Decision.Reason == DecisionReason.AlreadyCurrent &&
                    string.Equals(check.Decision.CategoryId, request.CategoryId, StringComparison.Ordinal));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private ValueTask<TwitchObservation> ObserveTwitchAsync(
        DateTimeOffset observedAtUtc,
        bool forceRefresh,
        CancellationToken cancellationToken) =>
        forceRefresh && _twitchProvider is ITwitchFreshObservationProvider freshProvider
            ? freshProvider.ObserveFreshAsync(observedAtUtc, cancellationToken)
            : _twitchProvider.ObserveAsync(observedAtUtc, cancellationToken);
}
