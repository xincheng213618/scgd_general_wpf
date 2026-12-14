using System.Windows.Media;

namespace ColorVision.UI.Search;

internal sealed class SearchPaletteEntry
{
    internal SearchPaletteEntry(SearchResultItem result, bool available, string? section = null)
    {
        Result = result;
        IsAvailable = available;
        Section = section;
        Context = result.CategoryKey switch
        {
            "Templates" or "FlowNodes" or "External" => result.Description,
            _ when result.Context.Length > 0 && result.Context != result.Title => result.Context,
            _ => result.Category
        };
        Description = !available ? SearchPaletteText.Get("Unavailable") : result.GuidId switch
        {
            "external:browser" => SearchPaletteText.Get("WebHint"),
            "external:everything" => SearchPaletteText.Get("EverythingHint"),
            _ when result.CategoryKey == "FlowNodes" => SearchPaletteText.Get("NodeHint"),
            _ when result.CategoryKey == "Templates" => $"{result.Category}  ›  {result.Description}",
            _ => result.Description
        };
    }

    internal SearchResultItem Result { get; }
    public string Title => Result.Title;
    public string Context { get; }
    public string Description { get; }
    public string? Section { get; }
    public string ShortcutText => Result.ShortcutText;
    public bool HasShortcut => ShortcutText.Length > 0;
    public bool IsAvailable { get; }
    public string Details => $"{Title}  ·  {Context}\n{Description}";
    public ImageSource? Image => Result.Source.Type == SearchType.ThirdPartyApp ? Result.Source.Icon as ImageSource : null;

    // Line icons share a 24 × 24 view box and inherit the current theme's text and selection brushes.
    public string IconPath => Result.GuidId switch
    {
        SearchMenuId.Flow => "M9,3 H15 V9 H9 Z M12,9 V13 M5,16 V13 H19 V16 M2,16 H8 V21 H2 Z M16,16 H22 V21 H16 Z",
        SearchMenuId.DevicePanel => "M3,4 H21 V20 H3 Z M9,4 V20 M5.5,8 H6.5 M5.5,12 H6.5",
        SearchMenuId.DeviceSettings => "M5,5 H19 V19 H5 Z M9,9 H15 V15 H9 Z M9,2 V5 M15,2 V5 M9,19 V22 M15,19 V22 M2,9 H5 M2,15 H5 M19,9 H22 M19,15 H22",
        SearchMenuId.Poi => "M20,12 A8,8 0 1 1 4,12 A8,8 0 1 1 20,12 M12,2 V7 M12,17 V22 M2,12 H7 M17,12 H22 M11,12 H13 M12,11 V13",
        SearchMenuId.OpenFile or SearchMenuId.OpenFolder => "M2,19 V5 H9 L12,8 H20 V11 M2,19 L5,11 H22 L19,19 Z",
        SearchMenuId.OpenWorkspace => "M3,4 H10 V11 H3 Z M14,4 H21 V11 H14 Z M3,15 H10 V21 H3 Z M14,15 H21 V21 H14 Z",
        SearchMenuId.Log or SearchMenuId.LogPanel => "M5,3 H19 V21 H5 Z M9,8 H15 M9,12 H15 M9,16 H12",
        SearchMenuId.Save or SearchMenuId.SaveAs => "M3,3 H17 L21,7 V21 H3 Z M8,3 V9 H16 V3 M8,21 V14 H16 V21",
        SearchMenuId.Settings => Sliders,
        _ => Result.CategoryKey switch
        {
            "Settings" => Sliders,
            "Templates" => "M12,3 L22,8 12,13 2,8 Z M2,12 L12,17 22,12 M2,16 L12,21 22,16",
            "FlowNodes" => "M3,3 H10 V10 H3 Z M14,14 H21 V21 H14 Z M6.5,10 V17.5 H14",
            "Tools" => "M3,4 H21 V20 H3 Z M3,9 H21 M7,6.5 H7.2",
            "External" => "M10,5 H4 V20 H19 V14 M13,3 H21 V11 M21,3 L10,14",
            _ => "M9,9 H6 A3,3 0 1 1 9,6 V18 A3,3 0 1 1 6,15 H18 A3,3 0 1 1 15,18 V6 A3,3 0 1 1 18,9 Z"
        }
    };

    private const string Sliders = "M3,7 H6 M12,7 H21 M3,17 H12 M18,17 H21 M12,7 A3,3 0 1 1 6,7 A3,3 0 1 1 12,7 M18,17 A3,3 0 1 1 12,17 A3,3 0 1 1 18,17";
}
