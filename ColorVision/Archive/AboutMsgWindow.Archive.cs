using ColorVision.Archive;
using ColorVision.UI;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision;

// With the gallery omitted the compiler removes these hooks, leaving the plain signature.
public partial class AboutMsgWindow
{
    private ArtGallery? _gallery;

    partial void ConfigureSignature()
    {
        var signature = SignatureHost.Child;
        SignatureHost.Child = null;
        var button = new Button
        {
            Content = signature, Style = (Style)Resources["About.Chrome"],
            Width = 56, Height = 32, Margin = new Thickness(-10, 0, 0, -4),
            ToolTip = ArchiveText.Gallery
        };
        AutomationProperties.SetName(button, ArchiveText.Enter);
        button.Click += OpenGallery;
        SignatureHost.Child = button;
    }

    partial void UpdatePage(bool active) => _gallery?.SetAppearance(_dark, active);

    partial void PreviewPageKey(KeyEventArgs e)
    {
        if (_gallery == null || e.Key is not (Key.Escape or Key.Left or Key.Right)) return;
        if (e.Key == Key.Escape) _gallery.GoBack();
        else _gallery.Navigate(e.Key == Key.Left ? -1 : 1);
        e.Handled = true;
    }

    private void OpenGallery(object sender, RoutedEventArgs e)
    {
        if (_gallery != null) return;
        _gallery = new ArtGallery(ConfigService.Instance as ConfigHandler);
        _gallery.ReturnRequested += ReturnToAbout;
        _gallery.PaletteRequested += () => ApplyPalette(!_dark);
        Exhibition.Visibility = Visibility.Collapsed;
        Pages.Children.Add(_gallery);
        SetActive(IsActive);
        ArtGallery.Fade(_gallery);
        _gallery.Focus();
    }

    private void ReturnToAbout()
    {
        if (_gallery == null) return;
        _gallery.SetAppearance(_dark, false);
        Pages.Children.Remove(_gallery);
        _gallery = null;
        Exhibition.Visibility = Visibility.Visible;
        SetActive(IsActive);
        ArtGallery.Fade(Exhibition);
        SignatureHost.Child.Focus();
    }
}
