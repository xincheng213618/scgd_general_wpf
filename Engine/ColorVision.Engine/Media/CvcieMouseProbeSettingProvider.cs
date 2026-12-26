using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Settings;

namespace ColorVision.Engine.Media
{
    public sealed class CvcieMouseProbeSettingProvider : IImageComponent
    {
        public void Execute(ImageView imageView)
        {
            imageView.RegisterSettings(() =>
            {
                var defaults = imageView.Preferences.Global<CvcieMouseProbeOptions>();
                ImageViewSettingsEntry defaultEntry = new(SettingsText.NewItems, Properties.Resources.CvcieProbe, defaults, ImageViewPreferences.Flush)
                {
                    Id = "cvcie-probe-defaults", OwnerId = "Engine", CategoryId = ImageSettingsCategories.Defaults,
                    Scope = ImageSettingsScope.Defaults, Order = 114, Description = SettingsText.DefaultHint
                };
                if (!imageView.Config.GetProperties<bool>("IsCVCIE") && !imageView.Config.GetProperties<bool>("HasCieMeasurements"))
                {
                    return [defaultEntry];
                }
                var current = imageView.Preferences.Profile<CvcieMouseProbeOptions>();
                return
                [
                    new ImageViewSettingsEntry(Properties.Resources.CvcieProbe, Properties.Resources.CvcieProbe, current)
                    {
                        Id = "cvcie-probe", OwnerId = "Engine", CategoryId = "view.cvcie-probe",
                        Scope = ImageSettingsScope.CurrentView, Order = 50, Description = imageView.ConfigurationCode == null ? SettingsText.CurrentOnly : SettingsText.WindowProfile,
                        Actions = ImageSettingsAction.ProfileDefaults<CvcieMouseProbeOptions>(imageView)
                    },
                    defaultEntry,
                ];
            });
        }
    }
}
