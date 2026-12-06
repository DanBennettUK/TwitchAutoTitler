using TwitchAutoTitler.Core;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class DecisionEngineTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 15, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NewRulesArePreviewOnlyUntilExplicitlyEnabled()
    {
        var rules = Rules(Mapping("game-a", "A", "1")) with { AutomationEnabled = false };
        var result = Evaluate(rules, DecisionState.Empty, Start, Process("game-a", 10, Start, true));

        Assert.Equal(DecisionKind.Blocked, result.Decision.Kind);
        Assert.Equal(DecisionReason.AutomationDisabled, result.Decision.Reason);
        Assert.Equal("1", result.Decision.CategoryId);
        Assert.Single(result.Candidates);
        Assert.Null(result.NextState.Pending);
    }

    [Fact]
    public void SteamExecutablesForOneGameProduceOneCandidate()
    {
        var mapping = Mapping("launcher.exe", "PUBG: BATTLEGROUNDS", "578080") with
        {
            SteamAppId = "578080",
            AdditionalExecutableIdentities = ["TslGame.exe"]
        };
        var result = Evaluate(Rules(mapping), DecisionState.Empty, Start,
            Process("launcher.exe", 10, Start, false),
            Process("TslGame.exe", 11, Start, true));

        Assert.Single(result.Candidates);
        Assert.Equal("TslGame.exe", result.Candidates[0].ExecutableIdentity);
        Assert.Equal("578080", result.Decision.CategoryId);
    }

    [Fact]
    public void RuleValidationRejectsAliasesUsedByAnotherGame()
    {
        var first = Mapping("launcher.exe", "PUBG: BATTLEGROUNDS", "578080") with
        {
            SteamAppId = "578080",
            AdditionalExecutableIdentities = ["TslGame.exe"]
        };
        var second = Mapping("TslGame.exe", "Other", "2");

        var errors = RuleValidation.Validate(Rules(first, second));

        Assert.Contains(errors, error => error.Contains("Duplicate mapping identity: TslGame.exe", StringComparison.Ordinal));
    }

    [Fact]
    public void RejectedCategoryIsHeldOutUntilRulesAreReloaded()
    {
        var rules = Rules(Mapping("game-a", "A", "1"));
        var state = DecisionState.Empty with
        {
            InvalidCategoryIds = new HashSet<string>(StringComparer.Ordinal) { "1" }
        };

        var result = Evaluate(rules, state, Start, Process("game-a", 10, Start, true));

        Assert.Equal(DecisionKind.Blocked, result.Decision.Kind);
        Assert.Equal(DecisionReason.UnknownCategory, result.Decision.Reason);
    }

    [Fact]
    public void CandidateTimerPersistsAcrossFreshProviderSamples()
    {
        var rules = Rules(Mapping("game-a", "A", "1"));
        var first = Evaluate(rules, DecisionState.Empty, Start, Process("game-a", 10, Start, false));
        var second = Evaluate(rules, first.NextState, Start.AddSeconds(10), Process("game-a", 10, Start.AddSeconds(10), false));
        var ready = Evaluate(rules, second.NextState, Start.AddSeconds(15), Process("game-a", 10, Start.AddSeconds(15), false));

        Assert.Equal(DecisionKind.Pending, first.Decision.Kind);
        Assert.Equal(DecisionKind.Pending, second.Decision.Kind);
        Assert.Equal(DecisionKind.RecommendChange, ready.Decision.Kind);
        Assert.Equal(Start.AddSeconds(15), ready.Decision.ReadyAtUtc);
    }

    [Fact]
    public void AlreadyCurrentWinnerClearsPreviousCandidatesStabilityTimer()
    {
        var rules = Rules(Mapping("game-a", "A", "1"), Mapping("game-b", "B", "2"));
        var first = EvaluateWithCategory(rules, DecisionState.Empty, Start,
            "1", Process("game-a", 10, Start, false), Process("game-b", 11, Start, true));
        var currentA = EvaluateWithCategory(rules, first.NextState, Start.AddSeconds(1),
            "1", Process("game-a", 10, Start.AddSeconds(1), true), Process("game-b", 11, Start.AddSeconds(1), false));
        var returnedB = EvaluateWithCategory(rules, currentA.NextState, Start.AddSeconds(2),
            "1", Process("game-a", 10, Start.AddSeconds(2), false), Process("game-b", 11, Start.AddSeconds(2), true));

        Assert.Equal(DecisionKind.Pending, first.Decision.Kind);
        Assert.Equal(DecisionReason.AlreadyCurrent, currentA.Decision.Reason);
        Assert.Null(currentA.NextState.Pending);
        Assert.Equal(DecisionKind.Pending, returnedB.Decision.Kind);
        Assert.Equal(Start.AddSeconds(17), returnedB.Decision.ReadyAtUtc);
    }

    [Fact]
    public void ResumeWaitsForFreshTrustedCategoryBeforeClearingManualHold()
    {
        var rules = Rules(Mapping("game-a", "A", "1"));
        var state = DecisionState.Empty with
        {
            LastObservedCategoryId = "old",
            ManualHold = true,
            ResumePending = true
        };
        var now = Start;
        var processes = new[] { Process("game-a", 10, now, true) };
        var obs = new ObsObservation(now, true, true, false, "Program", null,
            new[] { new ObsSceneObservation("Program", true, false, Array.Empty<ObsSourceObservation>()) });
        var unavailable = new ProviderSnapshot(now, processes, obs,
            new TwitchObservation(now, false, false, false, null, null));
        var stillHeld = DecisionEngine.Evaluate(rules, state, unavailable, now);

        Assert.True(stillHeld.NextState.ManualHold);
        Assert.True(stillHeld.NextState.ResumePending);
        Assert.Equal("old", stillHeld.NextState.LastObservedCategoryId);

        var available = unavailable with
        {
            Twitch = new TwitchObservation(now.AddSeconds(1), true, true, true, "external", "External")
        };
        var resumed = DecisionEngine.Evaluate(rules, stillHeld.NextState, available, now.AddSeconds(1));

        Assert.False(resumed.NextState.ManualHold);
        Assert.False(resumed.NextState.ResumePending);
        Assert.Equal("external", resumed.NextState.LastObservedCategoryId);
        Assert.Equal(DecisionKind.Pending, resumed.Decision.Kind);
    }

    [Fact]
    public void TemporaryProviderOutagePreservesBaselineForExternalEditDetection()
    {
        var rules = Rules(Mapping("game-a", "A", "1"));
        var state = DecisionState.Empty with { LastObservedCategoryId = "old" };
        var processes = new[] { Process("game-a", 10, Start, true) };
        var obs = new ObsObservation(Start, true, true, false, "Program", null,
            new[] { new ObsSceneObservation("Program", true, false, Array.Empty<ObsSourceObservation>()) });
        var outage = new ProviderSnapshot(Start, processes, obs,
            new TwitchObservation(Start, false, false, false, null, null));
        var disconnected = DecisionEngine.Evaluate(rules, state, outage, Start);
        var recovered = outage with
        {
            Twitch = new TwitchObservation(Start.AddSeconds(1), true, true, true, "external", "External")
        };

        var result = DecisionEngine.Evaluate(rules, disconnected.NextState, recovered, Start.AddSeconds(1));

        Assert.Equal("old", disconnected.NextState.LastObservedCategoryId);
        Assert.True(result.NextState.ManualHold);
        Assert.Equal(DecisionReason.ManualHold, result.Decision.Reason);
    }

    [Fact]
    public void EqualPriorityFocusSelectsFocusedGameAfterStability()
    {
        var rules = Rules(Mapping("game-a", "A", "1"), Mapping("game-b", "B", "2"));
        var first = Evaluate(rules, DecisionState.Empty, Start, Process("game-a", 10, Start, true), Process("game-b", 11, Start, false));
        var focusB = Evaluate(rules, first.NextState, Start.AddSeconds(1), Process("game-a", 10, Start.AddSeconds(1), false), Process("game-b", 11, Start.AddSeconds(1), true));
        var readyB = Evaluate(rules, focusB.NextState, Start.AddSeconds(16), Process("game-a", 10, Start.AddSeconds(16), false), Process("game-b", 11, Start.AddSeconds(16), true));

        Assert.Equal(DecisionKind.Pending, first.Decision.Kind);
        Assert.Equal("2", focusB.Decision.CategoryId);
        Assert.Equal(DecisionKind.RecommendChange, readyB.Decision.Kind);
        Assert.Equal("2", readyB.Decision.CategoryId);
        Assert.Equal(DecisionReason.Foreground, readyB.Decision.Reason);
    }

    [Fact]
    public void HigherPriorityGameWinsOverForegroundEvidence()
    {
        var rules = Rules(Mapping("game-a", "A", "1", priority: 10), Mapping("game-b", "B", "2"));
        var result = Evaluate(rules, DecisionState.Empty, Start, Process("game-a", 10, Start, false), Process("game-b", 11, Start, true));

        Assert.Equal(DecisionKind.Pending, result.Decision.Kind);
        Assert.Equal("1", result.Decision.CategoryId);
    }

    [Fact]
    public void BlacklistExcludesHigherPriorityGameBeforeRanking()
    {
        var rules = Rules(
            Mapping("game-a", "A", "1", priority: 10),
            Mapping("game-b", "B", "2")) with { BlacklistedExecutableIdentities = new[] { "game-a" } };
        var result = Evaluate(rules, DecisionState.Empty, Start, Process("game-a", 10, Start, true), Process("game-b", 11, Start, false));

        Assert.Equal(DecisionKind.Pending, result.Decision.Kind);
        Assert.Equal("2", result.Decision.CategoryId);
        Assert.DoesNotContain(result.Candidates, candidate => candidate.ExecutableIdentity == "game-a");
    }

    [Fact]
    public void ManualHoldCannotBeBypassedByPin()
    {
        var rules = Rules(Mapping("game-a", "A", "1")) with { Pin = new PinSelection("2", "Pinned") };
        var result = Evaluate(rules, DecisionState.Empty with { ManualHold = true }, Start, Process("game-a", 10, Start, true));

        Assert.Equal(DecisionKind.Blocked, result.Decision.Kind);
        Assert.Equal(DecisionReason.ManualHold, result.Decision.Reason);
    }

    [Fact]
    public void SceneForceCategoryUsesStabilityDelay()
    {
        var rules = Rules(Mapping("game-a", "A", "1")) with
        {
            SceneRules = new[] { new SceneRule("Program", SceneRuleAction.ForceCategory, "2", "Scene category") }
        };
        var first = Evaluate(rules, DecisionState.Empty, Start, Process("game-a", 10, Start, true));
        var ready = Evaluate(rules, first.NextState, Start.AddSeconds(15), Process("game-a", 10, Start.AddSeconds(15), true));

        Assert.Equal(DecisionKind.Pending, first.Decision.Kind);
        Assert.Equal(DecisionReason.CandidateStability, first.Decision.Reason);
        Assert.Equal(DecisionKind.RecommendChange, ready.Decision.Kind);
        Assert.Equal(DecisionReason.SceneCategory, ready.Decision.Reason);
    }

    [Fact]
    public void PinSkipsStabilityButReleaseStartsFreshTimer()
    {
        var pinnedRules = Rules(Mapping("game-a", "A", "1")) with { Pin = new PinSelection("2", "Pinned") };
        var pinned = Evaluate(pinnedRules, DecisionState.Empty, Start, Process("game-a", 10, Start, true));
        var releasedRules = pinnedRules with { Pin = null };
        var released = Evaluate(releasedRules, pinned.NextState, Start, Process("game-a", 10, Start, true));

        Assert.Equal(DecisionKind.RecommendChange, pinned.Decision.Kind);
        Assert.Equal(DecisionReason.Pinned, pinned.Decision.Reason);
        Assert.Equal(DecisionKind.Pending, released.Decision.Kind);
        Assert.Equal(Start.AddSeconds(15), released.Decision.ReadyAtUtc);
    }

    [Fact]
    public void EqualRankedGamesWithoutEvidenceRemainAmbiguous()
    {
        var rules = Rules(Mapping("game-a", "A", "1"), Mapping("game-b", "B", "2"));
        var result = Evaluate(rules, DecisionState.Empty, Start, Process("game-a", 10, Start, false), Process("game-b", 11, Start, false));

        Assert.Equal(DecisionKind.NoAction, result.Decision.Kind);
        Assert.Equal(DecisionReason.AmbiguousCandidates, result.Decision.Reason);
    }

    [Fact]
    public void UnmappedBrowserDoesNotReplaceRunningMappedGame()
    {
        var rules = Rules(Mapping("game-a", "A", "1"));
        var result = Evaluate(rules, DecisionState.Empty, Start,
            Process("game-a", 10, Start, false),
            Process("browser", 11, Start, true));

        Assert.Equal(DecisionKind.Pending, result.Decision.Kind);
        Assert.Equal("1", result.Decision.CategoryId);
    }

    [Fact]
    public void AmbiguousCaptureHintDoesNotChooseBetweenEqualGames()
    {
        var rules = Rules(Mapping("game-a", "A", "1"), Mapping("game-b", "B", "2"));
        var program = new ObsSceneObservation("Program", true, false, new[]
        {
            new ObsSourceObservation("capture-a", "game-a", true, true, true, true),
            new ObsSourceObservation("capture-b", "game-b", true, true, true, true)
        });
        var result = Evaluate(rules, DecisionState.Empty, Start,
            Process("game-a", 10, Start, false), Process("game-b", 11, Start, false), scenes: new[] { program });

        Assert.Equal(DecisionReason.AmbiguousCandidates, result.Decision.Reason);
    }

    [Fact]
    public void ExecutablesMappingToSameCategoryAreDeduplicated()
    {
        var rules = Rules(Mapping("game-a", "A", "1"), Mapping("game-b", "B", "1"));
        var result = Evaluate(rules, DecisionState.Empty, Start, Process("game-a", 10, Start, false), Process("game-b", 11, Start, false));

        Assert.Equal(DecisionKind.Pending, result.Decision.Kind);
        Assert.Single(result.Candidates);
        Assert.Equal("1", result.Decision.CategoryId);
    }

    [Fact]
    public void ProcessRestartInvalidatesPendingCandidate()
    {
        var rules = Rules(Mapping("game-a", "A", "1"));
        var first = Evaluate(rules, DecisionState.Empty, Start, Process("game-a", 10, Start, true));
        var restarted = Evaluate(rules, first.NextState, Start.AddSeconds(1), Process("game-a", 12, Start.AddSeconds(1), true));
        var beforeNewReady = Evaluate(rules, restarted.NextState, Start.AddSeconds(10), Process("game-a", 12, Start.AddSeconds(10), true));

        Assert.Equal(DecisionKind.Pending, first.Decision.Kind);
        Assert.Equal(DecisionKind.Pending, restarted.Decision.Kind);
        Assert.Equal(Start.AddSeconds(16), beforeNewReady.Decision.ReadyAtUtc);
    }

    [Fact]
    public void ProgramSceneChangeInvalidatesPendingCandidate()
    {
        var rules = Rules(Mapping("game-a", "A", "1"));
        var sceneA = new[] { new ObsSceneObservation("Program A", true, false, Array.Empty<ObsSourceObservation>()) };
        var sceneB = new[] { new ObsSceneObservation("Program B", true, false, Array.Empty<ObsSourceObservation>()) };
        var first = Evaluate(rules, DecisionState.Empty, Start, Process("game-a", 10, Start, true), scenes: sceneA);
        var changed = Evaluate(rules, first.NextState, Start.AddSeconds(10), Process("game-a", 10, Start.AddSeconds(10), true), scenes: sceneB);

        Assert.Equal(DecisionKind.Pending, first.Decision.Kind);
        Assert.Equal(Start.AddSeconds(25), changed.Decision.ReadyAtUtc);
    }

    [Fact]
    public void StaleProviderObservationBlocksDecision()
    {
        var rules = Rules(Mapping("game-a", "A", "1"));
        var result = Evaluate(rules, DecisionState.Empty, Start.AddSeconds(60), Process("game-a", 10, Start, true), snapshotObservedAt: Start);

        Assert.Equal(DecisionKind.Blocked, result.Decision.Kind);
        Assert.Equal(DecisionReason.ObservationStale, result.Decision.Reason);
    }

    [Fact]
    public void FutureProcessStartTimeBlocksDecision()
    {
        var rules = Rules(Mapping("game-a", "A", "1"));
        var future = new ProcessObservation(
            new ProcessInstanceKey("game-a", 10, Start.AddSeconds(1)), Start, true, true);
        var result = Evaluate(rules, DecisionState.Empty, Start, future);

        Assert.Equal(DecisionKind.Blocked, result.Decision.Kind);
        Assert.Equal(DecisionReason.ObservationInFuture, result.Decision.Reason);
    }

    [Fact]
    public void PreviewSceneCaptureDoesNotSupplyProgramEvidence()
    {
        var rules = Rules(Mapping("game-a", "A", "1"), Mapping("game-b", "B", "2"));
        var preview = new ObsSceneObservation("Preview", false, true,
            new[] { new ObsSourceObservation("preview-source", "game-b", true, true, true, false) });
        var program = new ObsSceneObservation("Program", true, false, Array.Empty<ObsSourceObservation>());
        var result = Evaluate(rules, DecisionState.Empty, Start, Process("game-a", 10, Start, false), Process("game-b", 11, Start, false), scenes: new[] { program, preview });

        Assert.Equal(DecisionReason.AmbiguousCandidates, result.Decision.Reason);
    }

    [Fact]
    public void HiddenNestedSourceDoesNotSupplyCaptureEvidence()
    {
        var rules = Rules(Mapping("game-a", "A", "1"), Mapping("game-b", "B", "2"));
        var program = new ObsSceneObservation("Program", true, false,
            new[] { new ObsSourceObservation("nested", "game-b", true, true, true, false, ParentVisible: false) });
        var result = Evaluate(rules, DecisionState.Empty, Start, Process("game-a", 10, Start, false), Process("game-b", 11, Start, false), scenes: new[] { program });

        Assert.Equal(DecisionReason.AmbiguousCandidates, result.Decision.Reason);
    }

    [Fact]
    public void UnknownCategoryMappingIsBlocked()
    {
        var rules = Rules(Mapping("game-a", "A", null));
        var result = Evaluate(rules, DecisionState.Empty, Start, Process("game-a", 10, Start, true));

        Assert.Equal(DecisionKind.Blocked, result.Decision.Kind);
        Assert.Equal(DecisionReason.UnknownCategory, result.Decision.Reason);
    }

    [Fact]
    public void SceneSuspendBlocksEvenWhenPinIsConfigured()
    {
        var rules = Rules(Mapping("game-a", "A", "1")) with
        {
            Pin = new PinSelection("2", "Pinned"),
            SceneRules = new[] { new SceneRule("Program", SceneRuleAction.Suspend) }
        };
        var result = Evaluate(rules, DecisionState.Empty, Start, Process("game-a", 10, Start, true));

        Assert.Equal(DecisionKind.Blocked, result.Decision.Kind);
        Assert.Equal(DecisionReason.SceneSuspended, result.Decision.Reason);
    }

    [Fact]
    public void RecordingWithoutStreamingBlocks()
    {
        var rules = Rules(Mapping("game-a", "A", "1"));
        var now = Start;
        var obs = new ObsObservation(now, true, false, false, "Program", null,
            new[] { new ObsSceneObservation("Program", true, false, Array.Empty<ObsSourceObservation>()) });
        var twitch = new TwitchObservation(now, true, true, true, "old", "Old");
        var snapshot = new ProviderSnapshot(now, new[] { Process("game-a", 10, now, true) }, obs, twitch);
        var result = DecisionEngine.Evaluate(rules, DecisionState.Empty, snapshot, now);

        Assert.Equal(DecisionReason.ObsNotStreaming, result.Decision.Reason);
    }

    [Fact]
    public void ExternalCategoryEditEntersManualHold()
    {
        var rules = Rules(Mapping("game-a", "A", "1"));
        var state = DecisionState.Empty with { LastObservedCategoryId = "old" };
        var now = Start;
        var obs = new ObsObservation(now, true, true, false, "Program", null,
            new[] { new ObsSceneObservation("Program", true, false, Array.Empty<ObsSourceObservation>()) });
        var twitch = new TwitchObservation(now, true, true, true, "external", "External");
        var snapshot = new ProviderSnapshot(now, new[] { Process("game-a", 10, now, true) }, obs, twitch);
        var result = DecisionEngine.Evaluate(rules, state, snapshot, now);

        Assert.Equal(DecisionReason.ManualHold, result.Decision.Reason);
        Assert.True(result.NextState.ManualHold);
    }

    [Fact]
    public async Task ConfigurationStoreRejectsNullCollectionsAndClearsSessionPin()
    {
        var path = Path.Combine(Path.GetTempPath(), $"twitch-autotitler-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(path, "{\"schemaVersion\":1,\"mappings\":null,\"blacklistedExecutableIdentities\":[],\"sceneRules\":[]}");
            var store = new RuleConfigurationStore();
            await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(path));

            var rules = Rules(Mapping("game-a", "A", "1")) with { Pin = new PinSelection("2", "Pinned") };
            await store.SaveAsync(path, rules);
            var loaded = await store.LoadAsync(path);
            Assert.Null(loaded.Pin);
            Assert.True(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".bak");
        }
    }

    [Fact]
    public void RuleValidationRejectsUnknownSceneAction()
    {
        var errors = RuleValidation.Validate(new AutomationRules
        {
            SceneRules = new[] { new SceneRule("Program", (SceneRuleAction)999) }
        });

        Assert.Contains(errors, error => error.Contains("unknown action", StringComparison.OrdinalIgnoreCase));
    }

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

    private static ProcessObservation Process(string identity, int pid, DateTimeOffset observedAt, bool foreground) =>
        new(new ProcessInstanceKey(identity, pid, Start.AddSeconds(-1)), observedAt, true, foreground);

    private static DecisionEvaluation Evaluate(
        AutomationRules rules,
        DecisionState state,
        DateTimeOffset now,
        params ProcessObservation[] processes) => Evaluate(rules, state, now, processes, now, null);

    private static DecisionEvaluation Evaluate(
        AutomationRules rules,
        DecisionState state,
        DateTimeOffset now,
        ProcessObservation process,
        ProcessObservation? second = null,
        IReadOnlyList<ObsSceneObservation>? scenes = null,
        DateTimeOffset? snapshotObservedAt = null) => Evaluate(
        rules,
        state,
        now,
        second is null ? new[] { process } : new[] { process, second },
        snapshotObservedAt ?? now,
        scenes);

    private static DecisionEvaluation Evaluate(
        AutomationRules rules,
        DecisionState state,
        DateTimeOffset now,
        IReadOnlyList<ProcessObservation> processes,
        DateTimeOffset snapshotObservedAt,
        IReadOnlyList<ObsSceneObservation>? scenes)
    {
        var actualScenes = scenes ?? new[] { new ObsSceneObservation("Program", true, false, Array.Empty<ObsSourceObservation>()) };
        var programSceneName = actualScenes.FirstOrDefault(scene => scene.IsProgramScene)?.Name ?? "Program";
        var obs = new ObsObservation(snapshotObservedAt, true, true, false, programSceneName, null, actualScenes);
        var twitch = new TwitchObservation(snapshotObservedAt, true, true, true, "old", "Old");
        return DecisionEngine.Evaluate(rules, state,
            new ProviderSnapshot(snapshotObservedAt, processes, obs, twitch), now);
    }

    private static DecisionEvaluation EvaluateWithCategory(
        AutomationRules rules,
        DecisionState state,
        DateTimeOffset now,
        string currentCategoryId,
        params ProcessObservation[] processes)
    {
        var obs = new ObsObservation(now, true, true, false, "Program", null,
            new[] { new ObsSceneObservation("Program", true, false, Array.Empty<ObsSourceObservation>()) });
        var twitch = new TwitchObservation(now, true, true, true, currentCategoryId, currentCategoryId);
        return DecisionEngine.Evaluate(rules, state,
            new ProviderSnapshot(now, processes, obs, twitch), now);
    }
}
