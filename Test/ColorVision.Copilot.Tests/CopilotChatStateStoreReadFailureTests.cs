using Newtonsoft.Json.Linq;
using System.IO;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotChatStateStoreReadFailureTests
{
    [Fact]
    public async Task SavingDoesNotReplaceAnUnreadablePrimaryAndCanRetryAfterUnlock()
    {
        using var fixture = new StateStoreFixture();
        fixture.SaveDraft("older backup");
        fixture.SaveDraft("latest primary");
        var primary = File.ReadAllBytes(fixture.Store.StateFilePath);
        var backup = File.ReadAllBytes(fixture.Store.BackupStateFilePath);

        Exception? error;
        using (new FileStream(fixture.Store.StateFilePath, FileMode.Open, FileAccess.Read, FileShare.Delete))
            error = await Record.ExceptionAsync(() => fixture.SaveDraftAsync("new draft"));

        Assert.Equal(primary, File.ReadAllBytes(fixture.Store.StateFilePath));
        Assert.Equal(backup, File.ReadAllBytes(fixture.Store.BackupStateFilePath));
        Assert.IsAssignableFrom<IOException>(error);

        await fixture.SaveDraftAsync("new draft");
        Assert.Equal("new draft", Assert.Single(fixture.Store.Load().Conversations).DraftText);
    }

    [Fact]
    public async Task SavingDoesNotReplaceAFutureTemporarySnapshot()
    {
        using var fixture = new StateStoreFixture();
        fixture.SaveDraft("older backup");
        fixture.SaveDraft("latest primary");
        fixture.Store.Load();
        fixture.WriteTemporaryDraft("newer application draft");
        var document = JObject.Parse(File.ReadAllText(fixture.Store.TemporaryStateFilePath));
        document[nameof(CopilotChatState.SchemaVersion)] = CopilotChatState.CurrentSchemaVersion + 1;
        File.WriteAllText(fixture.Store.TemporaryStateFilePath, document.ToString());
        var primary = File.ReadAllBytes(fixture.Store.StateFilePath);
        var backup = File.ReadAllBytes(fixture.Store.BackupStateFilePath);
        var temporary = File.ReadAllBytes(fixture.Store.TemporaryStateFilePath);

        var exception = await Assert.ThrowsAsync<CopilotChatStateFutureVersionException>(
            () => fixture.SaveDraftAsync("old application draft"));

        Assert.Equal(fixture.Store.TemporaryStateFilePath, exception.StateFilePath);
        Assert.Equal(CopilotChatStateLoadSource.FutureVersion, fixture.Store.LastLoadStatus.Source);
        Assert.Equal(primary, File.ReadAllBytes(fixture.Store.StateFilePath));
        Assert.Equal(backup, File.ReadAllBytes(fixture.Store.BackupStateFilePath));
        Assert.Equal(temporary, File.ReadAllBytes(fixture.Store.TemporaryStateFilePath));
    }

    private sealed class StateStoreFixture : IDisposable
    {
        private static readonly string FixtureDirectory = Path.GetFullPath(Path.Combine(
            Path.GetTempPath(), nameof(CopilotChatStateStoreReadFailureTests)));

        private readonly string _root = Path.Combine(FixtureDirectory, Guid.NewGuid().ToString("N"));
        private readonly CopilotChatState _state = new()
        {
            ActiveProfileId = "profile",
            Conversations = [CopilotConversationRecord.CreateEmpty("profile", "Profile")],
        };

        public CopilotChatStateStore Store { get; }

        public StateStoreFixture()
        {
            Store = new CopilotChatStateStore(_root);
            _state.ActiveConversationId = _state.Conversations[0].Id;
        }

        public void SaveDraft(string draft)
        {
            _state.Conversations[0].DraftText = draft;
            Store.Save(_state);
        }

        public Task SaveDraftAsync(string draft)
        {
            _state.Conversations[0].DraftText = draft;
            return Store.SaveSerializedAsync(Store.Serialize(_state));
        }

        public void WriteTemporaryDraft(string draft)
        {
            _state.Conversations[0].DraftText = draft;
            File.WriteAllText(Store.TemporaryStateFilePath, Store.Serialize(_state));
            File.SetLastWriteTimeUtc(Store.StateFilePath, DateTime.UtcNow.AddMinutes(-1));
        }

        public void Dispose()
        {
            var fullPath = Path.GetFullPath(_root);
            if (!fullPath.StartsWith(FixtureDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The fixture directory is outside its temporary root.");
            if (Directory.Exists(fullPath))
                Directory.Delete(fullPath, recursive: true);
        }
    }
}
