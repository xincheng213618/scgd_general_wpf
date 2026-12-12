using System;
using System.Threading.Tasks;

namespace ColorVision.ImageEditor;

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
    Action? RestoreGlobal = null);
