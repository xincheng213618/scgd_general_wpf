using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ColorVision.Archive.SpectralContinuum;

/// <summary>The 2.3.3.13 exhibition surface, with inert chrome and no plugin dependencies.</summary>
internal partial class SpectrumPrint : Grid, IAnimatedPrint
{
    private readonly SpectrumScene _scene = new();
    private (bool Dark, bool Contrast)? _palette;

    internal SpectrumPrint(Exhibit item)
    {
        InitializeComponent();
        Children.Insert(0, _scene);
        VersionLabel.Text = item.Version;
        BuildLabel.Text = $"BUILD {item.Date} / X64";
    }

    public void TrackPointer(Point? point) => _scene.TrackPointer(point);

    public void SetAppearance(bool dark, bool moving)
    {
        _scene.MotionEnabled = moving;
        _scene.IsDark = dark;
        bool contrast = SystemParameters.HighContrast;
        if (_palette == (dark, contrast)) return;
        _palette = (dark, contrast);
        PaletteLabel.Text = dark ? "N O C T U R N E" : "O P A L I N E";
        if (contrast)
        {
            Resources["About.Surface"] = SystemColors.WindowBrush;
            Resources["About.Ink"] = Resources["About.Muted"] = Resources["About.Faint"] = SystemColors.WindowTextBrush;
            Resources["About.Line"] = SystemColors.HighlightBrush;
            return;
        }

        // Original Spectrum palette, independent of the current About window.
        Set("About.Surface", dark ? "#080D19" : "#F1F4FA");
        Set("About.Ink", dark ? "#EDF3FF" : "#202C45");
        Set("About.Muted", dark ? "#99A9C0" : "#5B6C87");
        Set("About.Faint", dark ? "#788AA5" : "#6B7C92");
        Set("About.Line", dark ? "#424D6687" : "#35516B8E");
    }

    private void Set(string key, string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        Resources[key] = brush;
    }
}
