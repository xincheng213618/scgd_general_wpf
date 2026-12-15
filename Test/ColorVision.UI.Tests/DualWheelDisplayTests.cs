using ColorVision.Engine;
using ColorVision.Engine.Messages;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.CfwPort;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Themes;
using ColorVision.UI;
using Newtonsoft.Json.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class DualWheelDisplayTests
{
    [Fact]
    public void ChoosingTwoWheelsInTheEditorUpdatesTheOpenCardOnlyWhenApplied()
    {
        WithCard((device, card, recorder) =>
        {
            device.Config.SzComName = "COM13";
            device.DisplayConfig.UseLocalCfwPort = true;
            var editor = new EditCfwPort(device);
            try
            {
                Pump();
                Assert.Null(editor.FindName("CameraCompatibilityField"));
                Assert.Null(editor.FindName("CameraCompatibilityPortField"));
                Assert.Equal(5, Assert.IsType<StackPanel>(editor.FindName("DeviceFields")).Children.Count);
                var count = Assert.IsType<ComboBox>(editor.FindName("WheelCountSelector"));
                var fields = Assert.IsType<StackPanel>(editor.FindName("DualWheelFields"));
                Assert.Equal(1, count.SelectedItem);
                Assert.Equal(Visibility.Collapsed, fields.Visibility);
                count.SetCurrentValue(ComboBox.SelectedItemProperty, 2);
                Pump();
                Assert.Equal(Visibility.Visible, fields.Visibility);
                Assert.Equal(2, editor.Draft.WheelCount);
                Assert.IsType<TextBox>(editor.FindName("FirstWheelNameBox")).SetCurrentValue(TextBox.TextProperty, "ND");
                Assert.IsType<TextBox>(editor.FindName("SecondWheelNameBox")).SetCurrentValue(TextBox.TextProperty, "光路");
                Pump();
                Assert.True(Control<ComboBox>(card, "CombPort").IsVisible);
                Assert.Equal((false, true), editor.Draft.Apply(device.Config, device.DisplayConfig));
                device.UpdateConfirmedPort(2);
                device.UpdateConfirmedPort(9);
                CheckPositions(card, "ND100", "Spectra");
                Assert.Equal("ND", Control<TextBlock>(card, "FirstWheelLabel").Text);
                Assert.Equal("光路", Control<TextBlock>(card, "SecondWheelLabel").Text);
                Assert.Empty(recorder.Commands);
            }
            finally { editor.Close(); }
        });
    }

    [Theory]
    [InlineData(6, false)]
    [InlineData(12, false)]
    [InlineData(12, true)]
    public void SingleWheelIsTheDefaultEvenForAMatchedTwelvePortCamera(int ports, bool mapped)
    {
        WithCard((device, card, recorder) =>
        {
            Assert.Equal(1, device.DisplayConfig.WheelCount);
            device.UpdateConfirmedPort(2);
            Pump();
            Assert.False(Control<FrameworkElement>(card, "DualWheelPositions").IsVisible);
            var selector = Control<ComboBox>(card, "CombPort");
            Assert.True(selector.IsVisible);
            Assert.Equal(2, selector.SelectedValue);
            var position = Control<TextBlock>(card, "CurrentHoleText");
            Assert.True(position.IsVisible);
            Assert.Equal(mapped ? "ND100" : "ND64", position.Text);
            Assert.Empty(recorder.Commands);
        }, mapped, ports);
    }

    [Fact]
    public void ChangingWheelCountNamesAndBoundaryRegroupsTheOpenCardWithoutMovingEitherWheel()
    {
        WithCard((device, card, recorder) =>
        {
            var config = device.DisplayConfig;
            config.WheelCount = 2;
            config.SecondWheelStart = 5;
            Pump();
            var dual = Control<FrameworkElement>(card, "DualWheelPositions");
            var single = Control<ComboBox>(card, "CombPort");
            var position = Control<TextBlock>(card, "CurrentHoleText");
            var first = Control<ComboBox>(card, "FirstWheelTarget");
            var second = Control<ComboBox>(card, "SecondWheelTarget");
            Assert.True(dual.IsVisible);
            Assert.False(single.IsVisible);
            Assert.False(position.IsVisible);
            Assert.True(first.IsVisible && second.IsVisible);
            Assert.True(first.TranslatePoint(default, card).Y < second.TranslatePoint(default, card).Y);
            CheckGroups(5);
            device.UpdateConfirmedPort(4);
            CheckPositions(card, "EMPTY", "—");

            config.FirstWheelName = "前轮";
            config.SecondWheelName = "后轮";
            config.SecondWheelStart = 4;
            CheckPositions(card, "—", "EMPTY");
            Assert.Equal("前轮", Control<TextBlock>(card, "FirstWheelLabel").Text);
            Assert.Equal("后轮", Control<TextBlock>(card, "SecondWheelLabel").Text);
            CheckGroups(4);
            device.UpdateConfirmedPort(3);
            device.UpdateConfirmedPort(4);
            CheckPositions(card, "ND1000", "EMPTY");

            config.WheelCount = 1;
            Pump();
            Assert.False(dual.IsVisible);
            Assert.True(single.IsVisible && position.IsVisible);
            Assert.Equal("EMPTY", position.Text);
            Assert.Empty(recorder.Commands);

            void CheckGroups(int boundary)
            {
                var mapped = device.FilterWheelConfig.HoleMapping.Select(h => h.HoleIndex);
                Assert.Equal(mapped.Where(i => i < boundary), first.Items.Cast<HoleMap>().Select(h => h.HoleIndex));
                Assert.Equal(mapped.Where(i => i >= boundary), second.Items.Cast<HoleMap>().Select(h => h.HoleIndex));
            }
        });
    }

    [Fact]
    public void EachWheelRetainsOnlyItsLastConfirmedPositionForThisConnection()
    {
        WithCard((device, card, recorder) =>
        {
            device.DisplayConfig.WheelCount = 2;
            device.DisplayConfig.SecondWheelStart = 5;
            CheckPositions(card, "—", "—");
            device.UpdateConfirmedPort(2);
            CheckPositions(card, "ND100", "—");
            device.UpdateConfirmedPort(5);
            CheckPositions(card, "ND100", "G-Filter");
            device.UpdateConfirmedPort(7);
            CheckPositions(card, "ND100", "B-Filter");
            device.ObserveSpectrumPosition(8, () => false);
            CheckPositions(card, "ND100", "B-Filter");
            device.UpdateConfirmedPort(11);
            CheckPositions(card, "ND100", "B-Filter");

            device.CfwBackend.SetLocalStatus(DeviceStatusType.Closed);
            Pump();
            Assert.Null(device.ConfirmedPort);
            Assert.False(Control<FrameworkElement>(card, "DualWheelPositions").IsVisible);
            device.CfwBackend.SetLocalStatus(DeviceStatusType.Opened);
            CheckPositions(card, "—", "—");
            device.ObserveSpectrumPosition(8, () => true);
            CheckPositions(card, "—", "Empty");
            Assert.Null(device.ConfirmedPort);
            device.CfwBackend.SetLocalStatus(DeviceStatusType.Closed);
            device.CfwBackend.SetLocalStatus(DeviceStatusType.Opened);
            CheckPositions(card, "—", "—");
            Assert.Empty(recorder.Commands);
        });
    }

    [Fact]
    public void EachSwitchSendsOnlyItsSelectedHoleAndWaitsForConfirmation()
    {
        WithCard((device, card, recorder) =>
        {
            device.DisplayConfig.WheelCount = 2;
            device.DisplayConfig.SecondWheelStart = 5;
            device.UpdateConfirmedPort(2);
            device.UpdateConfirmedPort(7);
            CheckPositions(card, "ND100", "B-Filter");
            var first = Control<ComboBox>(card, "FirstWheelTarget");
            var second = Control<ComboBox>(card, "SecondWheelTarget");
            first.SetCurrentValue(ComboBox.SelectedValueProperty, 1);
            second.SetCurrentValue(ComboBox.SelectedValueProperty, 9);
            CheckPositions(card, "ND100", "B-Filter");
            Assert.Equal(1, device.DisplayConfig.FirstWheelTargetPortNum);
            Assert.Equal(9, device.DisplayConfig.SecondWheelTargetPortNum);
            Assert.Empty(recorder.Commands);

            ClickAndConfirm("FirstWheelSwitch", 1, "ND100", "B-Filter");
            CheckPositions(card, "ND10", "B-Filter");
            Assert.False(Control<Button>(card, "FirstWheelSwitch").IsEnabled);
            Assert.Equal(9, second.SelectedValue);
            ClickAndConfirm("SecondWheelSwitch", 9, "ND10", "B-Filter");
            CheckPositions(card, "ND10", "Spectra");
            Assert.Equal(1, first.SelectedValue);
            // A per-wheel observation does not prove which port the controller will report now.
            ClickAndConfirm("FirstWheelSwitch", 1, "ND10", "Spectra");
            CheckPositions(card, "ND10", "Spectra");
            Assert.Equal(1, device.ConfirmedPort);
            device.ObserveSpectrumPosition(3, () => true);
            CheckPositions(card, "ND1000", "Spectra");
            ClickAndConfirm("FirstWheelSwitch", 1, "ND1000", "Spectra");
            CheckPositions(card, "ND10", "Spectra");
            Assert.Empty(recorder.Commands);

            void ClickAndConfirm(string name, int port, string previousFirst, string previousSecond)
            {
                var button = Control<Button>(card, name);
                Assert.True(button.IsVisible && button.IsEnabled);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                CheckPositions(card, previousFirst, previousSecond);
                var record = Assert.Single(recorder.Commands);
                recorder.Commands.Clear();
                Assert.Equal("SetPort", record.MsgSend.EventName);
                Assert.Equal(port, JObject.FromObject((object)record.MsgSend.Params).Value<int>("PortNum"));
                record.MsgReturn = new MsgReturn { Data = new JObject { ["Port"] = port } };
                record.MsgRecordState = MsgRecordState.Success;
            }
        });
    }

    private static T Control<T>(DisplayCfwPort card, string name) where T : FrameworkElement =>
        Assert.IsAssignableFrom<T>(card.FindName(name));

    private static void CheckPositions(DisplayCfwPort card, string first, string second)
    {
        Pump();
        var firstPosition = Control<TextBlock>(card, "FirstWheelPosition");
        var secondPosition = Control<TextBlock>(card, "SecondWheelPosition");
        Assert.True(firstPosition.IsVisible && secondPosition.IsVisible);
        Assert.Equal(first, firstPosition.Text);
        Assert.Equal(second, secondPosition.Text);
    }

    private sealed class RecordingFilterWheel(ConfigCfwPort config) : MQTTCfwPort(config)
    {
        public List<MsgRecord> Commands { get; } = [];

        internal override MsgRecord PublishAsyncClient(MsgSend message, double timeout = 30000)
        {
            var record = new MsgRecord { MsgSend = message, MsgRecordState = MsgRecordState.Sended };
            Commands.Add(record);
            return record;
        }
    }

    private static void Pump() => Application.Current.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

    private static void WithCard(Action<DeviceCfwPort, DisplayCfwPort, RecordingFilterWheel> verify, bool mapped = true, int ports = 12)
    {
        WpfTestHost.Invoke(() =>
        {
            var managerField = typeof(PhyCameraManager).GetField("_instance", BindingFlags.NonPublic | BindingFlags.Static)!;
            var previousManager = managerField.GetValue(null);
            var previousConfig = ConfigService.Instance;
            var dictionaries = new List<ResourceDictionary>();
            try
            {
                TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
                foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
                {
                    var dictionary = new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) };
                    dictionaries.Add(dictionary);
                    Application.Current.Resources.MergedDictionaries.Add(dictionary);
                }

                var camera = (PhyCamera)RuntimeHelpers.GetUninitializedObject(typeof(PhyCamera));
                camera.SysResourceModel = new SysResourceModel { Code = "PHY.Dual" };
                camera.Config = new ConfigPhyCamera();
                string[] holes = ["ND0", "ND10", "ND100", "ND1000", "EMPTY", "G-Filter", "R-Filter", "B-Filter", "Empty", "Spectra"];
                camera.Config.FilterWheelConfig.HoleMapping = new(holes.Select((name, index) => new HoleMap { HoleIndex = index, HoleName = name }));
                var manager = (PhyCameraManager)RuntimeHelpers.GetUninitializedObject(typeof(PhyCameraManager));
                manager.PhyCameras = [camera];
                managerField.SetValue(null, manager);

                using var device = new DeviceCfwPort(new SysResourceModel
                {
                    Id = 0, Code = $"Wheel.Card.{Guid.NewGuid():N}", Name = "Camera_ND_filter",
                    Value = mapped ? """{"SN":"PHY.Dual","Ports":12}""" : $$"""{"Ports":{{ports}}}"""
                });
                device.DisplayConfig.UseLocalCfwPort = true;
                device.DService.Dispose();
                var recorder = new RecordingFilterWheel(device.Config) { Device = device };
                device.DService = recorder;
                using var card = new DisplayCfwPort(device);
                var window = new Window { Content = card, Width = 306, Height = 180,
                    Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
                try
                {
                    window.Show();
                    device.CfwBackend.SetLocalStatus(DeviceStatusType.Opened);
                    Pump();
                    verify(device, card, recorder);
                }
                finally { window.Content = null; window.Close(); }
            }
            finally
            {
                managerField.SetValue(null, previousManager);
                TestEnvironment.SetConfig(previousConfig);
                foreach (var dictionary in dictionaries) Application.Current.Resources.MergedDictionaries.Remove(dictionary);
            }
        });
    }
}
