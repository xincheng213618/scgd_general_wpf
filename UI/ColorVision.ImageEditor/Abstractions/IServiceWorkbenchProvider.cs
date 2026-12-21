using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.ImageEditor;

/// <summary>Optional inline alternative to a service menu command's standalone window.</summary>
public interface IServiceWorkbenchProvider
{
    IServiceWorkbenchEditor? CreateServiceEditor(string actionId);
}

public interface IServiceWorkbenchEditor : IDisposable
{
    FrameworkElement View { get; }
    bool IsCurrent { get; }
    bool CanRun { get; }
    event EventHandler? CanRunChanged;

    // Cancellation stops observing this run. A submitted service job still belongs to service history.
    Task RunAsync(AnalysisWorkbenchReport report, CancellationToken cancellationToken);
}
