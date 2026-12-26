using ColorVision.Core;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ColorVision.ImageEditor;

/// <summary>A measured value in display units. A missing value is different from zero.</summary>
public sealed record AnalysisWorkbenchMetric(string Name, double? Value, string Unit = "");

public delegate void AnalysisWorkbenchReport(string text, bool warning, Action? details = null,
    IReadOnlyList<AnalysisWorkbenchMetric>? metrics = null);

/// <summary>Allows a menu provider to offer an editable draft without opening its modal dialog.</summary>
public interface IAnalysisWorkbenchProvider
{
    AnalysisWorkbenchEditor? CreateWorkbenchEditor(string actionId);
}

/// <summary>
/// The draft belongs to the current scope. Only RunAsync may persist it. The callback supplies
/// result text, error state and an optional command for opening a detailed result.
/// </summary>
public sealed record AnalysisWorkbenchEditor(
    object Parameters,
    string Scope,
    Func<bool> IsCurrent,
    Func<Action<string, bool, Action?>, Task> RunAsync,
    Action? RestoreGlobal = null)
{
    // Providers compiled against the text-only callback continue to work unchanged.
    public Func<AnalysisWorkbenchReport, Task>? RunWithMetricsAsync { get; init; }

    /// <summary>Optional alternative to the whole-image run. The rectangle is in original image pixels.</summary>
    public Func<RoiRect, AnalysisWorkbenchReport, Task>? RunWithRectangleAsync { get; init; }
}
