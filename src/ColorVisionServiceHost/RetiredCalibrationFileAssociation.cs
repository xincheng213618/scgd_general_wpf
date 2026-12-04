using Microsoft.Win32;

namespace ColorVisionServiceHost;

internal static class RetiredCalibrationFileAssociation
{
    private const string Extension = ".cvcal";
    private const string ProgId = "ColorVision.Launcher.cvcal";
    private const string OpenWith = "OpenWithProgids";

    internal static void Remove()
    {
        using RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using RegistryKey? classes = machine.OpenSubKey(@"SOFTWARE\Classes", writable: true);
        if (classes != null)
            Remove(classes);
    }

    internal static void Remove(RegistryKey classes)
    {
        classes.DeleteSubKeyTree(ProgId, throwOnMissingSubKey: false);
        using RegistryKey? extension = classes.OpenSubKey(Extension, writable: true);
        if (extension == null) return;

        bool ownsDefault = MatchesValue(extension, "", ProgId);
        using (RegistryKey? openWith = extension.OpenSubKey(OpenWith, writable: true))
        {
            if (openWith != null)
            {
                openWith.DeleteValue(ProgId, throwOnMissingValue: false);
                if (ownsDefault && MatchesValue(openWith, "CompressedFolder", ""))
                    openWith.DeleteValue("CompressedFolder", throwOnMissingValue: false);
                if (ownsDefault && openWith.ValueCount == 0 && openWith.SubKeyCount == 0)
                    extension.DeleteSubKey(OpenWith, throwOnMissingSubKey: false);
            }
        }

        if (!ownsDefault) return;
        if (MatchesValue(extension, "Content Type", "application/x-zip-compressed"))
            extension.DeleteValue("Content Type", throwOnMissingValue: false);
        if (MatchesValue(extension, "PerceivedType", "compressed"))
            extension.DeleteValue("PerceivedType", throwOnMissingValue: false);
        extension.DeleteValue("", throwOnMissingValue: false);
        if (extension.ValueCount == 0 && extension.SubKeyCount == 0)
            classes.DeleteSubKey(Extension, throwOnMissingSubKey: false);
    }

    private static bool MatchesValue(RegistryKey key, string name, string expected) =>
        string.Equals(key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string,
            expected, StringComparison.OrdinalIgnoreCase);
}
