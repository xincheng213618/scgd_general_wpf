using ColorVision.Startup;
using ColorVision.Themes;
using ColorVision.UI;
using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision;

public partial class StartWindow
{
    private bool _presentationClosed;
    private StartupTheme _startupTheme;
    private StartupSurface? _surface;
    private Task _presentationReady = Task.CompletedTask;
    private bool _dark;

    private void InitializePresentation()
    {
        // Capture the saved selection for this splash; changes in Settings apply on the next startup.
        _startupTheme = ConfigService.Instance?.GetRequiredService<ThemeConfig>().StartupTheme ?? StartupTheme.Dark;
        _subscribedThemeManager!.CurrentUIThemeChanged += StartupUiThemeChanged;
        SystemParameters.StaticPropertyChanged += StartupSystemSettingsChanged;
        ApplyStartupPalette(_subscribedThemeManager.CurrentUITheme);
        AutomationProperties.SetItemStatus(StartupRoot, StartupText.PreparingWorkspace);
        _presentationReady = Dispatcher.InvokeAsync(ConnectPresentationAsync, DispatcherPriority.Loaded).Task.Unwrap();
    }

    private void StartupUiThemeChanged(Theme theme)
    {
        if (_startupTheme != StartupTheme.FollowApplication) return;
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(() => StartupUiThemeChanged(theme)); return; }
        if (!_presentationClosed) ApplyStartupPalette(theme);
    }

    private void StartupSystemSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SystemParameters.HighContrast)) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (!_presentationClosed && _subscribedThemeManager != null)
                ApplyStartupPalette(_subscribedThemeManager.CurrentUITheme);
        });
    }

    private void ApplyStartupPalette(Theme theme)
    {
        _dark = _startupTheme switch
        {
            StartupTheme.Light => false,
            StartupTheme.FollowApplication => theme == Theme.Dark,
            _ => true
        };
        Background = SystemParameters.HighContrast ? SystemColors.WindowBrush :
            new SolidColorBrush(_dark ? Color.FromRgb(5, 10, 20) : Color.FromRgb(248, 250, 252));
        bool dark = _dark;
        if (_surface is { } surface)
            surface.Dispatcher.InvokeAsync(() => surface.ApplyPalette(dark));
    }

    private async Task ConnectPresentationAsync()
    {
        if (_presentationClosed) return;
        string headline = StartupText.GetRandomHeadline();
        string version = typeof(StartWindow).Assembly.GetName().Version?.ToString() ?? string.Empty;
        bool dark = _dark;
        if (!SystemParameters.HighContrast && SystemParameters.ClientAreaAnimation &&
            !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged) &&
            RenderOptions.ProcessRenderMode != System.Windows.Interop.RenderMode.SoftwareOnly && (RenderCapability.Tier >> 16) > 0)
        {
            try
            {
                var host = new StartupVisualHost();
                StartupRoot.Child = host;
                _surface = await host.StartAsync(dark, headline, version, StartupCancellationToken);
                if (_presentationClosed) return;
                // A separate PresentationSource doesn't inherit the host's visibility.
                IsVisibleChanged += StartupVisibilityChanged;
                if (!IsVisible) SetSurfaceVisibility(false);
                if (_dark != dark) ApplyStartupPalette(_subscribedThemeManager!.CurrentUITheme);
                return;
            }
            catch (OperationCanceledException) when (_presentationClosed) { return; }
            catch (Exception ex)
            {
                log.Warn("Independent startup display unavailable. Using the window dispatcher.", ex);
            }
        }

        if (!_presentationClosed)
            StartupRoot.Child = _surface = new StartupSurface(_dark, headline, version);
    }

    private void StartupVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        SetSurfaceVisibility((bool)e.NewValue);

    private void SetSurfaceVisibility(bool visible)
    {
        var surface = _surface!;
        surface.Dispatcher.InvokeAsync(() => surface.Visibility = visible ? Visibility.Visible : Visibility.Hidden);
    }

    private Task ShowStageAsync(string stage)
    {
        AutomationProperties.SetItemStatus(StartupRoot, stage);
        return UpdateSurfaceAsync(surface => surface.SetStage(stage));
    }

    private void PostProgress(double completed, double maximum, double weight, bool running, string? stage)
    {
        var surface = _surface!;
        if (stage != null)
            Dispatcher.InvokeAsync(() => AutomationProperties.SetItemStatus(StartupRoot, stage));
        surface.Dispatcher.BeginInvoke(DispatcherPriority.Normal,
            () => surface.UpdateProgress(completed, maximum, weight, running, stage));
    }

    private Task FinishProgressAsync(double maximum, string stage)
    {
        Dispatcher.InvokeAsync(() => AutomationProperties.SetItemStatus(StartupRoot, stage));
        return UpdateSurfaceAsync(surface => surface.Complete(maximum, stage));
    }

    private async Task UpdateSurfaceAsync(Action<StartupSurface> update)
    {
        var surface = _surface!;
        try
        {
            await surface.Dispatcher.InvokeAsync(() => update(surface), DispatcherPriority.Normal);
        }
        catch (OperationCanceledException) when (surface.Dispatcher != Dispatcher && surface.Dispatcher.HasShutdownStarted)
        {
            // Losing the presentation dispatcher must not abort business startup.
            // A real window close still cancels the caller through the startup token.
            StartupCancellationToken.ThrowIfCancellationRequested();
        }
    }

    private void ReleasePresentation()
    {
        _presentationClosed = true;
        IsVisibleChanged -= StartupVisibilityChanged;
        if (_subscribedThemeManager != null) _subscribedThemeManager.CurrentUIThemeChanged -= StartupUiThemeChanged;
        SystemParameters.StaticPropertyChanged -= StartupSystemSettingsChanged;
    }
}
