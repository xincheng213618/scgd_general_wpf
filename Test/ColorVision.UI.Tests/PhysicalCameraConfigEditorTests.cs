using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Themes;
using cvColorVision;
using Newtonsoft.Json.Linq;
using System.Windows;
using System.Windows.Controls;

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

    private static IEnumerable<T> Descendants<T>(DependencyObject element) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(element).OfType<DependencyObject>())
        {
            if (child is T result) yield return result;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
}
