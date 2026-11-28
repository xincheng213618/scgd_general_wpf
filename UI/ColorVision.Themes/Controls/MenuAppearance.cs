using System.Windows;

namespace ColorVision.Themes;

public static class MenuAppearance
{
    public static readonly DependencyProperty ShowIconsProperty = DependencyProperty.RegisterAttached(
        "ShowIcons", typeof(bool), typeof(MenuAppearance),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetShowIcons(DependencyObject element) => (bool)element.GetValue(ShowIconsProperty);

    public static void SetShowIcons(DependencyObject element, bool value) => element.SetValue(ShowIconsProperty, value);
}
