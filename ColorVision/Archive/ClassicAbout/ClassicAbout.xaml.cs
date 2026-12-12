using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ColorVision.Archive;

// Three snapshots of the same About dialog. Preserve its artwork without the old window,
// machine queries, or dependency on the current TextShape implementation.
internal partial class ClassicAbout : AnimatedFacsimile
{
    internal ClassicAbout(Exhibit item)
    {
        InitializeComponent();

        // cfc1dd206b (July 2023). This seven-color wash survived both later redesigns.
        Color[] colors = [Colors.Red, Colors.Orange, Colors.Yellow, Colors.Green, Colors.DarkGreen, Colors.Blue, Colors.Violet];
        var wash = new ColorAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(2.1) };
        for (int i = 0; i < colors.Length; i++)
            wash.KeyFrames.Add(new LinearColorKeyFrame(colors[i], TimeSpan.FromMilliseconds(i * 300)));
        Animate(nameof(Tint), SolidColorBrush.ColorProperty, wash);

        if (item.Id == "Rainbow")
        {
            Width = 500;
            Height = 400;
            Confirm.Visibility = Visibility.Visible;
            Badge.Visibility = Visibility.Collapsed;
            Build.Text = $"ColorVision (64位) -  {item.Version}";
            return;
        }

        Build.Text = $"ColorVision (64位 -  {item.Version} -.NET Core 8 Build {item.Date.Replace('.', '/')})";
        Animate(nameof(Rotation), RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)));
        Animate(nameof(Leading), GradientStop.OffsetProperty, new DoubleAnimation(.6, .1, TimeSpan.FromSeconds(2)) { AutoReverse = true });
        Animate(nameof(Trailing), GradientStop.OffsetProperty, new DoubleAnimation(.4, .9, TimeSpan.FromSeconds(1)) { AutoReverse = true });
        if (item.Id == "Wordmark")
        {
            // ac8f97e27c (July 2024). The logo moves one pixel, at different periods on each axis.
            Animate(nameof(Tremor), TranslateTransform.XProperty, Shake(800, [0, 1, 1, 1, 0, -1, -1, -1, 0]));
            Animate(nameof(Tremor), TranslateTransform.YProperty, Shake(200, [1, 1, 0, -1, -1, -1, 0, 1, 1]));
            DrawText("COLOR");
        }
        else
        {
            // be5e77ea1a (December 2025). At runtime the version replaced the XAML placeholder.
            Page.Margin = new Thickness(20, 30, 10, 10);
            Company.Text = string.Empty;
            Company.Margin = new Thickness(5, 15, 5, 20);
            Vision.Visibility = Agreement.Visibility = Visibility.Collapsed;
            Hardware.Visibility = Visibility.Visible;
            Build.Margin = new Thickness(0);
            Copyright.Text = "CopyRight © 2024-2026 ColorVision All Rigths Reserved";
            DrawText(item.Version);
        }
    }

    private void DrawText(string text)
    {
        var label = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 50, Brushes.Black, 1);
        Lettering.Width = label.Width;
        Lettering.Height = label.Height;
        Lettering.Data = label.BuildGeometry(new Point());
    }

    private static DoubleAnimationUsingKeyFrames Shake(int period, int[] offsets)
    {
        var shake = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(period) };
        for (int i = 0; i < offsets.Length; i++)
            shake.KeyFrames.Add(new LinearDoubleKeyFrame(offsets[i], TimeSpan.FromMilliseconds(i * 25)));
        return shake;
    }
}
