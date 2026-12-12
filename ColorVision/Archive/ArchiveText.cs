using System.Globalization;
using System.Resources;

namespace ColorVision.Archive;

internal static class ArchiveText
{
    private static readonly ResourceManager Resources = new("ColorVision.Archive.ArchiveResources", typeof(ArchiveText).Assembly);

    internal static string Get(string name)
    {
        CultureInfo culture = CultureInfo.CurrentUICulture;
        if (culture.TwoLetterISOLanguageName != "zh") culture = CultureInfo.GetCultureInfo("en");
        return Resources.GetString(name, culture) ?? name;
    }

    public static string Gallery => Get(nameof(Gallery));
    public static string AllWorks => Get(nameof(AllWorks));
    public static string About => Get(nameof(About));
    public static string Splash => Get(nameof(Splash));
    public static string Enter => Get(nameof(Enter));
    public static string Artist => Get(nameof(Artist));
    public static string Back => Get(nameof(Back));
    public static string Close => Get(nameof(Close));
    public static string Previous => Get(nameof(Previous));
    public static string Next => Get(nameof(Next));
    public static string Expand => Get(nameof(Expand));
    public static string Collapse => Get(nameof(Collapse));

    // Preserve the captions printed on the original exhibits when current product copy changes.
    public static string AboutCaption => Get(nameof(AboutCaption));
    public static string VisionDescriptor => Get(nameof(VisionDescriptor));
    public static string VisionHeadline => Get(nameof(VisionHeadline));
    public static string VisionSubline => Get(nameof(VisionSubline));
    public static string VisionCapabilities => Get(nameof(VisionCapabilities));
    public static string SpectrumEyebrow => Get(nameof(SpectrumEyebrow));
    public static string SpectrumHeadline => Get(nameof(SpectrumHeadline));
    public static string SpectrumSubline => Get(nameof(SpectrumSubline));
    public static string PreparingCompute => Get(nameof(PreparingCompute));
    public static string Capabilities => Get(nameof(Capabilities));
}
