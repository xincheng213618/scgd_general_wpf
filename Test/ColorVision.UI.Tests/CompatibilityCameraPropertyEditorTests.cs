using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Templates.AutoExpTimeParam;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Templates;
using FlowEngineLib;
using FlowEngineLib.Node.Camera;
using Newtonsoft.Json.Linq;
using ST.Library.UI.NodeEditor;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace ColorVision.UI.Tests;

public sealed class CompatibilityCameraPropertyEditorTests
{
    [Fact]
    public void DeviceCommandPanelExcludesPhysicalSpectrumManagerOnlyInTheConfiguredHost() => WpfTestHost.Invoke(() =>
    {
        using var resources = new EditorResources();
        var spectrum = (DeviceSpectrum)RuntimeHelpers.GetUninitializedObject(typeof(DeviceSpectrum));
        spectrum.EditCommand = new ColorVision.Common.MVVM.RelayCommand(_ => { });
        spectrum.OpenPhysicalSpectrumManagerCommand = new ColorVision.Common.MVVM.RelayCommand(_ => { });
        spectrum.OpenSpectrumDriverToolCommand = new ColorVision.Common.MVVM.RelayCommand(_ => { });
        using var info = new InfoSpectrum(spectrum);

        var host = new Grid();
        PropertyEditorHelper.ConfigureCommandPanel(host, nameof(DeviceSpectrum.OpenPhysicalSpectrumManagerCommand), dense: true);
        host.Children.Add(info);
        var configuredButtons = GetButtons(info).ToArray();
        Assert.Single(configuredButtons, button => ReferenceEquals(button.Command, spectrum.EditCommand));
        Assert.Single(configuredButtons, button => ReferenceEquals(button.Command, spectrum.OpenSpectrumDriverToolCommand));
        Assert.DoesNotContain(configuredButtons, button => ReferenceEquals(button.Command, spectrum.OpenPhysicalSpectrumManagerCommand));

        host.Children.Remove(info);
        var unconfiguredButtons = GetButtons(info).ToArray();
        Assert.Single(unconfiguredButtons, button => ReferenceEquals(button.Command, spectrum.EditCommand));
        Assert.Single(unconfiguredButtons, button => ReferenceEquals(button.Command, spectrum.OpenSpectrumDriverToolCommand));
        Assert.Single(unconfiguredButtons, button => ReferenceEquals(button.Command, spectrum.OpenPhysicalSpectrumManagerCommand));

        static IEnumerable<Button> GetButtons(DependencyObject root)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            {
                if (child is Button button) yield return button;
                foreach (var descendant in GetButtons(child)) yield return descendant;
            }
        }
    });

    [Theory]
    [InlineData("zh-Hant", "馬達位置", "相對位移")]
    [InlineData("en-US", "Motor position", "Offset")]
    public void CameraMotorCommandsKeepLegacyValuesAndShowOnlyActiveSettings(string culture, string motorLabel, string offsetLabel) => WpfTestHost.Invoke(() =>
    {
        using var resources = new EditorResources();
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            var node = new CamMotorNode();
            node.Create();
            node.OnLoadNode(new Dictionary<string, byte[]>
            {
                ["RunType"] = Encoding.UTF8.GetBytes("焦距"),
                ["IsAbs"] = Encoding.UTF8.GetBytes("True"),
                ["Position"] = Encoding.UTF8.GetBytes("150000"),
                ["Aperture"] = Encoding.UTF8.GetBytes("4")
            });
            DockPanel Row(string name) => PropertyEditorHelper.GenProperties(typeof(CamMotorNode).GetProperty(name)!, node);
            var command = Assert.Single(Row(nameof(node.RunType)).Children.OfType<ComboBox>());
            var absolute = Row(nameof(node.IsAbs));
            var position = Row(nameof(node.Position));
            var aperture = Row(nameof(node.Aperture));
            var focus = Row(nameof(node.AutoFocusJson));
            var action = new FlowEngineLib.Base.CVStartCFC("SYNTHETIC-MOTOR-COMMAND");
            using var runtime = action.RuntimeResources;
            var getRequest = typeof(CamMotorNode).GetMethod("getBaseEventData", BindingFlags.Instance | BindingFlags.NonPublic)!;
            object Request() => getRequest.Invoke(node, [action])!;
            void CheckRows(Visibility move, Visibility iris, Visibility autoFocus)
            {
                Assert.Equal(move, absolute.Visibility);
                Assert.Equal(move, position.Visibility);
                Assert.Equal(iris, aperture.Visibility);
                Assert.Equal(autoFocus, focus.Visibility);
            }

            Assert.Equal(motorLabel, FlowNodePropertyMetadataProvider.Instance.GetDisplayName(typeof(CamMotorNode).GetProperty(nameof(node.Position))!));
            Assert.Equal(motorLabel, Assert.IsType<KeyValuePair<CamMotorRunType, string>>(command.SelectedItem).Value);
            Assert.Equal($"{motorLabel} 150000", node.GetCompactSummary());
            CheckRows(Visibility.Visible, Visibility.Collapsed, Visibility.Collapsed);
            var absoluteMove = Assert.IsType<FocusPosData>(Request());
            Assert.Equal((150000, true), (absoluteMove.nPosition, absoluteMove.bAbs));

            command.SetCurrentValue(Selector.SelectedValueProperty, CamMotorRunType.自动对焦);
            CheckRows(Visibility.Collapsed, Visibility.Collapsed, Visibility.Visible);
            Assert.IsType<AutoFocusData>(Request());
            Assert.DoesNotContain("150000", node.GetCompactSummary());
            command.SetCurrentValue(Selector.SelectedValueProperty, CamMotorRunType.光圈);
            CheckRows(Visibility.Collapsed, Visibility.Visible, Visibility.Collapsed);
            Assert.Equal(4f, Assert.IsType<FocusApertureData>(Request()).dPosition);

            node.RunType = CamMotorRunType.焦距;
            CheckRows(Visibility.Visible, Visibility.Collapsed, Visibility.Collapsed);
            Assert.Equal(CamMotorRunType.焦距, command.SelectedValue);
            Assert.Equal(150000, node.Position);
            node.IsAbs = false;
            node.Position = -100;
            Assert.Equal($"{offsetLabel} -100", node.GetCompactSummary());
            var relative = Assert.IsType<FocusPosData>(Request());
            Assert.Equal((-100, false), (relative.nPosition, relative.bAbs));
            var saved = STNodeSavedState.Parse(node.GetSaveData()).Properties;
            Assert.Equal("焦距", Encoding.UTF8.GetString(saved["RunType"]));
            Assert.Equal("-100", Encoding.UTF8.GetString(saved["Position"]));
            Assert.Equal("False", Encoding.UTF8.GetString(saved["IsAbs"]));
            Assert.DoesNotContain(nameof(CamMotorNode.AutoFocusJson), saved.Keys);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    });

    [Fact]
    public void LocalCameraStoresInlineAutoExposureJsonAndIgnoresLegacyTemplateNames() => WpfTestHost.Invoke(() =>
    {
        using var resources = new EditorResources();
        var node = new LocalCameraNode();
        node.Create();
        node.OnLoadNode(new Dictionary<string, byte[]>
        {
            [nameof(LocalCameraNode.IsAutoExp)] = Encoding.UTF8.GetBytes(bool.TrueString),
            ["AutoExpTempName"] = Encoding.UTF8.GetBytes("old-exposure-template")
        });
        Assert.Empty(node.AutoExposureJson);
        Assert.True(node.IsAutoExp);

        PropertyInfo property = typeof(LocalCameraNode).GetProperty(nameof(LocalCameraNode.AutoExposureJson))!;
        Assert.Equal(typeof(LocalAutoExposurePropertiesEditor), property.GetCustomAttribute<PropertyEditorTypeAttribute>()!.EditorType);
        DockPanel panel = PropertyEditorHelper.GenProperties(property, node);
        Assert.Equal(Visibility.Visible, panel.Visibility);
        Assert.Single(panel.Children.OfType<Button>());
        Assert.Empty(panel.Children.OfType<TextBox>());
        Assert.Equal(EngineLocalization.Get("跟随设备"), panel.Children.OfType<TextBlock>().Last().Text);
        node.AutoExposureJson = "{\"expTimeCfg\":{\"autoExpSaturation\":70}}";
        Assert.Equal(EngineLocalization.Get("配置有误"), panel.Children.OfType<TextBlock>().Last().Text);
        node.IsAutoExp = false;
        Assert.Equal(Visibility.Collapsed, panel.Visibility);

        var saved = STNodeSavedState.Parse(node.GetSaveData()).Properties;
        Assert.DoesNotContain("AutoExpTempName", saved.Keys);
        var reloaded = new LocalCameraNode();
        reloaded.Create();
        reloaded.OnLoadNode(saved);
        Assert.Equal(node.AutoExposureJson, reloaded.AutoExposureJson);
    });

    [Fact]
    public void LocalCameraExposureFormKeepsDeviceInheritanceAndRoundTripsSdkOptions() => WpfTestHost.Invoke(() =>
    {
        using var resources = new EditorResources();
        var defaults = new PhyExpTimeCfg { AutoExpTimeBegin = 15 };
        var inherited = new LocalAutoExposureConfigurationWindow("", defaults);
        Assert.True(((RadioButton)inherited.FindName("FormMode")).IsChecked);
        Assert.True(inherited.TryGetConfiguration(out string json));
        Assert.Empty(json);
        ((RadioButton)inherited.FindName("JsonMode")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var jsonEditor = Assert.IsType<ICSharpCode.AvalonEdit.TextEditor>(inherited.FindName("JsonText"));
        Assert.Equal(15, (int?)JObject.Parse(jsonEditor.Text)["expTimeCfg"]!["autoExpTimeBegin"]);
        Assert.True(inherited.TryGetConfiguration(out json));
        Assert.Empty(json);

        var settings = JObject.Parse(LocalCameraAutoExposure.BuildConfiguration(null, defaults));
        settings["expTimeCfg"]!["type"] = 1;
        settings["expTimeCfg"]!["autoExpFlag"] = false;
        settings["expTimeCfg"]!["autoExpMaxPecentage"] = 1e-20;
        var custom = new LocalAutoExposureConfigurationWindow(settings.ToString(), defaults);
        var form = Assert.IsType<StackPanel>(((ContentControl)custom.FindName("BasicForm")).Content);
        var advanced = Assert.IsType<StackPanel>(((ContentControl)custom.FindName("AdvancedForm")).Content);
        Assert.Equal("1E-20", GetSettingsControl<TextBox>(advanced, nameof(LocalAutoExposureConfigurationDraft.MaxPercentage)).Text);
        var saturation = GetSettingsControl<TextBox>(form, nameof(LocalAutoExposureConfigurationDraft.Saturation));
        saturation.SetCurrentValue(TextBox.TextProperty, "bad");
        Assert.False(custom.TryGetConfiguration(out _));
        saturation.SetCurrentValue(TextBox.TextProperty, "82.5");
        Assert.True(custom.TryGetConfiguration(out json));
        Assert.Equal(82.5, (double?)JObject.Parse(json)["expTimeCfg"]!["autoExpSaturation"]);
        Assert.Equal(1, (int?)JObject.Parse(json)["expTimeCfg"]!["type"]);
        Assert.False((bool?)JObject.Parse(json)["expTimeCfg"]!["autoExpFlag"]);
        Assert.Equal(1e-20, (double?)JObject.Parse(json)["expTimeCfg"]!["autoExpMaxPecentage"]);
        var minimum = GetSettingsControl<TextBox>(form, nameof(LocalAutoExposureConfigurationDraft.MinTime));
        minimum.SetCurrentValue(TextBox.TextProperty, "0");
        Assert.False(custom.TryGetConfiguration(out _));

        var invalid = new LocalAutoExposureConfigurationWindow("{}", defaults);
        Assert.True(((RadioButton)invalid.FindName("JsonMode")).IsChecked);
        Assert.False(invalid.TryGetConfiguration(out _));
        ((Button)invalid.FindName("UseDeviceButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(((RadioButton)invalid.FindName("FormMode")).IsChecked);
        Assert.True(invalid.TryGetConfiguration(out json));
        Assert.Empty(json);
    });

    [Fact]
    public void CommonCameraAutoExposureSwitchShowsTemplateEditorAndKeepsItsSelection() => WpfTestHost.Invoke(() =>
    {
        using var resources = new EditorResources();
        var template = new TemplateModel<AutoExpTimeParam>("editor-test-auto-exposure", new AutoExpTimeParam { Name = "editor-test-auto-exposure" });
        TemplateAutoExpTime.Params.Add(template);
        try
        {
            var node = new CommCameraNode();
            var property = typeof(CommCameraNode).GetProperty(nameof(CommCameraNode.TempName))!;
            DockPanel panel = PropertyEditorHelper.GenProperties(property, node);
            Assert.Equal(Visibility.Collapsed, panel.Visibility);
            node.IsAutoExp = true;
            Assert.Equal(Visibility.Visible, panel.Visibility);

            var grid = Assert.IsType<Grid>(Assert.Single(panel.Children));
            var combo = Assert.Single(grid.Children.OfType<HandyControl.Controls.ComboBox>());
            Assert.Single(grid.Children.OfType<Button>());
            combo.SelectedItem = template;
            Assert.Equal(template.Key, property.GetValue(node));

            node.IsAutoExp = false;
            Assert.Equal(Visibility.Collapsed, panel.Visibility);
            Assert.Equal(template.Key, property.GetValue(node));
        }
        finally { TemplateAutoExpTime.Params.Remove(template); }
    });

    private static T GetSettingsControl<T>(StackPanel form, string propertyName) where T : UIElement
    {
        var row = form.Children.OfType<Border>().Select(b => b.Child).OfType<Grid>()
            .SelectMany(g => g.Children.OfType<DockPanel>())
            .Single(p => p.Tag is PropertyInfo property && property.Name == propertyName);
        return Assert.Single(row.Children.OfType<T>());
    }

    private sealed class EditorResources : IDisposable
    {
        private readonly Dictionary<string, object> replacements = new()
        {
            ["GlobalTextBrush"] = Brushes.Black,
            ["GlobalBorderBrush"] = Brushes.Gray,
            ["BorderBrush"] = Brushes.Gray,
            ["ButtonCommand"] = new Style(typeof(Button)),
            ["ComboBox.Small"] = new Style(typeof(ComboBox)),
            ["TextBox.Small"] = new Style(typeof(TextBox)),
            ["bool2VisibilityConverter"] = new BooleanToVisibilityConverter(),
            ["enum2VisibilityConverter"] = new ColorVision.Themes.Converter.EnumToVisibilityConverter(),
            ["ComboBoxPlus.Small"] = new Style(typeof(HandyControl.Controls.ComboBox)),
            ["DrawingImageEdit"] = new DrawingImage()
        };
        private readonly Dictionary<string, object?> previous = new();

        public EditorResources()
        {
            foreach (var item in replacements)
            {
                if (Application.Current.Resources.Contains(item.Key))
                    previous[item.Key] = Application.Current.Resources[item.Key];
                Application.Current.Resources[item.Key] = item.Value;
            }
        }

        public void Dispose()
        {
            foreach (string key in replacements.Keys)
            {
                if (previous.TryGetValue(key, out object? value)) Application.Current.Resources[key] = value;
                else Application.Current.Resources.Remove(key);
            }
        }
    }
}
