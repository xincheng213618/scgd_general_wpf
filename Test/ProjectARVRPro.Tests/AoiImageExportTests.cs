using log4net;
using ProjectARVRPro.Process.AOI;
using System.IO;

namespace ProjectARVRPro.Tests;

public sealed class AoiImageExportTests
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(AoiImageExportTests));

    [Theory]
    [InlineData("capture.tif")]
    [InlineData("capture.cvcie")]
    public void AoiCopiesKeepDifferentSourcesWithTheSameName(string name)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-aoi-export-");
        try
        {
            string first = CreateSource(directory.CreateSubdirectory("first"), name, "first capture");
            string second = CreateSource(directory.CreateSubdirectory("second"), name, "second capture");
            string output = directory.CreateSubdirectory("export").FullName;

            string firstExport = AOIProcess.CopyExportFile(first, output, Log);
            string secondExport = AOIProcess.CopyExportFile(second, output, Log);

            Assert.Equal(name, Path.GetFileName(firstExport));
            Assert.Equal(Path.GetFileNameWithoutExtension(name) + "_2" + Path.GetExtension(name), Path.GetFileName(secondExport));
            Assert.Equal("first capture", File.ReadAllText(firstExport));
            Assert.Equal("second capture", File.ReadAllText(secondExport));
            Assert.Equal(firstExport, AOIProcess.CopyExportFile(firstExport, output, Log));
            Assert.Equal(2, Directory.GetFiles(output).Length);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentAoiCopiesKeepEachCapture()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-aoi-concurrent-");
        try
        {
            string output = directory.CreateSubdirectory("export").FullName;
            string first = CreateSource(directory.CreateSubdirectory("first"), "frame.png", "first");
            string second = CreateSource(directory.CreateSubdirectory("second"), "frame.png", "second");

            string[] exports = await Task.WhenAll(
                Task.Run(() => AOIProcess.CopyExportFile(first, output, Log)),
                Task.Run(() => AOIProcess.CopyExportFile(second, output, Log)));

            Assert.NotEqual(exports[0], exports[1]);
            Assert.Equal("first", File.ReadAllText(exports[0]));
            Assert.Equal("second", File.ReadAllText(exports[1]));
            Assert.Equal(2, Directory.GetFiles(output).Length);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void StagedTiffWriteKeepsItsExtensionAndPreservesExistingEvidenceOnFailure()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cv-aoi-stage-");
        try
        {
            string destination = CreateSource(directory, "capture.tif", "published evidence");

            Assert.Throws<IOException>(() => AtomicResultFile.WriteUnique(destination, staged =>
            {
                Assert.Equal(".tif", Path.GetExtension(staged));
                File.WriteAllText(staged, "partial measurement");
                throw new IOException("Simulated TIFF write failure.");
            }));

            Assert.Equal("published evidence", File.ReadAllText(destination));
            Assert.Equal(destination, Assert.Single(Directory.EnumerateFiles(directory.FullName)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string CreateSource(DirectoryInfo folder, string name, string content)
    {
        string path = Path.Combine(folder.FullName, name);
        File.WriteAllText(path, content);
        return path;
    }
}
