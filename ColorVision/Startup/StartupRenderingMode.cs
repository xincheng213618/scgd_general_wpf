using ColorVision.UI.Shell;
using ColorVision.Update;
using log4net;
using Microsoft.Win32;
using System;
using System.IO;
using System.Security;
using System.Threading;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision;

internal sealed class StartupRenderingMode
{
    private const string ArgumentName = "software-rendering";
    private const string PreferenceName = "SoftwareRendering";
    private static readonly ILog Log = LogManager.GetLogger(typeof(StartupRenderingMode));
    private readonly string _registryPath;

    internal bool RequestedByArgument { get; }
    internal bool AlwaysUseSoftware { get; private set; }
    internal RenderMode Mode => RequestedByArgument || AlwaysUseSoftware ? RenderMode.SoftwareOnly : RenderMode.Default;

    internal StartupRenderingMode(string[] args, string installationDirectory, string registryRoot = StartupRegistryChecker.RegistryPath)
    {
        var parser = new ArgumentParser();
        parser.AddArgument(ArgumentName, true);
        RequestedByArgument = parser.ParseSnapshot(args).Values.ContainsKey(ArgumentName);
        // Keep this separate from shared configuration and the disposable startup attempt.
        _registryPath = $@"{registryRoot}\Rendering\{ExitUpdateHandoff.GetInstallationKey(installationDirectory)}";
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(_registryPath);
            AlwaysUseSoftware = key?.GetValue(PreferenceName) is 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            Log.Warn("Cannot read the WPF rendering preference. Using launch arguments only.", ex);
        }
    }

    internal void SavePreference(bool enabled)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(_registryPath);
        key.SetValue(PreferenceName, enabled ? 1 : 0, RegistryValueKind.DWord);
        AlwaysUseSoftware = enabled;
    }

    internal static void WarmUpViewer(Dispatcher ui)
    {
        // The first WPF rendering channel initializes the process-wide compositor. Keep it alive
        // until the UI dispatcher has its own channel. No visual or bitmap crosses threads.
        var thread = new Thread(() =>
        {
            try
            {
                var worker = Dispatcher.CurrentDispatcher;
                try
                {
                    _ = RenderCapability.Tier;
                    ui.Invoke(static () => RenderCapability.Tier, DispatcherPriority.Loaded);
                }
                finally
                {
                    worker.InvokeShutdown();
                }
            }
            catch (OperationCanceledException) { } // Closed during startup.
            catch (Exception error)
            {
                Log.Warn("Could not pre-initialize the viewer rendering channel.", error);
            }
        }) { IsBackground = true, Name = "Viewer rendering startup" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    internal void Apply()
    {
        if (RenderOptions.ProcessRenderMode != Mode)
            RenderOptions.ProcessRenderMode = Mode;

        if (RequestedByArgument)
            Log.Warn("WPF software rendering was enabled by --software-rendering.");
        else if (AlwaysUseSoftware)
            Log.Info("WPF software rendering was enabled by the saved preference.");
        else
            Log.Info("WPF is using the default rendering mode.");
    }
}
