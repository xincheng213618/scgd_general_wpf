using System;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ColorVision.Archive;

internal partial class FirstStartup : AnimatedFacsimile
{
    internal FirstStartup(Exhibit item)
    {
        InitializeComponent();
        VersionLabel.Text = $"V{item.Version} - {item.Date.Replace('.', '/')}";
        // A 114 px indicator in the original 570 px track. Never start the connection checks.
        Animate(nameof(Sweep), TranslateTransform.XProperty,
            new DoubleAnimation(-228, 228, TimeSpan.FromSeconds(1.4)) { AutoReverse = true });
    }
}
