using log4net;
using System.Reflection;

namespace ColorVision.UI.Desktop.Settings;

// The window and global search use the same metadata projection. No setting
// controls are created, and property values are not read or changed here.
internal static class SettingEntryCatalog
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(SettingEntryCatalog));

    public static IReadOnlyList<SettingEntry> Create(IEnumerable<ConfigSettingMetadata> settings)
    {
        var entries = new List<SettingEntry>();
        foreach (ConfigSettingMetadata setting in settings)
        {
            try
            {
                PropertyInfo? property = null;
                if (setting.Type == ConfigSettingType.Property)
                {
                    if (setting.Source == null || string.IsNullOrWhiteSpace(setting.BindingName)) continue;
                    property = setting.Source.GetType().GetProperty(setting.BindingName);
                    if (property == null)
                    {
                        Log.Warn($"Setting property not found: {setting.Source.GetType().Name}.{setting.BindingName}");
                        continue;
                    }
                }
                SettingEntry entry = SettingMetadataResolver.CreateEntry(setting, property);
                if (property?.Name == "IsAutoUpdate" && setting.Source?.GetType().FullName == "ColorVision.Update.AutoUpdateConfig")
                {
                    entry.Id = "setting:startup-check-updates";
                    entry.Title = SettingResources.StartupCheckUpdates;
                    entry.Description = SettingResources.StartupCheckUpdatesDescription;
                    entry.SearchText = string.Join(" ", entry.SearchText, entry.Title, entry.Description,
                        SettingResources.StartupCheckUpdatesSearchAliases).ToLowerInvariant();
                }
                entries.Add(entry);
            }
            catch (Exception ex)
            {
                Log.Warn($"Failed to add setting: {setting.Name ?? setting.BindingName}: {ex.Message}");
            }
        }

        return entries;
    }
}
