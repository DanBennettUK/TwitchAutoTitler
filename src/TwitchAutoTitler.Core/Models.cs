using System.Text.Json.Serialization;

namespace TwitchAutoTitler.Core;

public readonly record struct ProcessInstanceKey(
    string ExecutableIdentity,
    int ProcessId,
    DateTimeOffset StartTimeUtc)
{
    public bool IsValid =>
        !string.IsNullOrWhiteSpace(ExecutableIdentity) &&
        ProcessId > 0 &&
        StartTimeUtc != default;
}

public sealed record ProcessObservation(
    ProcessInstanceKey Instance,
    DateTimeOffset ObservedAtUtc,
    bool IsRunning,
    bool IsForeground,
    string? DisplayName = null);

public sealed record ObsSourceObservation(
    string SourceIdentity,
    string? ExecutableIdentity,
    bool Enabled,
    bool Visible,
    bool ExplicitCapture,
    bool CaptureHintAmbiguous,
    bool ParentVisible = true)
{
    public bool IsEffectivelyVisible => Enabled && Visible && ParentVisible;
}

public sealed record ObsSceneObservation(
    string Name,
    bool IsProgramScene,
    bool IsPreviewScene,
    IReadOnlyList<ObsSourceObservation> Sources);

public sealed record ObsObservation(
    DateTimeOffset ObservedAtUtc,
    bool IsConnected,
    bool IsStreaming,
    bool? StudioModeEnabled,
    string? ProgramSceneName,
    string? PreviewSceneName,
    IReadOnlyList<ObsSceneObservation> Scenes);

public sealed record TwitchObservation(
    DateTimeOffset ObservedAtUtc,
    bool IsConnected,
    bool IsAuthorized,
    bool IsLive,
    string? CurrentCategoryId,
    string? CurrentCategoryName);

public sealed record ProviderSnapshot(
    DateTimeOffset ObservedAtUtc,
    IReadOnlyList<ProcessObservation> Processes,
    ObsObservation Obs,
    TwitchObservation Twitch);

public sealed record GameMapping(
    string ExecutableIdentity,
    string DisplayName,
    string? CategoryId,
    string? CategoryName,
    int Priority = 0,
    bool Enabled = true)
{
    public string? SteamAppId { get; init; }
    public IReadOnlyList<string>? AdditionalExecutableIdentities { get; init; }

    [JsonIgnore]
    public IEnumerable<string> AllExecutableIdentities =>
        new[] { ExecutableIdentity }
            .Concat(AdditionalExecutableIdentities ?? Array.Empty<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase);
}

public enum SceneRuleAction
{
    Suspend,
    ForceCategory
}

public sealed record SceneRule(
    string SceneName,
    SceneRuleAction Action,
    string? CategoryId = null,
    string? CategoryName = null,
    bool Enabled = true);

public sealed record PinSelection(string CategoryId, string CategoryName);

public sealed record AutomationRules
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public bool AutomationEnabled { get; init; }
    public bool Paused { get; init; }
    public TimeSpan StabilityDelay { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan Cooldown { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan MaxProcessAge { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan MaxProviderAge { get; init; } = TimeSpan.FromSeconds(45);
    public IReadOnlyList<GameMapping> Mappings { get; init; } = Array.Empty<GameMapping>();
    public IReadOnlyList<string> BlacklistedExecutableIdentities { get; init; } = Array.Empty<string>();
    public IReadOnlyList<SceneRule> SceneRules { get; init; } = Array.Empty<SceneRule>();
    public PinSelection? Pin { get; init; }
}

public sealed record PendingCandidate(
    string CategoryId,
    string CategoryName,
    ProcessInstanceKey? WinnerInstance,
    DateTimeOffset EligibleSinceUtc,
    string? ProgramSceneName = null);

public sealed record DecisionState(
    string? LastObservedCategoryId = null,
    string? LastAutomaticCategoryId = null,
    DateTimeOffset? LastAutomaticChangeAtUtc = null,
    PendingCandidate? Pending = null,
    bool ManualHold = false,
    bool OwnWriteInFlight = false,
    IReadOnlySet<string>? InvalidCategoryIds = null,
    bool ResumePending = false)
{
    public static DecisionState Empty { get; } = new();
}

public enum DecisionKind
{
    NoAction,
    Blocked,
    Pending,
    RecommendChange
}

public enum DecisionReason
{
    None,
    AutomationDisabled,
    Paused,
    ObservationInFuture,
    ObservationStale,
    ObsUnavailable,
    ObsNotStreaming,
    TwitchUnavailable,
    TwitchAuthorizationInvalid,
    TwitchChannelOffline,
    ManualHold,
    SceneSuspended,
    UnknownCategory,
    NoEligibleGame,
    Blacklisted,
    AmbiguousCandidates,
    CandidateStability,
    Cooldown,
    AlreadyCurrent,
    Pinned,
    SceneCategory,
    ExplicitCapture,
    Foreground,
    PreviousSelection,
    SoleCandidate
}

public sealed record CandidatePreview(
    string ExecutableIdentity,
    string DisplayName,
    string CategoryId,
    string CategoryName,
    int Priority,
    bool IsForeground,
    bool HasExplicitCaptureHint,
    bool IsBlacklisted,
    bool IsEligible,
    ProcessInstanceKey? Instance = null);

public sealed record CategoryDecision(
    DecisionKind Kind,
    DecisionReason Reason,
    DateTimeOffset EvaluatedAtUtc,
    string? CategoryId,
    string? CategoryName,
    string? WinningExecutableIdentity,
    DateTimeOffset? ReadyAtUtc,
    string Explanation);

public sealed record DecisionEvaluation(
    CategoryDecision Decision,
    DecisionState NextState,
    IReadOnlyList<CandidatePreview> Candidates);
