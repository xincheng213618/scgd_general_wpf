using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Themes;
using cvColorVision;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class PhysicalCameraConfigEditorTests
{
    [Fact]
    public void EditingMotorSettingsWithLegacyZeroExposureDoesNotInterruptSave() => WpfTestHost.Invoke(() =>
    {
        var dictionaries = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        var resources = Application.Current.Resources.MergedDictionaries;
        foreach (var dictionary in dictionaries) resources.Add(dictionary);
        try { VerifyLegacyExposureSave(); }
        finally { foreach (var dictionary in dictionaries) resources.Remove(dictionary); }
    });

    private static void VerifyLegacyExposureSave()
    {
        var saved = JObject.Parse("""
            { "CameraParameterLimit": { "ExpMin": 0, "ExpDefalut": 10, "ExpMax": 60000, "GainMin": 0, "GainDefault": 1, "GainMax": 100 } }
            """).ToObject<ConfigPhyCamera>()!;
        var draft = saved.Clone();
        var editor = new PhyCameraConfigEditor();
        editor.Initialize(draft);
        Assert.Equal(1f, draft.CameraParameterLimit.ExpMin);
        Assert.Equal(0f, saved.CameraParameterLimit.ExpMin);
        editor.SelectMotorSettings();
        draft.MotorConfig.MinPosition = -10;
        Assert.True(editor.TryValidateCameraParameters(out string message), message);
        Assert.Empty(message);
        Assert.Same(editor.FindName("MotorTab"), ((ListBox)editor.FindName("ConfigTabs")).SelectedItem);

        editor.SelectCameraParameters();
        var panel = (StackPanel)editor.FindName("CameraParameterLimitPanel");
        var input = Assert.Single(Descendants<TextBox>(panel), box =>
            box.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path.Path == "Exposure.Minimum");
        input.SetCurrentValue(TextBox.TextProperty, "0");
        input.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        Assert.Equal(0f, draft.CameraParameterLimit.ExpMin);
        Assert.True(editor.TryValidateCameraParameters(out message), message);
        draft.CopyTo(saved);
        Assert.Equal(1f, saved.CameraParameterLimit.ExpMin);
        Assert.Equal(10f, saved.CameraParameterLimit.ExpDefalut);
        Assert.Equal(60000f, saved.CameraParameterLimit.ExpMax);
        Assert.Equal(-10, saved.MotorConfig.MinPosition);
    }

    [Fact]
    public void CompactEditorKeepsCameraAndMotorFieldsAlignedWhenVisibilityChanges()
    {
        WpfTestHost.Invoke(() =>
        {
            var dictionaries = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
                .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
            var appDictionaries = Application.Current.Resources.MergedDictionaries;
            foreach (var dictionary in dictionaries) appDictionaries.Add(dictionary);
            try
            {
                var editor = new PhyCameraConfigEditor();
                editor.SetResourceReference(Control.BackgroundProperty, "GlobalBackground");
                var config = new ConfigPhyCamera { CameraModel = CameraModel.HK_USB };
                config.CameraCfg.TempCtlChecked = true;
                config.CameraCfg.OpticalCenterCoordinates = (4784.07, 3165.46);
                editor.Initialize(config);
                editor.Measure(new Size(636, 370));
                editor.Arrange(new Rect(0, 0, 636, 370));
                editor.UpdateLayout();

                var mode = (ComboBox)editor.FindName("ComboxCameraMode");
                Assert.DoesNotContain(mode.Items.Cast<KeyValuePair<CameraMode, string>>(), item => item.Key == CameraMode.LVTOBV_MODE);

                var parameters = (StackPanel)editor.FindName("CameraCfgPanel");
                var limits = (StackPanel)editor.FindName("CameraParameterLimitPanel");
                Assert.Same(parameters.Parent, limits.Parent);
                var rows = Descendants<DockPanel>(parameters).Where(row => row.Tag is PropertyInfo).ToArray();
                Assert.DoesNotContain(rows, row => ((PropertyInfo)row.Tag).Name is
                    nameof(PhyCameraCfg.Ob) or nameof(PhyCameraCfg.ObR) or nameof(PhyCameraCfg.ObT) or nameof(PhyCameraCfg.ObB));
                var roi = Assert.Single(rows, row => ((PropertyInfo)row.Tag).Name == nameof(PhyCameraCfg.ROI));
                var fields = Descendants<TextBox>(roi).ToArray();
                Assert.Equal(4, fields.Length);
                double buttonCenter = VerticalCenter(Assert.Single(Descendants<Button>(roi)), roi);
                Assert.All(fields, field => Assert.InRange(Math.Abs(VerticalCenter(field, roi) - buttonCenter), 0, 1));
                Assert.All(fields, field => Assert.True(field.ActualWidth > 0));
                SavePreview(editor, "camera");
                VerifyTemperatureFields(editor, config, rows);

                var tabs = (ListBox)editor.FindName("ConfigTabs");
                tabs.SelectedItem = editor.FindName("MotorTab");
                editor.UpdateLayout();
                SavePreview(editor, "motor");
                VerifyMotorLayout(editor, config);

                var legacy = new ConfigPhyCamera { CameraMode = CameraMode.LVTOBV_MODE };
                var legacyEditor = new PhyCameraConfigEditor();
                legacyEditor.Initialize(legacy);
                var legacyMode = (ComboBox)legacyEditor.FindName("ComboxCameraMode");
                Assert.Contains(legacyMode.Items.Cast<KeyValuePair<CameraMode, string>>(), item => item.Key == CameraMode.LVTOBV_MODE);
                Assert.Equal(CameraMode.LVTOBV_MODE, legacyMode.SelectedValue);
                Assert.Equal(CameraMode.LVTOBV_MODE, legacy.CameraMode);
            }
            finally
            {
                foreach (var dictionary in dictionaries) appDictionaries.Remove(dictionary);
            }
        });
    }

    [Fact]
    public void TemperatureVisibilityFollowsTheModelWhenReplacingOrCopyingCameraSettings()
    {
        var config = new ConfigPhyCamera
        {
            CameraModel = CameraModel.HK_CARD,
            CameraCfg = new PhyCameraCfg { TempCtlChecked = true, TargetTemp = 8.5f, TempSpanTime = 42 }
        };
        var session = PropertyEditSession.Create(config, PropertyEditorEditMode.Transactional);
        var draft = Assert.IsType<ConfigPhyCamera>(session.EditableObject);
        Assert.False(draft.CameraCfg.ShowTemperatureControl);
        Assert.False(draft.CameraCfg.ShowTemperatureSettings);
        draft.CameraModel = CameraModel.QHY_USB;
        Assert.True(draft.CameraCfg.ShowTemperatureSettings);
        draft.CameraModel = CameraModel.HK_FG_CARD;
        session.Commit();

        Assert.False(config.CameraCfg.ShowTemperatureControl);
        var saved = JObject.FromObject(config.CameraCfg);
        Assert.Null(saved[nameof(PhyCameraCfg.ShowTemperatureControl)]);
        Assert.Null(saved[nameof(PhyCameraCfg.ShowTemperatureSettings)]);
        Assert.True(saved.Value<bool>("tempCtlChecked"));
        Assert.Equal(8.5f, saved.Value<float>("targetTemp"));
        Assert.Equal(42, saved.Value<int>("TempSpanTime"));
    }

    private static void VerifyTemperatureFields(PhyCameraConfigEditor editor, ConfigPhyCamera config, DockPanel[] rows)
    {
        var model = (ComboBox)editor.FindName("ComboxCameraModel");
        DockPanel Row(string name) => Assert.Single(rows, row => ((PropertyInfo)row.Tag).Name == name);
        var toggle = Row(nameof(PhyCameraCfg.TempCtlChecked));
        var target = Row(nameof(PhyCameraCfg.TargetTemp));
        var interval = Row(nameof(PhyCameraCfg.TempSpanTime));
        foreach (var choice in Enum.GetValues<CameraModel>().Where(choice => choice != CameraModel.QHY_USB))
        {
            model.SelectedValue = choice;
            Assert.Equal(choice, config.CameraModel);
            Assert.Equal(Visibility.Collapsed, toggle.Visibility);
            Assert.Equal(Visibility.Collapsed, target.Visibility);
            Assert.Equal(Visibility.Collapsed, interval.Visibility);
            Assert.Equal(Visibility.Visible, Row(nameof(PhyCameraCfg.ROI)).Visibility);
        }

        model.SelectedValue = CameraModel.QHY_USB;
        Assert.True(config.CameraCfg.TempCtlChecked);
        Assert.Equal(Visibility.Visible, toggle.Visibility);
        Assert.Equal(Visibility.Visible, target.Visibility);
        Assert.Equal(Visibility.Visible, interval.Visibility);
        editor.UpdateLayout();
        SavePreview(editor, "qhy-on");

        config.CameraCfg.TempCtlChecked = false;
        Assert.Equal(Visibility.Visible, toggle.Visibility);
        Assert.Equal(Visibility.Collapsed, target.Visibility);
        Assert.Equal(Visibility.Collapsed, interval.Visibility);
        editor.UpdateLayout();
        SavePreview(editor, "qhy-off");
        model.SelectedValue = CameraModel.HK_USB;
        Assert.Equal(Visibility.Collapsed, toggle.Visibility);
    }

    private static void VerifyMotorLayout(PhyCameraConfigEditor editor, ConfigPhyCamera config)
    {
        var panel = (StackPanel)editor.FindName("MotorConfigPanel");
        var rows = Descendants<DockPanel>(panel).Where(row => row.Tag is PropertyInfo)
            .ToDictionary(row => ((PropertyInfo)row.Tag).Name);
        var toggle = rows[nameof(MotorConfig.IsUseMotor)];
        var card = (Border)((StackPanel)toggle.Parent).Parent;
        void AssertCentered()
        {
            Assert.True(toggle.ActualHeight > 0);
            Assert.InRange(Math.Abs(VerticalCenter(toggle, card) - card.ActualHeight / 2), 0, 0.5);
        }

        AssertCentered();
        config.MotorConfig.IsUseMotor = true;
        editor.UpdateLayout();
        SavePreview(editor, "motor-on");
        double FieldLeft(string name) => Assert.Single(Descendants<TextBox>(rows[name])).TranslatePoint(new Point(), panel).X;
        Assert.Equal(FieldLeft(nameof(MotorConfig.FocusEarlyStopRatio)), FieldLeft(nameof(MotorConfig.FocusEarlyStopCount)));
        config.MotorConfig.IsUseMotor = false;
        editor.UpdateLayout();
        AssertCentered();
    }

    [Fact]
    public void PhysicalCameraModelChoicesFollowTheEstablishedBackendAndRejectOtherFamilies()
    {
        WpfTestHost.Invoke(() =>
        {
            var dictionaries = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
                .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
            var appDictionaries = Application.Current.Resources.MergedDictionaries;
            foreach (var dictionary in dictionaries) appDictionaries.Add(dictionary);
            try
            {
                var editor = new PhyCameraConfigEditor();
                var saved = new ConfigPhyCamera { CameraMode = CameraMode.CV_MODE };
                Assert.Equal(CameraModel.QHY_USB, saved.CameraModel);
                var draft = saved.Clone();
                editor.Initialize(draft);
                var model = (ComboBox)editor.FindName("ComboxCameraModel");
                CameraModel[] Models() => model.Items.Cast<KeyValuePair<CameraModel, string>>().Select(option => option.Key).ToArray();
                Assert.Equal(Enum.GetValues<CameraModel>(), Models());

                editor.Initialize(draft, CameraModel.HK_USB);
                Assert.Equal(new[] { CameraModel.HK_USB, CameraModel.HK_CARD, CameraModel.HK_FG_CARD }, Models());
                Assert.Equal(CameraModel.HK_USB, model.SelectedValue);
                Assert.Equal(CameraModel.QHY_USB, saved.CameraModel);

                draft.CameraModel = CameraModel.HK_CARD;
                editor.SetCameraModelConstraint(CameraModel.HK_USB);
                Assert.Equal(CameraModel.HK_CARD, model.SelectedValue);
                model.SelectedIndex = 2;
                Assert.Equal(CameraModel.HK_FG_CARD, draft.CameraModel);
                Assert.Equal(CameraMode.CV_MODE, draft.CameraMode);

                draft.CameraModel = CameraModel.QHY_USB;
                Assert.False(editor.TryValidateCameraParameters(out string error));
                Assert.NotEmpty(error);

                editor.SetCameraModelConstraint(CameraModel.QHY_USB);
                Assert.Equal(new[] { CameraModel.QHY_USB }, Models());
                Assert.Equal(CameraModel.QHY_USB, model.SelectedValue);
                Assert.True(editor.TryValidateCameraParameters(out _));

                editor.SetCameraModelConstraint(CameraModel.MIL_CXP_CARD);
                Assert.Equal(new[] { CameraModel.MIL_CL_CARD, CameraModel.MIL_CXP_CARD }, Models());
                Assert.Equal(CameraModel.MIL_CXP_CARD, draft.CameraModel);
                editor.SetCameraModelConstraint(null);
                Assert.Equal(Enum.GetValues<CameraModel>(), Models());
            }
            finally
            {
                foreach (var dictionary in dictionaries) appDictionaries.Remove(dictionary);
            }
        });
    }

    [Fact]
    public void CachedModelsRequireAnUnambiguousBackendFamily()
    {
        Assert.Null(PhysicalCameraModelSelection.SingleFamilyModel([]));
        Assert.Equal(CameraModel.HK_CARD, PhysicalCameraModelSelection.SingleFamilyModel([CameraModel.HK_CARD, CameraModel.HK_FG_CARD]));
        Assert.Null(PhysicalCameraModelSelection.SingleFamilyModel([CameraModel.QHY_USB, CameraModel.HK_USB]));
    }

    private static double VerticalCenter(FrameworkElement element, UIElement row) =>
        element.TranslatePoint(new Point(0, element.ActualHeight / 2), row).Y;

    private static IEnumerable<T> Descendants<T>(DependencyObject element) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>())
        {
            if (child is T result) yield return result;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void SavePreview(FrameworkElement content, string name)
    {
        if (Environment.GetEnvironmentVariable("CV_PHY_CAMERA_PREVIEW_DIR") is not { Length: > 0 } directory)
            return;

        // Let the toggle animation finish before capturing an optional preview.
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.ApplicationIdle,
            (_, _) => frame.Continue = false, content.Dispatcher);
        Dispatcher.PushFrame(frame);
        timer.Stop();
        Directory.CreateDirectory(directory);
        var bitmap = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, $"{name}.png"));
        encoder.Save(stream);
    }
}
