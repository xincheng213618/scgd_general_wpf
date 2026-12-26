using System.IO;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotManagedAttachmentDeletionTests
{
    [Fact]
    public void DirectoryLinkCannotRedirectManagedFileDeletionOutsideAttachmentRoot()
    {
        using var fixture = ManagedAttachmentFixture.Create();
        var outsideFile = Path.Combine(fixture.OutsideRoot, "keep.png");
        File.WriteAllText(outsideFile, "keep");
        var linkedDirectory = Path.Combine(fixture.AttachmentRoot, "linked");
        Directory.CreateSymbolicLink(linkedDirectory, fixture.OutsideRoot);

        var deleted = CopilotChatStateStore.TryDeleteManagedAttachmentFile(
            fixture.AttachmentRoot,
            Path.Combine(linkedDirectory, Path.GetFileName(outsideFile)));

        Assert.False(deleted);
        Assert.True(File.Exists(outsideFile));
    }

    private sealed class ManagedAttachmentFixture : IDisposable
    {
        private ManagedAttachmentFixture(string root)
        {
            Root = root;
            Store = new CopilotChatStateStore(root);
            AttachmentRoot = Store.AttachmentDirectoryPath;
            OutsideRoot = Path.Combine(root, "Outside");
            Directory.CreateDirectory(AttachmentRoot);
            Directory.CreateDirectory(OutsideRoot);
        }

        public string Root { get; }

        public CopilotChatStateStore Store { get; }

        public string AttachmentRoot { get; }

        public string OutsideRoot { get; }

        public static ManagedAttachmentFixture Create()
        {
            var root = Path.Combine(
                Path.GetTempPath(),
                "ColorVision.UI.Tests",
                nameof(CopilotManagedAttachmentDeletionTests),
                Guid.NewGuid().ToString("N"));
            return new ManagedAttachmentFixture(root);
        }

        public void Dispose()
        {
            if (!Directory.Exists(Root))
                return;

            if (Directory.Exists(AttachmentRoot)
                && (File.GetAttributes(AttachmentRoot) & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(AttachmentRoot, recursive: false);
            }
            else
            {
                var linkedDirectory = Path.Combine(AttachmentRoot, "linked");
                if (Directory.Exists(linkedDirectory))
                    Directory.Delete(linkedDirectory, recursive: false);
            }
            Directory.Delete(Root, recursive: true);
        }
    }
}
