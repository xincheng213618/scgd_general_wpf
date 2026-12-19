using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Files;
using System.IO;
using System.Text;

namespace ColorVision.UI.Tests;

public sealed class LocalCleanupNodeTests
{
    [Fact]
    public void NodeSettingsRoundTripIncludingCommasInFolderNames()
    {
        var node = new LocalCleanupNode
        {
            FolderPaths = [@"C:\cache,one", @"D:\缓存"], TriggerSizeBytes = 100L * 1024 * 1024 * 1024, TargetSizeBytes = 50L * 1024 * 1024 * 1024,
            FileExtensions = ".cvraw,.cvcie", IncludeSubfolders = false
        };
        node.Create();
        Assert.Equal("LocalCleanup", node.NodeType);
        Assert.Equal(["IN"], node.GetAllInputOptions().Select(port => port.Text));
        Assert.Equal(["OUT"], node.GetAllOutputOptions().Select(port => port.Text));
        using var reader = new BinaryReader(new MemoryStream(node.GetSaveData()));
        reader.ReadBytes(reader.ReadByte()); reader.ReadBytes(reader.ReadByte());
        var properties = new Dictionary<string, byte[]>();
        while (reader.BaseStream.Position < reader.BaseStream.Length)
            properties.Add(Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadInt32())), reader.ReadBytes(reader.ReadInt32()));
        var restored = new LocalCleanupNode();
        restored.Create();
        restored.OnLoadNode(properties);
        Assert.Equal(node.FolderPaths, restored.FolderPaths);
        Assert.Equal(node.TriggerSizeBytes, restored.TriggerSizeBytes);
        Assert.Equal(node.TargetSizeBytes, restored.TargetSizeBytes);
        Assert.Equal(node.FileExtensions, restored.FileExtensions);
        Assert.Equal(node.IncludeSubfolders, restored.IncludeSubfolders);
        Assert.DoesNotContain("DeviceCode", properties.Keys);
    }

    [Fact]
    public void InvalidRootIsRejectedBeforeAnyConfiguredFolderIsChanged()
    {
        using var folder = new TestFolder();
        string file = folder.AddFile("keep.cvraw", -1);
        string driveRoot = System.IO.Path.GetPathRoot(folder.Path)!;
        Assert.Throws<ArgumentException>(() => FolderCleanupService.Execute([folder.Path, driveRoot], ".cvraw", true, 50, 0));
        Assert.True(File.Exists(file));
        Assert.Throws<ArgumentException>(() => FolderCleanupService.Execute(["relative-cache"], ".cvraw", true, 50, 0));
    }

    private sealed class TestFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ColorVision_LocalCleanup_" + Guid.NewGuid().ToString("N")));
        public TestFolder() => Directory.CreateDirectory(Path);
        public string AddFile(string name, int ageMinutes)
        {
            string file = System.IO.Path.Combine(Path, name);
            File.WriteAllBytes(file, new byte[100]);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(ageMinutes));
            return file;
        }
        public void Dispose()
        {
            string resolved = System.IO.Path.GetFullPath(Path);
            Assert.StartsWith(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()), resolved, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("ColorVision_LocalCleanup_", System.IO.Path.GetFileName(resolved));
            Directory.Delete(resolved, recursive: true);
        }
    }
}
