using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.MQTT;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.Devices.Sensor;
using ColorVision.Engine.Services.PhyCameras.Group;
using ColorVision.Engine.Templates.Flow;
using ColorVision.ImageEditor.Algorithms.Mtf;
using FlowEngineLib;
using FlowEngineLib.Algorithm;
using FlowEngineLib.Base;
using FlowEngineLib.End;
using FlowEngineLib.Node.OLED;
using FlowEngineLib.Start;
using ST.Library.UI.NodeContainer;
using ST.Library.UI.NodeEditor;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class FlowTemplatePresetTests
{
    private static void WithDeviceDirectory(Action<ServiceManager> test) => WpfTestHost.Invoke(() =>
    {
        var manager = ServiceManager.GetInstance();
        var original = manager.DeviceServices;
        try
        {
            manager.DeviceServices = [];
            test(manager);
        }
        finally { manager.DeviceServices = original; }
    });

    [Fact]
    public void PresetsSaveTheFirstMatchingDeviceAndReopenWithThatCameraSelected() => WithDeviceDirectory(manager =>
    {
        using var sensor = new DeviceSensor(new() { Id = -2, Code = "sensor", Value = "{}" });
        using var first = new DeviceCamera(new() { Id = -3, Code = "camera-B", Name = "相机乙", Value = "{}" });
        using var second = new DeviceCamera(new() { Id = -4, Code = "camera-A", Name = "相机甲", Value = "{}" });
        using var algorithm = new DeviceAlgorithm(new() { Id = -5, Code = "algorithm", Value = "{}" });
        manager.DeviceServices = [sensor, first, second, algorithm];
        first.DisplayConfig.ExpTime = 38.25;
        first.DisplayConfig.Gain = 7.5f;
        first.DisplayConfig.AvgCount = 4;
        first.DisplayConfig.FlipMode = CVImageFlipMode.Y;
        var drafts = FlowTemplatePresets.All.Select(FlowTemplatePresets.CreateDraft).ToArray();

        // Reordering before load distinguishes a saved choice from constructor defaults.
        manager.DeviceServices.Move(2, 0);
        var resources = new ResourceDictionary { ["ComboBox.Small"] = new Style(typeof(ComboBox)) };
        Application.Current.Resources.MergedDictionaries.Add(resources);
        var previousAlgorithm = AlgorithmObjType.instance.algorithmType;
        try
        {
            foreach (var draft in drafts)
            {
                using var editor = new STNodeEditor();
                editor.LoadCanvas(Convert.FromBase64String(draft.DataBase64));
                foreach (var node in editor.Nodes.OfType<IFlowDeviceNode>())
                {
                    string expected = node switch
                    {
                        LocalCameraNode or LVCameraNode => first.Code,
                        LocalSensorNode => sensor.Code,
                        CVBaseServerNode => algorithm.Code,
                        _ => string.Empty
                    };
                    Assert.Equal(expected, node.DeviceCode);
                    if (node is LocalCameraNode local)
                        Assert.Equal((38.25f, 7.5f, 4, CVImageFlipMode.Y, ""), (local.ExpTime, local.Gain, local.AvgCount, local.FlipMode, local.CalibTempName));
                    if (node is LVCameraNode lv)
                        Assert.Equal((38.25f, 7.5f, 4, CVImageFlipMode.Y, ""), (lv.ExpTime, lv.Gain, lv.AvgCount, lv.FlipMode, lv.CaliTempName));
                }
                if (draft.CreationPreset!.Source.Id != "flow-camera-capture") continue;
                var camera = Assert.Single(editor.Nodes.OfType<LocalCameraNode>());
                var property = typeof(LocalCameraNode).GetProperty(nameof(LocalCameraNode.DeviceCode))!;
                var panel = new DeviceNameEditor().GenProperties(property, camera);
                Assert.Contains(panel.LogicalDescendants<ComboBox>(), box => ReferenceEquals(first, box.SelectedItem));
            }
        }
        finally
        {
            AlgorithmObjType.instance.algorithmType = previousAlgorithm;
            Application.Current.Resources.MergedDictionaries.Remove(resources);
        }
    });

    [Fact]
    public void CameraCaptureKeepsTheSameCalibrationAndGroupGainAsRightClickCreation() => WithDeviceDirectory(manager =>
    {
        using var workspace = new CalibrationTestWorkspace();
        var physical = workspace.CreateCamera("preset-physical");
        physical.VisualChildren.Add(new GroupResource(new() { Name = "ND2", Value = """{"Gain":23}""" }));
        physical.CalibrationParams.Add(new("校正一", new() { Id = 1 }));
        physical.CalibrationParams.Add(new("校正二", new() { Id = 2, CalibrationMode = "ND2" }));
        using var device = new DeviceCamera(new() { Id = -6, Code = "preset-calibrated", Value = "{}" }) { PhyCamera = physical };
        manager.DeviceServices.Add(device);
        device.DisplayConfig.Gain = 5;
        device.DisplayConfig.CalibrationTemplateIndex = 2;
        var manual = Assert.IsType<LocalCameraNode>(FlowNodeContextMenuService.CreateInitializedNode(typeof(LocalCameraNode), default));
        var draft = FlowTemplatePresets.CreateDraft(FlowTemplatePresets.Find("flow-camera-capture")!);

        device.DisplayConfig.CalibrationTemplateIndex = 0;
        device.DisplayConfig.Gain = 9;
        using var editor = new STNodeEditor();
        editor.LoadCanvas(Convert.FromBase64String(draft.DataBase64));
        var camera = Assert.Single(editor.Nodes.OfType<LocalCameraNode>());
        Assert.Equal(("校正二", 23f), (manual.CalibTempName, manual.Gain));
        Assert.Equal((manual.CalibTempName, manual.Gain), (camera.CalibTempName, camera.Gain));
    });

    [Theory]
    [InlineData("flow-camera-capture", 3)]
    [InlineData("flow-luminance-uniformity", 5)]
    [InlineData("flow-image-mtf", 4)]
    [InlineData("flow-image-luminous-area", 4)]
    [InlineData("flow-sensor-command", 3)]
    public void WithoutDevicesPresetsReopenWithConnectedNodesAndBlankCodes(string id, int expectedCount)
    {
        WithDeviceDirectory(_ =>
        {
            var preset = Assert.IsType<FlowTemplatePreset>(FlowTemplatePresets.Find(id));
            var draft = FlowTemplatePresets.CreateDraft(preset);
            Assert.Equal(-1, draft.Id);
            Assert.Null(draft.FlowKey);
            Assert.Null(draft.ResourceId);
            using var editor = new STNodeEditor();
            editor.LoadCanvas(Convert.FromBase64String(draft.DataBase64));
            Assert.Equal(expectedCount, editor.Nodes.Count);
            Assert.Equal(expectedCount - 1, editor.GetConnectionInfo().Length);
            Assert.IsType<CVEndNode>(editor.Nodes[expectedCount - 1]);
            var start = Assert.IsType<MQTTStartNode>(editor.Nodes[0]);
            Assert.Equal(MQTTControl.Host, start.Server);
            Assert.Equal(MQTTControl.Port, start.Port);
            Assert.True(start.RequiresConnectionReady);
            Assert.All(editor.Nodes.OfType<IFlowDeviceNode>(), node => Assert.Empty(node.DeviceCode));
            foreach (STNode node in editor.Nodes)
            {
                if (node is LocalCameraNode camera) { Assert.Empty(camera.CalibTempName); Assert.Equal(15.67f, camera.ExpTime); }
                if (node is TestMessageBoxNode image) Assert.Empty(image.ImageFileUrl);
                if (node is LocalPoiNode poi) Assert.Empty(poi.POITempName);
                if (node is LocalSensorNode sensor) Assert.Empty(sensor.TemplateName);
                if (node is LocalFindLuminousAreaNode luminous) Assert.Empty(luminous.SavePOITempName);
                if (node is LocalMtfNode mtf) Assert.Equal(StripeMtfPattern.FourPart, StripeMtfParameters.FromJson(mtf.ParameterJson).Pattern);
            }
            Assert.NotEmpty(preset.Setup);
        });
    }

    [Theory]
    [InlineData("flow-camera-tv-distortion", false)]
    [InlineData("flow-camera-mtf-roi", true)]
    public void CameraExamplesReopenWithTheIntendedAlgorithmsAndInputSources(string id, bool hasRoi)
    {
        WithDeviceDirectory(_ =>
        {
            var preset = Assert.IsType<FlowTemplatePreset>(FlowTemplatePresets.Find(id));
            AlgorithmType previousAlgorithm = AlgorithmObjType.instance.algorithmType;
            var draft = FlowTemplatePresets.CreateDraft(preset);
            Assert.Equal(previousAlgorithm, AlgorithmObjType.instance.algorithmType);
            try
            {
                using var editor = new STNodeEditor();
                editor.LoadCanvas(Convert.FromBase64String(draft.DataBase64));
                Assert.Equal(hasRoi ? 5 : 4, editor.Nodes.Count);
                var start = Assert.IsType<MQTTStartNode>(editor.Nodes[0]);
                var camera = Assert.IsType<LVCameraNode>(editor.Nodes[1]);
                var end = Assert.IsType<CVEndNode>(editor.Nodes[editor.Nodes.Count - 1]);
                Assert.Equal("SVR.Camera.Default", camera.NodeName);
                Assert.Empty(camera.CaliTempName);
                Assert.All(editor.Nodes.OfType<IFlowDeviceNode>(), node => Assert.Empty(node.DeviceCode));
                ConnectionInfo[] connections = editor.GetConnectionInfo();
                Assert.Equal(hasRoi ? 5 : 3, connections.Length);
                AssertLink(connections, start, "OUT_START", camera, "IN");
                if (hasRoi)
                {
                    var poi = Assert.IsType<BuildPOINode>(editor.Nodes[2]);
                    var mtf = Assert.IsType<Algorithm2InNode>(editor.Nodes[3]);
                    Assert.Equal(Algorithm2Type.MTF, mtf.Algorithm);
                    Assert.Equal("SVR.Algorithm.Default", mtf.NodeName);
                    Assert.Empty(mtf.TempName);
                    Assert.Empty(poi.TemplateName);
                    AssertLink(connections, camera, "OUT", poi, "IN");
                    AssertLink(connections, camera, "OUT", mtf, "IN_IMG");
                    AssertLink(connections, poi, "OUT", mtf, "IN_ROI");
                    AssertLink(connections, mtf, "OUT", end, "IN");
                }
                else
                {
                    var distortion = Assert.IsType<AlgorithmNode>(editor.Nodes[2]);
                    Assert.Equal(AlgorithmType.畸变, distortion.Algorithm);
                    Assert.Equal("SVR.Algorithm.Default", distortion.NodeName);
                    Assert.Empty(distortion.TempName);
                    AssertLink(connections, camera, "OUT", distortion, "IN");
                    AssertLink(connections, distortion, "OUT", end, "IN");
                }
            }
            finally
            {
                AlgorithmObjType.instance.algorithmType = previousAlgorithm;
            }
        });
    }

    private static void AssertLink(ConnectionInfo[] connections, STNode source, string output, STNode target, string input)
    {
        Assert.Contains(connections, connection =>
            connection.Output.Owner == source && (source is BaseStartNode start
                ? ReferenceEquals(connection.Output, start.m_op_start) : connection.Output.Text == output) &&
            connection.Input.Owner == target && (target is CVEndNode end
                ? ReferenceEquals(connection.Input, end.m_in_start) : connection.Input.Text == input));
    }

    [Fact]
    public void SelectingAndCancellingNeverCreatesAFlowAndCreatingTwiceHasIndependentIdentities()
    {
        WpfTestHost.Invoke(() =>
        {
            string path = Path.Combine(Path.GetTempPath(), "ColorVision-flow-preset-tests", Guid.NewGuid() + ".db");
            var store = new LocalTemplateStore(path);
            var storage = new LocalFlowTemplateStorage(store);
            var old = TemplateFlow.Params.ToArray();
            TemplateFlow.Params.Clear();
            try
            {
                var template = new TemplateFlow(storage, () => false, () => throw new InvalidOperationException("Preset creation must not open MySQL."));
                Assert.Equal(11, template.GetCreatePresets().Count());
                Assert.True(template.ApplyCreatePreset("flow-camera-capture"));
                var preview = Assert.IsType<FlowParam>(template.CreateDefault());
                Assert.Equal(template.ImportTemp!.DataBase64, preview.DataBase64);
                Assert.False(File.Exists(path));
                template.ClearCreateTemplateSource();
                Assert.Null(template.ImportTemp);
                Assert.Empty(TemplateFlow.Params);
                Assert.False(File.Exists(path));
                Assert.True(template.ApplyCreatePreset("flow-camera-capture"));
                template.Create("流程一");
                Assert.True(template.ApplyCreatePreset("flow-camera-capture"));
                template.Create("流程二");
                var flows = storage.Load();
                Assert.Equal(2, flows.Count);
                Assert.NotEqual(flows[0].FlowKey, flows[1].FlowKey);
                Assert.NotEqual(flows[0].Id, flows[1].Id);
                Assert.All(flows, flow => Assert.False(string.IsNullOrEmpty(flow.DataBase64)));
                Assert.Empty(store.List("poi"));
                Assert.Empty(store.List("mod-details"));
            }
            finally
            {
                TemplateFlow.Params.Clear();
                foreach (var item in old) TemplateFlow.Params.Add(item);
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void StartCompletesALocalGraphWithoutMqttReadiness() => StaTest.Run(() =>
    {
        using var canvas = new CVNodeContainer();
        var start = new MQTTStartNode { Server = string.Empty, PersistResults = false };
        var end = new CVEndNode();
        foreach (STNode node in new STNode[] { start, end }) { node.Create(); canvas.Nodes.Add(node); }
        start.m_op_start.ConnectOption(end.m_in_start, false);
        using var control = new FlowEngineControl(canvas, false, new FlowNodeManager()) { PersistResults = false };
        Assert.False(start.IsExecutionReady);
        FlowEngineRun run = control.StartAsync(start.NodeName, "preset-local-contract").GetAwaiter().GetResult();
        Assert.True(run.Started);
        Assert.Equal(FlowStatus.Completed, run.Completion.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult().Status);
    });
}
