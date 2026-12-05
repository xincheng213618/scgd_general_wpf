using System.IO;

namespace ProjectARVRPro;

internal static class AtomicResultFile
{
    internal static void Write(string filePath, Action<string> write, CancellationToken cancellationToken = default)
        => WriteStaged(filePath, write, overwrite: true, cancellationToken);

    internal static string WriteUnique(string filePath, Action<string> write)
        => WriteStaged(filePath, write, overwrite: false, CancellationToken.None);

    private static string WriteStaged(string filePath, Action<string> write, bool overwrite, CancellationToken cancellationToken)
    {
        string destinationPath = Path.GetFullPath(filePath);
        // Stage beside the destination so promotion stays on the same volume.
        string directory = Path.GetDirectoryName(destinationPath)!;
        string extension = Path.GetExtension(destinationPath);
        string stagingExtension = overwrite ? string.Empty : extension;
        string stagingPath = Path.Combine(directory, $".{Guid.NewGuid():N}.arvr.tmp{stagingExtension}");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            write(stagingPath);
            cancellationToken.ThrowIfCancellationRequested();
            if (overwrite)
            {
                File.Move(stagingPath, destinationPath, overwrite: true);
                return destinationPath;
            }

            string stem = Path.GetFileNameWithoutExtension(destinationPath);
            for (int suffix = 1; ; suffix++)
            {
                string candidate = suffix == 1 ? destinationPath : Path.Combine(directory, $"{stem}_{suffix}{extension}");
                if (Directory.Exists(candidate))
                    continue;

                try
                {
                    // Promote without replacing evidence even when another writer selected the same name.
                    File.Move(stagingPath, candidate);
                    return candidate;
                }
                catch (IOException) when (File.Exists(candidate) || Directory.Exists(candidate)) { }
            }
        }
        finally
        {
            if (File.Exists(stagingPath))
                File.Delete(stagingPath);
        }
    }
}
