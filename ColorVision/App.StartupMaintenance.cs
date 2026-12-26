using ColorVision.Recovery;
using ColorVision.Solution.Workspace;
using ColorVision.UI;
using ColorVision.Update;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;

namespace ColorVision;

public partial class App : IUpdateShutdownHost
{
    private WeakReference<Window>? _preparedRecovery;
    private Window? _updateDialog;
    private Window? _disabledForUpdate;
    private bool _maintenanceExitRequested;

    internal void ShutdownForMaintenance()
    {
        // This is independent of replacement success: even a failed launch must not install an
        // unrelated update that became ready while the failure message was pumping events.
        _maintenanceExitRequested = true;
        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            Shutdown();
    }

    internal static bool ShouldApplyPrefetchedUpdateOnExit(bool maintenanceExitRequested)
        => !maintenanceExitRequested;

    internal void PrepareRuntimeRecovery(Window operationWindow)
    {
        ArgumentNullException.ThrowIfNull(operationWindow);
        Dispatcher.VerifyAccess();
        _preparedRecovery = null;
        PrepareUpdateWindows(operationWindow, () => StartupMaintenanceController.ThrowIfBlocked(this));
        // The modal recovery dialog requests consent before download and stays busy until handoff.
        _preparedRecovery = new(operationWindow);
    }

    void IUpdateShutdownHost.PrepareForUpdate(bool restoringSnapshot) => Dispatcher.Invoke(() =>
    {
        if (MainWindow is not MainWindow { IsLoaded: true } main) return; // Startup recovery or an associated package.
        _updateDialog = restoringSnapshot
            ? Windows.OfType<ApplicationSnapshotsWindow>().SingleOrDefault(window => window.IsBusy)
            : (Window?)Windows.OfType<ApplicationSnapshotsWindow>().SingleOrDefault(window => window.IsRestoringVersion)
                ?? Windows.OfType<StartupRecoveryWindow>().SingleOrDefault(window => !window.CanContinueStartup);
        bool prepared = _updateDialog != null && _preparedRecovery != null
            && _preparedRecovery.TryGetTarget(out Window? previous) && ReferenceEquals(previous, _updateDialog);
        _preparedRecovery = null;
        if (prepared)
            CheckUpdateWork();
        else
            PrepareUpdateWindows(_updateDialog, CheckUpdateWork);

        // Do not allow edits between consent and an async staging/elevation step.
        if (main.IsEnabled)
        {
            _disabledForUpdate = main;
            main.SetCurrentValue(Window.IsEnabledProperty, false);
        }
    });

    void IUpdateShutdownHost.ValidateUpdateShutdown() => Dispatcher.Invoke(CheckUpdateWork);

    private void CheckUpdateWork()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            throw new OperationCanceledException(StartupMaintenanceText.Get("ApplicationUnavailable"));
        if (MainWindow is MainWindow { IsLoaded: true })
            StartupMaintenanceController.ThrowIfWorkActive(this, _updateDialog);
    }

    void IUpdateShutdownHost.CancelUpdateShutdown() => Dispatcher.Invoke(() =>
    {
        _updateDialog = null;
        Window? main = _disabledForUpdate;
        _disabledForUpdate = null;
        main?.SetCurrentValue(Window.IsEnabledProperty, true);
    });

    private void PrepareUpdateWindows(Window? operationWindow, Action validate)
    {
        validate();
        // This existing method prepares dirty documents without removing them from the workspace.
        if (!EditorDocumentService.TryCloseAllDocuments())
            throw new OperationCanceledException(StartupMaintenanceText.Get("OperationCancelled"));

        Window[] otherWindows = Windows.Cast<Window>()
            .Where(window => ShouldCloseBeforeRecovery(window, MainWindow, operationWindow))
            .OrderByDescending(GetOwnerDepth).ToArray();
        if (!TryCloseMaintenanceWindows(otherWindows, validate))
            throw new OperationCanceledException(StartupMaintenanceText.Get("OperationCancelled"));

        ConfigHandler.GetInstance().SaveConfigs();
        validate();
    }

    internal static bool ShouldCloseBeforeRecovery(Window window, Window mainWindow, Window? operationWindow)
    {
        if (ReferenceEquals(window, mainWindow)) return false;
        for (Window? current = operationWindow; current != null; current = current.Owner)
            if (ReferenceEquals(window, current)) return false;
        return true;
    }

    internal bool TryRestartForMaintenance(StartupMaintenanceMode mode, IReadOnlyList<string> skippedPluginKeys)
    {
        StartupMaintenanceController.ThrowIfBlocked(this);
        string executablePath = Environment.ProcessPath ?? string.Empty;
        if (!File.Exists(executablePath))
            throw new InvalidOperationException(StartupMaintenanceText.Get("ApplicationUnavailable"));
        ProcessStartInfo startInfo = StartupMaintenanceController.CreateRestartStartInfo(executablePath, Environment.ProcessId, mode, skippedPluginKeys);
        Window primaryWindow = MainWindow;
        ShutdownMode previousShutdownMode = ShutdownMode;
        bool previousReplacement = _isSingleInstanceReplacement;
        bool handedOff = false;
        ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
        try
        {
            // Child windows must see their own Closing event; owner shutdown skips those save/cancel hooks.
            Window[] windows = Windows.Cast<Window>()
                .OrderBy(window => ReferenceEquals(window, primaryWindow) ? 1 : 0)
                .ThenByDescending(GetOwnerDepth).ToArray();
            if (!TryCloseMaintenanceWindows(windows, () =>
                {
                    StartupMaintenanceController.ThrowIfBlocked(this);
                    ConfigHandler.GetInstance().SaveConfigs();
                }))
                return false;

            // All windows explicitly accepted closing. The child waits before reading configuration or
            // acquiring the single-instance mutex; normal exit cleanup can finish writing first.
            StartupMaintenanceController.FinishAcceptedClose(
                () =>
                {
                    using Process replacement = Process.Start(startInfo)
                        ?? throw new InvalidOperationException(StartupMaintenanceText.Get("ApplicationUnavailable"));
                    _isSingleInstanceReplacement = true;
                    handedOff = true;
                },
                exception => MessageBox.Show(
                    string.Format(StartupMaintenanceText.Get("RestartFailedAfterClose"), exception.Message),
                    "ColorVision", MessageBoxButton.OK, MessageBoxImage.Warning),
                ShutdownForMaintenance);
            return handedOff;
        }
        finally
        {
            if (!handedOff)
            {
                _isSingleInstanceReplacement = previousReplacement;
                if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                    ShutdownMode = previousShutdownMode;
            }
        }
    }

    internal static bool TryCloseMaintenanceWindows(IReadOnlyList<Window> windows, Action beforeAcceptedClose)
    {
        foreach (Window window in windows)
        {
            bool closed = false;
            Exception? closeFailure = null;
            void OnClosed(object? sender, EventArgs args) => closed = true;
            void OnClosing(object? sender, CancelEventArgs args)
            {
                if (args.Cancel) return;
                try { beforeAcceptedClose(); }
                catch (Exception ex) { closeFailure = ex; args.Cancel = true; }
            }
            window.Closed += OnClosed;
            window.Closing += OnClosing;
            try { window.Close(); }
            finally
            {
                window.Closed -= OnClosed;
                window.Closing -= OnClosing;
            }
            if (closeFailure != null) throw closeFailure;
            if (!closed) return false;
        }
        return true;
    }

    private static int GetOwnerDepth(Window window)
    {
        int depth = 0;
        for (Window? owner = window.Owner; owner != null; owner = owner.Owner) depth++;
        return depth;
    }
}
