using ColorVision.Common.MVVM;
using ColorVision.Properties;
using ColorVision.Themes;
using ColorVision.UI;
using ColorVision.UI.HotKey;
using ColorVision.UI.Menus;
using ColorVision.UI.Views.About;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace ColorVision;

public class AboutMsgExport : MenuItemBase, IHotKey, IStatusBarProvider
{
    public HotKeys HotKeys => new(Resources.About, new Hotkey(), Execute) { Description = BuiltInHotkeyDescriptions.OpenAbout };
    public override string OwnerGuid => "Help";
    public override string GuidId => "AboutMsg";
    public override int Order => 100000;
    public override string Header => Resources.MenuAbout;

    public IEnumerable<StatusBarMeta> GetStatusBarIconMetadata()
    {
        var about = RelayCommand;
        yield return new StatusBarMeta
        {
            Id = "ColorVisionVersion",
            Name = Resources.Version,
            Description = DisplayText.Get("VersionStatusBarTooltip"),
            TargetName = MenuItemConstants.MainWindowTarget,
            Type = StatusBarType.Text,
            Alignment = StatusBarAlignment.Left,
            Order = -1,
            Source = AboutMsgWindow.VersionText,
            BindingName = ".",
            TextForegroundResourceKey = SystemParameters.HighContrast ? null : "CV.Text.WorkspaceMuted",
            Command = new RelayCommand(about.Execute, e =>
                e is MouseButtonEventArgs { ChangedButton: MouseButton.Left, ClickCount: 2 } && about.CanExecute(e)),
        };
    }

    public override void Execute()
    {
        new AboutMsgWindow { Owner = Application.Current.GetActiveWindow(), WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
    }
}

public partial class AboutMsgWindow : Window
{
    internal static string VersionText { get; } = typeof(AboutMsgWindow).Assembly.GetName().Version?.ToString() ?? "—";

    private ThemeManager? _themePublisher;
    private bool _dark;
    private bool _closed;
    private readonly Brush _brandBrush;

    public AboutMsgWindow()
    {
        InitializeComponent();
        ConfigureSignature();
        _brandBrush = (Brush)Resources["About.Brand"];
        Icon = null;
        AboutWindowChrome.FitToWorkArea(this, 16);
        Closing += (_, _) => Owner?.Activate();

        VersionLabel.Text = VersionText;
        BuildLabel.Text = $"BUILD {File.GetLastWriteTime(typeof(AboutMsgWindow).Assembly.Location):yyyy.MM.dd} / X{IntPtr.Size * 8}";
        RuntimeLabel.Text = $".NET {Environment.Version} / {IntPtr.Size * 8}-BIT";
        CopyrightLabel.Text = $"© 2023–{DateTime.Now.Year} ColorVision";
        ApplyPalette(ThemeManager.Current.CurrentUITheme == Theme.Dark);
        Loaded += Window_Loaded;
        Activated += Window_Activated;
        Deactivated += Window_Deactivated;
    }

    partial void ConfigureSignature();
    partial void UpdatePage(bool active);
    partial void PreviewPageKey(KeyEventArgs e);

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= Window_Loaded;
        _themePublisher = ThemeManager.Current;
        _themePublisher.CurrentUIThemeChanged += ThemeChanged;
        SystemParameters.StaticPropertyChanged += SystemSettingsChanged;
        ApplyPalette(_themePublisher.CurrentUITheme == Theme.Dark);
        SetActive(IsActive);
    }

    private void ThemeChanged(Theme theme)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(() => ThemeChanged(theme)); return; }
        if (!_closed) ApplyPalette(theme == Theme.Dark);
    }

    private void SystemSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
            Dispatcher.InvokeAsync(() => { if (!_closed) ApplyPalette(_dark); });
    }

    private void ApplyPalette(bool dark)
    {
        _dark = dark;
        bool highContrast = SystemParameters.HighContrast;
        Resources["About.Brand"] = highContrast ? SystemColors.WindowTextBrush : _brandBrush;
        void SetBrush(string key, string value) => Resources[key] = FreezeBrush((Color)ColorConverter.ConvertFromString(value));
        SetBrush("About.Ink", dark ? "#EDF3FF" : "#101D33");
        SetBrush("About.Muted", dark ? "#99A9C0" : "#475A73");
        SetBrush("About.Faint", dark ? "#788AA5" : "#5F7186");
        SetBrush("About.Line", dark ? "#424D6687" : "#35516B8E");
        SetBrush("About.Surface", dark ? "#FF050A14" : "#FFF8FAFC");
        SetBrush("About.Hover", dark ? "#246794CD" : "#1853678F");
        Background = (Brush)Resources["About.Surface"];
        if (highContrast)
        {
            Resources["About.Surface"] = Background = SystemColors.WindowBrush;
            Resources["About.Ink"] = Resources["About.Muted"] = Resources["About.Faint"] = SystemColors.WindowTextBrush;
            Resources["About.Line"] = Resources["About.Hover"] = SystemColors.HighlightBrush;
        }
        SpectralScene.IsDark = dark;
        UpdatePage(IsActive);
    }

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void PaletteButton_Click(object sender, RoutedEventArgs e) => ApplyPalette(!_dark);
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
    private void Window_Activated(object? sender, EventArgs e) => SetActive(true);
    private void Window_Deactivated(object? sender, EventArgs e) => SetActive(false);

    private void SetActive(bool active)
    {
        SpectralScene.MotionEnabled = active && Exhibition.Visibility == Visibility.Visible;
        UpdatePage(active);
    }

    private void Exhibition_MouseMove(object sender, MouseEventArgs e) => SpectralScene.TrackPointer(e.GetPosition(Exhibition));
    private void Exhibition_MouseLeave(object sender, MouseEventArgs e) => SpectralScene.TrackPointer(null);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.IsRepeat) { e.Handled = true; return; }
        PreviewPageKey(e);
        if (e.Handled) return;
        if (e.Key != Key.Escape) { base.OnPreviewKeyDown(e); return; }
        Close();
        e.Handled = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        if (_themePublisher != null) _themePublisher.CurrentUIThemeChanged -= ThemeChanged;
        _themePublisher = null;
        SystemParameters.StaticPropertyChanged -= SystemSettingsChanged;
        SetActive(false);
        base.OnClosed(e);
    }
}
