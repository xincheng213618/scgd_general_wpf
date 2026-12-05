using ProjectARVRPro.ImageExport;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class ProjectSourceImageShortcutTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("ProjectARVRPro-Shortcut-");

    [Fact]
    public void PublishesTheShortcutInTheResultDirectoryWithAValidFileName()
    {
        string source = Path.Combine(directory.FullName, "Capture.cvraw");
        string destination = Path.Combine(directory.FullName, "Capture_White51Right.lnk");
        File.WriteAllText(destination, "previous shortcut");
        ProjectImageExportService.SaveSourceImageShortcut(directory.FullName, source, "White51/Right:", (staging, target) =>
        {
            Assert.Equal(source, target);
            Assert.Equal(directory.FullName, Path.GetDirectoryName(staging));
            Assert.Equal(0L, new FileInfo(staging).Length);
            Assert.Equal("previous shortcut", File.ReadAllText(destination));
            File.WriteAllText(staging, "new shortcut");
            return target;
        });

        Assert.Equal(destination, Assert.Single(Directory.GetFiles(directory.FullName)));
        Assert.Equal("new shortcut", File.ReadAllText(destination));
    }

    [Theory]
    [InlineData(false, "Capture.cvraw")]
    [InlineData(true, "")]
    [InlineData(true, "Other.cvraw")]
    public void AFailedShortcutWriteLeavesThePreviousLinkUntouched(bool wroteStagingFile, string readBackFileName)
    {
        string source = Path.Combine(directory.FullName, "Capture.cvraw");
        string destination = Path.Combine(directory.FullName, "Capture_White51.lnk");
        File.WriteAllText(destination, "previous shortcut");

        Assert.Throws<IOException>(() =>
            ProjectImageExportService.SaveSourceImageShortcut(directory.FullName, source, "White51", (staging, _) =>
            {
                if (wroteStagingFile)
                    File.WriteAllText(staging, "invalid shortcut");
                return readBackFileName.Length == 0 ? string.Empty : Path.Combine(directory.FullName, readBackFileName);
            }));

        Assert.Equal(destination, Assert.Single(Directory.GetFiles(directory.FullName)));
        Assert.Equal("previous shortcut", File.ReadAllText(destination));
    }

    [Fact]
    public void ABlockedReplacementLeavesThePreviousLinkUntouched()
    {
        string destination = Path.Combine(directory.FullName, "Capture_White51.lnk");
        File.WriteAllText(destination, "previous shortcut");
        Exception? error;
        using (File.Open(destination, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            error = Record.Exception(() =>
                ProjectImageExportService.SaveSourceImageShortcut(directory.FullName, "Capture.cvraw", "White51", (staging, target) =>
                {
                    File.WriteAllText(staging, "new shortcut");
                    return target;
                }));
        }

        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        Assert.Equal(destination, Assert.Single(Directory.GetFiles(directory.FullName)));
        Assert.Equal("previous shortcut", File.ReadAllText(destination));
    }

    public void Dispose()
    {
        foreach (FileInfo file in directory.GetFiles()) file.Delete();
        directory.Delete();
    }
}
