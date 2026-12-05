using ColorVision.Engine.Services.PhyCameras;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Themes;
using cvColorVision;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class PhysicalCameraConfigEditorTests
{
    [Fact]
    public void CompactEditorKeepsRoiAlignedAndPreservesAnExistingLvToBvMode()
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

                var tabs = (ListBox)editor.FindName("ConfigTabs");
                tabs.SelectedItem = editor.FindName("MotorTab");
                editor.UpdateLayout();
                SavePreview(editor, "motor");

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

        Directory.CreateDirectory(directory);
        var bitmap = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, $"{name}.png"));
        encoder.Save(stream);
    }
}
