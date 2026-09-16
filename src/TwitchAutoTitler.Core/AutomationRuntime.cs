namespace TwitchAutoTitler.Core;

public sealed record RuntimeTickResult(
    DecisionEvaluation Evaluation,
    UpdateResult? Update,
    DecisionState State,
    string Explanation)
{
    public static RuntimeTickResult FromEvaluation(DecisionEvaluation evaluation) =>
        new(evaluation, null, evaluation.NextState, evaluation.Decision.Explanation);
}

/// <summary>
/// Orchestrates one automation cycle: gather a provider snapshot, evaluate the
/// deterministic engine, and execute a recommended change through the single-writer
/// coordinator. Own writes are tracked so the engine's external-change detection
/// never misreads our own confirmed category as a manual edit, and no stale
/// follow-up write is ever queued.
/// </summary>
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

    /// <summary>True while a coordinator write is in flight for this runtime.</summary>
    public bool IsBusy => _coordinator.IsBusy;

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

        var observedAtUtc = _timeProvider.GetUtcNow();

        TwitchObservation twitch;
        ObsObservation obs;
        IReadOnlyList<ProcessObservation> processes;
        try
        {
            twitch = await _twitchProvider.ObserveAsync(observedAtUtc, cancellationToken);
            obs = await _obsProvider.ObserveAsync(observedAtUtc, cancellationToken);
            processes = await _processProvider.ObserveAsync(observedAtUtc, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            // A provider failure must never trigger a write; treat the cycle as blocked
            // and drop pending work so a reconnect starts from a fresh baseline.
            var blockedState = state with { Pending = null, OwnWriteInFlight = false };
            var failureEvaluation = new DecisionEvaluation(
                new CategoryDecision(
                    DecisionKind.Blocked, DecisionReason.TwitchUnavailable, _timeProvider.GetUtcNow(),
                    null, null, null, null,
                    $"A provider observation failed; no write was considered: {exception.Message}"),
                blockedState,
                Array.Empty<CandidatePreview>());
            return RuntimeTickResult.FromEvaluation(failureEvaluation);
        }

        var nowUtc = _timeProvider.GetUtcNow();
        var snapshot = new ProviderSnapshot(observedAtUtc, processes, obs, twitch);
        var evaluation = DecisionEngine.Evaluate(rules, state, snapshot, nowUtc);

        if (evaluation.Decision.Kind != DecisionKind.RecommendChange ||
            string.IsNullOrWhiteSpace(evaluation.Decision.CategoryId))
        {
            return RuntimeTickResult.FromEvaluation(evaluation);
        }

        // Never stack a second write behind one already in flight.
        if (state.OwnWriteInFlight || _coordinator.IsBusy)
        {
            var heldState = evaluation.NextState with { Pending = null, OwnWriteInFlight = state.OwnWriteInFlight };
            var heldEvaluation = new DecisionEvaluation(
                new CategoryDecision(
                    DecisionKind.Blocked, DecisionReason.Cooldown, nowUtc,
                    evaluation.Decision.CategoryId, evaluation.Decision.CategoryName,
                    evaluation.Decision.WinningExecutableIdentity, null,
                    "A category update is already in flight; the newer desired state was dropped."),
                heldState,
                evaluation.Candidates);
            return RuntimeTickResult.FromEvaluation(heldEvaluation);
        }

        var request = new UpdateRequest(
            evaluation.Decision.CategoryId!,
            evaluation.Decision.CategoryName ?? evaluation.Decision.CategoryId!,
            evaluation.Decision.WinningExecutableIdentity ?? string.Empty,
            evaluation.Decision.Reason,
            evaluation.Decision.Explanation);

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
        catch (Exception exception)
        {
            // The coordinator surfaced an unexpected failure: no state advance that
            // could mask an external edit, and no retry loop from stale state.
            var failedState = inFlightState with { OwnWriteInFlight = false };
            var failedEvaluation = new DecisionEvaluation(
                new CategoryDecision(
                    DecisionKind.Blocked, DecisionReason.TwitchUnavailable, _timeProvider.GetUtcNow(),
                    request.CategoryId, request.CategoryName, request.WinningExecutableIdentity, null,
                    $"The category update failed unexpectedly: {exception.Message}"),
                failedState,
                evaluation.Candidates);
            return new RuntimeTickResult(failedEvaluation, null, failedState, failedEvaluation.Decision.Explanation);
        }

        var confirmedAtUtc = _timeProvider.GetUtcNow();
        var nextState = update.Outcome switch
        {
            // Our own confirmed write: record it as automatic so cooldown applies and
            // the confirmed value becomes the new external-change baseline.
            UpdateOutcome.Confirmed => inFlightState with
            {
                OwnWriteInFlight = false,
                LastAutomaticCategoryId = update.CategoryId,
                LastAutomaticChangeAtUtc = confirmedAtUtc,
                LastObservedCategoryId = update.ConfirmedCategoryId ?? update.CategoryId,
                ManualHold = false
            },
            // Twitch already matched: refresh the baseline without cooldown side effects.
            UpdateOutcome.SkippedAlreadyCurrent => inFlightState with
            {
                OwnWriteInFlight = false,
                LastObservedCategoryId = update.ConfirmedCategoryId ?? update.CategoryId
            },
            // The write was uncertain or raced an external edit: hold for manual resume.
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

        return new RuntimeTickResult(evaluation, update, nextState, update.Explanation);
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

            var observedAtUtc = _timeProvider.GetUtcNow();
            var twitch = await _twitchProvider.ObserveAsync(observedAtUtc, cancellationToken);
            var obs = await _obsProvider.ObserveAsync(observedAtUtc, cancellationToken);
            var processes = await _processProvider.ObserveAsync(observedAtUtc, cancellationToken);
            var nowUtc = _timeProvider.GetUtcNow();
            var check = DecisionEngine.Evaluate(
                rules with { StabilityDelay = TimeSpan.Zero },
                state with { Pending = null },
                new ProviderSnapshot(observedAtUtc, processes, obs, twitch),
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
}
