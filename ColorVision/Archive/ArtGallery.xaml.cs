using ColorVision.Archive.SpectralContinuum;
using ColorVision.UI;
using System;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ColorVision.Archive;

internal interface IAnimatedPrint
{
    void SetAppearance(bool dark, bool moving);
    void TrackPointer(Point? point);
}

internal sealed record Exhibit(string Id, string Date, string Version, bool IsSplash)
{
    public string Title => ArchiveText.Get(Id);
    public FrameworkElement Create() => Id switch
    {
        "First" => new FirstAbout(),
        "Halo" => new BlueHalo(),
        "Spectrum" => new SpectrumPrint(this),
        _ => new ArtPrint(this)
    };
}

internal partial class ArtGallery : Grid
{
    internal static readonly Exhibit[] Collection =
    [
        new("First", "2023.05.29", "1.0.0.10", false),
        new("Halo", "2025.09.23", "1.3.12.10", true),
        new("Layers", "2026.09.08", "1.4.14.23", false),
        new("Orbit", "2026.09.08", "1.4.14.23", true),
        new("Spectrum", "2026.09.08", "2.3.3.13", false),
        new("Iris", "2026.12.12", "1.4.18.114", false),
        new("LightPath", "2026.12.12", "1.4.18.114", true)
    ];

    private readonly ConfigHandler? _store;
    private readonly ArtworkConfig _config;
    private readonly Border _mount = new() { Background = Brushes.Transparent };
    private readonly Thickness _inset;
    private Exhibit[] _visible = Collection;
    private bool _onlySaved;
    private bool _paused;
    private bool _dark;
    private bool _active;
    private int _index;
    internal bool Expanded { get; private set; }
    internal Exhibit Current => _visible[_index];
    internal event Action? ReturnRequested;
    internal event Action? PaletteRequested;

    internal ArtGallery(ConfigHandler? store)
    {
        InitializeComponent();
        _store = store;
        _config = store?.GetRequiredService<ArtworkConfig>() ?? new ArtworkConfig();
        _inset = Stage.Margin;
        Stage.Child = _mount;
        Loaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged += AnimationSettingsChanged;
            RenderCapability.TierChanged += RenderTierChanged;
        };
        Unloaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= AnimationSettingsChanged;
            RenderCapability.TierChanged -= RenderTierChanged;
        };
        ShowCollection(Collection.First(item => item.Id == "Layers"));
    }

    private void AnimationSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
            Dispatcher.InvokeAsync(() => { if (IsLoaded) UpdateMotion(); });
    }

    private void RenderTierChanged(object? sender, EventArgs e) => UpdateMotion();

    private void ShowCollection(Exhibit selected)
    {
        var saved = Collection.Where(x => _config.Favorites.Contains(x.Id)).ToArray();
        if (saved.Length == 0) _onlySaved = false;
        _visible = _onlySaved ? saved : Collection;
        FilterButton.IsEnabled = saved.Length > 0;
        FilterLabel.Text = $"{ArchiveText.Get(_onlySaved ? "All" : "Favorites")}  {(_onlySaved ? Collection.Length : saved.Length)}";
        FilterButton.ToolTip = FilterLabel.Text;
        PreviousButton.IsEnabled = NextButton.IsEnabled = _visible.Length > 1;
        Rail.Children.Clear();
        for (int i = 0; i < _visible.Length; i++)
        {
            var button = new Button
            {
                Style = (Style)Resources["Action"], Height = 32, Width = 41, Tag = i,
                ToolTip = $"{_visible[i].Title}  ·  {_visible[i].Date}",
                Content = new Border { Height = 3, Width = 30, CornerRadius = new CornerRadius(2) }
            };
            button.Click += Rail_Click;
            Rail.Children.Add(button);
        }
        Select(Math.Max(0, Array.IndexOf(_visible, selected)));
    }

    internal void Navigate(int offset)
    {
        if (_visible.Length > 1) Select((_index + offset + _visible.Length) % _visible.Length);
    }

    private void Select(int index)
    {
        _index = index;
        if (Rail.IsKeyboardFocusWithin) Rail.Children[index].Focus();
        var item = Current;
        NameLabel.Text = item.Title;
        KindLabel.Text = (item.Id == "Spectrum" ? "Spectrum  ·  " : "") + ArchiveText.Get(item.IsSplash ? "Splash" : "About");
        Stamp.Text = $"{item.Date}   /   v{item.Version}";
        Description.Text = ArchiveText.Get(item.Id + "Note");
        bool saved = _config.Favorites.Contains(item.Id);
        FavoriteLabel.Text = ArchiveText.Get(saved ? "Remove" : "Add");
        FavoriteButton.ToolTip = ArchiveText.Get(saved ? "Unsave" : "Add");
        Bookmark.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, saved ? "About.Ink" : "About.Surface");
        for (int i = 0; i < Rail.Children.Count; i++)
        {
            var segment = (Border)((Button)Rail.Children[i]).Content;
            segment.SetResourceReference(BackgroundProperty, i == index ? "About.Brand" : "About.Muted");
            segment.Opacity = i == index ? 1 : .34;
        }

        if (_mount.Tag as Exhibit != item)
        {
            if (_mount.Child is IAnimatedPrint previous) previous.SetAppearance(_dark, false);
            _mount.Child = item.Create();
            _mount.Tag = item;
            Fade(_mount);
        }
        UpdateMotion();
    }

    internal void SetAppearance(bool dark, bool active)
    {
        _dark = dark;
        _active = active;
        Atmosphere.Opacity = SystemParameters.HighContrast ? 0 : dark ? 1 : .54;
        UpdateMotion();
    }

    private static bool CanAnimate => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast &&
        RenderOptions.ProcessRenderMode != System.Windows.Interop.RenderMode.SoftwareOnly && (RenderCapability.Tier >> 16) > 0;

    private void UpdateMotion()
    {
        bool showPlay = _mount.Child is IAnimatedPrint && CanAnimate;
        if (!showPlay && PlayButton.IsKeyboardFocused) ExpandButton.Focus();
        PlayButton.Visibility = showPlay ? Visibility.Visible : Visibility.Collapsed;
        PlayButton.ToolTip = ArchiveText.Get(_paused ? "Play" : "Pause");
        PlayIcon.Data = Geometry.Parse(_paused ? "M 0,0 L 11,7 0,14 Z" : "M 0,0 H 3 V 13 H 0 Z M 8,0 H 11 V 13 H 8 Z");
        if (_mount.Child is IAnimatedPrint print) print.SetAppearance(_dark, _active && !_paused);
    }

    internal static void Fade(UIElement view)
    {
        if (CanAnimate)
            view.BeginAnimation(OpacityProperty, new DoubleAnimation(.15, 1, TimeSpan.FromMilliseconds(245)) { FillBehavior = FillBehavior.Stop });
    }

    private void ToggleSize()
    {
        Expanded = !Expanded;
        Frame.Visibility = Expanded ? Visibility.Collapsed : Visibility.Visible;
        Stage.Margin = Expanded ? new Thickness(0) : _inset;
        Stage.StretchDirection = Expanded ? StretchDirection.Both : StretchDirection.DownOnly;
        Stage.ToolTip = Expanded ? ArchiveText.Collapse : null;
        if (Expanded) Focus();
        else ExpandButton.Focus();
        Fade(Stage);
    }

    internal void GoBack()
    {
        if (Expanded) ToggleSize();
        else ReturnRequested?.Invoke();
    }

    private void Favorite_Click(object sender, RoutedEventArgs e)
    {
        if (_store == null || !_config.Toggle(Current.Id, _store))
        {
            Description.Text = ArchiveText.Get("Failed");
            return;
        }
        ShowCollection(Current);
    }

    private void Filter_Click(object sender, RoutedEventArgs e)
    {
        _onlySaved = !_onlySaved;
        ShowCollection(Current);
    }

    private void Rail_Click(object sender, RoutedEventArgs e) => Select((int)((Button)sender).Tag);
    private void Play_Click(object sender, RoutedEventArgs e) { _paused = !_paused; UpdateMotion(); }
    private void Back_Click(object sender, RoutedEventArgs e) => GoBack();
    private void Palette_Click(object sender, RoutedEventArgs e) => PaletteRequested?.Invoke();
    private void Close_Click(object sender, RoutedEventArgs e) => Window.GetWindow(this)?.Close();
    private void Previous_Click(object sender, RoutedEventArgs e) => Navigate(-1);
    private void Next_Click(object sender, RoutedEventArgs e) => Navigate(1);
    private void Expand_Click(object sender, RoutedEventArgs e) => ToggleSize();

    private void Stage_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ToggleSize();
    }

    private void Stage_MouseMove(object sender, MouseEventArgs e)
    {
        if (_mount.Child is IAnimatedPrint print) print.TrackPointer(e.GetPosition(_mount.Child));
    }

    private void Stage_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_mount.Child is IAnimatedPrint print) print.TrackPointer(null);
    }
}
