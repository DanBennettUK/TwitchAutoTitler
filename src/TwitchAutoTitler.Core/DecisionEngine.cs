namespace TwitchAutoTitler.Core;

public static class DecisionEngine
{
    public static DecisionEvaluation Evaluate(
        AutomationRules rules,
        DecisionState state,
        ProviderSnapshot snapshot,
        DateTimeOffset nowUtc)
    {
        var validationErrors = RuleValidation.Validate(rules);
        if (validationErrors.Count > 0)
        {
            return Blocked(
                state with { Pending = null },
                nowUtc,
                DecisionReason.UnknownCategory,
                $"Rules are invalid: {validationErrors[0]}");
        }

        if (snapshot.ObservedAtUtc > nowUtc ||
            snapshot.Obs.ObservedAtUtc > nowUtc ||
            snapshot.Twitch.ObservedAtUtc > nowUtc)
        {
            return Blocked(state with { Pending = null }, nowUtc, DecisionReason.ObservationInFuture,
                "A provider observation is dated in the future.");
        }

        if (snapshot.Processes.Any(process =>
                process.ObservedAtUtc > nowUtc || process.Instance.StartTimeUtc > nowUtc))
        {
            return Blocked(state with { Pending = null }, nowUtc, DecisionReason.ObservationInFuture,
                "A process observation or process start time is dated in the future.");
        }

        var trustedCategoryId = snapshot.Twitch.IsConnected && snapshot.Twitch.IsAuthorized
            ? snapshot.Twitch.CurrentCategoryId
            : null;
        var resumeBaselineEstablished = state.ResumePending && trustedCategoryId is not null;
        var nextState = trustedCategoryId is null
            ? state
            : state with
            {
                LastObservedCategoryId = trustedCategoryId,
                ManualHold = resumeBaselineEstablished ? false : state.ManualHold,
                ResumePending = resumeBaselineEstablished ? false : state.ResumePending
            };

        var externalChangeObserved = !state.OwnWriteInFlight &&
            !resumeBaselineEstablished &&
            snapshot.Twitch.IsConnected &&
            snapshot.Twitch.IsAuthorized &&
            Age(snapshot.Twitch.ObservedAtUtc, nowUtc) <= rules.MaxProviderAge &&
            state.LastObservedCategoryId is not null &&
            snapshot.Twitch.CurrentCategoryId is not null &&
            !string.Equals(state.LastObservedCategoryId, snapshot.Twitch.CurrentCategoryId,
                StringComparison.Ordinal);
        var gatedState = externalChangeObserved
            ? nextState with { ManualHold = true, Pending = null }
            : nextState;

        if (rules.Paused)
        {
            return BlockedWithPreview(rules, gatedState, snapshot, nowUtc,
                DecisionReason.Paused, "Automation is paused.");
        }

        if (!rules.AutomationEnabled)
        {
            return BlockedWithPreview(rules, gatedState, snapshot, nowUtc, DecisionReason.AutomationDisabled,
                "Preview only. Enable automation to allow category changes.");
        }

        if (!snapshot.Obs.IsConnected)
        {
            return BlockedWithPreview(rules, gatedState, snapshot, nowUtc,
                DecisionReason.ObsUnavailable, "Waiting for OBS to connect.");
        }

        if (!snapshot.Obs.IsStreaming)
        {
            return BlockedWithPreview(rules, gatedState, snapshot, nowUtc,
                DecisionReason.ObsNotStreaming, "Waiting for OBS to start streaming.");
        }

        if (!snapshot.Twitch.IsConnected)
        {
            return BlockedWithPreview(rules, gatedState, snapshot, nowUtc,
                DecisionReason.TwitchUnavailable, "Connect your Twitch account to allow category changes.");
        }

        if (!snapshot.Twitch.IsAuthorized)
        {
            return BlockedWithPreview(rules, gatedState, snapshot, nowUtc, DecisionReason.TwitchAuthorizationInvalid,
                "Sign in to Twitch again to allow category changes.");
        }

        if (!snapshot.Twitch.IsLive)
        {
            return BlockedWithPreview(rules, gatedState, snapshot, nowUtc, DecisionReason.TwitchChannelOffline,
                "Waiting for your Twitch channel to go live.");
        }

        if (Age(snapshot.ObservedAtUtc, nowUtc) > rules.MaxProviderAge ||
            Age(snapshot.Obs.ObservedAtUtc, nowUtc) > rules.MaxProviderAge ||
            Age(snapshot.Twitch.ObservedAtUtc, nowUtc) > rules.MaxProviderAge)
        {
            return BlockedWithPreview(rules, gatedState, snapshot, nowUtc, DecisionReason.ObservationStale,
                "Waiting for fresh OBS and Twitch status.");
        }

        if (gatedState.ManualHold)
        {
            return BlockedWithPreview(rules, gatedState with { ManualHold = true }, snapshot, nowUtc, DecisionReason.ManualHold,
                "Automation is paused because the Twitch category changed outside this plugin. Select Resume to continue.");
        }

        if (externalChangeObserved)
        {
            return BlockedWithPreview(rules, gatedState with { ManualHold = true }, snapshot, nowUtc, DecisionReason.ManualHold,
                "The Twitch category changed outside this plugin. Select Resume to continue.");
        }

        var programScene = FindProgramScene(snapshot.Obs);
        var sceneRule = programScene is null
            ? null
            : (rules.SceneRules ?? Array.Empty<SceneRule>()).FirstOrDefault(rule =>
                rule.Enabled && string.Equals(rule.SceneName, programScene.Name, StringComparison.OrdinalIgnoreCase));

        if (sceneRule?.Action == SceneRuleAction.Suspend)
        {
            return Blocked(nextState with { Pending = null }, nowUtc, DecisionReason.SceneSuspended,
                "A scene rule has paused automation.");
        }

        if (rules.Pin is not null)
        {
            if (IsInvalidCategory(state, rules.Pin.CategoryId))
            {
                return Blocked(nextState with { Pending = null }, nowUtc, DecisionReason.UnknownCategory,
                    "Twitch no longer recognizes the pinned category. Choose it again.");
            }

            return ApplyImmediateSelection(rules, nextState, snapshot, nowUtc,
                rules.Pin.CategoryId, rules.Pin.CategoryName, DecisionReason.Pinned, null, skipStability: true);
        }

        if (sceneRule?.Action == SceneRuleAction.ForceCategory)
        {
            if (string.IsNullOrWhiteSpace(sceneRule.CategoryId))
            {
                return Blocked(nextState with { Pending = null }, nowUtc, DecisionReason.UnknownCategory,
                    "The current scene rule needs a category. Choose one in Scenes.");
            }

            if (IsInvalidCategory(state, sceneRule.CategoryId))
            {
                return Blocked(nextState with { Pending = null }, nowUtc, DecisionReason.UnknownCategory,
                    "Twitch no longer recognizes the scene rule's category. Choose it again.");
            }

            return ApplyImmediateSelection(rules, nextState, snapshot, nowUtc,
                sceneRule.CategoryId, sceneRule.CategoryName ?? sceneRule.CategoryId,
                DecisionReason.SceneCategory, null, skipStability: false,
                pendingSceneName: programScene?.Name);
        }

        var candidateSet = BuildCandidates(rules, state, snapshot, nowUtc);
        if (candidateSet.Candidates.Count == 0)
        {
            var reason = candidateSet.HadUnknownCategory
                ? DecisionReason.UnknownCategory
                : candidateSet.HadBlacklisted
                    ? DecisionReason.Blacklisted
                    : candidateSet.HadStaleProcess
                        ? DecisionReason.ObservationStale
                        : DecisionReason.NoEligibleGame;
            return Blocked(nextState with { Pending = null }, nowUtc, reason, candidateSet.Explanation);
        }

        var previews = candidateSet.Candidates
            .Select(candidate => candidate.Preview)
            .ToArray();

        if (candidateSet.IsAmbiguous || candidateSet.Winner is null)
        {
            return new DecisionEvaluation(
                new CategoryDecision(DecisionKind.NoAction, DecisionReason.AmbiguousCandidates, nowUtc,
                    null, null, null, null, "Several games match equally. Untick the one you don't want to use in Games."),
                nextState with { Pending = null },
                previews);
        }

        var winner = candidateSet.Winner;
        return ApplyCandidateSelection(rules, nextState, snapshot, nowUtc, winner, previews);
    }

    private static DecisionEvaluation ApplyCandidateSelection(
        AutomationRules rules,
        DecisionState state,
        ProviderSnapshot snapshot,
        DateTimeOffset nowUtc,
        Candidate winner,
        IReadOnlyList<CandidatePreview> previews)
    {
        var programSceneName = FindProgramScene(snapshot.Obs)?.Name;
        if (string.Equals(snapshot.Twitch.CurrentCategoryId, winner.CategoryId, StringComparison.Ordinal))
        {
            return new DecisionEvaluation(
                new CategoryDecision(DecisionKind.NoAction, DecisionReason.AlreadyCurrent, nowUtc,
                    winner.CategoryId, winner.CategoryName, winner.Instance.ExecutableIdentity, null,
                    $"The category is already {winner.CategoryName}."),
                state with { Pending = null },
                previews);
        }

        if (IsCoolingDown(rules, state, nowUtc))
        {
            return new DecisionEvaluation(
                new CategoryDecision(DecisionKind.Blocked, DecisionReason.Cooldown, nowUtc,
                    winner.CategoryId, winner.CategoryName, winner.Instance.ExecutableIdentity, null,
                    "Waiting before the next automatic category change."),
                state,
                previews);
        }

        var pending = state.Pending;
        if (pending is null ||
            !string.Equals(pending.CategoryId, winner.CategoryId, StringComparison.Ordinal) ||
            pending.WinnerInstance != winner.Instance ||
            !string.Equals(pending.ProgramSceneName, programSceneName, StringComparison.OrdinalIgnoreCase))
        {
            pending = new PendingCandidate(winner.CategoryId, winner.CategoryName, winner.Instance, nowUtc, programSceneName);
        }

        var readyAt = pending.EligibleSinceUtc + rules.StabilityDelay;
        if (nowUtc < readyAt)
        {
            return new DecisionEvaluation(
                new CategoryDecision(DecisionKind.Pending, DecisionReason.CandidateStability, nowUtc,
                    winner.CategoryId, winner.CategoryName, winner.Instance.ExecutableIdentity, readyAt,
                    $"Waiting for {winner.DisplayName} to stay active for {rules.StabilityDelay.TotalSeconds:0} seconds."),
                state with { Pending = pending },
                previews);
        }

        return new DecisionEvaluation(
            new CategoryDecision(DecisionKind.RecommendChange, winner.EvidenceReason, nowUtc,
                winner.CategoryId, winner.CategoryName, winner.Instance.ExecutableIdentity, readyAt,
                $"Ready to change the category to {winner.CategoryName}."),
            state with { Pending = null },
            previews);
    }

    private static DecisionEvaluation ApplyImmediateSelection(
        AutomationRules rules,
        DecisionState state,
        ProviderSnapshot snapshot,
        DateTimeOffset nowUtc,
        string categoryId,
        string categoryName,
        DecisionReason reason,
        IReadOnlyList<CandidatePreview>? previews,
        bool skipStability,
        string? pendingSceneName = null)
    {
        if (string.IsNullOrWhiteSpace(categoryId))
        {
            return Blocked(state with { Pending = null }, nowUtc, DecisionReason.UnknownCategory, "Choose a category before continuing.");
        }

        if (string.Equals(snapshot.Twitch.CurrentCategoryId, categoryId, StringComparison.Ordinal))
        {
            return new DecisionEvaluation(
                new CategoryDecision(DecisionKind.NoAction, DecisionReason.AlreadyCurrent, nowUtc,
                    categoryId, categoryName, null, null, $"The category is already {categoryName}."),
                state with { Pending = null },
                previews ?? Array.Empty<CandidatePreview>());
        }

        if (IsCoolingDown(rules, state, nowUtc))
        {
            return new DecisionEvaluation(
                new CategoryDecision(DecisionKind.Blocked, DecisionReason.Cooldown, nowUtc,
                    categoryId, categoryName, null, null, "Waiting before the next automatic category change."),
                state with { Pending = null },
                previews ?? Array.Empty<CandidatePreview>());
        }

        if (skipStability)
        {
            return new DecisionEvaluation(
                new CategoryDecision(DecisionKind.RecommendChange, reason, nowUtc,
                    categoryId, categoryName, null, nowUtc,
                    $"The {categoryName} category is pinned for this OBS session."),
                state with { Pending = null },
                previews ?? Array.Empty<CandidatePreview>());
        }

        var pending = state.Pending;
        if (pending is null ||
            !string.Equals(pending.CategoryId, categoryId, StringComparison.Ordinal) ||
            pending.WinnerInstance is not null ||
            !string.Equals(pending.ProgramSceneName, pendingSceneName, StringComparison.OrdinalIgnoreCase))
        {
            pending = new PendingCandidate(categoryId, categoryName, null, nowUtc, pendingSceneName);
        }

        var readyAt = pending.EligibleSinceUtc + rules.StabilityDelay;
        if (nowUtc < readyAt)
        {
            return new DecisionEvaluation(
                new CategoryDecision(DecisionKind.Pending, DecisionReason.CandidateStability, nowUtc,
                    categoryId, categoryName, null, readyAt,
                    $"Waiting for the scene rule to stay active for {rules.StabilityDelay.TotalSeconds:0} seconds."),
                state with { Pending = pending },
                previews ?? Array.Empty<CandidatePreview>());
        }

        return new DecisionEvaluation(
            new CategoryDecision(DecisionKind.RecommendChange, reason, nowUtc,
                categoryId, categoryName, null, readyAt,
                $"Ready to change the category to {categoryName} from the scene rule."),
            state with { Pending = null },
            previews ?? Array.Empty<CandidatePreview>());
    }

    private static bool IsCoolingDown(AutomationRules rules, DecisionState state, DateTimeOffset nowUtc)
    {
        return state.LastAutomaticChangeAtUtc is { } changedAt &&
               nowUtc - changedAt < rules.Cooldown;
    }

    private static DecisionEvaluation BlockedWithPreview(
        AutomationRules rules,
        DecisionState state,
        ProviderSnapshot snapshot,
        DateTimeOffset nowUtc,
        DecisionReason blockedReason,
        string explanation)
    {
        var candidateSet = BuildCandidates(rules, state, snapshot, nowUtc);
        var previews = candidateSet.Candidates.Select(candidate => candidate.Preview).ToArray();
        DecisionEvaluation? proposed = null;
        var programScene = FindProgramScene(snapshot.Obs);
        var sceneRule = programScene is null
            ? null
            : (rules.SceneRules ?? Array.Empty<SceneRule>()).FirstOrDefault(rule =>
                rule.Enabled && string.Equals(rule.SceneName, programScene.Name, StringComparison.OrdinalIgnoreCase));

        if (sceneRule?.Action != SceneRuleAction.Suspend)
        {
            if (rules.Pin is { } pin && !IsInvalidCategory(state, pin.CategoryId))
            {
                proposed = ApplyImmediateSelection(rules, state with { Pending = null }, snapshot, nowUtc,
                    pin.CategoryId, pin.CategoryName, DecisionReason.Pinned, previews, skipStability: true);
            }
            else if (sceneRule?.Action == SceneRuleAction.ForceCategory &&
                     sceneRule.CategoryId is { Length: > 0 } sceneCategory &&
                     !IsInvalidCategory(state, sceneCategory))
            {
                proposed = ApplyImmediateSelection(rules, state with { Pending = null }, snapshot, nowUtc,
                    sceneCategory, sceneRule.CategoryName ?? sceneCategory, DecisionReason.SceneCategory,
                    previews, skipStability: false, pendingSceneName: programScene?.Name);
            }
            else if (!candidateSet.IsAmbiguous && candidateSet.Winner is { } winner)
            {
                proposed = ApplyCandidateSelection(rules, state with { Pending = null }, snapshot,
                    nowUtc, winner, previews);
            }
        }

        var suggestion = proposed?.Decision;
        var detail = suggestion?.CategoryId is { } categoryId
            ? suggestion.Reason switch
            {
                DecisionReason.AlreadyCurrent => $" {suggestion.CategoryName ?? categoryId} is already the current category.",
                DecisionReason.Pinned => $" Preview: {suggestion.CategoryName ?? categoryId} is pinned for this OBS session.",
                DecisionReason.SceneCategory => $" Preview: the active scene selects {suggestion.CategoryName ?? categoryId}.",
                _ => $" Preview: {suggestion.CategoryName ?? categoryId} is next. The stability check starts when automation can run."
            }
            : candidateSet.IsAmbiguous
                ? " Several games match equally. Untick the one you don't want to use in Games."
                : candidateSet.Candidates.Count == 0
                    ? $" {candidateSet.Explanation}"
                    : string.Empty;

        return new DecisionEvaluation(
            new CategoryDecision(
                DecisionKind.Blocked,
                blockedReason,
                nowUtc,
                suggestion?.CategoryId,
                suggestion?.CategoryName,
                suggestion?.WinningExecutableIdentity,
                null,
                $"{explanation}{detail}"),
            state with { Pending = null },
            previews);
    }

    private static CandidateSet BuildCandidates(
        AutomationRules rules,
        DecisionState state,
        ProviderSnapshot snapshot,
        DateTimeOffset nowUtc)
    {
        var mappings = (rules.Mappings ?? Array.Empty<GameMapping>())
            .Where(mapping => mapping.Enabled)
            .SelectMany(mapping => mapping.AllExecutableIdentities.Select(identity => (identity, mapping)))
            .ToDictionary(item => item.identity, item => item.mapping, StringComparer.OrdinalIgnoreCase);
        var blacklisted = (rules.BlacklistedExecutableIdentities ?? Array.Empty<string>())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var programScene = FindProgramScene(snapshot.Obs);
        var candidatesByMapping = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        var hadUnknown = false;
        var hadBlacklisted = false;
        var hadStale = false;

        foreach (var process in snapshot.Processes ?? Array.Empty<ProcessObservation>())
        {
            if (!process.Instance.IsValid || !process.IsRunning)
            {
                continue;
            }

            if (process.ObservedAtUtc > nowUtc || Age(process.ObservedAtUtc, nowUtc) > rules.MaxProcessAge)
            {
                hadStale = true;
                continue;
            }

            if (!mappings.TryGetValue(process.Instance.ExecutableIdentity, out var mapping))
            {
                mapping = mappings.FirstOrDefault(candidate =>
                    IdentityMatches(candidate.Key, process.Instance.ExecutableIdentity)).Value;
                if (mapping is null)
                {
                    continue;
                }
            }

            var isBlacklisted = blacklisted.Any(identity => IdentityMatches(identity, process.Instance.ExecutableIdentity));
            if (isBlacklisted)
            {
                hadBlacklisted = true;
                continue;
            }

            if (string.IsNullOrWhiteSpace(mapping.CategoryId))
            {
                hadUnknown = true;
                continue;
            }

            if (IsInvalidCategory(state, mapping.CategoryId))
            {
                hadUnknown = true;
                continue;
            }

            var captureState = CaptureState(programScene, process.Instance.ExecutableIdentity);
            var evidenceRank = captureState == CaptureEvidence.Unambiguous
                ? 3
                : process.IsForeground
                    ? 2
                    : string.Equals(snapshot.Twitch.CurrentCategoryId, mapping.CategoryId, StringComparison.Ordinal) ||
                      string.Equals(state.LastAutomaticCategoryId, mapping.CategoryId, StringComparison.Ordinal)
                        ? 1
                        : 0;
            var evidenceReason = evidenceRank switch
            {
                3 => DecisionReason.ExplicitCapture,
                2 => DecisionReason.Foreground,
                1 => DecisionReason.PreviousSelection,
                _ => DecisionReason.SoleCandidate
            };

            var candidate = new Candidate(
                process.Instance.ExecutableIdentity,
                mapping.DisplayName,
                mapping.CategoryId,
                mapping.CategoryName ?? mapping.CategoryId,
                mapping.Priority,
                process.Instance,
                process.IsForeground,
                captureState == CaptureEvidence.Unambiguous,
                evidenceRank,
                evidenceReason,
                new CandidatePreview(
                    process.Instance.ExecutableIdentity,
                    mapping.DisplayName,
                    mapping.CategoryId,
                    mapping.CategoryName ?? mapping.CategoryId,
                    mapping.Priority,
                    process.IsForeground,
                    captureState == CaptureEvidence.Unambiguous,
                    false,
                    true,
                    process.Instance));

            if (candidatesByMapping.TryGetValue(mapping.ExecutableIdentity, out var existing) &&
                (existing.EvidenceRank > candidate.EvidenceRank ||
                 existing.EvidenceRank == candidate.EvidenceRank &&
                 (existing.IsForeground || !candidate.IsForeground)))
            {
                continue;
            }

            candidatesByMapping[mapping.ExecutableIdentity] = candidate;
        }

        var candidatesByCategory = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);
        foreach (var candidate in candidatesByMapping.Values)
        {
            var categoryId = candidate.CategoryId;
            if (!candidatesByCategory.TryGetValue(categoryId, out var categoryCandidates))
            {
                categoryCandidates = new List<Candidate>();
                candidatesByCategory.Add(categoryId, categoryCandidates);
            }

            categoryCandidates.Add(candidate);
        }

        var categoryWinners = candidatesByCategory.Values
            .Select(candidates => candidates
                .OrderByDescending(candidate => candidate.Priority)
                .ThenByDescending(candidate => candidate.EvidenceRank)
                .ThenBy(candidate => candidate.Instance.ExecutableIdentity, StringComparer.OrdinalIgnoreCase)
                .ThenBy(candidate => candidate.Instance.ProcessId)
                .ThenBy(candidate => candidate.Instance.StartTimeUtc)
                .First())
            .ToArray();

        if (categoryWinners.Length == 0)
        {
            return new CandidateSet(Array.Empty<Candidate>(), null, false, hadUnknown, hadBlacklisted, hadStale,
                hadStale ? "Waiting for an up-to-date game check."
                    : hadUnknown ? "This game needs a Twitch category before it can be used."
                    : hadBlacklisted ? "The running game is excluded."
                    : "Open a game to check for a Twitch category match.");
        }

        var maxPriority = categoryWinners.Max(candidate => candidate.Priority);
        var priorityWinners = categoryWinners.Where(candidate => candidate.Priority == maxPriority).ToArray();
        var maxEvidence = priorityWinners.Max(candidate => candidate.EvidenceRank);
        var evidenceWinners = priorityWinners.Where(candidate => candidate.EvidenceRank == maxEvidence).ToArray();
        var isAmbiguous = evidenceWinners.Length > 1 &&
                          !(evidenceWinners.Length == 1 && categoryWinners.Length == 1);

        Candidate? winner = null;
        if (!isAmbiguous)
        {
            winner = evidenceWinners[0];
        }
        else if (categoryWinners.Length == 1)
        {
            winner = categoryWinners[0];
            isAmbiguous = false;
        }

        return new CandidateSet(
            categoryWinners,
            winner,
            isAmbiguous,
            hadUnknown,
            hadBlacklisted,
            hadStale,
            "A game is ready.");
    }

    private static CaptureEvidence CaptureState(ObsSceneObservation? programScene, string identity)
    {
        if (programScene is null)
        {
            return CaptureEvidence.None;
        }

        var matching = programScene.Sources
            .Where(source => source is not null && source.IsEffectivelyVisible &&
                             source.ExecutableIdentity is not null &&
                             IdentityMatches(source.ExecutableIdentity, identity))
            .ToArray();
        if (matching.Length == 0 || matching.Any(source => source.CaptureHintAmbiguous))
        {
            return CaptureEvidence.None;
        }

        return matching.Any(source => source.ExplicitCapture)
            ? CaptureEvidence.Unambiguous
            : CaptureEvidence.None;
    }

    private static bool IdentityMatches(string configuredIdentity, string observedIdentity)
    {
        if (string.Equals(configuredIdentity.Trim(), observedIdentity.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !Path.IsPathRooted(configuredIdentity) &&
               string.Equals(Path.GetFileName(configuredIdentity), Path.GetFileName(observedIdentity),
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInvalidCategory(DecisionState state, string? categoryId) =>
        !string.IsNullOrWhiteSpace(categoryId) &&
        state.InvalidCategoryIds?.Contains(categoryId) == true;

    private static ObsSceneObservation? FindProgramScene(ObsObservation obs)
    {
        if (string.IsNullOrWhiteSpace(obs.ProgramSceneName))
        {
            return null;
        }

        return (obs.Scenes ?? Array.Empty<ObsSceneObservation>()).FirstOrDefault(scene =>
            scene.IsProgramScene &&
            string.Equals(scene.Name, obs.ProgramSceneName, StringComparison.OrdinalIgnoreCase));
    }

    private static TimeSpan Age(DateTimeOffset observedAtUtc, DateTimeOffset nowUtc) => nowUtc - observedAtUtc;

    private static DecisionEvaluation Blocked(
        DecisionState state,
        DateTimeOffset nowUtc,
        DecisionReason reason,
        string explanation)
    {
        return new DecisionEvaluation(
            new CategoryDecision(DecisionKind.Blocked, reason, nowUtc, null, null, null, null, explanation),
            state,
            Array.Empty<CandidatePreview>());
    }

    private sealed record Candidate(
        string ExecutableIdentity,
        string DisplayName,
        string CategoryId,
        string CategoryName,
        int Priority,
        ProcessInstanceKey Instance,
        bool IsForeground,
        bool HasExplicitCaptureHint,
        int EvidenceRank,
        DecisionReason EvidenceReason,
        CandidatePreview Preview);

    private sealed record CandidateSet(
        IReadOnlyList<Candidate> Candidates,
        Candidate? Winner,
        bool IsAmbiguous,
        bool HadUnknownCategory,
        bool HadBlacklisted,
        bool HadStaleProcess,
        string Explanation);

    private enum CaptureEvidence
    {
        None,
        Unambiguous
    }
}

