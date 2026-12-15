using ColorVision.Common.MVVM;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services.Devices.Camera.Configs;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Themes;
using ColorVision.UI;
using cvColorVision;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using ChannelCfg = ColorVision.Engine.Services.PhyCameras.Configs.ChannelCfg;

namespace ColorVision.UI.Tests;

public sealed class PhysicalCfwRestoreSettingsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacySerialSettingsSurviveWithoutImplicitlyEnablingRestore(bool resetNd)
    {
        var config = JsonConvert.DeserializeObject<ConfigPhyCamera>(
            """
            {"CFW":{"IsUseCFW":true,"IsCOM":true,"SzComName":"COM32","IsNDPort":true,
            "CFWNum":2,"NDMaxExpTime":200,"NDMinExpTime":3,
            "NDRate":[2,8],"NDCaliNameGroups":["A","B"]}}
            """)!;
        config.CameraMode = CameraMode.CV_MODE;
        config.CFW.EnableResetND = resetNd;
        Assert.False(config.CFW.RestorePositionAfterCapture);
        Assert.False(config.CFW.UseLocalBoundWheel);
        Assert.False(config.CFW.IsLocalWheelEnabled);

        var draft = config.Clone();
        draft.CFW = config.CFW.CloneForEdit();
        draft.CFW.RestorePositionAfterCapture = true;
        draft.CFW.NormalizeChannelCfgsForSave();
        Assert.False(config.CFW.RestorePositionAfterCapture);
        draft.CopyTo(config);
        var saved = JsonConvert.DeserializeObject<ConfigPhyCamera>(JsonConvert.SerializeObject(config))!;
        Assert.Equal(resetNd, saved.CFW.EnableResetND);
        Assert.Equal(2, saved.CFW.CFWNum);
        Assert.Equal(new[] { 2, 8 }, saved.CFW.NDRate);
        Assert.Equal(new[] { "A", "B" }, saved.CFW.NDCaliNameGroups);
        Assert.True(saved.CFW.CloneForEdit().RestorePositionAfterCapture);
        Assert.True(saved.CFW.IsNDPort);
        Assert.True(saved.CFW.IsCOM);
        Assert.False(saved.CFW.IsBingNDDevice);
        Assert.Equal("COM32", saved.CFW.SzComName);

        var logical = new ConfigCamera();
        saved.ApplyTo(logical);
        Assert.True(logical.CFW.RestorePositionAfterCapture);
        saved.CFW.RestorePositionAfterCapture = false;
        saved.ApplyTo(logical);
        Assert.False(logical.CFW.RestorePositionAfterCapture);
        Assert.True(logical.CFW.IsNDPort);
    }

    [Fact]
    public void DirectWheelIsOptInAndClearsTheOldCameraPortOnSave()
    {
        var config = JsonConvert.DeserializeObject<ConfigPhyCamera>(
            """{"CFW":{"IsUseCFW":true,"IsBingNDDevice":true,"NDBindDeviceCode":"ND.Local","SzComName":"COM32"}}""")!;
        Assert.False(config.CFW.UseLocalBoundWheel);
        Assert.False(config.CFW.IsLocalWheelEnabled);
        Assert.False(config.CFW.IsRestorePositionVisible);
        Assert.Equal(CfwControlMode.CameraBuiltIn, config.CFW.ControlMode);
        config.CFW.IsNDPort = true;
        config.CFW.ChannelCfgs = Enumerable.Range(1, 6).Select(i => new ChannelCfg { Cfwport = i }).ToList();

        var draft = config.CFW.CloneForEdit();
        draft.ControlMode = CfwControlMode.LocalDevice;
        draft.RestorePositionAfterCapture = true;
        draft.NormalizeChannelCfgsForSave();
        Assert.False(config.CFW.UseLocalBoundWheel);
        Assert.Equal("COM32", config.CFW.SzComName);
        Assert.Equal(string.Empty, draft.SzComName);
        Assert.False(draft.IsNDPort);
        Assert.Equal(6, config.CFW.ChannelCfgs.Count);
        Assert.Equal(new[] { 1, 2, 3 }, draft.ChannelCfgs.Select(channel => channel.Cfwport));
        var persisted = JObject.FromObject(draft);
        Assert.Equal(new[] { "ChannelCfgs", "IsUseCFW", "NDBindDeviceCode", "RestorePositionAfterCapture", "UseLocalBoundWheel" },
            persisted.Properties().Select(property => property.Name).Order(StringComparer.Ordinal));
        config.CFW = persisted.ToObject<CFWPORT>()!;
        var logical = new ConfigCamera();
        logical.CFW.IsUseCFW = true;
        logical.CFW.ControlMode = CfwControlMode.SerialCompatibility;
        logical.CFW.SzComName = "COM32";
        config.ApplyTo(logical);
        Assert.True(logical.CFW.IsLocalWheelEnabled);
        Assert.True(logical.CFW.RestorePositionAfterCapture);
        Assert.Equal("ND.Local", logical.CFW.NDBindDeviceCode);
        Assert.Equal(CfwControlMode.LocalDevice, logical.CFW.ControlMode);
        Assert.False(logical.CFW.IsCOM);

        var serial = config.CFW.CloneForEdit();
        serial.ControlMode = CfwControlMode.SerialCompatibility;
        serial.SzComName = "COM32";
        Assert.False(serial.IsLocalWheelEnabled);
        serial.NormalizeChannelCfgsForSave();
        Assert.False(serial.UseLocalBoundWheel);
        Assert.False(serial.IsBingNDDevice);
        Assert.Equal("COM32", serial.SzComName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HiddenSettingsAndOtherChannelGroupsSurviveLegacyEdits(bool serial)
    {
        var config = new ConfigPhyCamera
        {
            CFW = new CFWPORT
            {
                IsUseCFW = true, IsCOM = serial, NDBindDeviceCode = "old", SzComName = "COM32", BaudRate = 19200,
                IsNDPort = true,
                ChannelCfgs = Enumerable.Range(1, 9).Select(i => new ChannelCfg { Cfwport = i, Chtype = ImageChannelType.Gray_Z }).ToList()
            }
        };
        var original = JObject.FromObject(config.CFW);
        var session = PropertyEditSession.Create(config, PropertyEditorEditMode.Transactional);
        var draft = Assert.IsType<ConfigPhyCamera>(session.EditableObject);
        Assert.Equal(serial ? CfwControlMode.SerialCompatibility : CfwControlMode.CameraBuiltIn, draft.CFW.ControlMode);
        Assert.False(draft.CFW.IsLocalWheelEnabled);
        draft.CFW.EnsureChannelCfgsForEdit();
        draft.CFW.NormalizeChannelCfgsForSave();
        session.Commit();
        Assert.True(JToken.DeepEquals(original, JObject.FromObject(config.CFW)));
        config.CFW.ResetChannels();
        Assert.Equal(new[] { 0, 1, 2, 4, 5, 6, 7, 8, 9 }, config.CFW.ChannelCfgs.Select(channel => channel.Cfwport));
    }

    [Fact]
    public void PhysicalCameraEditorRequiresADirectWheelCodeAndShowsRestoreForBothConnectionTypes()
    {
        WpfTestHost.Invoke(() =>
        {
            var dictionaries = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
                .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
            var resources = Application.Current.Resources.MergedDictionaries;
            foreach (var dictionary in dictionaries) resources.Add(dictionary);
            try
            {
                var editor = new PhyCameraConfigEditor();
                var config = new ConfigPhyCamera { CameraMode = CameraMode.CV_MODE, CFW = new CFWPORT { IsUseCFW = true, IsCOM = true } };
                editor.Initialize(config);
                var panel = Assert.IsType<StackPanel>(editor.FindName("CfwConfigPanel"));
                var fields = panel.Children.OfType<DockPanel>().ToDictionary(item => ((PropertyInfo)item.Tag).Name);
                Assert.Equal(6, fields.Count);
                var mode = Assert.Single(fields[nameof(CFWPORT.ControlMode)].Children.OfType<ComboBox>());
                Assert.Equal(3, mode.Items.Count);
                Assert.Equal(CfwControlMode.SerialCompatibility, mode.SelectedValue);
                var device = fields[nameof(CFWPORT.NDBindDeviceCode)];
                var row = fields[nameof(CFWPORT.RestorePositionAfterCapture)];
                Assert.Equal(Visibility.Collapsed, device.Visibility);
                Assert.Equal(Visibility.Visible, fields[nameof(CFWPORT.SzComName)].Visibility);
                Assert.Equal(Visibility.Visible, fields[nameof(CFWPORT.BaudRate)].Visibility);
                Assert.Equal(Visibility.Visible, row.Visibility);
                Assert.NotNull(Assert.Single(row.Children.OfType<TextBlock>()).ToolTip);
                var toggle = Assert.Single(row.Children.OfType<ToggleButton>());
                toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                toggle.GetBindingExpression(ToggleButton.IsCheckedProperty)!.UpdateSource();
                Assert.True(config.CFW.RestorePositionAfterCapture);
                Assert.False(config.CFW.IsNDPort);
                mode.SetCurrentValue(Selector.SelectedValueProperty, CfwControlMode.CameraBuiltIn);
                Assert.False(config.CFW.IsCOM);
                Assert.False(config.CFW.IsBingNDDevice);
                Assert.Equal(Visibility.Collapsed, device.Visibility);
                Assert.Equal(Visibility.Collapsed, fields[nameof(CFWPORT.SzComName)].Visibility);
                Assert.Equal(Visibility.Collapsed, fields[nameof(CFWPORT.BaudRate)].Visibility);
                Assert.Equal(Visibility.Collapsed, row.Visibility);
                Assert.True(editor.TryValidateCameraParameters(out _));
                mode.SetCurrentValue(Selector.SelectedValueProperty, CfwControlMode.LocalDevice);
                Assert.True(config.CFW.IsLocalWheelEnabled);
                Assert.Equal(Visibility.Visible, row.Visibility);
                Assert.Equal(Visibility.Visible, device.Visibility);
                Assert.False(editor.TryValidateCameraParameters(out string error));
                Assert.NotEmpty(error);

                var property = Assert.IsAssignableFrom<PropertyInfo>(device.Tag);
                Assert.Equal(typeof(DeviceCfwPort), property.GetCustomAttribute<DeviceSourceTypeAttribute>()!.DeviceType);
                var devices = Assert.Single(device.Children.OfType<ComboBox>());
                devices.ItemsSource = new[] { new { Name = "Camera_ND_filter", Code = "ND.Local" } };
                devices.SelectedIndex = 0;
                Assert.Equal("ND.Local", config.CFW.NDBindDeviceCode);
                Assert.True(editor.TryValidateCameraParameters(out _));

                // A different instrument may use a different acquisition order and wheel layout.
                editor.Measure(new Size(730, 460));
                editor.Arrange(new Rect(0, 0, 730, 460));
                editor.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.DataBind);
                var order = new[] { ImageChannelType.Gray_Z, ImageChannelType.Gray_Y, ImageChannelType.Gray_X };
                var ports = new[] { 8, 6, 7 };
                for (int i = 0; i < order.Length; i++)
                {
                    var selector = Assert.IsType<ComboBox>(editor.FindName($"chType{i + 1}"));
                    Assert.Equal(config.CFW.ChannelCfgs[i].Chtype, selector.SelectedValue);
                    selector.SetCurrentValue(Selector.SelectedValueProperty, order[i]);
                    Assert.Equal(order[i], config.CFW.ChannelCfgs[i].Chtype);
                    var grid = Assert.IsType<Grid>(selector.Parent);
                    var port = grid.Children.OfType<HandyControl.Controls.NumericUpDown>().Single(item => Grid.GetColumn(item) == i + 1);
                    port.SetCurrentValue(HandyControl.Controls.NumericUpDown.ValueProperty, (double)ports[i]);
                    port.GetBindingExpression(HandyControl.Controls.NumericUpDown.ValueProperty)!.UpdateSource();
                }
                config.CFW.NormalizeChannelCfgsForSave();
                var saved = JsonConvert.DeserializeObject<ConfigPhyCamera>(JsonConvert.SerializeObject(config))!;
                Assert.Equal(order, saved.CFW.ChannelCfgs.Select(item => item.Chtype));
                Assert.Equal(ports, saved.CFW.ChannelCfgs.Select(item => item.Cfwport));
                Assert.Equal(CfwControlMode.LocalDevice, saved.CFW.ControlMode);

                config.CFW.IsUseCFW = false;
                Assert.False(config.CFW.IsLocalWheelEnabled);
                Assert.Same(fields[nameof(CFWPORT.IsUseCFW)], Assert.Single(fields.Values, field => field.Visibility == Visibility.Visible));
                config.CFW.IsUseCFW = true;
                Assert.True(config.CFW.IsLocalWheelEnabled);
                mode.SetCurrentValue(Selector.SelectedValueProperty, CfwControlMode.SerialCompatibility);
                Assert.False(config.CFW.IsLocalWheelEnabled);
                Assert.Equal(Visibility.Collapsed, device.Visibility);
                Assert.Equal(Visibility.Visible, row.Visibility);
                Assert.True(config.CFW.RestorePositionAfterCapture);

                config.CameraMode = CameraMode.BV_MODE;
                config.CFW.IsUseCFW = true;
                config.CFW.ControlMode = CfwControlMode.LocalDevice;
                config.CFW.NDBindDeviceCode = " ";
                Assert.True(editor.TryValidateCameraParameters(out _));
            }
            finally
            {
                foreach (var dictionary in dictionaries) resources.Remove(dictionary);
            }
        });
    }
}
