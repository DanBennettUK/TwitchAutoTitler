namespace TwitchAutoTitler.Core;

public static class RuleValidation
{
    public static IReadOnlyList<string> Validate(AutomationRules? rules)
    {
        var errors = new List<string>();
        if (rules is null)
        {
            return new[] { "Configuration is null." };
        }

        if (rules.SchemaVersion != AutomationRules.CurrentSchemaVersion)
        {
            errors.Add($"Unsupported schema version {rules.SchemaVersion}.");
        }

        if (rules.StabilityDelay < TimeSpan.Zero || rules.StabilityDelay > TimeSpan.FromHours(1))
        {
            errors.Add("StabilityDelay must be between zero and one hour.");
        }

        if (rules.Cooldown < TimeSpan.Zero || rules.Cooldown > TimeSpan.FromHours(24))
        {
            errors.Add("Cooldown must be between zero and 24 hours.");
        }

        if (rules.MaxProcessAge <= TimeSpan.Zero || rules.MaxProviderAge <= TimeSpan.Zero)
        {
            errors.Add("Observation age limits must be positive.");
        }

        if (rules.Mappings is null)
        {
            errors.Add("Mappings cannot be null.");
        }

        if (rules.BlacklistedExecutableIdentities is null)
        {
            errors.Add("Blacklist cannot be null.");
        }

        if (rules.SceneRules is null)
        {
            errors.Add("SceneRules cannot be null.");
        }

        var mappingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in rules.Mappings ?? Array.Empty<GameMapping>())
        {
            if (mapping is null)
            {
                errors.Add("A mapping entry is null.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(mapping.ExecutableIdentity))
            {
                errors.Add("A mapping has an empty executable identity.");
            }

            if (string.IsNullOrWhiteSpace(mapping.DisplayName))
            {
                errors.Add($"Mapping '{mapping.ExecutableIdentity}' has an empty display name.");
            }

            foreach (var identity in mapping.AllExecutableIdentities)
            {
                if (string.IsNullOrWhiteSpace(identity))
                {
                    errors.Add($"Mapping '{mapping.ExecutableIdentity}' has an empty executable identity.");
                    continue;
                }

                if (!mappingIds.Add(identity))
                {
                    errors.Add($"Duplicate mapping identity: {identity}.");
                }
            }

            if (mapping.SteamAppId is not null && !uint.TryParse(mapping.SteamAppId, out _))
            {
                errors.Add($"Mapping '{mapping.ExecutableIdentity}' has an invalid Steam app ID.");
            }

            if (mapping.Priority is < -1000 or > 1000)
            {
                errors.Add($"Priority for {mapping.ExecutableIdentity} is out of range.");
            }
        }

        var blacklisted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var identity in rules.BlacklistedExecutableIdentities ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(identity) || !blacklisted.Add(identity))
            {
                errors.Add("Blacklist identities must be non-empty and unique.");
            }
        }

        var sceneNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules.SceneRules ?? Array.Empty<SceneRule>())
        {
            if (rule is null)
            {
                errors.Add("A scene rule entry is null.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(rule.SceneName) || !sceneNames.Add(rule.SceneName))
            {
                errors.Add("Scene rule names must be non-empty and unique.");
            }

            if (!Enum.IsDefined(rule.Action))
            {
                errors.Add($"Scene rule '{rule.SceneName}' has an unknown action.");
            }

            if (rule.Action == SceneRuleAction.ForceCategory && string.IsNullOrWhiteSpace(rule.CategoryId))
            {
                errors.Add($"Force category scene rule '{rule.SceneName}' has no category ID.");
            }
        }

        if (rules.Pin is not null && string.IsNullOrWhiteSpace(rules.Pin.CategoryId))
        {
            errors.Add("Pin category ID must be non-empty.");
        }

        return errors;
    }
}
