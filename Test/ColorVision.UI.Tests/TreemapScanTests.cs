using ColorVision.UI.Desktop.ThirdPartyApps.Treemap;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class TreemapScanTests
{
    [Fact]
    public void ScanCountsOrdinaryFilesWithoutCountingTheirAliases()
    {
        string root = Directory.CreateTempSubdirectory("ColorVision-TreemapScan-").FullName;
        string folder = Path.Combine(root, "folder");
        string file = Path.Combine(root, "primary.bin");
        string nested = Path.Combine(folder, "nested.bin");
        string directoryAlias = Path.Combine(root, "folder-alias");
        string fileAlias = Path.Combine(root, "file-alias.bin");
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(file, new byte[3]);
            File.WriteAllBytes(nested, new byte[7]);
            try
            {
                Directory.CreateSymbolicLink(directoryAlias, folder);
                File.CreateSymbolicLink(fileAlias, file);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // Windows may require Developer Mode or explicit symbolic-link privileges.
            }

            var (tree, count) = TreemapWindow.ScanDirectory(root, new Progress<int>(), CancellationToken.None);
            Assert.NotNull(tree);
            tree.RecalculateSize();
            Assert.Equal(2, count);
            Assert.Equal(10, tree.Size);
            Assert.Collection(tree.Children,
                child => Assert.Equal(file, child.FullPath),
                child => Assert.Equal(nested, Assert.Single(child.Children).FullPath));

            if (Directory.Exists(directoryAlias))
            {
                var (explicitRoot, explicitCount) = TreemapWindow.ScanDirectory(directoryAlias, new Progress<int>(), CancellationToken.None);
                Assert.NotNull(explicitRoot);
                Assert.Equal(1, explicitCount);
            }
        }
        finally
        {
            File.Delete(fileAlias);
            if (Directory.Exists(directoryAlias)) Directory.Delete(directoryAlias);
            File.Delete(file);
            File.Delete(nested);
            if (Directory.Exists(folder)) Directory.Delete(folder);
            Directory.Delete(root);
        }
    }
}
