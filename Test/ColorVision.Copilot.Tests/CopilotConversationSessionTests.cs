using System.Collections.ObjectModel;

namespace ColorVision.Copilot.Tests;

public sealed class CopilotConversationSessionTests
{
    [Fact]
    public void SelectConversationRejectsArchivedOrForeignRecordsWithoutChangingSelection()
    {
        var (config, firstProfile, _) = CreateConfig();
        var selectedConversation = CreateConversation("selected", firstProfile);
        var archivedConversation = CreateConversation("archived", firstProfile);
        archivedConversation.IsArchived = true;
        var foreignConversation = CreateConversation("foreign", firstProfile);
        var state = new CopilotChatState
        {
            Conversations = [selectedConversation, archivedConversation],
            ActiveConversationId = selectedConversation.Id,
            ActiveProfileId = firstProfile.Id,
        };
        var session = new CopilotConversationSession(state, config);
        session.SelectConversation(selectedConversation);

        var archivedResult = session.SelectConversation(archivedConversation);
        var foreignResult = session.SelectConversation(foreignConversation);

        Assert.False(archivedResult.IsAccepted);
        Assert.False(foreignResult.IsAccepted);
        Assert.Same(selectedConversation, session.SelectedConversation);
        Assert.Same(firstProfile, session.SelectedProfile);
        Assert.Equal(selectedConversation.Id, state.ActiveConversationId);
        Assert.Equal(firstProfile.Id, state.ActiveProfileId);
    }

    private static (CopilotConfig Config, CopilotProfileConfig First, CopilotProfileConfig Second) CreateConfig()
    {
        var first = new CopilotProfileConfig
        {
            Id = "profile-first",
            Name = "First profile",
        };
        var second = new CopilotProfileConfig
        {
            Id = "profile-second",
            Name = "Second profile",
        };
        var config = new CopilotConfig
        {
            Profiles = new ObservableCollection<CopilotProfileConfig> { first, second },
        };
        return (config, first, second);
    }

    private static CopilotConversationRecord CreateConversation(
        string id,
        CopilotProfileConfig profile)
    {
        var conversation = CopilotConversationRecord.CreateEmpty(profile.Id, profile.DisplayLabel);
        conversation.Id = id;
        return conversation;
    }
}
