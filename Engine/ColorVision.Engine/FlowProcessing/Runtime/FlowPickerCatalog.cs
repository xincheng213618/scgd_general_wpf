using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Engine.FlowProcessing;

/// <summary>Optional project metadata for browsing templates. Step settings are never applied by the picker.</summary>
public interface IFlowPickerGroupProvider
{
    IReadOnlyList<FlowPickerGroup> GetGroups();
}

public sealed record FlowPickerGroup(string Name, bool IsActive, IReadOnlyList<(string Name, string Template)> Steps);

internal sealed record FlowPickerItem(TemplateModel<FlowParam> Template, string Alias, int? Step, string HistoryKey)
{
    public bool IsCurrent { get; init; }
    public string Query { get; init; } = string.Empty;
    public string Number => Step?.ToString("00") ?? string.Empty;
    public string IdLabel => $"#{Template.Id}";
}

internal sealed class FlowPickerCatalog
{
    public string GroupName { get; }
    public FlowPickerItem[] Group { get; }
    public FlowPickerItem[] All { get; }

    public FlowPickerCatalog(IEnumerable<TemplateModel<FlowParam>> templates, IReadOnlyList<FlowPickerGroup> groups)
    {
        var active = groups.FirstOrDefault(g => g.IsActive);
        GroupName = active?.Name ?? string.Empty;
        var steps = (active?.Steps ?? []).Select((step, i) => (step.Template, Index: i + 1))
            .ToLookup(s => s.Template, StringComparer.OrdinalIgnoreCase);
        var aliases = groups.OrderByDescending(g => g.IsActive).SelectMany(g => g.Steps)
            .Where(s => !string.IsNullOrWhiteSpace(s.Name)).ToLookup(s => s.Template, s => s.Name, StringComparer.OrdinalIgnoreCase);

        // Template order and numeric IDs can change. A legacy resource shared by multiple
        // templates needs the name as well, so a history entry never silently picks a sibling.
        var byKey = templates.ToLookup(t => t.Value.FlowKey);
        All = templates.Select(t =>
        {
            string alias = string.Join(" / ", aliases[t.Key].Distinct(StringComparer.OrdinalIgnoreCase));
            int? step = steps[t.Key].Select(s => (int?)s.Index).FirstOrDefault();
            string? key = t.Value.FlowKey;
            if (string.IsNullOrEmpty(key) || byKey[key].Count() != 1)
                key = $"{key}:{t.Key}";
            return new FlowPickerItem(t, alias, step, key);
        }).OrderBy(i => i.Template.Key, StringComparer.CurrentCultureIgnoreCase).ToArray();
        Group = All.Where(i => i.Step != null).OrderBy(i => i.Step).ToArray();
    }

    public FlowPickerItem[] Recent(IEnumerable<string> keys) =>
        keys.Select(key => All.FirstOrDefault(i => i.HistoryKey == key)).OfType<FlowPickerItem>().ToArray();

    public FlowPickerItem[] Search(string text)
    {
        string[] words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return All.Where(item => words.All(word =>
                item.Template.Key.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                item.Alias.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                item.IdLabel.Contains(word, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(i => i.Step ?? int.MaxValue).ToArray();
    }
}
