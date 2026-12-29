using ColorVision.Engine.Backup;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.Templates;
using ColorVision.SocketProtocol;
using ColorVision.Themes;
using ColorVision.UI;
using ColorVision.UI.HotKey;
using ColorVision.UI.Languages;
using ColorVision.UI.Search;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ColorVision.Settings.Maintenance;

public sealed class ApplicationSettingsBackupProvider : SettingsBackupProvider
{
    public override string Id => "application";
    public override int SchemaVersion => 2;
    public override bool SupportsSchema(int schema) => schema is 1 or 2;
    public override int Order => 10;
    public override string Title => MaintenanceText.Get("WorkstationAppSettings");
    public override string Description => MaintenanceText.Get("WorkstationAppScope");

    protected override IReadOnlyCollection<Type> AmbiguousShortNames { get; } = [typeof(MainWindowConfig), typeof(SocketConfig)];

    protected override IReadOnlyDictionary<Type, string[]> Sections { get; } = new Dictionary<Type, string[]>
    {
        [typeof(ThemeConfig)] = ["Theme", "StartupTheme", "TransparentWindow", "LightAppearance", "DarkAppearance"],
        [typeof(LanguageConfig)] = ["UICulture"],
        [typeof(HotKeyConfig)] = ["Hotkeys"],
        [typeof(MainWindowConfig)] = ["IsOpenStatusBar"],
        [typeof(DisPlayManagerConfig)] = ["StoreIndex", "PinnedControls", "HiddenControls", "ControlGroups",
            "ControlExpandedStates", "Groups", "LastSelectIndex", "LastSelectedControlKey"],
        [typeof(SearchConfig)] = ["EnableMenuIndex", "EnableTemplateIndex", "EnableThirdPartyAppIndex",
            "SearchEngine", "EnableEverythingSearch", "EnableBrowserSearch"],
        [typeof(SocketConfig)] = ["SocketBufferSize", "SocketPhraseType"],
        [typeof(FlowEditorSettings)] = ["ThemeMode", "ShowGrid", "ShowMagnet", "ShowNodeShadow", "NodeCornerRadius",
            "Curvature", "CustomIsDark", "CanvasColor", "SurfaceColor", "GridMajorColor", "GridMinorColor",
            "TextColor", "SecondaryTextColor", "BorderColor", "AccentColor", "SuccessColor", "ErrorColor", "WarningColor"],
        [typeof(TemplateSetting)] = ["DefaultCreateTemplateName", "FlowBrowserListView", "PoiBrowserListView",
            "FlowBrowserIconSize", "PoiBrowserIconSize", "FlowBrowserSort", "PoiBrowserSort",
            "FlowBrowserSortDescending", "PoiBrowserSortDescending", "FlowBrowserGroup", "PoiBrowserGroup"]
    };

    private static readonly string LayoutSection = ConfigSectionNames.GetSectionName(typeof(DisPlayManagerConfig));

    protected override string CaptureAdditionalData(JObject data)
    {
        if (data["settings"]?[LayoutSection] is not { } layout) return "";
        _ = ReadLayout(layout);
        return MaintenanceText.Get("WorkstationLayoutIncluded");
    }

    protected override void PrepareSettings(JObject settings, WorkstationRestorePlan plan)
    {
        RemoveObsoleteSetting<FlowEngineConfig>(settings, "FlowEndDelayMilliseconds");
        if (settings.Remove(LayoutSection, out var layout))
        {
            plan.Settings.StageReplacement(ReadLayout(layout));
            plan.Describe(MaintenanceText.Get("WorkstationLayoutRestore"));
        }
        else if (plan.RestoresDatabase)
        {
            // Old migration packages restore the device codes but have no source layout.
            // A destination's old hidden list can mask every newly restored control.
            plan.Settings.StageReplacement(new DisPlayManagerConfig());
            plan.Describe(MaintenanceText.Get("WorkstationLayoutDefault"));
        }
        base.PrepareSettings(settings, plan);
    }

    private static DisPlayManagerConfig ReadLayout(JToken token)
    {
        var serializer = JsonSerializer.Create(new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error });
        // Deserializing a group with no ID would silently generate a new identity and detach its controls.
        if (token is not JObject { HasValues: true } data ||
            data[nameof(DisPlayManagerConfig.Groups)] is JArray groups &&
                groups.Any(g => g is not JObject group || group[nameof(DisPlayGroupConfig.Id)]?.Type != JTokenType.String) ||
            token.ToObject<DisPlayManagerConfig>(serializer) is not { } layout ||
            layout.Groups == null || layout.Groups.Any(group => group == null || string.IsNullOrWhiteSpace(group.Id)) ||
            layout.Groups.Select(group => group.Id).Distinct(StringComparer.Ordinal).Count() != layout.Groups.Count ||
            layout.StoreIndex == null || layout.PinnedControls == null || layout.HiddenControls == null ||
            layout.ControlGroups == null || layout.ControlExpandedStates == null)
            throw new InvalidDataException(MaintenanceText.Get("WorkstationLayoutInvalid"));
        return layout;
    }
}
