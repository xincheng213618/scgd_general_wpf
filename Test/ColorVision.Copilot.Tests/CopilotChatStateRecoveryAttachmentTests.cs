using System.IO;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotChatStateRecoveryAttachmentTests
{
    [Fact]
    public void OlderSnapshotRecoveryPreservesNewerAttachmentsAcrossLoads()
    {
        using var fixture = new RecoveryAttachmentFixture();
        fixture.PrepareFallback();

        var recovered = fixture.Store.Load();

        Assert.Equal(CopilotChatStateLoadSource.Backup, fixture.Store.LastLoadStatus.Source);
        Assert.Empty(Assert.Single(recovered.Conversations).Attachments);
        Assert.True(fixture.Store.IsManagedAttachmentCleanupProtected);
        Assert.Equal(0, fixture.Store.CleanupOrphanedAttachments(recovered));
        Assert.True(File.Exists(fixture.AttachmentPath));

        var restartedStore = new CopilotChatStateStore(fixture.Root);
        var restarted = restartedStore.Load();

        Assert.Equal(CopilotChatStateLoadSource.Primary, restartedStore.LastLoadStatus.Source);
        Assert.True(restartedStore.IsManagedAttachmentCleanupProtected);
        Assert.Equal(0, restartedStore.CleanupOrphanedAttachments(restarted));
        Assert.True(File.Exists(fixture.AttachmentPath));

        Assert.Single(restarted.Conversations).Attachments.Add(fixture.CreateAttachment());
        Assert.Equal(0, restartedStore.CleanupOrphanedAttachments(restarted));
        Assert.False(restartedStore.IsManagedAttachmentCleanupProtected);
        Assert.True(File.Exists(fixture.AttachmentPath));
    }

    private sealed class RecoveryAttachmentFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(
            Path.GetTempPath(),
            nameof(CopilotChatStateRecoveryAttachmentTests),
            Guid.NewGuid().ToString("N"));

        public CopilotChatStateStore Store { get; }

        public CopilotChatState State { get; } = new()
        {
            ActiveProfileId = "profile",
            Conversations = [CopilotConversationRecord.CreateEmpty("profile", "Profile")],
        };

        public string AttachmentPath => Path.Combine(Store.AttachmentDirectoryPath, "newer-attachment.txt");

        public RecoveryAttachmentFixture()
        {
            Store = new CopilotChatStateStore(Root);
            State.ActiveConversationId = State.Conversations[0].Id;
        }

        public void PrepareFallback()
        {
            Store.Save(State);
            File.WriteAllText(AttachmentPath, "attachment referenced only by the newer state");
            State.Conversations[0].Attachments.Add(CreateAttachment());
            Store.Save(State);
            File.WriteAllText(Store.StateFilePath, "{broken-primary");
        }

        public CopilotAttachmentItem CreateAttachment() => new()
        {
            Type = CopilotAttachmentType.File,
            Value = AttachmentPath,
        };

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }
}
