using System;
using System.IO;

namespace ColorVision
{
    internal static class StartupFileOpenPolicy
    {
        // Only a bare path or the exact shell verb is safe to treat as a single input before parsing options.
        internal static bool IsDirectImage(string[] args) =>
            args is [_] or ["-i" or "--input", _]
            && !args[^1].StartsWith('-') && ShouldOpenBeforeMainWindow(args[^1]);

        internal static bool ShouldOpenBeforeMainWindow(string? inputPath)
        {
            if (string.IsNullOrWhiteSpace(inputPath))
                return false;

            string extension = Path.GetExtension(inputPath);
            return string.Equals(extension, ".cvraw", StringComparison.OrdinalIgnoreCase)
                || string.Equals(extension, ".cvcie", StringComparison.OrdinalIgnoreCase);
        }
    }
}
