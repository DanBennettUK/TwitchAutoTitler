namespace TwitchAutoTitler.Core;

public static class MappingRulesEditor
{
    public static bool TryApply(
        AutomationRules rules,
        GameMapping mapping,
        string? selectedIdentity,
        out AutomationRules updatedRules,
        out GameMapping? collision)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(mapping);

        var mappings = rules.Mappings ?? Array.Empty<GameMapping>();
        var requestedIdentities = mapping.AllExecutableIdentities.ToHashSet(StringComparer.OrdinalIgnoreCase);
        collision = mappings.FirstOrDefault(candidate =>
            !candidate.AllExecutableIdentities.Any(identity =>
                string.Equals(identity, selectedIdentity, StringComparison.OrdinalIgnoreCase)) &&
            candidate.AllExecutableIdentities.Any(requestedIdentities.Contains));
        if (collision is not null)
        {
            updatedRules = rules;
            return false;
        }

        updatedRules = rules with
        {
            Mappings = mappings
                .Where(candidate =>
                    !candidate.AllExecutableIdentities.Any(identity =>
                        string.Equals(identity, selectedIdentity, StringComparison.OrdinalIgnoreCase) ||
                        requestedIdentities.Contains(identity)))
                .Append(mapping)
                .ToArray()
        };
        return true;
    }
}
