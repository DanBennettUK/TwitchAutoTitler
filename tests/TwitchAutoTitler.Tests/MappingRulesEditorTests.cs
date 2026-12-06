using TwitchAutoTitler.Core;
using Xunit;

namespace TwitchAutoTitler.Tests;

public sealed class MappingRulesEditorTests
{
    [Fact]
    public void EditingMappingKeepsPriorityEnabledStateAndUnrelatedEntries()
    {
        var existing = Mapping("Game.exe", "Old name", "1", priority: 7, enabled: false);
        var unrelated = Mapping("Other.exe", "Other", "2", priority: -4);
        var rules = Rules(existing, unrelated);
        var edited = Mapping("Renamed.exe", "New name", "3", priority: 11, enabled: false);

        var applied = MappingRulesEditor.TryApply(
            rules, edited, existing.ExecutableIdentity, out var updated, out var collision);

        Assert.True(applied);
        Assert.Null(collision);
        Assert.Equal(11, Assert.Single(updated.Mappings, item => item.ExecutableIdentity == "Renamed.exe").Priority);
        Assert.False(Assert.Single(updated.Mappings, item => item.ExecutableIdentity == "Renamed.exe").Enabled);
        Assert.Equal(unrelated, Assert.Single(updated.Mappings, item => item.ExecutableIdentity == "Other.exe"));
        Assert.DoesNotContain(updated.Mappings, item => item.ExecutableIdentity == "Game.exe");
    }

    [Fact]
    public void AddingMappingKeepsExistingMappings()
    {
        var existing = Mapping("First.exe", "First", "1", priority: 5, enabled: false);
        var rules = Rules(existing);
        var added = Mapping("Second.exe", "Second", "2", priority: 9);

        var applied = MappingRulesEditor.TryApply(
            rules, added, selectedIdentity: null, out var updated, out var collision);

        Assert.True(applied);
        Assert.Null(collision);
        Assert.Equal(2, updated.Mappings.Count);
        Assert.Equal(existing, Assert.Single(updated.Mappings, item => item.ExecutableIdentity == "First.exe"));
        Assert.Equal(added, Assert.Single(updated.Mappings, item => item.ExecutableIdentity == "Second.exe"));
    }

    [Fact]
    public void IdentityCollisionLeavesRulesUnchanged()
    {
        var selected = Mapping("Selected.exe", "Selected", "1");
        var collision = Mapping("Taken.exe", "Taken", "2");
        var rules = Rules(selected, collision);
        var rename = Mapping("taken.EXE", "Renamed", "3");

        var applied = MappingRulesEditor.TryApply(
            rules, rename, selected.ExecutableIdentity, out var updated, out var foundCollision);

        Assert.False(applied);
        Assert.Equal(collision, foundCollision);
        Assert.Same(rules, updated);
    }

    private static AutomationRules Rules(params GameMapping[] mappings) => new()
    {
        Mappings = mappings
    };

    private static GameMapping Mapping(
        string identity,
        string name,
        string categoryId,
        int priority = 0,
        bool enabled = true) =>
        new(identity, name, categoryId, $"Category {categoryId}", priority, enabled);
}
