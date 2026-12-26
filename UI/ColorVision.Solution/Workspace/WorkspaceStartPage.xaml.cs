using AvalonDock.Controls;
using AvalonDock.Layout;
using ColorVision.Solution.Editor;
using log4net;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ColorVision.Solution.Workspace;

public partial class WorkspaceStartPage : UserControl, IDisposable
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(WorkspaceStartPage));

    private WebView2? _browser;
    private CoreWebView2? _core;
    private bool _initializing;
    private bool _disposed;

    public WorkspaceStartPage() => InitializeComponent();

    public string PageTitle { get; private set; } = WorkspaceTabCommands.NewTabTitle;

    public event EventHandler? PageTitleChanged;

    private void LocalActions_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        LocalActions.Columns = e.NewSize.Width < 280 ? 1 : 2;
    }

    private void FirstLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is LayoutDocumentPaneControl emptyPane)
        {
            ExpandEmptyPane(emptyPane);
            return;
        }

        Loaded -= FirstLoaded;
        if (!_disposed && IsVisible) AddressBox.Focus();
    }

    private static void ExpandEmptyPane(LayoutDocumentPaneControl pane)
    {
        // AvalonDock gives an empty pane a zero-sized cell. Expand only the last
        // cell in the group, leaving split panes and saved dock lengths alone.
        if (VisualTreeHelper.GetParent(pane) is not LayoutDocumentPaneGroupControl { Children.Count: 1 } group) return;
        if (group.ColumnDefinitions is [{ Width.Value: 0 } column]) column.Width = new GridLength(1, GridUnitType.Star);
        if (group.RowDefinitions is [{ Height.Value: 0 } row]) row.Height = new GridLength(1, GridUnitType.Star);
    }

    private async void Go_Click(object sender, RoutedEventArgs e) => await NavigateFromAddressAsync();

    private async void AddressBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await NavigateFromAddressAsync();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_core?.CanGoBack == true) _core.GoBack();
    }

    private void Forward_Click(object sender, RoutedEventArgs e)
    {
        if (_core?.CanGoForward == true) _core.GoForward();
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => _core?.Reload();

    private async void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        Window? owner = Window.GetWindow(this);
        var dialog = new OpenFileDialog { CheckFileExists = true, Filter = ColorVision.UI.Properties.Resources.AllFiles };
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true)
            await OpenLocalPathAsync(dialog.FileName);
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        Window? owner = Window.GetWindow(this);
        var dialog = new OpenFolderDialog { Title = DisplayText.Get("WorkspaceBrowseFolder") };
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) != true) return;

        ReportOpenResult(ResourceOpenService.Instance.OpenWith(dialog.FolderName, ProjectEditor.EditorId));
    }

    private async Task OpenLocalPathAsync(string path)
    {
        ResourceOpenService resources = ResourceOpenService.Instance;
        ResourceOpenResult result = Directory.Exists(path)
            ? resources.OpenWith(path, ProjectEditor.EditorId)
            : await resources.OpenAsync(path);
        ReportOpenResult(result);
    }

    private void ReportOpenResult(ResourceOpenResult result)
    {
        if (_disposed || result.Canceled) return;
        SetStatus(result.Succeeded ? null : result.ErrorMessage);
    }

    private async Task NavigateFromAddressAsync()
    {
        if (_disposed || _initializing) return;
        if (TryParseLocalPath(AddressBox.Text, out string? path))
        {
            await OpenLocalPathAsync(path);
            return;
        }

        if (!TryParseAddress(AddressBox.Text, out Uri? address))
        {
            SetStatus(DisplayText.Get("WorkspaceWebInvalidAddress"));
            AddressBox.Focus();
            return;
        }

        // Only a real tab owns a browser and releases it on close.
        var page = this;
        if (DataContext is LayoutDocumentPaneControl host)
        {
            if (host.Model is not LayoutDocumentPane { Root: LayoutRoot layout, ChildrenCount: 0 } pane) return;
            page = (WorkspaceStartPage)WorkspaceTabCommands.CreateBlankTab(layout, pane).Content;
        }

        await page.NavigateWebAsync(address);
    }

    private async Task NavigateWebAsync(Uri address)
    {
        AddressBox.Text = address.AbsoluteUri;
        SetStatus(null);
        try
        {
            if (_core is null) await InitializeBrowserAsync();
            if (!_disposed) _core?.Navigate(address.AbsoluteUri);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
            or System.Runtime.InteropServices.COMException or WebView2RuntimeNotFoundException)
        {
            if (_disposed) return;
            Log.Warn("Could not open a webpage in the workspace browser.", ex);
            ReleaseBrowser();
            SetStatus(DisplayText.Get(ex is WebView2RuntimeNotFoundException
                ? "WorkspaceWebRuntimeUnavailable"
                : "WorkspaceWebOpenFailed"));
        }
    }

    private async Task InitializeBrowserAsync()
    {
        _initializing = true;
        GoButton.IsEnabled = false;
        SetStatus(DisplayText.Get("WorkspaceWebStarting"));
        try
        {
            // Keep browser sessions separate from WebViews that are used for application UI and local content.
            string userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ColorVision", "WorkspaceBrowser");
            CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(userDataFolder: userData);
            if (_disposed) return;

            var browser = new WebView2();
            _browser = browser;
            BrowserHost.Content = browser;
            await browser.EnsureCoreWebView2Async(environment);
            if (_disposed) return;

            CoreWebView2 core = browser.CoreWebView2 ?? throw new InvalidOperationException("WebView2 is unavailable.");
            CoreWebView2Settings settings = core.Settings;
            settings.AreHostObjectsAllowed = false;
            settings.IsWebMessageEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            core.NavigationStarting += Browser_NavigationStarting;
            core.NavigationCompleted += Browser_NavigationCompleted;
            core.SourceChanged += Browser_SourceChanged;
            core.DocumentTitleChanged += Browser_DocumentTitleChanged;
            core.HistoryChanged += Browser_HistoryChanged;
            core.NewWindowRequested += Browser_NewWindowRequested;
            core.LaunchingExternalUriScheme += Browser_LaunchingExternalUriScheme;
            _core = core;
            LocalActions.Visibility = Visibility.Collapsed;
            UpdateNavigationButtons();
            SetStatus(null);
        }
        finally
        {
            _initializing = false;
            if (!_disposed) GoButton.IsEnabled = true;
        }
    }

    private void Browser_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (TryParseWebUri(e.Uri, out _))
        {
            SetStatus(null);
            return;
        }

        e.Cancel = true;
        SetStatus(DisplayText.Get("WorkspaceWebInvalidAddress"));
    }

    private void Browser_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
            SetStatus(DisplayText.Get("WorkspaceWebOpenFailed"));
        UpdateNavigationButtons();
    }

    private void Browser_SourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        if (TryParseWebUri(_core?.Source, out Uri? address)) AddressBox.Text = address.AbsoluteUri;
        UpdatePageTitle();
    }

    private void Browser_DocumentTitleChanged(object? sender, object e) => UpdatePageTitle();

    private void Browser_HistoryChanged(object? sender, object e) => UpdateNavigationButtons();

    private void Browser_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (e.IsUserInitiated && TryParseWebUri(e.Uri, out Uri? address)) _core?.Navigate(address.AbsoluteUri);
    }

    private static void Browser_LaunchingExternalUriScheme(object? sender, CoreWebView2LaunchingExternalUriSchemeEventArgs e)
        => e.Cancel = true;

    private void UpdateNavigationButtons()
    {
        BackButton.IsEnabled = _core?.CanGoBack == true;
        ForwardButton.IsEnabled = _core?.CanGoForward == true;
        ReloadButton.IsEnabled = TryParseWebUri(_core?.Source, out _);
    }

    private void UpdatePageTitle()
    {
        string? title = _core?.DocumentTitle?.Trim();
        if (string.IsNullOrEmpty(title) && TryParseWebUri(_core?.Source, out Uri? address)) title = address.Host;
        title = string.IsNullOrEmpty(title) ? WorkspaceTabCommands.NewTabTitle : title;
        if (title == PageTitle) return;

        PageTitle = title;
        PageTitleChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetStatus(string? text)
    {
        Status.Text = text ?? string.Empty;
        Status.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    internal static bool TryParseAddress(string? input, [NotNullWhen(true)] out Uri? address)
    {
        string value = input?.Trim() ?? string.Empty;
        if (value.Length == 0 || value[0] is '/' or '\\' || TryParseLocalPath(value, out _))
        {
            address = null;
            return false;
        }

        int schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd > 0 && Uri.CheckSchemeName(value[..schemeEnd])) return TryParseWebUri(value, out address);

        int authorityEnd = value.IndexOfAny(['/', '?', '#']);
        ReadOnlySpan<char> authority = value.AsSpan(0, authorityEnd < 0 ? value.Length : authorityEnd);
        if (authority.Length > 0 && authority[0] != '[' && authority[^1] == ':')
        {
            address = null;
            return false;
        }

        return TryParseWebUri("https://" + value, out address);
    }

    internal static bool TryParseLocalPath(string? input, [NotNullWhen(true)] out string? path)
    {
        string value = input?.Trim() ?? string.Empty;
        if (value.Length > 1 && value[0] == '"' && value[^1] == '"') value = value[1..^1];

        if (value.StartsWith(@"\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal))
        {
            // A UNC path needs a server and share. A protocol-relative web address has neither a scheme nor a share.
            int shareStart = value.IndexOfAny(['\\', '/'], 2) + 1;
            if (shareStart < 4 || shareStart == value.Length || value[shareStart] is '\\' or '/')
            {
                path = null;
                return false;
            }
        }

        path = Path.IsPathFullyQualified(value) && !value.Any(char.IsControl) ? value : null;
        return path is not null;
    }

    private static bool TryParseWebUri(string? value, [NotNullWhen(true)] out Uri? address)
    {
        if (value is not null && !value.Contains('\\') && !value.Any(char.IsControl) &&
            Uri.TryCreate(value, UriKind.Absolute, out Uri? parsed) &&
            parsed.Scheme is "http" or "https" &&
            parsed.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6 &&
            parsed.UserInfo.Length == 0)
        {
            address = parsed;
            return true;
        }

        address = null;
        return false;
    }

    private void ReleaseBrowser()
    {
        if (_core is { } core)
        {
            core.NavigationStarting -= Browser_NavigationStarting;
            core.NavigationCompleted -= Browser_NavigationCompleted;
            core.SourceChanged -= Browser_SourceChanged;
            core.DocumentTitleChanged -= Browser_DocumentTitleChanged;
            core.HistoryChanged -= Browser_HistoryChanged;
            core.NewWindowRequested -= Browser_NewWindowRequested;
            core.LaunchingExternalUriScheme -= Browser_LaunchingExternalUriScheme;
            _core = null;
        }

        _browser?.Dispose();
        _browser = null;
        BrowserHost.Content = null;
        LocalActions.Visibility = Visibility.Visible;
        UpdatePageTitle();
        UpdateNavigationButtons();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseBrowser();
        GC.SuppressFinalize(this);
    }
}
