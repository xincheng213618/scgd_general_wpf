using System;
using System.Diagnostics;
using System.Threading;

namespace ColorVision.UI
{
    public class ConfigService
    {
        private static readonly object Sync = new();
        private static long _revision;
        public static IConfigService Instance { get; private set; } = null!;

        /// <summary>Changes when the service or its set of config instances is replaced, never on an ordinary property edit.</summary>
        public static long Revision => Volatile.Read(ref _revision);
        public static event EventHandler? ConfigurationsChanged;

        public static void SetInstance(IConfigService instance)
        {
            lock (Sync)
            {
                if (ReferenceEquals(Instance, instance)) return;
                if (Instance is IConfigReloadNotifier previous)
                    previous.ConfigsReloaded -= OnConfigsReloaded;
                Instance = instance;
                if (instance is IConfigReloadNotifier current)
                    current.ConfigsReloaded += OnConfigsReloaded;
                Interlocked.Increment(ref _revision);
            }

            NotifyConfigurationChange();
        }

        private static void OnConfigsReloaded(object? sender, EventArgs e)
        {
            Interlocked.Increment(ref _revision);
            NotifyConfigurationChange();
        }

        private static void NotifyConfigurationChange()
        {
            if (ConfigurationsChanged is not { } handlers) return;
            foreach (EventHandler subscriber in handlers.GetInvocationList())
            {
                try { subscriber(Instance, EventArgs.Empty); }
                catch (Exception ex) { Trace.TraceError($"Configuration change listener failed: {ex}"); }
            }
        }
    }
}
