using System.Text.Json.Serialization;

namespace TwitchAutoTitler.Core;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AutomationRules))]
[JsonSerializable(typeof(TwitchTokenSet))]
[JsonSerializable(typeof(Dictionary<string, string>))]
public partial class CoreJsonContext : JsonSerializerContext;
