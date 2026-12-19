using System.Windows;
using System.Windows.Media;

namespace ColorVision.Themes.Tests;

public partial class ThemeResourceTests
{
    [Fact]
    public void SystemFollowingUsesItsOwnProfileAndFailedLoadPreservesLastAppearance()
    {
        Run((app, manager) =>
        {
            manager.AppsTheme = Theme.Light;
            manager.ApplyAppearance(app, Theme.UseSystem, new() { Preset = ThemePreset.Codex }, new() { Preset = ThemePreset.Warm }, null);
            var lightBackground = (Color)app.Resources["CV.Color.Surface.Window"];
            manager.AppsTheme = Theme.Dark;
            Assert.Equal(Theme.UseSystem, manager.CurrentTheme);
            var darkBackground = (Color)app.Resources["CV.Color.Surface.Window"];
            Assert.NotEqual(lightBackground, darkBackground);
            List<string> original = ThemeManager.ResourceDictionaryDark;
            try
            {
                ThemeManager.ResourceDictionaryDark = ["/ColorVision.Themes;component/DoesNotExist.xaml"];
                Assert.ThrowsAny<Exception>(() => manager.ApplyAppearance(app, Theme.Dark, new(), new() { Accent = "#FF0000" }, null));
                Assert.Equal(darkBackground, app.Resources["CV.Color.Surface.Window"]);
                Assert.Equal(Theme.UseSystem, manager.CurrentTheme);
            }
            finally { ThemeManager.ResourceDictionaryDark = original; }
            manager.ApplyThemeChanged(app, Theme.Dark);
            Assert.Equal(darkBackground, app.Resources["CV.Color.Surface.Window"]);
        });
    }
}
