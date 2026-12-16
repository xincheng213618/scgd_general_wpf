using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Editor.NodeConfiguration;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.PropertyEditor;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.Devices.Camera.Templates.AutoExpTimeParam;
using ColorVision.Engine.Services.Devices.Camera.Templates.CameraRunParam;
using ColorVision.Engine.Services.Devices.Spectrum;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Engine.Services.PhyCameras.Group;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Jsons.AAFindPoints;
using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Templates.POI.POIFilters;
using ColorVision.Engine.Templates.POI.POIRevise;
using ColorVision.UI;
using FlowEngineLib;
using FlowEngineLib.Node.Camera;
using FlowEngineLib.Node.POI;
using Newtonsoft.Json.Linq;
using ST.Library.UI.NodeEditor;
using System.Collections;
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
    public void PoiIndexAndCalibrationFileUseTheirOwnInspectorVisibility() => WpfTestHost.Invoke(() =>
    {
        using var resources = new EditorResources();
#pragma warning disable CS0618 // POI analysis is still editable in saved flows.
        var analysis = new POIAnalysisNode { ZIndex = 2 };
#pragma warning restore CS0618
        var calibration = new FlowEngineLib.Algorithm.CalibrationNode { ImgFileName = "saved.cvraw" };
        analysis.Create();
        calibration.Create();

        var indexRow = Assert.Single(Rows(analysis, false), row => IsRow(row, nameof(analysis.ZIndex)));
        var index = Assert.Single(indexRow.Children.OfType<TextBox>());
        Assert.Equal("2", index.Text);
        index.SetCurrentValue(TextBox.TextProperty, "3");
        index.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        Assert.Equal(3, analysis.ZIndex);

        var standard = Rows(calibration, false);
        Assert.Contains(standard, row => IsRow(row, nameof(calibration.TempName)));
        Assert.DoesNotContain(standard, row => IsRow(row, nameof(calibration.ImgFileName)) || IsRow(row, nameof(calibration.ZIndex)));
        var advanced = Rows(calibration, true);
        Assert.Contains(advanced, row => IsRow(row, nameof(calibration.ImgFileName)));
        Assert.Contains(advanced, row => IsRow(row, nameof(calibration.ZIndex)));
        Assert.Equal("saved.cvraw", calibration.ImgFileName);

        static bool IsRow(DockPanel row, string name) => row.Tag is PropertyInfo property && property.Name == name;

        static DockPanel[] Rows(STNode node, bool advanced)
        {
            var options = FlowNodePropertyMetadataProvider.GetInspectorOptions(useCompactLabels: true);
            options.ShowAdvancedProperties = advanced;
            var form = PropertyEditorHelper.GenPropertyEditorControl(node, PropertyEditorHelper.GetResourceManager(node),
                metadataProvider: FlowNodePropertyMetadataProvider.Instance, advancedOptions: options);
            return form.Children.OfType<StackPanel>().SelectMany(group => group.Children.OfType<DockPanel>()).ToArray();
        }
    });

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

    [Fact]
    public void PoiCctWaveDisplaysFixedReadOnlyText() => WpfTestHost.Invoke(() =>
    {
        using var resources = new EditorResources();
        var node = new POINode();
        node.Create();
        node.IsCCTWave = false;
        PropertyInfo property = typeof(POINode).GetProperty(nameof(node.IsCCTWave))!;
        DockPanel panel = PropertyEditorHelper.GenProperties(property, node);
        Assert.False(panel.IsEnabled);
        var textBox = Assert.Single(panel.Children.OfType<TextBox>());
        textBox.GetBindingExpression(TextBox.TextProperty)!.UpdateTarget();
        Assert.Equal(bool.TrueString, textBox.Text);
        Assert.Equal(typeof(TextboxPropertiesEditor), property.GetCustomAttribute<PropertyEditorTypeAttribute>()!.EditorType);
    });

    [Fact]
    public void SettingsFormUsesRegisteredEditorsForUnspecifiedEditorTypes() => WpfTestHost.Invoke(() =>
    {
        using var resources = new EditorResources();
        var settings = new PrimitiveSettings();
        var panel = Assert.IsType<StackPanel>(SettingsPropertyPresenter.Create(settings));

        var toggle = GetSettingsControl<ColorVision.Themes.Controls.ToggleSwitch>(panel, nameof(settings.Enabled));
        toggle.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
        Assert.True(settings.Enabled);

        var choices = GetSettingsControl<ComboBox>(panel, nameof(settings.Day));
        choices.SetCurrentValue(ComboBox.SelectedValueProperty, DayOfWeek.Friday);
        Assert.Equal(DayOfWeek.Friday, settings.Day);

        var attempts = GetSettingsControl<TextBox>(panel, nameof(settings.Attempts));
        attempts.SetCurrentValue(TextBox.TextProperty, "1.5");
        Assert.True(Validation.GetHasError(attempts));
        Assert.Equal(3, settings.Attempts);
        attempts.SetCurrentValue(TextBox.TextProperty, "5");
        Assert.False(Validation.GetHasError(attempts));
        Assert.Equal(5, settings.Attempts);
    });

    [Fact]
    public void LightAreaAaEditorUpdatesThePersistedTemplateField() => WpfTestHost.Invoke(() =>
    {
        using var resources = new EditorResources();
        var template = new TemplateModel<TAAFindPointsParam>("editor-test-aa", new TAAFindPointsParam());
        TemplateAAFindPoints.Params.Add(template);
        try
        {
            var node = new FlowEngineLib.Node.Algorithm.AlgorithmFindLightAreaNode { TempName = "unavailable-template" };
            PropertyInfo property = node.GetType().GetProperty(nameof(node.TempName))!;
            var editor = (IPropertyEditor)Activator.CreateInstance(property.GetCustomAttribute<PropertyEditorTypeAttribute>()!.EditorType!)!;
            DockPanel panel = editor.GenProperties(property, node);
            try
            {
                Assert.Equal("unavailable-template", node.TempName);
                var grid = Assert.IsType<Grid>(Assert.Single(panel.Children));
                var combo = Assert.Single(grid.Children.OfType<HandyControl.Controls.ComboBox>());
                combo.SelectedItem = template;
                Assert.Equal(template.Key, node.TempName);
                combo.SelectedItem = null;
                Assert.Equal(string.Empty, node.TempName);
            }
            finally { panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); }
        }
        finally { TemplateAAFindPoints.Params.Remove(template); }
    });

    [Theory]
    [InlineData(typeof(POINode), nameof(POINode.TempName))]
    [InlineData(typeof(POINode), nameof(POINode.FilterTemplateName))]
    [InlineData(typeof(POINode), nameof(POINode.ReviseTemplateName))]
    [InlineData(typeof(POIReviseNode), nameof(POIReviseNode.Output))]
    public void DirectPoiEditorsPreserveAndUpdateTheNodeProperty(Type nodeType, string propertyName) => WpfTestHost.Invoke(() =>
    {
        using var resources = new EditorResources();
        (IList Templates, TemplateBase Added) data = propertyName switch
        {
            nameof(POINode.TempName) => (TemplatePoi.Params, new TemplateModel<PoiParam>("editor-test-poi", new PoiParam())),
            nameof(POINode.FilterTemplateName) => (TemplatePoiFilterParam.Params, new TemplateModel<PoiFilterParam>("editor-test-filter", new PoiFilterParam())),
            _ => (TemplatePoiReviseParam.Params, new TemplateModel<PoiReviseParam>("editor-test-revise", new PoiReviseParam()))
        };
        var (templates, added) = data;
        templates.Add(added);
        try
        {
            var node = (STNode)Activator.CreateInstance(nodeType)!;
            node.Create();
            PropertyInfo property = node.GetType().GetProperty(propertyName)!;
            var direct = (IPropertyEditor)Activator.CreateInstance(property.GetCustomAttribute<PropertyEditorTypeAttribute>()!.EditorType!)!;
            VerifySelection(direct, node, property, added, expectedTemplateActions: direct is PoiTemplatePropertiesEditor ? 2 : 1);

        }
        finally { templates.Remove(added); }
    });

    [Fact]
    public void CommonCameraPropertyRowEditsTheOrdinaryTemplate() => WpfTestHost.Invoke(() =>
    {
        using var resources = new EditorResources();
        var originalTemplates = TemplateCameraRunParam.Params;
        var template = new TemplateModel<CameraRunParam>("editor-test-camera", new CameraRunParam());
        TemplateCameraRunParam.Params = [template];
        try
        {
            var node = new CommCameraNode();
            node.Create();
            PropertyInfo property = typeof(CommCameraNode).GetProperty(nameof(CommCameraNode.CamTempName))!;
            Assert.Equal(typeof(CameraRunTemplatePropertiesEditor), property.GetCustomAttribute<PropertyEditorTypeAttribute>()!.EditorType);
            Assert.Null(NodeConfiguratorRegistry.GetConfigurator(typeof(CommCameraNode)));
            VerifySelection(new CameraRunTemplatePropertiesEditor(), node, property, template, expectedTemplateActions: 1);
        }
        finally { TemplateCameraRunParam.Params = originalTemplates; }
    });

    [Fact]
    public void DirectCalibrationEditorDisplaysAndCanClearUnavailableTemplateWithoutADevice() => WpfTestHost.Invoke(() =>
    {
        using var resources = new EditorResources();
        var node = new LVCameraNode { DeviceCode = string.Empty, CaliTempName = "unavailable-calibration" };
        DockPanel panel = new CalibrationTemplatePropertiesEditor().GenProperties(typeof(LVCameraNode).GetProperty(nameof(LVCameraNode.CaliTempName))!, node);
        try
        {
            var grid = Assert.IsType<Grid>(Assert.Single(panel.Children));
            var combo = Assert.Single(grid.Children.OfType<HandyControl.Controls.ComboBox>());
            var missing = Assert.IsType<TemplateSelectionDisplay.MissingTemplate>(combo.SelectedItem);
            Assert.Equal(EngineLocalization.Format($"找不到模板：{node.CaliTempName}"), combo.Text);
            Assert.Equal(missing.Key, combo.ToolTip);
            Assert.Equal("unavailable-calibration", node.CaliTempName);
            Assert.False(Assert.Single(grid.Children.OfType<Button>()).IsEnabled);
            combo.SelectedItem = null;
            Assert.Equal(string.Empty, node.CaliTempName);
        }
        finally { panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); }
    });

    [Fact]
    public void CalibrationManagerButtonOpensAtTheSelectedTemplate() => WpfTestHost.Invoke(() =>
    {
        using var resources = new EditorResources();
        var template = new CalibrationWithManagerEditor();
        template.TemplateParams.Add(new TemplateModel<CalibrationParam>("calibration0", new CalibrationParam()));
        var selectedTemplate = new TemplateModel<CalibrationParam>("calibration1", new CalibrationParam());
        template.TemplateParams.Add(selectedTemplate);
        var node = new LocalCameraNode { CalibTempName = selectedTemplate.Key };
        PropertyInfo property = typeof(LocalCameraNode).GetProperty(nameof(LocalCameraNode.CalibTempName))!;
        DockPanel panel = FlowNodePropertyEditorRegistration.CreateTemplateEditor(
            property, node, () => template, refreshPropertyName: null, hasDirectTemplateEditor: false);
        var grid = Assert.IsType<Grid>(Assert.Single(panel.Children));
        var combo = Assert.Single(grid.Children.OfType<HandyControl.Controls.ComboBox>());
        var manager = Assert.Single(grid.Children.OfType<Button>());

        Assert.Same(selectedTemplate, combo.SelectedItem);
        Assert.True(manager.IsEnabled);
        manager.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, template.OpenedIndex);
        Assert.Same(selectedTemplate, combo.SelectedItem);
        Assert.Equal(selectedTemplate.Key, node.CalibTempName);

        combo.SelectedItem = null;
        Assert.True(manager.IsEnabled);
    });

    [Theory]
    [InlineData("zh-CN", "电机位", "相对位移")]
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

    [Fact]
    public void SupplementalTemplatePanelDisplaysMissingReferenceAndTracksPropertyChanges() => WpfTestHost.Invoke(() =>
    {
        using var resources = new EditorResources();
        var node = new POINode();
        node.Create();
        node.TempName = "unavailable-template";
        var template = new TemplateModel<PoiParam>("available-template", new PoiParam());
        var templates = new System.Collections.ObjectModel.ObservableCollection<TemplateModel<PoiParam>> { template };
        var context = new NodeConfiguratorContext { Node = node, SignStackPanel = new StackPanel() };
        context.AddTemplateCollectionPanel(nameof(node.TempName), "POI", templates);
        var panel = Assert.IsType<DockPanel>(Assert.Single(context.SignStackPanel.Children));
        var combo = Assert.Single(panel.Children.OfType<HandyControl.Controls.ComboBox>());
        try
        {
            Assert.Equal("unavailable-template", node.TempName);
            Assert.Equal(EngineLocalization.Format($"找不到模板：{node.TempName}"), combo.Text);
            Assert.Single(templates);
            combo.SelectedItem = template;
            Assert.Equal("available-template", node.TempName);
            Assert.Null(combo.ToolTip);
            node.TempName = "another-missing-template";
            Assert.Equal(EngineLocalization.Format($"找不到模板：{node.TempName}"), combo.Text);
            combo.SelectedItem = null;
            Assert.Equal(string.Empty, node.TempName);
            Assert.Equal(string.Empty, combo.Text);
        }
        finally { combo.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); }
    });

    private static void VerifySelection(IPropertyEditor editor, STNode node, PropertyInfo property, TemplateBase template, int expectedTemplateActions)
    {
        property.SetValue(node, "unavailable-template");
        DockPanel panel = editor.GenProperties(property, node);
        try
        {
            Assert.Equal("unavailable-template", property.GetValue(node));
            var grid = Assert.IsType<Grid>(Assert.Single(panel.Children));
            Assert.Equal(expectedTemplateActions, grid.Children.OfType<Button>().Count());
            var combo = Assert.Single(grid.Children.OfType<HandyControl.Controls.ComboBox>());
            var missing = Assert.IsType<TemplateSelectionDisplay.MissingTemplate>(combo.SelectedItem);
            Assert.Equal(missing.Key, combo.Text);
            Assert.Contains(template, combo.Items.Cast<object>());
            combo.SelectedItem = template;
            Assert.Equal(template.Key, property.GetValue(node));
            Assert.Null(combo.ToolTip);
            combo.SelectedItem = missing;
            Assert.Equal("unavailable-template", property.GetValue(node));
            combo.SelectedItem = null;
            Assert.Equal(string.Empty, property.GetValue(node));
        }
        finally { panel.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent)); }
    }

    private static T GetSettingsControl<T>(StackPanel form, string propertyName) where T : UIElement
    {
        var row = form.Children.OfType<Border>().Select(b => b.Child).OfType<Grid>()
            .SelectMany(g => g.Children.OfType<DockPanel>())
            .Single(p => p.Tag is PropertyInfo property && property.Name == propertyName);
        return Assert.Single(row.Children.OfType<T>());
    }

    private sealed class PrimitiveSettings
    {
        [PropertyEditorType] public bool Enabled { get; set; }
        [PropertyEditorType] public DayOfWeek Day { get; set; }
        [PropertyEditorType] public int Attempts { get; set; } = 3;
    }

    private sealed class CalibrationWithManagerEditor : ITemplate<CalibrationParam>
    {
        public int? OpenedIndex { get; private set; }

        public override Window CreateManagerWindow(int selectedIndex = 0)
        {
            OpenedIndex = selectedIndex;
            var window = new Window { Width = 1, Height = 1, Opacity = 0, ShowInTaskbar = false };
            window.Loaded += (_, _) => window.Close();
            return window;
        }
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
