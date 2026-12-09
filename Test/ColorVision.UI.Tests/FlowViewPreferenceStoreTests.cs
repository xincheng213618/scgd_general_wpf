using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.Templates.Flow;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class FlowViewPreferenceStoreTests
{
    [Fact]
    public void ExplicitChoicesPersistByDocumentWithoutChangingLocalTemplates()
    {
        string databasePath = Path.Combine(Path.GetTempPath(), $"flow-view-{Guid.NewGuid():N}.db");
        string filePath = Path.Combine(Path.GetTempPath(), "Example.stn");
        string fileKey = FlowViewPreferenceStore.FileKey(filePath);
        string templateKey = FlowViewPreferenceStore.TemplateKey(new FlowParam { FlowKey = "local-flow:example", Id = -2 })!;
        try
        {
            var preferences = new FlowViewPreferenceStore(databasePath);
            Assert.Equal(default, preferences.Read(fileKey));
            Assert.False(File.Exists(databasePath));

            var templates = new LocalTemplateStore(databasePath);
            int templateId = templates.Save("flow", null, "Example", 1, "{}");
            Assert.Equal(default, preferences.Read(templateKey));
            preferences.Write(fileKey, false);
            preferences.Write(templateKey, true);

            var reopened = new FlowViewPreferenceStore(databasePath);
            Assert.False(reopened.Read(FlowViewPreferenceStore.FileKey(filePath.ToLowerInvariant())).ExplicitChoice);
            Assert.True(reopened.Read(templateKey).ExplicitChoice);
            Assert.Null(reopened.Read(FlowViewPreferenceStore.FileKey(Path.ChangeExtension(filePath, ".cvflow"))).ExplicitChoice);
            reopened.Write(fileKey, true);
            Assert.True(preferences.Read(fileKey).ExplicitChoice);
            Assert.True(preferences.Read(templateKey).ExplicitChoice);
            Assert.Equal("{}", templates.Read("flow", templateId).Payload);
            Assert.Single(templates.List("flow"));
        }
        finally
        {
            File.Delete(databasePath);
        }
    }

    [Fact]
    public void ResetReplacesTheDefaultAndClearsExistingChoicesBeforeNotifying()
    {
        string databasePath = Path.Combine(Path.GetTempPath(), $"flow-view-reset-{Guid.NewGuid():N}.db");
        const string templateKey = "local-flow:example";
        string fileKey = FlowViewPreferenceStore.FileKey(Path.Combine(Path.GetTempPath(), "Example.stn"));
        try
        {
            var templates = new LocalTemplateStore(databasePath);
            int templateId = templates.Save("flow", null, "Example", 1, "{}");
            var preferences = new FlowViewPreferenceStore(databasePath);
            preferences.Write(templateKey, true);
            preferences.Write(fileKey, false);

            var reopened = new FlowViewPreferenceStore(databasePath);
            var observed = new List<(bool? ExplicitChoice, bool UseGraphByDefault)>();
            preferences.PreferencesReset += (_, _) => observed.Add(reopened.Read(templateKey));

            Assert.True(preferences.TryResetAll(useGraphByDefault: true));
            Assert.Equal((null, true), Assert.Single(observed));
            Assert.Equal((null, true), reopened.Read(fileKey));
            Assert.Equal((null, true), reopened.Read(null));

            reopened.Write(templateKey, true);
            Assert.Equal(((bool?)true, true), preferences.Read(templateKey));
            Assert.Equal((null, true), preferences.Read(fileKey));
            Assert.Single(observed);

            Assert.True(preferences.TryResetAll(useGraphByDefault: false));
            Assert.Equal(2, observed.Count);
            Assert.Equal(default, observed[1]);
            Assert.Equal(default, reopened.Read(fileKey));
            Assert.Equal(default, reopened.Read(null));
            Assert.Equal("{}", templates.Read("flow", templateId).Payload);
        }
        finally
        {
            File.Delete(databasePath);
        }
    }

    [Fact]
    public void ServerTemplatePrefersTheResourceIdentityWhenOrderingChangesItsRowId()
    {
        var flow = new FlowParam { Id = 2, ResourceId = 45 };
        string? key = FlowViewPreferenceStore.TemplateKey(flow);
        Assert.NotNull(key);
        flow.Id = 22;
        Assert.Equal(key, FlowViewPreferenceStore.TemplateKey(flow));
    }
}
