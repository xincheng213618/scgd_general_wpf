using ColorVision.UI;
using Conoscope.ApplicationServices;
using Conoscope.Core;
using System.IO;

namespace Conoscope.Tests;

[Collection("Conoscope view export")]
public sealed class ConoscopeSettingsEditTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"Conoscope-{Guid.NewGuid():N}.json");
    public void Dispose() => File.Delete(path);

    private ConoscopeConfig FromDisk()
    {
        ConfigHandler handler = new() { ConfigFilePath = path };
        handler.LoadConfigs();
        return handler.GetRequiredService<ConoscopeConfig>();
    }

    [Fact]
    public Task DraftKeepsAxisDefaultsAndMergesLatestReferenceCalibrationAndExportSettings() =>
        ConoscopeTestWorkspace.Run(() =>
        {
            ConfigHandler handler = new() { ConfigFilePath = path };
            var live = handler.GetRequiredService<ConoscopeConfig>();
            var profile = live.CurrentModelProfile;
            var axis = profile.CoordinateAxisParam;
            axis.ReferenceHorizontalAngle = -11.23456;
            axis.ReferenceVerticalAngle = 6.54321;
            var edit = new ConoscopeSettingsEdit(live);
            var draft = edit.Draft.CurrentModelProfile.CoordinateAxisParam;
            Assert.NotSame(axis, draft);
            Assert.NotSame(axis.AxisBrush, draft.AxisBrush);
            Assert.Equal(-11.23456, draft.ReferenceHorizontalAngle);
            Assert.Equal(6.54321, draft.ReferenceVerticalAngle);
            draft.ReferenceHorizontalAngle = 10.125;
            draft.ReferenceVerticalAngle = -5.75;
            edit.Draft.ExportDecimalPlaces = 6;
            Assert.Equal(-11.23456, axis.ReferenceHorizontalAngle);

            live.ColorDifferenceReferenceUMatPath = "current-u";
            live.ColorDifferenceReferenceVMatPath = "current-v";
            live.ContrastBlackReferenceYMatPath = "current-black";
            live.NdCalibrationBindings.Add(new() { CalibrationTemplateId = 718, CameraCode = "C1" });
            live.AdvancedExport.Channels = [ExportChannel.Y, ExportChannel.X];
            live.AdvancedExport.FilePrefix = "current-prefix";
            var status = edit.Apply(handler, out string error);
            Assert.True(status == ConfigSavePublicationStatus.PersistedAndPublished, error);
            Assert.False(edit.CurrentModelGeometryChanged);
            Assert.True(edit.CurrentModelViewSettingsChanged);
            Assert.Same(profile, live.CurrentModelProfile);
            Assert.Same(axis, live.CurrentModelProfile.CoordinateAxisParam);
            foreach (var config in new[] { live, FromDisk() })
            {
                var saved = config.CurrentModelProfile.CoordinateAxisParam;
                Assert.Equal(10.125, saved.ReferenceHorizontalAngle);
                Assert.Equal(-5.75, saved.ReferenceVerticalAngle);
                Assert.Equal("current-u", config.ColorDifferenceReferenceUMatPath);
                Assert.Equal("current-v", config.ColorDifferenceReferenceVMatPath);
                Assert.Equal("current-black", config.ContrastBlackReferenceYMatPath);
                Assert.Equal(718, Assert.Single(config.NdCalibrationBindings).CalibrationTemplateId);
                Assert.Equal([ExportChannel.Y, ExportChannel.X], config.AdvancedExport.Channels);
                Assert.Equal("current-prefix", config.AdvancedExport.FilePrefix);
                Assert.Equal(6, config.ExportDecimalPlaces);
            }
        });

    [Fact]
    public Task WriteFailureDoesNotChangeLiveSettingsOrPublishModelChangesAndCanBeRetried() =>
        ConoscopeTestWorkspace.Run(() =>
        {
            File.WriteAllText(path, "{}");
            ConfigHandler handler = new() { ConfigFilePath = Path.Combine(path, "not-a-directory.json") };
            var live = handler.GetRequiredService<ConoscopeConfig>();
            var original = live.CurrentModelProfile;
            var edit = new ConoscopeSettingsEdit(live);
            edit.Draft.CurrentModel = ConoscopeModelType.VA80;
            edit.Draft.ExportDecimalPlaces = 7;
            int precision = live.ExportDecimalPlaces;
            int changes = 0;
            live.PropertyChanged += (_, _) => changes++;
            live.ModelTypeChanged += (_, _) => changes++;
            Assert.Equal(ConfigSavePublicationStatus.NotPersisted, edit.Apply(handler, out string error));
            Assert.NotEmpty(error);
            Assert.Equal(0, changes);
            Assert.Same(original, live.CurrentModelProfile);
            Assert.Equal(precision, live.ExportDecimalPlaces);
            Assert.Throws<InvalidOperationException>(() => ConoscopeConfigPersistence.SaveCurrent<ConoscopeConfig>(handler));
            Assert.Equal("{}", File.ReadAllText(path));

            handler.ConfigFilePath = path;
            Assert.Equal(ConfigSavePublicationStatus.PersistedAndPublished, edit.Apply(handler, out _));
            Assert.True(changes > 0);
            Assert.Equal(ConoscopeModelType.VA80, live.CurrentModel);
            Assert.Equal(7, FromDisk().ExportDecimalPlaces);
        });

    [Fact]
    public Task ListenerFailureAfterPersistenceReportsAPartialApplyWithoutRevertingTheFile() =>
        ConoscopeTestWorkspace.Run(() =>
        {
            ConfigHandler handler = new() { ConfigFilePath = path };
            var live = handler.GetRequiredService<ConoscopeConfig>();
            var edit = new ConoscopeSettingsEdit(live);
            edit.Draft.CurrentModel = ConoscopeModelType.VA80;
            live.ModelTypeChanged += (_, _) => throw new InvalidOperationException("test consumer");
            Assert.Equal(ConfigSavePublicationStatus.PersistedButPublishFailed, edit.Apply(handler, out string error));
            Assert.Contains("test consumer", error);
            Assert.Equal(ConoscopeModelType.VA80, FromDisk().CurrentModel);
        });

    [Fact]
    public Task ServiceWithoutPersistenceCannotReportSuccessOrMutateTheLiveModel() =>
        ConoscopeTestWorkspace.Run(() =>
        {
            var live = new ConoscopeConfig();
            var edit = new ConoscopeSettingsEdit(live);
            edit.Draft.CurrentModel = ConoscopeModelType.VA80;
            Assert.Equal(ConfigSavePublicationStatus.NotPersisted, edit.Apply(ConfigService.Instance, out string error));
            Assert.NotEmpty(error);
            Assert.Equal(ConoscopeModelType.VA60, live.CurrentModel);
        });
}
