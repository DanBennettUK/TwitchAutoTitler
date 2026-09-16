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

        var nextState = state with
        {
            LastObservedCategoryId = snapshot.Twitch.CurrentCategoryId
        };

        // A fresh Twitch category change is meaningful even while another
        // availability gate is closed. Preserve the hold so that an edit made
        // while OBS is stopped or automation is paused cannot become the new
        // baseline silently.
        var externalChangeObserved = !state.OwnWriteInFlight &&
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
            return Blocked(gatedState with { Pending = null }, nowUtc, DecisionReason.Paused, "Automation is paused.");
        }

        if (!rules.AutomationEnabled)
        {
            return Blocked(gatedState with { Pending = null }, nowUtc, DecisionReason.AutomationDisabled,
                "Automation is in preview mode; enable writes from the tray or settings.");
        }

        if (!snapshot.Obs.IsConnected)
        {
            return Blocked(gatedState with { Pending = null }, nowUtc, DecisionReason.ObsUnavailable, "OBS is not connected.");
        }

        if (!snapshot.Obs.IsStreaming)
        {
            return Blocked(gatedState with { Pending = null }, nowUtc, DecisionReason.ObsNotStreaming, "OBS is not streaming.");
        }

        if (!snapshot.Twitch.IsConnected)
        {
            return Blocked(gatedState with { Pending = null }, nowUtc, DecisionReason.TwitchUnavailable, "Twitch is not connected.");
        }

        if (!snapshot.Twitch.IsAuthorized)
        {
            return Blocked(gatedState with { Pending = null }, nowUtc, DecisionReason.TwitchAuthorizationInvalid,
                "Twitch authorization is unavailable or invalid.");
        }

        if (!snapshot.Twitch.IsLive)
        {
            return Blocked(gatedState with { Pending = null }, nowUtc, DecisionReason.TwitchChannelOffline,
                "The linked Twitch channel is offline.");
        }

        if (Age(snapshot.ObservedAtUtc, nowUtc) > rules.MaxProviderAge ||
            Age(snapshot.Obs.ObservedAtUtc, nowUtc) > rules.MaxProviderAge ||
            Age(snapshot.Twitch.ObservedAtUtc, nowUtc) > rules.MaxProviderAge)
        {
            return Blocked(gatedState with { Pending = null }, nowUtc, DecisionReason.ObservationStale,
                "OBS or Twitch state is stale.");
        }

        if (state.ManualHold)
        {
            return Blocked(gatedState with { Pending = null, ManualHold = true }, nowUtc, DecisionReason.ManualHold,
                "Automation is held after an external Twitch category change.");
        }

        if (externalChangeObserved)
        {
            return Blocked(gatedState with { Pending = null, ManualHold = true }, nowUtc, DecisionReason.ManualHold,
                "The Twitch category changed outside this app; resume is required.");
        }

        var programScene = FindProgramScene(snapshot.Obs);
        var sceneRule = programScene is null
            ? null
            : (rules.SceneRules ?? Array.Empty<SceneRule>()).FirstOrDefault(rule =>
                rule.Enabled && string.Equals(rule.SceneName, programScene.Name, StringComparison.OrdinalIgnoreCase));

        if (sceneRule?.Action == SceneRuleAction.Suspend)
        {
            return Blocked(nextState with { Pending = null }, nowUtc, DecisionReason.SceneSuspended,
                $"Scene rule suspends automation for the current program scene.");
        }

        if (rules.Pin is not null)
        {
            if (IsInvalidCategory(state, rules.Pin.CategoryId))
            {
                return Blocked(nextState with { Pending = null }, nowUtc, DecisionReason.UnknownCategory,
                    "The pinned Twitch category was rejected and needs to be repaired before it can be used again.");
            }

            return ApplyImmediateSelection(rules, nextState, snapshot, nowUtc,
                rules.Pin.CategoryId, rules.Pin.CategoryName, DecisionReason.Pinned, null, skipStability: true);
        }

        if (sceneRule?.Action == SceneRuleAction.ForceCategory)
        {
            if (string.IsNullOrWhiteSpace(sceneRule.CategoryId))
            {
                return Blocked(nextState with { Pending = null }, nowUtc, DecisionReason.UnknownCategory,
                    "The current scene rule has no Twitch category ID.");
            }

            if (IsInvalidCategory(state, sceneRule.CategoryId))
            {
                return Blocked(nextState with { Pending = null }, nowUtc, DecisionReason.UnknownCategory,
                    "The scene rule's Twitch category was rejected and needs to be repaired before it can be used again.");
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
                    null, null, null, null, "Multiple equally ranked mapped games remain unresolved."),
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
                    "The Twitch category already matches the selected game."),
                state,
                previews);
        }

        if (IsCoolingDown(rules, state, nowUtc))
        {
            return new DecisionEvaluation(
                new CategoryDecision(DecisionKind.Blocked, DecisionReason.Cooldown, nowUtc,
                    winner.CategoryId, winner.CategoryName, winner.Instance.ExecutableIdentity, null,
                    "The automatic category cooldown is active."),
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
                    $"The selected game must remain eligible for {rules.StabilityDelay.TotalSeconds:0} seconds."),
                state with { Pending = pending },
                previews);
        }

        return new DecisionEvaluation(
            new CategoryDecision(DecisionKind.RecommendChange, winner.EvidenceReason, nowUtc,
                winner.CategoryId, winner.CategoryName, winner.Instance.ExecutableIdentity, readyAt,
                "The selected mapped game is stable and may be previewed as the next category."),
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
            return Blocked(state with { Pending = null }, nowUtc, DecisionReason.UnknownCategory, "The requested category ID is empty.");
        }

        if (string.Equals(snapshot.Twitch.CurrentCategoryId, categoryId, StringComparison.Ordinal))
        {
            return new DecisionEvaluation(
                new CategoryDecision(DecisionKind.NoAction, DecisionReason.AlreadyCurrent, nowUtc,
                    categoryId, categoryName, null, null, "The Twitch category already matches the requested category."),
                state with { Pending = null },
                previews ?? Array.Empty<CandidatePreview>());
        }

        if (IsCoolingDown(rules, state, nowUtc))
        {
            return new DecisionEvaluation(
                new CategoryDecision(DecisionKind.Blocked, DecisionReason.Cooldown, nowUtc,
                    categoryId, categoryName, null, null, "The automatic category cooldown is active."),
                state with { Pending = null },
                previews ?? Array.Empty<CandidatePreview>());
        }

        if (skipStability)
        {
            return new DecisionEvaluation(
                new CategoryDecision(DecisionKind.RecommendChange, reason, nowUtc,
                    categoryId, categoryName, null, nowUtc,
                    "A configured pin selects this category immediately."),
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
                    $"The scene category must remain selected for {rules.StabilityDelay.TotalSeconds:0} seconds."),
                state with { Pending = pending },
                previews ?? Array.Empty<CandidatePreview>());
        }

        return new DecisionEvaluation(
            new CategoryDecision(DecisionKind.RecommendChange, reason, nowUtc,
                categoryId, categoryName, null, readyAt,
                "The configured scene category is stable and may be previewed as the next category."),
            state with { Pending = null },
            previews ?? Array.Empty<CandidatePreview>());
    }

    private static bool IsCoolingDown(AutomationRules rules, DecisionState state, DateTimeOffset nowUtc)
    {
        return state.LastAutomaticChangeAtUtc is { } changedAt &&
               nowUtc - changedAt < rules.Cooldown;
    }

    private static CandidateSet BuildCandidates(
        AutomationRules rules,
        DecisionState state,
        ProviderSnapshot snapshot,
        DateTimeOffset nowUtc)
    {
        var mappings = (rules.Mappings ?? Array.Empty<GameMapping>())
            .Where(mapping => mapping.Enabled)
            .ToDictionary(mapping => mapping.ExecutableIdentity, StringComparer.OrdinalIgnoreCase);
        var blacklisted = (rules.BlacklistedExecutableIdentities ?? Array.Empty<string>())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var programScene = FindProgramScene(snapshot.Obs);
        var candidatesByCategory = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal);
        var previews = new List<Candidate>();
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
                mapping = mappings.Values.FirstOrDefault(candidate =>
                    IdentityMatches(candidate.ExecutableIdentity, process.Instance.ExecutableIdentity));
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

            var captureState = CaptureState(programScene, mapping.ExecutableIdentity);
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
                mapping.ExecutableIdentity,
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
                    mapping.ExecutableIdentity,
                    mapping.DisplayName,
                    mapping.CategoryId,
                    mapping.CategoryName ?? mapping.CategoryId,
                    mapping.Priority,
                    process.IsForeground,
                    captureState == CaptureEvidence.Unambiguous,
                    false,
                    true));

            previews.Add(candidate);
            if (!candidatesByCategory.TryGetValue(mapping.CategoryId, out var categoryCandidates))
            {
                categoryCandidates = new List<Candidate>();
                candidatesByCategory.Add(mapping.CategoryId, categoryCandidates);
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
                hadStale ? "Mapped process observations were stale." : "No mapped, eligible game is running.");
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
            "At least one mapped game is eligible.");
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

        // A basename rule is an explicit fallback for access-denied process
        // inspection. Full-path rules remain exact so two same-named binaries
        // in different directories cannot silently collapse into one mapping.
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
