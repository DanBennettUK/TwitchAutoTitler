using System.Text.Json.Serialization;
using TwitchAutoTitler.Core;

namespace TwitchAutoTitler.Bridge;

public sealed record ObsInput(bool Streaming, bool StudioMode, string? ProgramScene,
    string? PreviewScene, ObsSourceObservation[] Sources, bool Suspended = false);
public sealed record PluginCommand(string Action, bool Value = false, string? Text = null,
    string? Id = null, string? Name = null, AutomationRules? Rules = null);
public sealed record PublicCategory(string Id, string Name);
public sealed record PluginSnapshot(
    AutomationRules Rules, bool TwitchConfigured, bool Connected, string Account, string Status,
    string Error, string UserCode, string VerificationUrl, bool SigningIn, bool Busy,
    string CurrentCategory, string ProposedCategory, string ProgramScene, bool Streaming,
    bool ManualHold, DateTimeOffset? ReadyAtUtc, string[] Processes,
    PublicCategory[] Categories, string[] History, string LastUpdate);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ObsInput))]
[JsonSerializable(typeof(PluginCommand))]
[JsonSerializable(typeof(PluginSnapshot))]
public partial class BridgeJsonContext : JsonSerializerContext;
