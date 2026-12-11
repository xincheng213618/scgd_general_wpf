using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.Engine.Services.PhyCameras.Group;
using FlowEngineLib;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class CameraCalibrationGainTests
{
    public static TheoryData<Type> DirectGainCameraNodeTypes => new()
    {
        typeof(CVCameraNode),
        typeof(LVCameraNode),
        typeof(LocalCameraNode)
    };

    [Fact]
    public void SelectedCalibrationAppliesMatchingGroupGainAndLocksEditor()
    {
        StaTest.Run(() =>
        {
            CalibrationParam calibration = new() { Id = 42, CalibrationMode = "calibration1" };
            GroupResource other = CreateGroup("other", 12);
            GroupResource selected = CreateGroup("calibration1", 53);
            DisplayCameraConfig displayConfig = new() { Gain = 17 };

            CalibrationGroupGainResolver.Synchronize(displayConfig, calibration, [other, selected]);

            Assert.Equal(53f, displayConfig.Gain);
            Assert.True(displayConfig.IsGainControlledByCalibrationGroup);
            Assert.Contains("校正组“calibration1”", displayConfig.GainSourceHint);
        });
    }

    [Fact]
    public void EmptyCalibrationPreservesGainAndUnlocksEditor()
    {
        StaTest.Run(() =>
        {
            CalibrationParam calibration = new() { Id = -1, CalibrationMode = "calibration1" };
            DisplayCameraConfig displayConfig = new()
            {
                Gain = 17,
                IsGainControlledByCalibrationGroup = true,
                GainSourceHint = "old"
            };

            CalibrationGroupGainResolver.Synchronize(displayConfig, calibration, [CreateGroup("calibration1", 53)]);

            Assert.Equal(17f, displayConfig.Gain);
            Assert.False(displayConfig.IsGainControlledByCalibrationGroup);
            Assert.Empty(displayConfig.GainSourceHint);
        });
    }

    [Theory]
    [MemberData(nameof(DirectGainCameraNodeTypes))]
    public void DirectGainCameraNodesUseCalibrationAwareEditor(Type nodeType)
    {
        PropertyInfo? gainProperty = nodeType.GetProperty("Gain");

        Assert.NotNull(gainProperty);
        Assert.Equal(typeof(CameraCalibrationGainPropertiesEditor), FlowNodePropertyMetadataProvider.Instance.GetEditorType(gainProperty));
    }

    [Theory]
    [MemberData(nameof(DirectGainCameraNodeTypes))]
    public void DirectGainEditorAppliesCalibrationGroupGainAndUnlocksOnClear(Type nodeType)
    {
        WpfTestHost.Invoke(() =>
        {
            using var camera = new CurrentCameraDefaultsScope();
            ResourceDictionary resources = Application.Current.Resources;
            var editorResources = new ResourceDictionary { ["TextBox.Small"] = new Style(typeof(TextBox)) };
            resources.MergedDictionaries.Add(editorResources);
            try
            {
                object node = Activator.CreateInstance(nodeType)!;
                PropertyInfo gain = nodeType.GetProperty("Gain")!;
                PropertyInfo calibration = nodeType.GetProperty("CalibTempName") ?? nodeType.GetProperty("CaliTempName")!;
                nodeType.GetProperty("DeviceCode")!.SetValue(node, camera.Camera.Code);
                gain.SetValue(node, 17f);
                calibration.SetValue(node, "calibration-template");

                DockPanel panel = new CameraCalibrationGainPropertiesEditor().GenProperties(gain, node);
                try
                {
                    Assert.False(panel.IsEnabled);
                    Assert.Equal(7f, gain.GetValue(node));
                    Assert.Contains("group1", Assert.IsType<string>(panel.ToolTip));

                    calibration.SetValue(node, string.Empty);

                    Assert.True(panel.IsEnabled);
                    Assert.Equal(7f, gain.GetValue(node));
                    Assert.Null(panel.ToolTip);
                }
                finally
                {
                    panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                }
            }
            finally
            {
                resources.MergedDictionaries.Remove(editorResources);
            }
        });
    }

    private static GroupResource CreateGroup(string name, int gain) => new(new SysResourceModel
    {
        Name = name,
        Value = $"{{\"Gain\":{gain}}}"
    });
}
