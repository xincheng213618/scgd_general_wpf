using ColorVision.UI;
using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.ComponentModel;
using System.Reflection;

namespace ProjectARVRPro.Tests;

[Collection(ProcessManagerPersistenceTestGroup.Name)]
public sealed class ProjectSettingsSessionTests
{
    [Fact]
    public void OutputSettingsLogPersistedValueChangesOnly()
    {
        const string previous = @"D:\output\old";
        const string replacement = @"D:\output\new";
        var results = new ViewResultManagerConfig { CsvSavePath = previous };
        var session = new ProjectSettingsSession(new ProjectARVRProConfig { LuxMachineNo = "H03AR" }, results, true);
        var logger = (Logger)LogManager.GetLogger(typeof(ProjectSettingsSession).Assembly, typeof(ProjectConfigurationLog)).Logger;
        var hierarchy = Assert.IsType<Hierarchy>(logger.Repository);
        bool configured = hierarchy.Configured;
        Level previousLevel = logger.Level;
        var appender = new MemoryAppender();
        try
        {
            hierarchy.Configured = true;
            logger.Level = Level.Info;
            logger.AddAppender(appender);
            session.Results.CsvSavePath = replacement;
            var persistFailure = new IOException("test failure");
            Assert.Throws<IOException>(() =>
                session.SaveChange(session.Results, nameof(results.CsvSavePath), () => throw persistFailure));
            Assert.Empty(appender.GetEvents());
            session.SaveChange(session.Results, nameof(results.CsvSavePath), () =>
            {
                Assert.Equal(replacement, results.CsvSavePath);
                Assert.Empty(appender.GetEvents());
            });
            session.SaveChange(session.Results, nameof(results.CsvSavePath), () => Assert.Fail("No-op setting was persisted."));
            var entry = Assert.Single(appender.GetEvents());
            var fields = JObject.Parse(entry.RenderedMessage);
            Assert.Equal(Level.Info, entry.Level);
            Assert.Equal("ArvrConfigurationSaved", fields.Value<string>("Event"));
            Assert.Equal("H03AR", fields.Value<string>("Station"));
            Assert.Equal(nameof(results.CsvSavePath), fields.Value<string>("Property"));
            Assert.Equal(previous, fields.Value<string>("OldValue"));
            Assert.Equal(replacement, fields.Value<string>("NewValue"));
        }
        finally
        {
            logger.RemoveAppender(appender);
            appender.Close();
            logger.Level = previousLevel;
            hierarchy.Configured = configured;
        }
    }

    [Fact]
    public void ImageNamingSettingsDefaultOffAndSaveIndependently()
    {
        var results = JsonConvert.DeserializeObject<ViewResultManagerConfig>("{}")!;
        Assert.False(results.UseFlowNameForResultImage);
        Assert.False(results.UseFlowNameForSourceImage);
        Assert.Equal("{FlowName}", results.ResultImageFileNameTemplate);
        Assert.Equal("{FlowName}_source", results.SourceImageFileNameTemplate);
        var session = new ProjectSettingsSession(new(), results, false);
        Assert.Equal(ProjectSettingsPage.Images, Assert.Single(session.Sections, section => section.Matches("标记图文件名模板")).Id);
        Assert.Equal(ProjectSettingsPage.Images, Assert.Single(session.Sections, section => section.Matches("原图文件名模板")).Id);

        session.Results.UseFlowNameForResultImage = true;
        session.Results.ResultImageFileNameTemplate = "{WrongToken}";
        Assert.Throws<InvalidOperationException>(() => session.SaveChange(session.Results, nameof(results.ResultImageFileNameTemplate), () => { }));
        session.Results.ResultImageFileNameTemplate = "{SN}_{FlowName}";
        session.Save(() => { });

        var restored = JsonConvert.DeserializeObject<ViewResultManagerConfig>(JsonConvert.SerializeObject(results))!;
        Assert.True(restored.UseFlowNameForResultImage);
        Assert.Equal("{SN}_{FlowName}", restored.ResultImageFileNameTemplate);
        Assert.False(restored.UseFlowNameForSourceImage);
        Assert.Equal("{FlowName}_source", restored.SourceImageFileNameTemplate);
    }

    [Fact]
    public void StorageReserveDefaultsRemainCompatibleAndInvalidValuesCannotBeSaved()
    {
        var results = JsonConvert.DeserializeObject<ViewResultManagerConfig>("{}")!;
        Assert.False(results.AutoCleanupEnabled);
        Assert.Equal(100, results.MinimumFreeSpaceGB);
        var session = new ProjectSettingsSession(new(), results, false);
        Assert.Equal(ProjectSettingsPage.Results, Assert.Single(session.Sections, section => section.Matches("MinimumFreeSpaceGB")).Id);
        session.Results.AutoCleanupEnabled = true;
        session.Results.MinimumFreeSpaceGB = 0;
        Assert.Equal(ProjectSettingsPage.Results, session.Validate()!.Page);
        Assert.Throws<InvalidOperationException>(() => session.Save(() => { }));
        Assert.False(results.AutoCleanupEnabled);
        session.Results.MinimumFreeSpaceGB = 80;
        session.Save(() => { });
        var restored = JsonConvert.DeserializeObject<ViewResultManagerConfig>(JsonConvert.SerializeObject(results))!;
        Assert.True(restored.AutoCleanupEnabled);
        Assert.Equal(80, restored.MinimumFreeSpaceGB);
        session.RestoreDefaults();
        session.Save(() => { });
        Assert.False(results.AutoCleanupEnabled);
        Assert.Equal(100, results.MinimumFreeSpaceGB);
    }

    [Fact]
    public void DraftAndDefaultsNeverChangeSourcesOrRuntimeState()
    {
        var project = new ProjectARVRProConfig { TryCountMax = 6, SN = "running", StepIndex = 3 };
        var results = new ViewResultManagerConfig { Count = 120, Height = 321, SourceExportFormat = SourceImageFormat.BMP };
        var session = new ProjectSettingsSession(project, results, true);
        session.Project.TryCountMax = 10;
        session.Results.Count = 30;
        session.RestoreDefaults();

        Assert.Equal(6, project.TryCountMax);
        Assert.Equal(120, results.Count);
        Assert.Equal("running", project.SN);
        Assert.Equal(3, project.StepIndex);
        Assert.Equal(321, results.Height);
        Assert.Equal(SourceImageFormat.BMP, results.SourceExportFormat);
        Assert.Equal(2, session.Project.TryCountMax);
        Assert.Equal(50, session.Results.Count);
        Assert.True(session.Results.SourceImageSupportsBmp);
        Assert.Equal(SourceImageFormat.TIFF, session.Results.SourceExportFormat);
    }

    [Fact]
    public void SaveWritesBothExistingObjectsAndPreservesConcurrentRuntimeAndUntouchedSettings()
    {
        var project = new ProjectARVRProConfig { SN = "before", StepIndex = 1 };
        var results = new ViewResultManagerConfig { Count = 50, Height = 300 };
        var session = new ProjectSettingsSession(project, results, true);
        session.Project.TryCountMax = 4;
        session.Results.IsSaveSourceImage = true;
        session.Results.SourceExportFormatWithBmp = SourceImageFormat.BMP;
        project.SN = "after";
        project.StepIndex = 5;
        project.TemplateSelectedIndex = 9;
        results.Height = 420;
        results.Count = 75;
        int saves = 0;
        session.Save(() =>
        {
            saves++;
            Assert.Equal(4, project.TryCountMax);
            Assert.True(results.IsSaveSourceImage);
            Assert.Equal(SourceImageFormat.BMP, results.SourceExportFormat);
        });

        Assert.Equal(1, saves);
        Assert.Equal("after", project.SN);
        Assert.Equal(5, project.StepIndex);
        Assert.Equal(9, project.TemplateSelectedIndex);
        Assert.Equal(420, results.Height);
        Assert.Equal(75, results.Count);
        var restored = JsonConvert.DeserializeObject<ViewResultManagerConfig>(JsonConvert.SerializeObject(results))!;
        Assert.Equal(SourceImageFormat.BMP, restored.SourceExportFormat);
        Assert.True(restored.IsSaveSourceImage);
    }

    [Fact]
    public void PersistenceFailureRestoresPreSaveValuesAndRetainsDraftForRetry()
    {
        var project = new ProjectARVRProConfig();
        var results = new ViewResultManagerConfig();
        var session = new ProjectSettingsSession(project, results, false);
        session.Project.TryCountMax = 8;
        session.Results.IsSaveCsv = false;
        project.TryCountMax = 3;
        Assert.Throws<IOException>(() => session.Save(() => throw new IOException("test failure")));
        Assert.Equal(3, project.TryCountMax);
        Assert.True(results.IsSaveCsv);
        Assert.Equal(8, session.Project.TryCountMax);
        Assert.False(session.Results.IsSaveCsv);
        session.Save(() => { });
        Assert.Equal(8, project.TryCountMax);
        Assert.False(results.IsSaveCsv);
    }

    [Theory]
    [InlineData(true, SourceImageFormat.BMP)]
    [InlineData(false, SourceImageFormat.TIFF)]
    public void SourceFormatCapabilityNormalizationIsDraftOnly(bool supportsBmp, SourceImageFormat expected)
    {
        var results = new ViewResultManagerConfig { IsSaveSourceImage = true, SourceExportFormat = SourceImageFormat.BMP };
        var session = new ProjectSettingsSession(new(), results, supportsBmp);
        Assert.Equal(SourceImageFormat.BMP, results.SourceExportFormat);
        Assert.Equal(expected, session.Results.SourceExportFormat);
        Assert.Equal(supportsBmp, session.Results.ShowSourceFormatWithBmp);
        Assert.Equal(!supportsBmp, session.Results.ShowSourceFormatWithoutBmp);
        session.Results.IsSaveCsv = false; // Force a save even when BMP already matches.
        session.Save(() => { });
        Assert.Equal(expected, results.SourceExportFormat);
    }

    [Fact]
    public void EveryEditablePropertyIsAvailableExactlyOnceAndSearchIncludesHiddenDependentSettings()
    {
        var session = new ProjectSettingsSession(new(), new(), false);
        foreach (var source in new object[] { session.Project, session.Results })
        {
            var expected = PropertyEditorHelper.GetEditableProperties(source.GetType())
                .Where(property => property.GetCustomAttribute<CategoryAttribute>()?.Category is not ("串口参数" or "LUX协议"))
                .Select(property => property.Name).Order();
            var actual = session.Sections.SelectMany(section => section.Groups).Where(group => group.Source == source)
                .SelectMany(group => group.Properties).Select(property => property.Name).Order();
            Assert.Equal(expected, actual);
        }
        Assert.Equal(ProjectSettingsPage.Images, Assert.Single(session.Sections, section => section.Matches("TIFF")).Id);
        Assert.Equal(ProjectSettingsPage.Results, Assert.Single(session.Sections, section => section.Matches("CodeUseSN")).Id);
        Assert.Equal(ProjectSettingsPage.Images, Assert.Single(session.Sections, section => section.Matches("IsSaveLink")).Id);
        Assert.Equal(ProjectSettingsPage.Results, Assert.Single(session.Sections, section => section.Matches("CsvSavePath")).Id);
        Assert.DoesNotContain(session.Sections, section => section.Matches("TextSavePath") || section.Matches("Thunderbird"));
        Assert.Equal(ProjectSettingsPage.Results, Assert.Single(session.Sections, section => section.Matches("Lux")).Id);
        Assert.Equal(4, session.Sections.Count);
    }

    [Fact]
    public void DefaultsAndSaveDoNotChangeConnectionOrLegacyTextDirectory()
    {
        var project = new ProjectARVRProConfig { ThunderbirdPortName = "COM19", ThunderbirdBaudRate = 57600,
            ThunderbirdTimeoutMs = -1, ThunderbirdAutoConnect = true, LuxMachineNo = "H03AR",
            LuxVidMode = LuxVidMeasurementMode.GetPosition, LuxVidMin = 100, LuxVidMax = 200, LuxVidFix = 2, LuxVidB = 3 };
        var results = new ViewResultManagerConfig { TextSavePath = "legacy-text" };
        var session = new ProjectSettingsSession(project, results, false);
        session.RestoreDefaults();
        session.Project.TryCountMax = 9;
        session.Save(() => { });
        Assert.Equal("H03AR", project.LuxMachineNo);
        Assert.Equal(LuxVidMeasurementMode.GetPosition, project.LuxVidMode);
        Assert.Equal((100d, 200d, 2d, 3d), (project.LuxVidMin, project.LuxVidMax, project.LuxVidFix, project.LuxVidB));
        Assert.Equal("COM19", project.ThunderbirdPortName);
        Assert.Equal(57600, project.ThunderbirdBaudRate);
        Assert.Equal(-1, project.ThunderbirdTimeoutMs);
        Assert.True(project.ThunderbirdAutoConnect);
        Assert.Equal("legacy-text", results.TextSavePath);
        Assert.Equal("legacy-text", JsonConvert.DeserializeObject<ViewResultManagerConfig>(JsonConvert.SerializeObject(results))!.TextSavePath);
    }

    [Fact]
    public void NoOpDoesNotPersistAndInvalidFormatCannotReachSources()
    {
        var project = new ProjectARVRProConfig();
        var results = new ViewResultManagerConfig { Count = -1 };
        var session = new ProjectSettingsSession(project, results, false);
        int saves = 0;
        session.Save(() => saves++);
        Assert.Equal(0, saves);
        Assert.Null(session.Validate()); // The existing unlimited-query setting remains valid.
        session.Results.CodeDateFormat = "%";
        Assert.Equal(ProjectSettingsPage.Results, session.Validate()!.Page);
        Assert.Throws<InvalidOperationException>(() => session.Save(() => saves++));
        Assert.Equal(0, saves);
        Assert.NotEqual("%", results.CodeDateFormat);
    }

    [Fact]
    public void PerSettingSavesAdvanceBaselineAndDoNotCommitOtherInvalidDrafts()
    {
        var results = new ViewResultManagerConfig();
        var session = new ProjectSettingsSession(new(), results, true);
        int saves = 0;
        session.Results.CodeDateFormat = "%";
        session.Results.IsSaveCsv = false;
        session.SaveChange(session.Results, nameof(results.IsSaveCsv), () => saves++);
        Assert.False(results.IsSaveCsv);
        Assert.NotEqual("%", results.CodeDateFormat);
        session.SaveChange(session.Results, nameof(results.IsSaveCsv), () => saves++);
        Assert.Equal(1, saves);
        session.Results.IsSaveCsv = true;
        session.SaveChange(session.Results, nameof(results.IsSaveCsv), () => saves++);
        Assert.True(results.IsSaveCsv);
        Assert.Equal(2, saves);
        Assert.Throws<InvalidOperationException>(() => session.SaveChange(session.Results, nameof(results.CodeDateFormat), () => saves++));
        Assert.Equal(2, saves);
        session.Results.CodeDateFormat = "yyyyMMdd";
        session.SaveChange(session.Results, nameof(results.CodeDateFormat), () => saves++);
        Assert.Equal("yyyyMMdd", results.CodeDateFormat);
        session.Save(() => saves++);
        Assert.Equal(3, saves);
    }

    [Fact]
    public void FirstActualAutoSaveIncludesHighBitFormatNormalization()
    {
        var results = new ViewResultManagerConfig { SourceExportFormat = SourceImageFormat.BMP };
        var session = new ProjectSettingsSession(new(), results, false);
        int saves = 0;
        session.SaveChange(session.Results, nameof(results.IsSaveCsv), () => saves++);
        Assert.Equal(0, saves);
        Assert.Equal(SourceImageFormat.BMP, results.SourceExportFormat);
        session.Results.IsSaveCsv = false;
        session.SaveChange(session.Results, nameof(results.IsSaveCsv), () => saves++);
        Assert.Equal(1, saves);
        Assert.Equal(SourceImageFormat.TIFF, results.SourceExportFormat);
        session.Save(() => saves++);
        Assert.Equal(1, saves);
    }
}
