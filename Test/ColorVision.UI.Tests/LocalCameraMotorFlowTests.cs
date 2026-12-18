using ColorVision.Engine;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Templates.AutoFocus;
using ColorVision.Engine.Templates;
using cvColorVision;
using FlowEngineLib;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using Newtonsoft.Json.Linq;
using System.IO;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ColorVision.UI.Tests;

public class LocalCameraMotorFlowTests
{
    [Fact]
    public void OldMotorNodeMigratesOnlyOnLocalCameraAndSurvivesRemovalOfSharedTemplate()
    {
        using var scope = new Scope();
        WpfTestHost.Invoke(() =>
        {
            var old = new CamMotorNode();
            old.Create();
            old.DeviceCode = scope.Device.Code;
            old.RunType = CamMotorRunType.自动对焦;
            old.AutoFocusTemp = scope.Template.Key;
            var properties = STNodeSavedState.Parse(old.GetSaveData()).Properties;
            properties.Remove(nameof(CamMotorNode.AutoFocusJson));
            var node = new CamMotorNode();
            node.Create();
            scope.Backend.SetPreference(false);
            node.OnLoadNode(properties);
            Assert.Empty(node.AutoFocusJson);
            Assert.Equal(scope.Template.Key, node.AutoFocusTemp);
            scope.Backend.SetPreference(true);
            node.OnLoadNode(properties);
            Assert.Empty(node.AutoFocusTemp);
            Assert.True(node.ShowFocusParameters);
            Assert.Equal(LocalAutoFocusParameters.FromTemplate(scope.Template.Value), LocalAutoFocusParameters.FromJson(node.AutoFocusJson));
            Assert.Empty(scope.Device.DisplayConfig.LocalAutoFocusJson);
            var migrated = STNodeSavedState.Parse(node.GetSaveData()).Properties;
            string config = Newtonsoft.Json.JsonConvert.SerializeObject(scope.Device.DisplayConfig);
            DisplayConfigManager.Instance.Configs[scope.Device.Config.Code] =
                Newtonsoft.Json.JsonConvert.DeserializeObject<DisplayCameraConfig>(config)!;
            TemplateAutoFocus.Params.Remove(scope.Template);
            var originalCanvas = new CamMotorNode();
            originalCanvas.Create();
            originalCanvas.OnLoadNode(properties);
            Assert.Equal(node.AutoFocusJson, originalCanvas.AutoFocusJson);
            Assert.Empty(originalCanvas.AutoFocusTemp);
            var restored = new CamMotorNode();
            restored.Create();
            restored.OnLoadNode(migrated);
            var settings = LocalFlowFocus.Resolve(scope.Device, restored.AutoFocusJson, restored.AutoFocusTemp, false);
            Assert.Equal(1000, settings.Maximum);
            Assert.Equal(50, settings.MaxDiffStep);
            Assert.Empty(scope.Native.Events);
        });
    }

    [Fact]
    public void DelayedLegacyTemplateNeverSubstitutesDeviceParametersAndOnlyCopiesOnce()
    {
        using var scope = new Scope();
        WpfTestHost.Invoke(() =>
        {
            var device = scope.Device.DisplayConfig;
            device.LocalAutoFocusJson = (LocalAutoFocusParameters.FromTemplate(scope.Template.Value) with { Maximum = 2000 }).ToJson();
            var node = new CamMotorNode();
            node.Create();
            node.DeviceCode = scope.Device.Code;
            node.RunType = CamMotorRunType.自动对焦;
            node.AutoFocusTemp = scope.Template.Key;
            TemplateAutoFocus.Params.Remove(scope.Template);
            LocalFlowFocus.Import(node);
            Assert.Empty(node.AutoFocusJson);
            Assert.Throws<InvalidOperationException>(() => LocalFlowFocus.Resolve(scope.Device, node.AutoFocusJson, node.AutoFocusTemp, false));
            TemplateAutoFocus.Params.Add(scope.Template);
            LocalFlowFocus.Import(node);
            scope.Template.Value.MaxPosition = 3000;
            Assert.Equal(1000, LocalFlowFocus.Resolve(scope.Device, node.AutoFocusJson, null, false).Maximum);
            Assert.Equal(1000, LocalFlowFocus.Resolve(scope.Device, null, scope.Template.Key, false).Maximum);
            Assert.Equal(2000, LocalFlowFocus.Resolve(scope.Device, null, null, true).Maximum);
            Assert.Single(device.LocalAutoFocusCopies);
            Assert.Empty(scope.Native.Events);
        });
    }

    // Saved motor nodes must share the camera owner and completion path without MQTT.
    [Theory]
    [InlineData(CamMotorRunType.焦距, null)]
    [InlineData(CamMotorRunType.光圈, null)]
    [InlineData(CamMotorRunType.自动对焦, null)]
    [InlineData(CamMotorRunType.焦距, TakeImageMode.Measure_Normal)]
    [InlineData(CamMotorRunType.自动对焦, TakeImageMode.Live)]
    public async Task ExistingMotorNodeUsesLocalCameraAndAutoConnectsWhenClosed(CamMotorRunType command, TakeImageMode? openedMode)
    {
        using var scope = new Scope();
        if (openedMode.HasValue)
        {
            scope.Session.Open("camera", openedMode.Value, 16);
            scope.Backend.SetPreference(false); // The active owner wins over the next-open preference.
        }
        var result = await scope.Run(command);
        Assert.Equal(FlowStatus.Completed, result.Status);
        Assert.Equal(0, scope.Start!.PublishCount);
        Assert.True(scope.Session.IsOpen);
        Assert.Equal(TakeImageMode.Measure_Normal, scope.Session.OpenedMode);
        Assert.Equal(new[] { "open", "configure" }, scope.Native.Events);
        Assert.NotNull(scope.Response);
        if (command == CamMotorRunType.焦距) Assert.Equal(150, scope.Response.Value<int>("nPosition"));
        if (command == CamMotorRunType.自动对焦)
        {
            Assert.InRange(scope.Response.Value<int>("Position"), 462, 464);
            Assert.True(scope.Response.Value<int>("Samples") > 0);
        }
    }

    [Fact]
    public async Task FlowReturnsTheReportedPositionWithoutMovingToIt()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"a":0,"b":0,"c":1,"d":10}""");
            using var scope = new Scope(new AutoFocusVidHistory(path + ".db"));
            scope.Device.Config.MotorConfig.VID.IsUseVID = true;
            scope.Device.Config.MotorConfig.VID.MappingFileName = path;
            scope.Device.DisplayConfig.UseUniqueAutoFocusPosition = true;
            scope.Session.Open("camera", TakeImageMode.Measure_Normal, 16);
            var settings = LocalFlowFocus.Resolve(scope.Device, null, scope.Template.Key, false);
            var first = scope.Session.AutoFocus(settings, 10, 1);
            var run = await scope.Run(CamMotorRunType.自动对焦);
            Assert.Equal(FlowStatus.Completed, run.Status);
            Assert.Equal(first.Position, scope.Native.Position);
            Assert.Equal(first.Position + 1, scope.Response!.Value<int>("Position"));
        }
        finally { File.Delete(path); File.Delete(path + ".db"); }
    }

    [Theory]
    [InlineData(CamMotorRunType.焦距)]
    [InlineData(CamMotorRunType.自动对焦)]
    public async Task LocalMotorCommandCanOutlastNodeTimeout(CamMotorRunType command)
    {
        using var scope = new Scope();
        scope.Native.MoveResponse = _ =>
        {
            if (scope.Native.Moves == 1) Thread.Sleep(100);
            return cvErrorDefine.CV_ERR_SUCCESS;
        };

        var result = await scope.Run(command, maxTime: 1);

        Assert.True(scope.Native.Moves > 0);
        Assert.Equal(FlowStatus.Completed, result.Status);
        Assert.Equal(0, scope.Start!.PublishCount);
        Assert.NotNull(scope.Response);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalMotorOrTemplateFailureNeverFallsBackToMqtt(bool missingTemplate)
    {
        using var scope = new Scope();
        scope.Native.MoveResult = -10063;
        var result = await scope.Run(missingTemplate ? CamMotorRunType.自动对焦 : CamMotorRunType.焦距, missingTemplate);
        Assert.Equal(FlowStatus.Failed, result.Status);
        Assert.Equal(0, scope.Start!.PublishCount);
        if (missingTemplate) Assert.Empty(scope.Native.Events);
        // A failed request must release the command reservation.
        scope.Backend.BeginLocalCommand();
        scope.Backend.EndLocalCommand();
    }

    [Fact]
    public async Task FlowStopWaitsForCurrentFocusSampleAndPreventsFurtherMotion()
    {
        using var scope = new Scope();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        scope.Native.OnSample = () => { entered.Set(); release.Wait(); };
        var request = new CVMQTTRequest
        {
            DeviceCode = scope.Device.Code, EventName = "AutoFocus", SerialNumber = "motor-stop",
            Data = new AutoFocusData(scope.Template.Key)
        };
        using var execution = LocalCameraMotorExecution.Create(request)!;
        var action = new CVStartCFC("motor-stop");
        execution.Bind(action);
        Task task = Task.Run(execution.Execute);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            action.RuntimeResources.Dispose();
            Assert.False(task.IsCompleted);
            Assert.Throws<InvalidOperationException>(() => scope.Backend.BeginLocalCommand());
            Assert.Equal(0, scope.Native.Closes);
            release.Set();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await task);
            Assert.Equal(1, scope.Native.Moves);
            scope.Backend.BeginLocalCommand();
            scope.Backend.EndLocalCommand();
        }
        finally { release.Set(); }
    }

    private sealed class Scope : IDisposable
    {
        private readonly ServiceManager? previousManager = ServiceManager.Current;
        private readonly IConfigService previousConfig = ConfigService.Instance;
        private static readonly FieldInfo ManagerField = typeof(ServiceManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        private CVNodeContainer? container;
        private FlowEngineControl? control;
        internal DeviceCamera Device { get; }
        internal CameraBackendState Backend { get; } = new(true);
        internal LocalCameraMotorTests.FakeMotor Native { get; } = new();
        internal LocalCameraSession Session { get; }
        internal TemplateModel<AutoFocusParam> Template { get; }
        internal RuntimeTestStartNode? Start { get; private set; }
        internal JObject? Response;

        internal Scope(AutoFocusVidHistory? vidHistory = null)
        {
            WpfTestHost.Invoke(() => TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false }));
            var config = LocalCameraMotorTests.Configuration();
            config.Code = "synthetic-camera-motor-" + Guid.NewGuid();
            config.CameraID = "camera";
            config.ImageBpp = ImageBpp.bpp16;
            config.MotorConfig.IsCameraLinkage = false;
            Device = (DeviceCamera)RuntimeHelpers.GetUninitializedObject(typeof(DeviceCamera));
            Device.Config = config;
            Device.SysResourceModel = new SysResourceModel { Code = config.Code };
            Session = new LocalCameraSession(new LocalCameraSessionTests.FakeNative(), Backend, config, motorNative: Native, vidHistory: vidHistory);
            typeof(DeviceCamera).GetField("<CameraBackend>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Device, Backend);
            typeof(DeviceCamera).GetField("<LocalCameraSession>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Device, Session);
            Template = WpfTestHost.Invoke(() =>
            {
                var manager = (ServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(ServiceManager));
                manager.DeviceServices = [Device];
                ManagerField.SetValue(null, manager);
                var template = new TemplateModel<AutoFocusParam>("synthetic-focus-" + Guid.NewGuid(), new AutoFocusParam
                {
                    MinPosition = 0, MaxPosition = 1000, CurStep = 100, Forwardparam = 100, StopStep = 1, Curtailparam = 0.5
                });
                TemplateAutoFocus.Params.Add(template);
                return template;
            });
        }

        internal async Task<FlowRunResult> Run(CamMotorRunType command, bool missingTemplate = false, int maxTime = 5000)
        {
            var run = await WpfTestHost.Invoke(() =>
            {
                container = new CVNodeContainer();
                Start = new RuntimeTestStartNode();
                var node = new CamMotorNode();
                var end = new CVEndNode();
                foreach (var item in new STNode[] { Start, node, end }) { item.Create(); container.Nodes.Add(item); }
                node.DeviceCode = Device.Code;
                node.RunType = command;
                node.MaxTime = maxTime;
                node.Position = 150;
                node.Aperture = 2.8f;
                node.AutoFocusTemp = missingTemplate ? "missing-focus-template" : Template.Key;
                Assert.False(node.RequiresRemoteService);
                Assert.Equal(ConnectionStatus.Connected, Start.m_op_start.ConnectOption(node.GetAllInputOptions()[0], false));
                Assert.Equal(ConnectionStatus.Connected, node.GetAllOutputOptions()[0].ConnectOption(end.m_in_start, false));
                node.nodeEndEvent += (_, args) => { if (!string.IsNullOrWhiteSpace(args.RecvPayload)) Response = JObject.Parse(args.RecvPayload); };
                control = new FlowEngineControl(container, false, new FlowNodeManager());
                return control.StartAsync(Start.NodeName, "motor-flow");
            });
            Assert.True(run.Started);
            return await run.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public void Dispose()
        {
            WpfTestHost.Invoke(() =>
            {
                control?.Dispose();
                container?.Dispose();
                Session.Dispose();
                TemplateAutoFocus.Params.Remove(Template);
                DisplayConfigManager.Instance.Configs.TryRemove(Device.Code, out _);
                ManagerField.SetValue(null, previousManager);
                TestEnvironment.SetConfig(previousConfig);
            });
        }
    }
}
