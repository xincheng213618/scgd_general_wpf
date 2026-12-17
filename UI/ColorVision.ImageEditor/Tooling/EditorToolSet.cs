using log4net;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.ImageEditor.Tooling;

/// <summary>Read extension identity once per publication, before looking at any WPF properties.</summary>
internal readonly record struct EditorToolEntry(IEditorTool Tool, string? LegacyId, EditorToolDescriptor? Descriptor)
{
    public string? ToolId => Descriptor?.ToolId ?? LegacyId;
    public string? SlotId => Descriptor?.SlotId ?? ToolId;

    public static EditorToolEntry Read(IEditorTool tool, Func<bool>? isCurrent = null)
    {
        string? legacyId = tool.GuidId;
        EditorToolDescriptor? descriptor = null;
        if (tool is IDescribedEditorTool described && (isCurrent == null || isCurrent()))
        {
            descriptor = described.Descriptor;
            ArgumentNullException.ThrowIfNull(descriptor);
            ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.ToolId);
            if (descriptor.SlotId != null) ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.SlotId);
        }
        return new(tool, legacyId, descriptor);
    }
}

/// <summary>Effective tools for one view. The legacy collection remains mutable between publications.</summary>
internal sealed class EditorToolSet
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(EditorToolSet));
    internal static readonly EditorToolSet Empty = new([], []);
    private readonly IEditorTool[] _globals;
    internal IReadOnlyList<EditorToolEntry> Entries { get; }

    private EditorToolSet(IEditorTool[] globals, List<EditorToolEntry> entries)
    {
        _globals = globals;
        Entries = entries;
    }

    internal bool Matches(IList<IEditorTool> globals)
    {
        if (globals.Count != _globals.Length) return false;
        for (int i = 0; i < globals.Count; i++)
            if (!ReferenceEquals(globals[i], _globals[i])) return false;
        return true;
    }

    internal static EditorToolSet? Resolve(IList<IEditorTool> globals, IReadOnlyList<IEditorTool> content, Func<bool> isCurrent)
    {
        // Getters can publish new content or edit the public collection synchronously.
        var snapshot = globals.ToArray();
        List<EditorToolEntry> entries = new(snapshot.Length + content.Count);
        HashSet<string> overrides = new(StringComparer.Ordinal);
        if (!Append(content, true) || !Append(snapshot, false)) return null;
        return new(snapshot, entries);

        bool Append(IReadOnlyList<IEditorTool> tools, bool isContent)
        {
            foreach (var tool in tools)
            {
                if (!isCurrent()) return false;
                if (tool == null) continue;
                try
                {
                    var entry = EditorToolEntry.Read(tool, isCurrent);
                    if (!isCurrent()) return false;
                    if (!string.IsNullOrWhiteSpace(entry.SlotId))
                    {
                        if (isContent) overrides.Add(entry.SlotId);
                        else if (overrides.Contains(entry.SlotId)) continue;
                    }
                    entries.Add(entry);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.Warn($"Skip editor tool {tool.GetType().FullName} with unreadable identity.", ex);
                }
            }
            return isCurrent();
        }
    }

    internal IEditorTool? FindUnique(Func<EditorToolEntry, bool> match, string key)
    {
        IEditorTool? found = null;
        foreach (var entry in Entries)
        {
            if (!match(entry)) continue;
            if (found != null)
            {
                Log.Warn($"Ambiguous editor tool '{key}': {found.GetType().FullName} and {entry.Tool.GetType().FullName}.");
                return null;
            }
            found = entry.Tool;
        }
        return found;
    }
}
