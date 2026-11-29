using ColorVision.Common.Utilities;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class DirectorySizeTests
{
    [Fact]
    public void RecursionIncludesHiddenFilesAndExcludesOnlyExactlyNamedSubdirectories()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("ColorVision-DirectorySize-");
        string excluded = Path.Combine(root.FullName, "SkipMe");
        string other = Path.Combine(root.FullName, "other");
        string included = Path.Combine(other, "skipme");
        string ordinaryFile = Path.Combine(root.FullName, "root.bin");
        string excludedFile = Path.Combine(excluded, "inside.bin");
        string sameNameFile = Path.Combine(included, "SkipMe");
        string hiddenFile = Path.Combine(included, "hidden.bin");
        try
        {
            Directory.CreateDirectory(excluded);
            Directory.CreateDirectory(included);
            File.WriteAllBytes(ordinaryFile, new byte[3]);
            File.WriteAllBytes(excludedFile, new byte[5]);
            File.WriteAllBytes(sameNameFile, new byte[7]);
            File.WriteAllBytes(hiddenFile, new byte[11]);
            File.SetAttributes(hiddenFile, FileAttributes.Hidden | FileAttributes.System);

            Assert.Equal(26L, MemorySize.GetDirectoryLength(root.FullName));
            Assert.Equal(21L, MemorySize.GetDirectoryLength(root.FullName, "SkipMe"));
            Assert.Equal(26L, MemorySize.GetDirectoryLength(root.FullName, root.Name));
            Assert.Equal(7L, MemorySize.GetDirectoryLength(sameNameFile, "SkipMe"));
        }
        finally
        {
            foreach (string file in new[] { hiddenFile, sameNameFile, excludedFile, ordinaryFile })
            {
                if (!File.Exists(file)) continue;
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }
            foreach (string directory in new[] { included, other, excluded })
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory);
            }
            root.Delete();
        }
    }

    [Fact]
    public void EmptyDirectoryAndMissingPathRetainTheirDistinctResults()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("ColorVision-DirectorySize-");
        try
        {
            string missing = Path.Combine(root.FullName, "missing");
            Assert.Equal(0L, MemorySize.GetDirectoryLength(root.FullName));
            Assert.Throws<FileNotFoundException>(() => MemorySize.GetDirectoryLength(missing));
            Assert.Throws<FileNotFoundException>(() => MemorySize.GetDirectoryLength(missing, "ignored"));
        }
        finally
        {
            root.Delete();
        }
    }
}
