using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Settings;

namespace ColorVision.Engine.Media
{
    public sealed class CvcieDisplaySettingProvider : IImageComponent
    {
        public void Execute(ImageView imageView)
        {
            imageView.RegisterSettings(() =>
            {
                var config = imageView.Preferences.Global<CvcieDisplayConfig>();
                return [new ImageViewSettingsEntry(SettingsText.FileOpening, "CVCIE", config, ImageViewPreferences.Flush)
                {
                    Id = "cvcie-display", OwnerId = "Engine", CategoryId = ImageSettingsCategories.FileOpening,
                    Scope = ImageSettingsScope.Defaults, Order = 121, Description = SettingsText.FileHint
                }];
            });
        }
    }
}
