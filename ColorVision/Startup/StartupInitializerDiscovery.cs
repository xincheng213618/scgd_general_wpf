using ColorVision.UI;
using log4net;
using System;
using System.Collections.Generic;

namespace ColorVision.Startup;

/// <summary>Keep failures that happen before an initializer has a usable Name or can run.</summary>
internal static class StartupInitializerDiscovery
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(StartupInitializerDiscovery));

    internal static List<T> Load<T>(List<StartupInitializerResult> failures) where T : class
    {
        void RecordFailure(Type type, Exception error)
        {
            if (typeof(IMainWindowInitialized).IsAssignableFrom(typeof(T))
                && typeof(IBackgroundMainWindowInitializer).IsAssignableFrom(type))
                return;
            failures.Add(new StartupInitializerResult(type.FullName ?? type.Name, TimeSpan.Zero, error));
        }

        var items = AssemblyHandler.Instance.LoadImplementationsWithDiagnostics<T>(RecordFailure);
        // Name and Order are consumed by sorting and progress tracking outside execution guards.
        items.RemoveAll(item =>
        {
            try
            {
                if (item is IInitializer startup)
                {
                    ArgumentException.ThrowIfNullOrWhiteSpace(startup.Name);
                    _ = startup.Order;
                }
                else if (item is IMainWindowInitialized main)
                {
                    ArgumentException.ThrowIfNullOrWhiteSpace(main.Name);
                    _ = main.Order;
                }
                return false;
            }
            catch (Exception ex)
            {
                Log.Error($"Cannot read initializer metadata for '{item.GetType().FullName}'.", ex);
                RecordFailure(item.GetType(), ex);
                return true;
            }
        });
        return items;
    }
}
