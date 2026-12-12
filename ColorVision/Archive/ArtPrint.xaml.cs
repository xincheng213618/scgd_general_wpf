using ColorVision.Archive.ImageLayers;
using ColorVision.Archive.Orbit;
using ColorVision.UI.Views.About;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ColorVision.Archive;

internal partial class ArtPrint : Grid, IAnimatedPrint
{
    private readonly FrameworkElement _scene;

    internal ArtPrint(Exhibit item)
    {
        InitializeComponent();
        _scene = item.Id switch
        {
            "Layers" => new ImageLayersScene { RenderTransform = new TranslateTransform(0, -24) },
            "Orbit" => new OrbitScene(),
            "Iris" => new AboutArtScene { Artwork = AboutArtwork.Vision },
            "LightPath" => new StartupScene(),
            _ => throw new ArgumentOutOfRangeException(nameof(item))
        };
        Children.Insert(0, _scene);
        if (item.IsSplash)
        {
            Width = 820;
            Height = 460;
            SplashPage.Visibility = Visibility.Visible;
            SplashVersion.Text = item.Version;
            Headline.Text = ArchiveText.Get(item.Id + "Headline");
        }
        else
        {
            Width = 880;
            Height = 530;
            AboutPage.Visibility = Visibility.Visible;
            Version.Text = item.Version;
            Build.Text = $"BUILD {item.Date} / X64";
            if (item.Id == "Iris")
            {
                Identity.Margin = new Thickness(43, 140, 0, 0);
                Brand.FontSize = 54;
                Brand.FontWeight = FontWeights.SemiBold;
            }
        }
        Clip = new RectangleGeometry(new Rect(0, 0, Width, Height), 16, 16);
    }

    public void SetAppearance(bool dark, bool moving)
    {
        switch (_scene)
        {
            case ImageLayersScene layers:
                layers.IsDark = dark;
                layers.MotionEnabled = moving;
                break;
            case OrbitScene orbit:
                orbit.IsDark = dark;
                orbit.MotionEnabled = moving;
                break;
            case AboutArtScene about:
                about.IsDark = dark;
                about.MotionEnabled = moving;
                break;
            case StartupScene startup:
                startup.IsDark = dark;
                startup.MotionEnabled = moving;
                break;
        }
    }

    public void TrackPointer(Point? point)
    {
        if (_scene is AboutArtScene about) about.TrackPointer(point);
        else if (_scene is ImageLayersScene layers) layers.TrackPointer(point);
    }
}
