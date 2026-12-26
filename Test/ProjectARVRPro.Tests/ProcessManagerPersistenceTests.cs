using ColorVision.Engine.Templates.Flow;
using ColorVision.Testing;
using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process;
using ProjectARVRPro.Process.Black;
using ProjectARVRPro.Process.Calibration;
using ProjectARVRPro.Process.Chessboard;
using ProjectARVRPro.Process.Distortion;
using ProjectARVRPro.Process.OpticCenter;
using ProjectARVRPro.Recipe;
using System.IO;

namespace ProjectARVRPro.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessManagerPersistenceTestGroup
{
    public const string Name = "ProjectARVRPro process persistence";
}

[Collection(ProcessManagerPersistenceTestGroup.Name)]
public sealed class ProcessManagerPersistenceTests
{
    [Fact]
    public void OpticalProfilesFollowTheGroupAndFreezeAtSessionStart()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            var original = manager.ActiveGroup!;
            Assert.False(original.OpticalCalibrationEnabled);
            var optics = new OpticalCalibration
            {
                Name = "LE-1", FluxLumens = 2, Uniformity = 0.86,
                Points = Enumerable.Range(1, 9).Select(i => new OpticalMtfPoint(i / 10d, 0.8, 0.73)).ToList()
            };
            var spare = new OpticalCalibration { Name = "LE-2", FluxLumens = 3 };
            Assert.True(manager.TrySetOpticalCalibrations(original, [optics, spare], optics.Id, true, out var error), error);
            var session = ObjectiveTestResult.StartSession(DateTime.Now, manager.ActiveOpticalCalibration);
            Assert.True(manager.TryDuplicateGroup(original, out error), error);
            var copy = manager.ActiveGroup!;
            Assert.Equal(optics.Id, copy.OpticalCalibrationId);
            Assert.True(copy.OpticalCalibrationEnabled);
            Assert.True(manager.TrySetOpticalCalibrations(copy, [optics, spare], spare.Id, true, out error), error);
            Assert.Equal(1, manager.ActiveOpticalCalibration!.Version);
            optics.FluxLumens = 4;
            optics.Points[0] = new(0.92, 0.71);
            Assert.True(manager.TrySetOpticalCalibrations(copy, [optics, spare], spare.Id, false, out error), error);
            Assert.Null(manager.ActiveOpticalCalibration);
            var reloaded = new ProcessManager();
            Assert.Null(reloaded.ActiveOpticalCalibration);
            Assert.Equal(spare.Id, reloaded.ActiveGroup!.OpticalCalibrationId);
            Assert.False(reloaded.ActiveGroup.OpticalCalibrationEnabled);
            Assert.Null(reloaded.GetOpticalCalibrationError());
            reloaded.ActiveGroupIndex = 0;
            Assert.Equal(2, reloaded.ActiveOpticalCalibration!.Version);
            Assert.Equal(4d, reloaded.ActiveOpticalCalibration.FluxLumens);
            Assert.Equal(optics.Points, reloaded.ActiveOpticalCalibration.Points);
            Assert.Equal(1, reloaded.OpticalCalibrations[1].Version);

            var step = new ProjectARVRReuslt { ObjectiveSessionKey = session.ObjectiveSessionKey };
            var record = ObjectiveTestResultRecord.Create(step, session);
            var saved = JsonConvert.DeserializeObject<ObjectiveTestResult>(record.ObjectiveTestResultJson!)!.OpticalCalibration!;
            Assert.Equal(1, saved.Version);
            Assert.Equal(2d, saved.FluxLumens);
            Assert.Equal(new OpticalMtfPoint(0.1, 0.8, 0.73), saved.Points[0]);
            Assert.DoesNotContain("OpticalCalibration", JsonConvert.SerializeObject(ObjectiveTestResult.StartSession(DateTime.Now)));
            var imported = JsonConvert.DeserializeObject<ProcessGroupsRoot>(File.ReadAllText(ProcessManager.GroupPersistFilePath),
                new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.All })!;
            manager.ApplyImportedGroups(imported, null);
            Assert.Equal(optics.Id, manager.ActiveOpticalCalibration!.Id);
            Assert.Equal(2, manager.ActiveOpticalCalibration.Version);
        });
    }

    [Fact]
    public void PartialFieldsAndContrastSurviveSaveImportAndTogglingWithoutChangingAnOpenSession()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var profile = new OpticalCalibration
            {
                Name = "A", ChessboardContrast = 1000,
                MtfFields = [new(.4m, MtfPosition.RightUp), new(.8m, MtfPosition.RightDown)],
                Points = [new(.7, .8), new(.4, .5)]
            };
            var manager = new ProcessManager();
            Assert.True(manager.TrySetOpticalCalibrations(manager.ActiveGroup!, [profile], profile.Id, false, out string error), error);
            Assert.Null(manager.ActiveOpticalCalibration);
            var persisted = JsonConvert.DeserializeObject<ProcessGroupsRoot>(File.ReadAllText(ProcessManager.GroupPersistFilePath),
                new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.All })!;
            manager.ApplyImportedGroups(persisted, null);
            Assert.Null(manager.ActiveOpticalCalibration);
            Assert.Equal(profile.Id, manager.ActiveGroup!.OpticalCalibrationId);
            Assert.True(manager.TrySetOpticalCalibrations(manager.ActiveGroup, manager.OpticalCalibrations, profile.Id, true, out error), error);
            var reloaded = new ProcessManager();
            var saved = reloaded.ActiveOpticalCalibration!;
            Assert.Equal(1, saved.Version);
            Assert.True(profile.HasSameValues(saved));
            var session = ObjectiveTestResult.StartSession(DateTime.Now, saved);
            saved.MtfFields!.RemoveAt(0);
            saved.ChessboardContrast = 500;
            var frozen = JsonConvert.DeserializeObject<ObjectiveTestResult>(JsonConvert.SerializeObject(session))!.OpticalCalibration!;
            Assert.Equal(1000d, frozen.ChessboardContrast);
            Assert.Equal(.7, frozen.FindReference(new(.4m, MtfPosition.RightUp))!.H);
            Assert.Equal(.5, frozen.FindReference(new(.8m, MtfPosition.RightDown))!.V);
            Assert.False(manager.TrySetOpticalCalibrations(manager.ActiveGroup, [profile], null, true, out _));
            profile.MtfFields![1] = profile.MtfFields[0];
            Assert.False(manager.TrySetOpticalCalibrations(manager.ActiveGroup, [profile], profile.Id, true, out _));
            Assert.True(JsonConvert.DeserializeObject<ProcessGroupPersist>("""{"OpticalCalibrationId":"applied"}""")!.OpticalCalibrationEnabled);
            Assert.False(JsonConvert.DeserializeObject<ProcessGroupPersist>("{}")!.OpticalCalibrationEnabled);
        });
    }

    [Fact]
    public void BadProfileOrUnresolvableImportDoesNotReplaceTheExistingBinding()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            var group = manager.ActiveGroup!;
            var profile = new OpticalCalibration { Name = "unit", Uniformity = 0.84 };
            Assert.True(manager.TrySetOpticalCalibrations(group, [profile], profile.Id, true, out var error), error);
            string before = File.ReadAllText(ProcessManager.GroupPersistFilePath);
            profile.Points.Add(new(0.4, 0.8));
            Assert.False(manager.TrySetOpticalCalibrations(group, [profile], profile.Id, true, out _));
            Assert.False(manager.TrySetOpticalCalibrations(group, [], profile.Id, true, out _));
            var badImport = new ProcessGroupsRoot { Groups = [new() { Name = "New", OpticalCalibrationId = "missing" }] };
            Assert.Throws<InvalidDataException>(() => manager.ApplyImportedGroups(badImport, null));
            Assert.Equal(before, File.ReadAllText(ProcessManager.GroupPersistFilePath));
            Assert.Same(group, manager.ActiveGroup);
            Assert.Empty(manager.ActiveOpticalCalibration!.Points);
        });
    }

    [Fact]
    public void GeometryUpgradePreservesGroupsRecipesAndIndependentResultParsersAcrossReloadAndImport()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var distortion = new DistortionDynamicProcessConfig
            {
                Name = " Distortion_R ", DrawGridOverlay = false,
                ShowConfig = "F2", Unit = "ratio", SaveCsv = true
            };
            distortion.RecipeConfig.HorizontalTVDistortion.Max = 1.25;
            var oldDistortion = JObject.FromObject(distortion);
            oldDistortion["PointSource"] = 1;
            var center = new OpticCenterDynamicProcessConfig { Name = "Optical_Center_G", ShowConfig = "F3", Unit = "deg" };
            center.RecipeConfig.OptCenterXTilt.B = 0.25;
            var root = new ProcessGroupsRoot
            {
                ActiveGroupIndex = 1,
                Groups = [
                    new() { Name = "Other", Metas = [new() { Name = "R", FlowTemplate = "R", IsEnabled = false,
                        ProcessTypeFullName = typeof(DistortionDynamicProcess).FullName!, ConfigJson = oldDistortion.ToString() }] },
                    new() { Name = "Active", Metas = [
                        new() { Name = "G", FlowTemplate = "G", ProcessTypeFullName = typeof(OpticCenterDynamicProcess).FullName!,
                            ConfigJson = JsonConvert.SerializeObject(center) },
                        new() { Name = "Single", FlowTemplate = "Single", ProcessTypeFullName = typeof(OpticCenterProcess).FullName!,
                            ConfigJson = """{"Key":"Optical_Center"}""" }
                    ] }
                ],
                ResultParsers = [new() { Name = "Parser", FlowTemplate = "G", ProcessTypeFullName = typeof(OpticCenterDynamicProcess).FullName!,
                    ConfigJson = """{"Name":" "}""" }]
            };
            string path = ProcessManager.GroupPersistFilePath;
            string original = JsonConvert.SerializeObject(root);
            File.WriteAllText(path, original);

            var manager = new ProcessManager();
            AssertUpgraded(manager);
            Assert.Equal(original, File.ReadAllText(path + ".bak"));
            string saved = File.ReadAllText(path);
            Assert.DoesNotContain(nameof(DistortionDynamicProcess), saved);
            Assert.DoesNotContain(nameof(OpticCenterDynamicProcess), saved);
            AssertUpgraded(new ProcessManager());
            Assert.Equal(original, File.ReadAllText(path + ".bak"));
            manager.ApplyImportedGroups(root, null);
            AssertUpgraded(manager);

            static void AssertUpgraded(ProcessManager manager)
            {
                Assert.DoesNotContain(manager.Processes, p => p is DistortionDynamicProcess or OpticCenterDynamicProcess);
                Assert.Equal(1, manager.ActiveGroupIndex);
                var red = Assert.Single(manager.ProcessGroups[0].ProcessMetas);
                Assert.False(red.IsEnabled);
                var config = Assert.IsType<DistortionProcess>(red.Process).Config;
                Assert.Equal("Distortion_R", config.Key);
                Assert.Equal("F2", config.ShowConfig);
                Assert.Equal("ratio", config.Unit);
                Assert.True(config.SaveCsv);
                Assert.False(config.DrawGridOverlay);
                Assert.Null(JObject.FromObject(config)["PointSource"]);
                Assert.Equal(1.25, config.RecipeConfig.HorizontalTVDistortion.Max);
                var green = Assert.IsType<OpticCenterProcess>(manager.ProcessMetas[0].Process).Config;
                Assert.Equal("Optical_Center_G", green.Key);
                Assert.Equal("F3", green.ShowConfig);
                Assert.Equal("deg", green.Unit);
                Assert.Equal(0.25, green.RecipeConfig.OptCenterXTilt.B);
                Assert.Equal(OpticCenterProcessConfig.DefaultKey, Assert.IsType<OpticCenterProcess>(manager.ProcessMetas[1].Process).Config.Key);
                var parser = Assert.IsType<OpticCenterProcess>(Assert.Single(manager.ResultParserMetas).Process);
                Assert.Equal(OpticCenterProcessConfig.DefaultKey, parser.Config.Key);
                Assert.Equal("degree", parser.Config.Unit);
            }
        });
    }

    [Fact]
    public void ChessboardUpgradeKeepsEachStepAndParserIndependentAcrossReloadAndImport()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var root = new ProcessGroupsRoot
            {
                ActiveGroupIndex = 1,
                Groups = [
                    new() { Name = "Other", Metas = [new() { Name = "Near", FlowTemplate = "NearFlow", IsEnabled = false,
                        ProcessTypeFullName = typeof(ChessboardDynamicProcess).FullName!,
                        ConfigJson = """
                            {"Key":" Near ","Name":"Obsolete","RowCount":4,"ColumnCount":6,"FirstPointColor":1,
                             "ChessboardContrastResultName":"NearContrast","StrayLightCoefficient":0.025,
                             "AllowNegativeCorrectedDarkLuminance":true,"SaveCsv":true,"DisplayTemplate":"Y:@Y:F4",
                             "ShowConfig":"F2","Unit":"ratio","RecipeConfig":{"ChessboardContrast":{"Min":18,"Max":24,"Fix":1.1,"B":2}}}
                            """ }] },
                    new() { Name = "Active", Metas = [
                        new() { Name = "Empty", FlowTemplate = "EmptyFlow", ProcessTypeFullName = typeof(ChessboardDynamicProcess).FullName!,
                            ConfigJson = " " },
                        new() { Name = "Normal", FlowTemplate = "NormalFlow", ProcessTypeFullName = typeof(ChessboardProcess).FullName!,
                            ConfigJson = "{}" }
                    ] }
                ],
                ResultParsers = [new() { Name = "Mapping", FlowTemplate = "NearFlow", ProcessTypeFullName = typeof(ChessboardDynamicProcess).FullName!,
                    ConfigJson = """{"Key":" ","Name":" Archive ","RecipeConfig":{"ChessboardContrast":{"Min":42}}}""" }]
            };
            string path = ProcessManager.GroupPersistFilePath;
            string original = JsonConvert.SerializeObject(root);
            File.WriteAllText(path, original);

            var manager = new ProcessManager();
            AssertUpgraded(manager);
            Assert.DoesNotContain(nameof(ChessboardDynamicProcess), File.ReadAllText(path));
            AssertUpgraded(new ProcessManager());
            Assert.Equal(original, File.ReadAllText(path + ".bak"));
            manager.ApplyImportedGroups(root, null);
            AssertUpgraded(manager);

            static void AssertUpgraded(ProcessManager manager)
            {
                Assert.DoesNotContain(manager.Processes, p => p is ChessboardDynamicProcess);
                Assert.Equal(1, manager.ActiveGroupIndex);
                var step = Assert.Single(manager.ProcessGroups[0].ProcessMetas);
                Assert.False(step.IsEnabled);
                var near = Assert.IsType<ChessboardProcess>(step.Process).Config;
                Assert.Equal("Near", near.Key);
                Assert.Equal((4, 6, 1), (near.RowCount, near.ColumnCount, (int)near.FirstPointColor));
                Assert.Equal("NearContrast", near.ChessboardContrastResultName);
                Assert.Equal(0.025, near.StrayLightCoefficient);
                Assert.True(near.AllowNegativeCorrectedDarkLuminance);
                Assert.True(near.SaveCsv);
                Assert.Equal(("Y:@Y:F4", "F2", "ratio"), (near.DisplayTemplate, near.ShowConfig, near.Unit));
                var limits = near.RecipeConfig.ChessboardContrast;
                Assert.Equal((18d, 24d, 1.1, 2d), (limits.Min, limits.Max, limits.Fix, limits.B));
                var empty = Assert.IsType<ChessboardProcess>(manager.ProcessMetas[0].Process).Config;
                Assert.Equal(("Chessboard", "F3", "%"), (empty.Key, empty.ShowConfig, empty.Unit));
                var ordinary = Assert.IsType<ChessboardProcess>(manager.ProcessMetas[1].Process).Config;
                Assert.Equal("Chessboard", ordinary.GetOutputKey());
                Assert.True(string.IsNullOrEmpty(ordinary.Unit));
                var mapping = Assert.Single(manager.ResultParserMetas);
                Assert.Equal("NearFlow", mapping.FlowTemplate);
                var parser = Assert.IsType<ChessboardProcess>(mapping.Process).Config;
                Assert.Equal("Archive", parser.Key);
                Assert.Null(JObject.Parse(mapping.ConfigJson)["Name"]);
                Assert.Equal(42, parser.RecipeConfig.ChessboardContrast.Min);
                Assert.NotSame(limits, parser.RecipeConfig.ChessboardContrast);
            }
        });
    }

    [Fact]
    public void ActiveGroupChangeIsLoggedOnlyAfterPersistenceSucceeds()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            string originalGroup = Assert.Single(manager.ProcessGroups).Name;
            Assert.True(manager.TryAddGroup("Other model", out string error), error);
            var logger = (Logger)LogManager.GetLogger(typeof(ProcessManager).Assembly, typeof(ProjectConfigurationLog)).Logger;
            var hierarchy = Assert.IsType<Hierarchy>(logger.Repository);
            bool configured = hierarchy.Configured;
            Level previousLevel = logger.Level;
            var appender = new MemoryAppender();
            try
            {
                hierarchy.Configured = true;
                logger.Level = Level.Info;
                logger.AddAppender(appender);

                using (new FileStream(ProcessManager.GroupPersistFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    manager.ActiveGroupIndex = 0;
                    Assert.Empty(appender.GetEvents());
                }

                Assert.True(manager.TrySaveProcessGroups());
                manager.SaveProcessGroups();
                var entry = Assert.Single(appender.GetEvents());
                var fields = JObject.Parse(entry.RenderedMessage);
                Assert.Equal(Level.Info, entry.Level);
                Assert.Equal("ArvrConfigurationSaved", fields.Value<string>("Event"));
                Assert.Equal(nameof(manager.ActiveGroup), fields.Value<string>("Property"));
                Assert.Equal(Environment.MachineName, fields.Value<string>("Machine"));
                Assert.Equal("Other model", fields.Value<string>("OldValue"));
                Assert.Equal(originalGroup, fields.Value<string>("NewValue"));
                Assert.Equal(originalGroup, fields.Value<string>("FlowGroup"));
            }
            finally
            {
                logger.RemoveAppender(appender);
                appender.Close();
                logger.Level = previousLevel;
                hierarchy.Configured = configured;
            }
        });
    }

    [Fact]
    public void FailedSerializationPreservesTheCurrentGroupsAndBackup()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            Assert.True(manager.TrySaveProcessGroups());
            Assert.True(manager.TryAddGroup("Other model", out string error), error);
            string path = ProcessManager.GroupPersistFilePath;
            byte[] current = File.ReadAllBytes(path);
            byte[] backup = File.ReadAllBytes(path + ".bak");
            Func<JsonSerializerSettings>? original = JsonConvert.DefaultSettings;
            try
            {
                JsonConvert.DefaultSettings = () => new JsonSerializerSettings
                {
                    Converters = { new FailingGroupsConverter() },
                };
                Assert.False(manager.TrySaveProcessGroups());
            }
            finally
            {
                JsonConvert.DefaultSettings = original;
            }

            Assert.Equal(current, File.ReadAllBytes(path));
            Assert.Equal(backup, File.ReadAllBytes(path + ".bak"));
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.tmp"));
        });
    }

    [Fact]
    public void CameraOverrideMappingRequiresOneProcessForTheFlowTemplate()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            ProcessGroup group = Assert.Single(manager.ProcessGroups);
            var first = new ProcessMeta
            {
                Name = "First",
                FlowTemplate = "SharedFlow",
                Process = new BlackProcess()
            };
            group.ProcessMetas.Add(first);

            Assert.Same(first, manager.FindUniqueProcessMetaForTemplate("sharedflow"));

            group.ProcessMetas.Add(new ProcessMeta
            {
                Name = "Second",
                FlowTemplate = "SharedFlow",
                Process = new BlackProcess()
            });

            Assert.Null(manager.FindUniqueProcessMetaForTemplate("SharedFlow"));
        });
    }

    [Fact]
    public void DuplicateMetaCreatesIndependentConfiguredCopyAfterSource()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            ProcessGroup group = Assert.Single(manager.ProcessGroups);
            var sourceProcess = new BlackProcess();
            sourceProcess.Config.RecipeConfig.FOFOContrast.Min = 123;
            var source = new ProcessMeta
            {
                Name = "Source",
                FlowTemplate = "SourceTemplate",
                SocketCode = "21",
                Process = sourceProcess,
                IsEnabled = false,
                ConfigJson = JsonConvert.SerializeObject(sourceProcess.Config),
                PictureSwitchConfig = new PictureSwitchConfig
                {
                    IsEnabled = true,
                    SendCommand = "PIC9",
                    SuccessDelayMs = 900
                },
                FlowCameraParameterOverrideConfig = new FlowCameraParameterOverrideConfig
                {
                    IsEnabled = true,
                    ExposureTimeMs = 15.5f,
                    CalibrationTemplateName = "CalibrationA"
                }
            };
            group.ProcessMetas.Add(source);
            group.ProcessMetas.Add(new ProcessMeta { Name = "Source_Copy" });
            manager.SelectedProcessMeta = source;

            manager.DuplicateMetaCommand.Execute(null);

            Assert.Equal(3, group.ProcessMetas.Count);
            ProcessMeta copy = group.ProcessMetas[1];
            Assert.Same(copy, manager.SelectedProcessMeta);
            Assert.Equal("Source_Copy_1", copy.Name);
            Assert.Equal(source.FlowTemplate, copy.FlowTemplate);
            Assert.Equal("21", copy.SocketCode);
            Assert.Equal(source.IsEnabled, copy.IsEnabled);
            Assert.NotSame(source.Process, copy.Process);
            BlackProcess copiedProcess = Assert.IsType<BlackProcess>(copy.Process);
            Assert.Equal(123, copiedProcess.Config.RecipeConfig.FOFOContrast.Min);
            Assert.NotSame(sourceProcess.Config.RecipeConfig, copiedProcess.Config.RecipeConfig);
            Assert.NotSame(source.PictureSwitchConfig, copy.PictureSwitchConfig);
            Assert.True(copy.PictureSwitchConfig.IsEnabled);
            Assert.Equal("PIC9", copy.PictureSwitchConfig.SendCommand);
            Assert.Equal(900, copy.PictureSwitchConfig.SuccessDelayMs);
            Assert.NotSame(source.FlowCameraParameterOverrideConfig, copy.FlowCameraParameterOverrideConfig);
            Assert.True(copy.FlowCameraParameterOverrideConfig.IsEnabled);
            Assert.Equal(15.5f, copy.FlowCameraParameterOverrideConfig.ExposureTimeMs);
            Assert.Equal("CalibrationA", copy.FlowCameraParameterOverrideConfig.CalibrationTemplateName);

            copiedProcess.Config.RecipeConfig.FOFOContrast.Min = 456;
            copy.PictureSwitchConfig.SendCommand = "PICA";
            copy.FlowCameraParameterOverrideConfig.ExposureTimeMs = 88f;
            copy.FlowCameraParameterOverrideConfig.CalibrationTemplateName = "CalibrationB";
            Assert.Equal(123, sourceProcess.Config.RecipeConfig.FOFOContrast.Min);
            Assert.Equal("PIC9", source.PictureSwitchConfig.SendCommand);
            Assert.Equal(15.5f, source.FlowCameraParameterOverrideConfig.ExposureTimeMs);
            Assert.Equal("CalibrationA", source.FlowCameraParameterOverrideConfig.CalibrationTemplateName);
        });
    }

    [Fact]
    public void AddGroupCanCopyANamedSourceWithoutSharingStepSettings()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            var source = Assert.Single(manager.ProcessGroups);
            var process = new BlackProcess();
            var first = CreateMeta("Black", process);
            first.IsEnabled = false;
            first.SocketCode = "21";
            first.PictureSwitchConfig.IsEnabled = true;
            first.PictureSwitchConfig.SendCommand = "PIC5";
            first.FlowCameraParameterOverrideConfig.ExposureTimeMs = 18;
            source.ProcessMetas.Add(first);
            source.ProcessMetas.Add(CreateMeta("Second", new BlackProcess()));
            process.Config.Key = "BlackA";
            process.Config.RecipeConfig.FOFOContrast.Min = 75;

            Assert.True(manager.TryAddGroup("Empty", out string error), error);
            Assert.Empty(manager.ProcessMetas);
            Assert.False(manager.TryAddGroup("Empty", out _, source));
            Assert.False(manager.TryAddGroup("Unavailable", out _, new ProcessGroup()));
            Assert.True(manager.TryAddGroup("  Variant  ", out error, source), error);
            Assert.Equal("Variant", manager.ActiveGroup!.Name);
            Assert.Equal(new[] { "Black", "Second" }, manager.ProcessMetas.Select(step => step.Name));
            var copied = manager.ProcessMetas[0];
            Assert.False(copied.IsEnabled);
            Assert.Equal("21", copied.SocketCode);
            Assert.Equal("PIC5", copied.PictureSwitchConfig.SendCommand);
            Assert.Equal(18, copied.FlowCameraParameterOverrideConfig.ExposureTimeMs);
            var copiedProcess = Assert.IsType<BlackProcess>(copied.Process);
            Assert.Equal("BlackA", copiedProcess.Config.Key);
            Assert.Equal(75, copiedProcess.Config.RecipeConfig.FOFOContrast.Min);
            copiedProcess.Config.RecipeConfig.FOFOContrast.Min = 95;
            copied.PictureSwitchConfig.SendCommand = "PIC6";
            copied.FlowCameraParameterOverrideConfig.ExposureTimeMs = 31;
            Assert.True(manager.TrySaveProcessGroups());
            var reloaded = new ProcessManager();
            Assert.Equal("Variant", reloaded.ActiveGroup!.Name);
            Assert.Equal(3, reloaded.ProcessGroups.Count);
            var original = reloaded.ProcessGroups[0].ProcessMetas[0];
            Assert.Equal(75, Assert.IsType<BlackProcess>(original.Process).Config.RecipeConfig.FOFOContrast.Min);
            Assert.Equal("PIC5", original.PictureSwitchConfig.SendCommand);
            Assert.Equal(18, original.FlowCameraParameterOverrideConfig.ExposureTimeMs);
            Assert.Equal(95, Assert.IsType<BlackProcess>(reloaded.ProcessMetas[0].Process).Config.RecipeConfig.FOFOContrast.Min);
        });
    }

    [Fact]
    public void CopyGroupParsersAddsOnlyMissingTemplatesAndKeepsExecutionSettingsSeparate()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            manager.ProcessMetas.Add(CreateMeta("OtherGroupOnly", new BlackProcess()));
            Assert.True(manager.TryAddGroup("Active", out string error), error);
            Assert.False(manager.CopyGroupParsersCommand.CanExecute(null));
            var existing = CreateMeta("Existing", new BlackProcess());
            manager.ResultParserMetas.Add(existing);
            manager.ProcessMetas.Add(CreateMeta("EXISTING", new BlackProcess()));
            manager.ProcessMetas.Add(new ProcessMeta { FlowTemplate = "Blank", Process = manager.CreateBlankProcess() });
            manager.ProcessMetas.Add(new ProcessMeta { FlowTemplate = "Unavailable", UnresolvedProcessTypeFullName = "Missing.Process" });
            manager.ProcessMetas.Add(CreateMeta(" ", new BlackProcess()));
            var process = new BlackProcess();
            var first = CreateMeta("Black", process);
            first.Name = "Display name";
            first.IsEnabled = false;
            first.SocketCode = "29";
            first.PictureSwitchConfig.IsEnabled = true;
            first.FlowCameraParameterOverrideConfig.IsEnabled = true;
            manager.ProcessMetas.Add(first);
            manager.ProcessMetas.Add(CreateMeta("black", new BlackProcess()));
            manager.ProcessMetas.Add(CreateMeta("Last", new BlackProcess()));
            process.Config.Key = "LiveKey";
            process.Config.RecipeConfig.FOFOContrast.Min = 50;

            Assert.True(manager.CopyGroupParsersCommand.CanExecute(null));
            manager.CopyGroupParsersCommand.Execute(null);
            Assert.Equal(new[] { "Existing", "Black", "Last" }, manager.ResultParserMetas.Select(item => item.FlowTemplate));
            Assert.Same(existing, manager.ResultParserMetas[0]);
            var mapping = manager.ResultParserMetas[1];
            Assert.Same(mapping, manager.SelectedResultParserMeta);
            Assert.Same(first, manager.FindProcessMetaForTemplate("Black"));
            Assert.Equal("Black", mapping.Name);
            Assert.Empty(mapping.SocketCode);
            Assert.False(mapping.PictureSwitchConfig.IsEnabled);
            Assert.False(mapping.FlowCameraParameterOverrideConfig.IsEnabled);
            var cloned = Assert.IsType<BlackProcess>(mapping.Process);
            Assert.Equal("LiveKey", cloned.Config.Key);
            Assert.Equal(50, cloned.Config.RecipeConfig.FOFOContrast.Min);
            cloned.Config.RecipeConfig.FOFOContrast.Min = 70;
            Assert.Equal(50, process.Config.RecipeConfig.FOFOContrast.Min);
            manager.CopyGroupParsersCommand.Execute(null);
            Assert.Equal(3, manager.ResultParserMetas.Count);
            Assert.Same(mapping, manager.ResultParserMetas[1]);
            manager.ActiveGroupIndex = 0;
            Assert.Same(mapping, manager.FindProcessMetaForTemplate("BLACK"));
            Assert.Equal(70, Assert.IsType<BlackProcess>(new ProcessManager().ResultParserMetas[1].Process).Config.RecipeConfig.FOFOContrast.Min);
        });
    }

    [Fact]
    public void CopyGroupParsersCommitsTheBatchOnceAndCanRetryAfterAWriteFailure()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            var existing = CreateMeta("Existing", new BlackProcess());
            manager.ResultParserMetas.Add(existing);
            manager.SelectedResultParserMeta = existing;
            manager.ProcessMetas.Add(CreateMeta("One", new BlackProcess()));
            manager.ProcessMetas.Add(CreateMeta("Two", new BlackProcess()));
            string path = ProcessManager.GroupPersistFilePath;
            string original = File.ReadAllText(path);
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                manager.CopyGroupParsersCommand.Execute(null);
            Assert.NotEmpty(manager.ParserCopyStatus);
            Assert.Same(existing, Assert.Single(manager.ResultParserMetas));
            Assert.Same(existing, manager.SelectedResultParserMeta);
            Assert.Equal(original, File.ReadAllText(path));

            manager.CopyGroupParsersCommand.Execute(null);
            Assert.Equal(original, File.ReadAllText(path + ".bak"));
            Assert.Equal(3, new ProcessManager().ResultParserMetas.Count);
            manager.CopyGroupParsersCommand.Execute(null);
            Assert.Equal(original, File.ReadAllText(path + ".bak"));
        });
    }

    [Fact]
    public void GroupCopyAndRemovalKeepTheCurrentGroupOnWriteFailure()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            var original = Assert.Single(manager.ProcessGroups);
            original.ProcessMetas.Add(CreateMeta("Black", new BlackProcess()));
            Assert.True(manager.TryDuplicateGroup(original, out string error), error);
            var copy = Assert.IsType<ProcessGroup>(manager.ActiveGroup);
            Assert.Equal(original.Name + "_Copy", copy.Name);
            Assert.NotSame(original.ProcessMetas[0].Process, copy.ProcessMetas[0].Process);
            manager.SelectedProcessMeta = copy.ProcessMetas[0];
            string path = ProcessManager.GroupPersistFilePath;
            string saved = File.ReadAllText(path);
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(manager.TryDuplicateGroup(copy, out error));
                Assert.NotEmpty(error);
                Assert.False(manager.TryRemoveGroup(copy, out error));
                Assert.NotEmpty(error);
            }
            Assert.Equal(saved, File.ReadAllText(path));
            Assert.Equal(2, manager.ProcessGroups.Count);
            Assert.Same(copy, manager.ActiveGroup);
            Assert.Same(copy.ProcessMetas[0], manager.SelectedProcessMeta);

            Assert.True(manager.TryRemoveGroup(copy, out error), error);
            Assert.Same(original, manager.ActiveGroup);
            Assert.Null(manager.SelectedProcessMeta);
            Assert.False(manager.TryRemoveGroup(original, out _));
            Assert.Equal(original.Name, Assert.Single(new ProcessManager().ProcessGroups).Name);
        });
    }

    [Fact]
    public void StepRemovalSelectsANeighborOnlyAfterSaving()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            var first = new ProcessMeta { Name = "First" };
            var second = new ProcessMeta { Name = "Second" };
            var third = new ProcessMeta { Name = "Third" };
            manager.ProcessMetas.Add(first);
            manager.ProcessMetas.Add(second);
            manager.ProcessMetas.Add(third);
            manager.SelectedProcessMeta = second;
            using (new FileStream(ProcessManager.GroupPersistFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.False(manager.TryRemoveStep(second, out _));

            Assert.Equal(new[] { first, second, third }, manager.ProcessMetas);
            Assert.Same(second, manager.SelectedProcessMeta);
            Assert.True(manager.TryRemoveStep(second, out string error), error);
            Assert.Same(third, manager.SelectedProcessMeta);
            Assert.True(manager.TryRemoveStep(third, out error), error);
            Assert.Same(first, manager.SelectedProcessMeta);
            Assert.Equal(first.Name, Assert.Single(new ProcessManager().ProcessMetas).Name);
            Assert.True(manager.TryRemoveStep(first, out error), error);
            Assert.Null(manager.SelectedProcessMeta);
            Assert.Empty(new ProcessManager().ProcessMetas);
        });
    }

    [Fact]
    public void QuickEditKeepsProcessAndCameraWhenOnlyNameOrSocketCodeChanges()
    {
        StaTest.Run(() => RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager { templateModels = [new("White", new FlowParam())] };
            var process = new BlackProcess();
            process.Config.RecipeConfig.FOFOContrast.Min = 123;
            var step = CreateMeta("white", process);
            step.FlowCameraParameterOverrideConfig.IsEnabled = true;
            step.PictureSwitchConfig.IsEnabled = true;
            step.IsEnabled = false;
            manager.ProcessMetas.Add(step);

            manager.EditStepCommand.Execute(step);
            ProcessStepDraft draft = Assert.IsType<ProcessStepDraft>(manager.StepDraft);
            Assert.Equal("White", draft.Template?.Key);
            draft.Name = "  Night  ";
            draft.SocketCode = "02";
            Assert.Equal("white", step.Name);
            Assert.Empty(step.SocketCode);
            manager.SaveStepCommand.Execute(null);

            Assert.Null(manager.StepDraft);
            Assert.Same(process, step.Process);
            Assert.Same(step, manager.SelectedProcessMeta);
            Assert.Equal("Night", step.Name);
            Assert.Equal("white", step.FlowTemplate);
            ProcessMeta saved = Assert.Single(new ProcessManager().ProcessMetas);
            Assert.Equal("Night", saved.Name);
            Assert.Equal("02", saved.SocketCode);
            Assert.False(saved.IsEnabled);
            Assert.True(saved.PictureSwitchConfig.IsEnabled);
            Assert.True(saved.FlowCameraParameterOverrideConfig.IsEnabled);
            Assert.Equal(123, Assert.IsType<BlackProcess>(saved.Process).Config.RecipeConfig.FOFOContrast.Min);
        }));
    }

    [Fact]
    public void QuickEditPreservesMissingReferencesAndCanBeCancelled()
    {
        StaTest.Run(() => RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager { templateModels = [new("Available", new FlowParam())] };
            manager.Processes.Add(new BlackProcess());
            var step = new ProcessMeta
            {
                Name = "Original",
                FlowTemplate = "Missing",
                UnresolvedProcessTypeFullName = "Vendor.Unavailable",
                ConfigJson = "{\"original\":42}"
            };
            manager.ProcessMetas.Add(step);
            string original = File.ReadAllText(ProcessManager.GroupPersistFilePath);
            manager.EditStepCommand.Execute(step);
            ProcessStepDraft draft = Assert.IsType<ProcessStepDraft>(manager.StepDraft);
            Assert.Null(draft.Template);
            Assert.Null(draft.ProcessType);
            draft.Template = manager.templateModels[0];
            draft.ProcessType = draft.ProcessTypes.First();
            manager.CancelStepCommand.Execute(null);
            Assert.False(manager.IsEditingStep);
            Assert.Equal(original, File.ReadAllText(ProcessManager.GroupPersistFilePath));

            manager.EditStepCommand.Execute(step);
            manager.StepDraft!.Name = "Renamed";
            manager.SaveStepCommand.Execute(null);
            var saved = Assert.Single(new ProcessManager().ProcessMetas);
            Assert.Equal("Renamed", saved.Name);
            Assert.Equal("Missing", saved.FlowTemplate);
            Assert.Equal("Vendor.Unavailable", saved.ProcessTypeFullName);
            Assert.Equal(step.ConfigJson, saved.ConfigJson);
            Assert.Null(saved.Process);
        }));
    }

    [Fact]
    public void QuickEditChangesTemplateAndClonesTheNewProcessOnlyOnSuccessfulSave()
    {
        StaTest.Run(() => RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager { templateModels = [new("Before", new FlowParam()), new("After", new FlowParam())] };
            manager.Processes.Add(new BlackProcess());
            var step = new ProcessMeta { Name = "Original", FlowTemplate = "Before" };
            step.FlowCameraParameterOverrideConfig.IsEnabled = true;
            manager.ProcessMetas.Add(step);
            manager.ProcessMetas.Add(new ProcessMeta { Name = "Taken" });

            manager.EditStepCommand.Execute(step);
            ProcessStepDraft draft = Assert.IsType<ProcessStepDraft>(manager.StepDraft);
            draft.Name = " taken ";
            draft.SocketCode = "21";
            draft.Template = manager.templateModels[1];
            draft.ProcessType = draft.ProcessTypes.Single(type => type.Process is BlackProcess);
            Assert.True(draft.ResetsCameraOverride);
            Assert.True(draft.ChangesProcess);
            manager.SaveStepCommand.Execute(null);
            Assert.NotNull(draft.Error);
            Assert.Equal("Original", step.Name);
            Assert.Empty(step.SocketCode);

            draft.Name = "New";
            using (new FileStream(ProcessManager.GroupPersistFilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                manager.SaveStepCommand.Execute(null);

            Assert.Same(draft, manager.StepDraft);
            Assert.NotNull(draft.Error);
            Assert.Null(step.Process);
            Assert.Equal("Before", step.FlowTemplate);
            Assert.True(step.FlowCameraParameterOverrideConfig.IsEnabled);
            manager.SaveStepCommand.Execute(null);

            Assert.False(manager.IsEditingStep);
            Assert.NotSame(draft.ProcessType.Process, Assert.IsType<BlackProcess>(step.Process));
            Assert.False(step.FlowCameraParameterOverrideConfig.IsEnabled);
            var saved = new ProcessManager().ProcessMetas[0];
            Assert.Equal("After", saved.FlowTemplate);
            Assert.Equal("21", saved.SocketCode);
            Assert.Equal("New", saved.Name);
            Assert.IsType<BlackProcess>(saved.Process);
            Assert.False(saved.FlowCameraParameterOverrideConfig.IsEnabled);
        }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MoveMetaToIndexKeepsOriginalOrderWhenDeclinedOrSaveFails(bool confirm)
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            var first = new ProcessMeta { Name = "First" };
            var second = new ProcessMeta { Name = "Second" };
            manager.ProcessMetas.Add(first);
            manager.ProcessMetas.Add(second);
            manager.SelectedProcessMeta = first;
            string filePath = ProcessManager.GroupPersistFilePath;
            string originalJson = File.ReadAllText(filePath);

            using (new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(manager.MoveMetaToIndex(first, 1, _ => confirm, out string? error));
                Assert.Equal(confirm, error != null);
            }

            Assert.Equal(new[] { first, second }, manager.ProcessMetas);
            Assert.Same(first, manager.SelectedProcessMeta);
            Assert.Equal(originalJson, File.ReadAllText(filePath));
        });
    }

    [Fact]
    public void SaveReloadDuplicateAndResultParserKeepIndependentRecipeValues()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            ProcessGroup originalGroup = Assert.Single(manager.ProcessGroups);
            var source = new BlackProcess();
            source.Config.RecipeConfig.FOFOContrast.Min = 111;
            originalGroup.ProcessMetas.Add(new ProcessMeta
            {
                Name = "Source",
                FlowTemplate = "SourceTemplate",
                SocketCode = "22",
                Process = source,
                ConfigJson = JsonConvert.SerializeObject(new BlackProcessConfig()),
                FlowCameraParameterOverrideConfig = new FlowCameraParameterOverrideConfig
                {
                    IsEnabled = true,
                    ExposureTimeMs = 25f,
                    CalibrationTemplateName = "CalibrationA"
                }
            });

            manager.DuplicateGroupCommand.Execute(null);

            var parser = new BlackProcess();
            parser.Config.RecipeConfig.FOFOContrast.Min = 222;
            manager.ResultParserMetas.Add(new ProcessMeta
            {
                Name = "Parser",
                FlowTemplate = "ParserTemplate",
                Process = parser,
                ConfigJson = JsonConvert.SerializeObject(parser.Config)
            });
            Assert.True(manager.TrySaveProcessGroups());

            var reloaded = new ProcessManager();
            Assert.Equal(2, reloaded.ProcessGroups.Count);
            ProcessMeta restoredSourceMeta = Assert.Single(reloaded.ProcessGroups[0].ProcessMetas);
            ProcessMeta restoredCopyMeta = Assert.Single(reloaded.ProcessGroups[1].ProcessMetas);
            Assert.Equal("22", restoredSourceMeta.SocketCode);
            Assert.Equal("22", restoredCopyMeta.SocketCode);
            Assert.Same(restoredCopyMeta, reloaded.FindProcessMetaBySocketCode("22"));
            restoredCopyMeta.IsEnabled = false; // Legacy Socket dispatch is independent of RunAll's enabled list.
            Assert.Same(restoredCopyMeta, reloaded.FindProcessMetaBySocketCode("22"));
            Assert.Null(reloaded.FindProcessMetaBySocketCode("99"));
            BlackProcess restoredSource = Assert.IsType<BlackProcess>(restoredSourceMeta.Process);
            BlackProcess restoredCopy = Assert.IsType<BlackProcess>(restoredCopyMeta.Process);
            BlackProcess restoredParser = Assert.IsType<BlackProcess>(Assert.Single(reloaded.ResultParserMetas).Process);

            Assert.Equal(111, restoredSource.Config.RecipeConfig.FOFOContrast.Min);
            Assert.Equal(111, restoredCopy.Config.RecipeConfig.FOFOContrast.Min);
            Assert.Equal(222, restoredParser.Config.RecipeConfig.FOFOContrast.Min);
            Assert.NotSame(restoredSource.Config.RecipeConfig, restoredCopy.Config.RecipeConfig);
            Assert.NotSame(restoredSource.Config.RecipeConfig.FOFOContrast, restoredCopy.Config.RecipeConfig.FOFOContrast);
            Assert.NotSame(restoredSource.Config.RecipeConfig, restoredParser.Config.RecipeConfig);
            Assert.NotSame(restoredSourceMeta.FlowCameraParameterOverrideConfig, restoredCopyMeta.FlowCameraParameterOverrideConfig);
            Assert.True(restoredSourceMeta.FlowCameraParameterOverrideConfig.IsEnabled);
            Assert.True(restoredCopyMeta.FlowCameraParameterOverrideConfig.IsEnabled);
            Assert.Equal(25f, restoredSourceMeta.FlowCameraParameterOverrideConfig.ExposureTimeMs);
            Assert.Equal(25f, restoredCopyMeta.FlowCameraParameterOverrideConfig.ExposureTimeMs);
            Assert.Equal("CalibrationA", restoredSourceMeta.FlowCameraParameterOverrideConfig.CalibrationTemplateName);
            Assert.Equal("CalibrationA", restoredCopyMeta.FlowCameraParameterOverrideConfig.CalibrationTemplateName);
        });
    }

    [Fact]
    public void ReloadingConfigurationWithoutCameraOverrideCreatesDisabledDefaults()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            Directory.CreateDirectory(ViewResultManager.DirectoryPath);
            string filePath = Path.Combine(ViewResultManager.DirectoryPath, ProcessManager.GroupPersistFileName);
            var process = new BlackProcess();
            var legacyRoot = new ProcessGroupsRoot
            {
                Version = 3,
                Groups = new List<ProcessGroupPersist>
                {
                    new()
                    {
                        Name = "Legacy",
                        Metas = new List<ProcessMetaPersist>
                        {
                            new()
                            {
                                Name = "LegacyStep",
                                FlowTemplate = "LegacyFlow",
                                ProcessTypeFullName = typeof(BlackProcess).FullName!,
                                IsEnabled = true,
                                ConfigJson = JsonConvert.SerializeObject(process.Config)
                            }
                        }
                    }
                }
            };
            string currentJson = JsonConvert.SerializeObject(
                legacyRoot,
                new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.All, Formatting = Formatting.Indented });
            JObject legacyJson = JObject.Parse(currentJson);
            foreach (JProperty property in legacyJson
                .DescendantsAndSelf()
                .OfType<JObject>()
                .Select(value => value.Property(nameof(ProcessMetaPersist.FlowCameraParameterOverrideConfig)))
                .Where(property => property != null)
                .Cast<JProperty>()
                .ToArray())
            {
                property.Remove();
            }
            File.WriteAllText(filePath, legacyJson.ToString(Formatting.Indented));

            var reloaded = new ProcessManager();

            ProcessMeta restored = Assert.Single(Assert.Single(reloaded.ProcessGroups).ProcessMetas);
            Assert.NotNull(restored.FlowCameraParameterOverrideConfig);
            Assert.False(restored.FlowCameraParameterOverrideConfig.IsEnabled);
            Assert.Equal(100, restored.FlowCameraParameterOverrideConfig.ExposureTimeMs);
            Assert.Equal(string.Empty, restored.FlowCameraParameterOverrideConfig.CalibrationTemplateName);
        });
    }

    [Fact]
    public void UnavailableProcessTypesSurviveImportCopySaveAndReload()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            const string unavailableStepType = "OptionalVendor.MissingArvrStepProcess";
            const string unavailableMappingType = "OptionalVendor.MissingArvrResultParser";
            const string stepSettings = """{"OutputKey":"Panel-A","Threshold":7}""";
            const string mappingSettings = """{"OutputKey":"Saved-History","Threshold":8}""";
            var manager = new ProcessManager();
            manager.ApplyImportedGroups(new ProcessGroupsRoot
            {
                Groups = [new ProcessGroupPersist
                {
                    Name = "Imported",
                    Metas = [new ProcessMetaPersist
                    {
                        Name = "Inspection",
                        FlowTemplate = "InspectionFlow",
                        ProcessTypeFullName = unavailableStepType,
                        ConfigJson = stepSettings,
                    }],
                }],
                ResultParsers = [new ProcessMetaPersist
                {
                    Name = "Archive",
                    FlowTemplate = "ArchiveFlow",
                    ProcessTypeFullName = unavailableMappingType,
                    ConfigJson = mappingSettings,
                }],
            }, null);

            ProcessGroup group = Assert.Single(manager.ProcessGroups);
            manager.SelectedProcessMeta = Assert.Single(group.ProcessMetas);
            manager.DuplicateMetaCommand.Execute(null);
            Assert.True(manager.TryRenameGroup(group, "Renamed", out string error), error);

            var reloaded = new ProcessManager();
            ProcessGroup saved = Assert.Single(reloaded.ProcessGroups);
            Assert.Equal("Renamed", saved.Name);
            Assert.Collection(saved.ProcessMetas,
                item => AssertUnavailable(item, "Inspection", unavailableStepType, stepSettings),
                item => AssertUnavailable(item, "Inspection_Copy", unavailableStepType, stepSettings));
            ProcessMeta mapping = Assert.Single(reloaded.ResultParserMetas);
            AssertUnavailable(mapping, "Archive", unavailableMappingType, mappingSettings);

            var replacement = new BlackProcess();
            mapping.ConfigJson = JsonConvert.SerializeObject(replacement.Config);
            mapping.Process = replacement;
            Assert.True(reloaded.TrySaveProcessGroups());
            ProcessMeta restoredMapping = Assert.Single(new ProcessManager().ResultParserMetas);
            Assert.IsType<BlackProcess>(restoredMapping.Process);
            Assert.Equal(typeof(BlackProcess).FullName, restoredMapping.ProcessTypeFullName);
        });

        static void AssertUnavailable(ProcessMeta meta, string name, string type, string config)
        {
            Assert.Equal(name, meta.Name);
            Assert.Null(meta.Process);
            Assert.Equal(type, meta.ProcessTypeFullName);
            Assert.Equal(config, meta.ConfigJson);
        }
    }

    [Fact]
    public void RetiredDragGhostConfigurationLoadsWithoutAnExecutableProcessor()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            const string typeName = DragGhostProcessTests.HistoricalProcessType;
            const string settings = """{"AutoDetect":true,"OutputKey":"LeftGhost","RecipeConfig":{"UpperLimitPercent":2}}""";
            var root = new ProcessGroupsRoot
            {
                Groups = [new ProcessGroupPersist
                {
                    Name = "Retest",
                    Metas = [new ProcessMetaPersist
                    {
                        Name = "Ghost",
                        FlowTemplate = "GhostFlow",
                        ProcessTypeFullName = typeName,
                        ConfigJson = settings,
                    }],
                }],
            };
            File.WriteAllText(ProcessManager.GroupPersistFilePath, JsonConvert.SerializeObject(root));

            var manager = new ProcessManager();
            ProcessMeta restored = Assert.Single(Assert.Single(manager.ProcessGroups).ProcessMetas);

            Assert.DoesNotContain(manager.Processes, process => process.GetType().FullName == typeName);
            Assert.Null(restored.Process);
            Assert.Equal(typeName, restored.ProcessTypeFullName);
            Assert.Equal(settings, restored.ConfigJson);
            Assert.NotEmpty(Assert.Throws<InvalidOperationException>(() => restored.GetProcessForExecution()).Message);
        });
    }

    [Fact]
    public void ImportedGroupsDoNotReplaceMemoryOrDiskWhenPersistenceFails()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            ProcessGroup originalGroup = Assert.Single(manager.ProcessGroups);
            RecipeConfig originalRecipeConfig = manager.RecipeConfig;
            Assert.True(manager.TrySaveProcessGroups());
            string filePath = Path.Combine(ViewResultManager.DirectoryPath, ProcessManager.GroupPersistFileName);
            string originalJson = File.ReadAllText(filePath);
            var importedProcess = new BlackProcess();
            importedProcess.Config.RecipeConfig.FOFOContrast.Min = 999;
            var importedRoot = new ProcessGroupsRoot
            {
                Version = 3,
                Groups = new List<ProcessGroupPersist>
                {
                    new()
                    {
                        Name = "Imported",
                        Metas = new List<ProcessMetaPersist>
                        {
                            new()
                            {
                                Name = "Imported",
                                FlowTemplate = "ImportedTemplate",
                                ProcessTypeFullName = typeof(BlackProcess).FullName!,
                                ConfigJson = JsonConvert.SerializeObject(importedProcess.Config)
                            }
                        }
                    }
                }
            };

            using (new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Throws<IOException>(() => manager.ApplyImportedGroups(importedRoot, new RecipeConfig()));
            }

            Assert.Same(originalGroup, Assert.Single(manager.ProcessGroups));
            Assert.Same(originalRecipeConfig, manager.RecipeConfig);
            Assert.Empty(manager.ResultParserMetas);
            Assert.Equal(originalJson, File.ReadAllText(filePath));
        });
    }

    [Fact]
    public void LegacySharedArvrGroupsMigrateWithoutChangingTheSharedFile()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            string sharedFilePath = Path.Combine(ViewResultManager.DirectoryPath, "ProcessGroups.json");
            var process = new BlackProcess();
            var legacyRoot = new ProcessGroupsRoot
            {
                Version = 3,
                Groups =
                [
                    new ProcessGroupPersist
                    {
                        Name = "ARVR Legacy",
                        Metas =
                        [
                            new ProcessMetaPersist
                            {
                                Name = "Black",
                                FlowTemplate = "BlackFlow",
                                ProcessTypeFullName = typeof(BlackProcess).FullName!,
                                ConfigJson = JsonConvert.SerializeObject(process.Config)
                            }
                        ]
                    }
                ]
            };
            string sharedJson = JsonConvert.SerializeObject(
                legacyRoot,
                new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.All, Formatting = Formatting.Indented });
            File.WriteAllText(sharedFilePath, sharedJson);

            var manager = new ProcessManager();

            Assert.Equal("ARVR Legacy", Assert.Single(manager.ProcessGroups).Name);
            Assert.IsType<BlackProcess>(Assert.Single(manager.ProcessMetas).Process);
            Assert.True(File.Exists(Path.Combine(ViewResultManager.DirectoryPath, ProcessManager.GroupPersistFileName)));
            Assert.Equal(sharedJson, File.ReadAllText(sharedFilePath));
        });
    }

    [Fact]
    public void SharedLuxGroupsAreIgnoredAndFutureSavesUseTheArvrFile()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            string sharedFilePath = Path.Combine(ViewResultManager.DirectoryPath, "ProcessGroups.json");
            const string sharedJson = """
                {
                  "Version": 1,
                  "ActiveGroupIndex": 0,
                  "Groups": [
                    {
                      "Name": "LUX",
                      "Metas": [
                        {
                          "Name": "White255",
                          "FlowTemplate": "LuxFlow",
                          "ProcessTypeFullName": "ProjectLUX.Process.W255.White255Process",
                          "IsEnabled": true,
                          "SocketCode": "21",
                          "ConfigJson": null
                        }
                      ]
                    }
                  ]
                }
                """;
            File.WriteAllText(sharedFilePath, sharedJson);

            var manager = new ProcessManager();

            Assert.Equal("Default", Assert.Single(manager.ProcessGroups).Name);
            Assert.Empty(manager.ProcessMetas);
            Assert.False(File.Exists(Path.Combine(ViewResultManager.DirectoryPath, ProcessManager.GroupPersistFileName)));

            Assert.True(manager.TryAddGroup("ARVR", out string error), error);

            Assert.True(File.Exists(Path.Combine(ViewResultManager.DirectoryPath, ProcessManager.GroupPersistFileName)));
            Assert.Equal(sharedJson, File.ReadAllText(sharedFilePath));
        });
    }

    [Fact]
    public void GroupNameChangesPreserveStepsAndRejectDuplicateOrInvalidNames()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            ProcessGroup original = Assert.Single(manager.ProcessGroups);
            var process = new BlackProcess();
            process.Config.RecipeConfig.FOFOContrast.Min = 123;
            var meta = CreateMeta("Step", process);
            original.ProcessMetas.Add(meta);
            Assert.True(manager.TryAddGroup("  Product A  ", out string error), error);
            Assert.Equal("Product A", manager.ActiveGroup!.Name);
            Assert.True(manager.AddGroupCommand.CanExecute(null));
            Assert.True(manager.RenameGroupCommand.CanExecute(null));

            string filePath = ProcessManager.GroupPersistFilePath;
            string jsonBeforeInvalidNames = File.ReadAllText(filePath);
            Assert.False(manager.TryAddGroup(" product a ", out error));
            Assert.False(manager.TryAddGroup("   ", out error));
            Assert.False(manager.TryRenameGroup(original, "PRODUCT A", out error));
            Assert.False(manager.TryRenameGroup(original, "Product\nB", out error));
            Assert.Equal(jsonBeforeInvalidNames, File.ReadAllText(filePath));
            Assert.Equal(2, manager.ProcessGroups.Count);
            Assert.Equal("Default", original.Name);

            Assert.True(manager.TryRenameGroup(original, "  Product B  ", out error), error);
            Assert.Same(meta, Assert.Single(original.ProcessMetas));
            Assert.Same(process, meta.Process);
            Assert.Equal("Product A", manager.ActiveGroup.Name);
            var reloaded = new ProcessManager();
            Assert.Equal("Product B", reloaded.ProcessGroups[0].Name);
            Assert.Equal("Product A", reloaded.ActiveGroup!.Name);
            var reloadedProcess = Assert.IsType<BlackProcess>(Assert.Single(reloaded.ProcessGroups[0].ProcessMetas).Process);
            Assert.Equal(123, reloadedProcess.Config.RecipeConfig.FOFOContrast.Min);
        });
    }

    [Fact]
    public void GroupNameSaveFailureKeepsMemoryAndDiskAndAllowsRetry()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            ProcessGroup original = Assert.Single(manager.ProcessGroups);
            Assert.True(manager.TrySaveProcessGroups());
            string filePath = ProcessManager.GroupPersistFilePath;
            string originalJson = File.ReadAllText(filePath);
            using (new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(manager.TryAddGroup("Product A", out string addError));
                Assert.NotEmpty(addError);
                Assert.False(manager.TryRenameGroup(original, "Product B", out string renameError));
                Assert.NotEmpty(renameError);
                Assert.Same(original, Assert.Single(manager.ProcessGroups));
                Assert.Same(original, manager.ActiveGroup);
                Assert.Equal("Default", original.Name);
            }
            Assert.Equal(originalJson, File.ReadAllText(filePath));
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(filePath)!, "*.tmp"));
            Assert.True(manager.TryAddGroup("Product A", out string error), error);
            Assert.Equal(originalJson, File.ReadAllText(filePath + ".bak"));
            Assert.True(manager.TryRenameGroup(original, "Product B", out error), error);
            Assert.Equal("Product B", new ProcessManager().ProcessGroups[0].Name);
        });
    }

    [Fact]
    public void LegacyRecipeImportUpdatesEveryGroupAndResultParserInstance()
    {
        RunInTemporaryPersistenceDirectory(() =>
        {
            var manager = new ProcessManager();
            var first = new BlackProcess();
            var second = new BlackProcess();
            var parser = new BlackProcess();
            manager.ProcessGroups[0].ProcessMetas.Add(CreateMeta("First", first));
            var secondGroup = new ProcessGroup { Name = "Second" };
            secondGroup.ProcessMetas.Add(CreateMeta("Second", second));
            manager.ProcessGroups.Add(secondGroup);
            manager.ResultParserMetas.Add(CreateMeta("Parser", parser));
            var imported = new BlackRecipeConfig();
            imported.FOFOContrast.Min = 333;
            var importResult = new LegacyRecipeImportResult();
            importResult.SharedConfigs[typeof(BlackRecipeConfig)] = imported;

            var summary = manager.ApplyLegacyRecipe(importResult);

            Assert.Equal(3, summary.UpdatedProcessRecipes);
            Assert.Equal(333, first.Config.RecipeConfig.FOFOContrast.Min);
            Assert.Equal(333, second.Config.RecipeConfig.FOFOContrast.Min);
            Assert.Equal(333, parser.Config.RecipeConfig.FOFOContrast.Min);
            Assert.NotSame(first.Config.RecipeConfig, second.Config.RecipeConfig);
            Assert.NotSame(first.Config.RecipeConfig, parser.Config.RecipeConfig);
            Assert.NotSame(first.Config.RecipeConfig.FOFOContrast, second.Config.RecipeConfig.FOFOContrast);
        });
    }

    private static ProcessMeta CreateMeta(string name, BlackProcess process)
    {
        return new ProcessMeta
        {
            Name = name,
            FlowTemplate = name,
            Process = process,
            ConfigJson = JsonConvert.SerializeObject(process.Config)
        };
    }

    private sealed class FailingGroupsConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType) => objectType == typeof(ProcessGroupsRoot);
        public override bool CanRead => false;

        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
        {
            writer.WriteStartObject();
            writer.WritePropertyName("partial");
            writer.WriteValue(new string('x', 16 * 1024));
            throw new JsonSerializationException("Synthetic configuration write failure.");
        }

        public override object ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer) =>
            throw new NotSupportedException();
    }

    private static void RunInTemporaryPersistenceDirectory(Action action)
    {
        string originalDirectory = ViewResultManager.DirectoryPath;
        string temporaryDirectory = Path.Combine(Path.GetTempPath(), $"ProjectARVRPro.Tests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            ViewResultManager.DirectoryPath = temporaryDirectory + Path.DirectorySeparatorChar;
            action();
        }
        finally
        {
            ViewResultManager.DirectoryPath = originalDirectory;
            Directory.Delete(temporaryDirectory, recursive: true);
        }
    }
}
