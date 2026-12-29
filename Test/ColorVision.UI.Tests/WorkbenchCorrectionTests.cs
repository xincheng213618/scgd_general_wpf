using ColorVision.Algorithms;
using ColorVision.Engine;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageRegistration;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.Themes;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class WorkbenchCorrectionTests
{
    [Fact]
    public Task MatrixAndReferencePresetsOnlyChangeTheirOwnDraft() => InEditor((view, host, file) =>
    {
        using var lens = Open("LensDistortionCorrection", view, host);
        Assert.True(lens.ReplacesImage);
        var center = lens.LogicalDescendants<ComboBox>().Single(box => box.SelectedValue is LensDistortionPrincipalPointMode);
        TextBox Coordinate(string name) => Assert.Single(lens.LogicalDescendants<TextBox>(),
            box => box.GetBindingExpression(TextBox.TextProperty)?.ParentBinding.Path.Path == name);
        Assert.False(Coordinate(nameof(LensDistortionCorrectionParameters.PrincipalPointX)).IsVisible);
        Assert.False(Coordinate(nameof(LensDistortionCorrectionParameters.PrincipalPointY)).IsVisible);
        center.SelectedValue = LensDistortionPrincipalPointMode.Explicit;
        Assert.True(Coordinate(nameof(LensDistortionCorrectionParameters.PrincipalPointX)).IsVisible);
        Assert.True(Coordinate(nameof(LensDistortionCorrectionParameters.PrincipalPointY)).IsVisible);
        lens.ValidateInput();

        using var transform = Open("GeometricTransform", view, host);
        Assert.True(transform.ReplacesImage);
        var matrix = transform.LogicalDescendants<TextBox>().Single(cell => AutomationProperties.GetName(cell) == "M31");
        matrix.Text = "2";
        matrix.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        Assert.Throws<InvalidDataException>(transform.ValidateInput);
        matrix.Text = "0";
        matrix.GetBindingExpression(TextBox.TextProperty)!.UpdateSource();
        transform.ValidateInput();

        using var correction = Open("ImagingCorrection", view, host);
        Assert.True(correction.ReplacesImage);
        var load = Assert.Single(correction.LogicalDescendants<Button>(), button => Equals(button.Content, DisplayText.Get("加载预设")));
        bool ShowsReference() => correction.LogicalDescendants<TextBlock>().Any(block => block.Text == "reference");
        string path = Path.ChangeExtension(file, ".json");
        try
        {
            File.WriteAllText(path, ImagingCorrectionPresetSerializer.Serialize("reference", new()
            {
                EnableDarkFrame = true, DarkFramePath = file, FlatFieldPath = file
            }));
            WorkbenchDrop.Raise(load, path);
            Assert.True(ShowsReference());
            var dark = Assert.Single(WorkbenchDrop.FileRow(correction, "暗场").LogicalDescendants<CheckBox>());
            var flatField = WorkbenchDrop.FileRow(correction, "平场");
            var flat = Assert.Single(flatField.LogicalDescendants<CheckBox>());
            Assert.True(dark.IsChecked);
            Assert.False(flat.IsChecked);
            Assert.Equal(file, flatField.FilePath);
            flat.IsChecked = true;
            Assert.False(ShowsReference());
            flat.IsChecked = false;
            Assert.True(ShowsReference());

            // Reject a valid preset from a different correction without losing the current reference set.
            File.WriteAllText(path, GeometricTransformPresetSerializer.Serialize("wrong", new()));
            WorkbenchDrop.Raise(load, path);
            Assert.True(ShowsReference());
            Assert.Equal(file, WorkbenchDrop.FileRow(correction, "暗场").FilePath);
        }
        finally { File.Delete(path); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task RegistrationHandsOffReadingsAndDefersDetailsWithoutReplacingSource() => InEditor(async (view, host, file) =>
    {
        using var editor = Open("ImageRegistration", view, host);
        Assert.False(editor.ReplacesImage);
        Assert.Throws<InvalidOperationException>(editor.ValidateInput);
        var moving = WorkbenchDrop.FileRow(editor, "待配准图像");
        WorkbenchDrop.Raise(moving, file);
        Assert.True(editor.TryResetParameters());
        Assert.Equal(file, moving.FilePath);
        editor.ValidateInput();
        var image = view.EditorContext.ProcessingContext;
        long revision = image.ImageRevision;
        AlgorithmResult? received = null;
        Func<AlgorithmResult, Window>? details = null;
        try
        {
            await editor.RunAsync(new WorkbenchRun(null, (_, _, _, _) => { }, (result, create) => (received, details) = (result, create)));
            Assert.NotNull(received);
            Assert.False(received.IsDisposed);
            Assert.NotNull(received.GetArtifact<AlgorithmMeasurementArtifact>("image-registration-summary"));
            Assert.NotNull(received.GetArtifact<AlgorithmImageArtifact>("registered-image"));
            Assert.Equal(revision, image.ImageRevision);
            Assert.Empty(Application.Current.Windows.OfType<ImageRegistrationResultWindow>());
            Assert.NotNull(details);
            var window = details(received);
            try { Assert.IsType<ImageRegistrationResultWindow>(window); }
            finally { window.Close(); }
        }
        finally { received?.Dispose(); }
    });

    private static WorkbenchCorrectionEditor Open(string id, ImageView view, Window host)
    {
        var context = view.EditorContext;
        var action = new ImageContextMenuComposer(context).GetAnalysisActions(WorkbenchMode.Processing).Single(item => item.Id == id);
        var editor = Assert.IsType<WorkbenchCorrectionEditor>(WorkbenchCorrectionEditor.Create(context, action));
        host.Content = editor;
        host.UpdateLayout();
        return editor;
    }

    private static Task InEditor(Func<ImageView, Window, string, Task> exercise) => WpfTestHost.Invoke<Task>(async () =>
    {
        var previous = ConfigService.Instance;
        var resources = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        var host = new Window { Width = 380, Height = 520, ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
        string file = Path.Combine(Path.GetTempPath(), $"moving-{Guid.NewGuid():N}.png");
        try
        {
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            foreach (var resource in resources) Application.Current.Resources.MergedDictionaries.Add(resource);
            using var view = CalibratedRawDisplayTests.CreateView();
            var image = new WriteableBitmap(128, 96, 96, 96, PixelFormats.Gray8, null);
            byte[] pixels = new byte[128 * 96];
            new Random(311).NextBytes(pixels);
            image.WritePixels(new Int32Rect(0, 0, 128, 96), pixels, 128, 0);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var stream = File.Create(file)) encoder.Save(stream);
            view.SetImageSource(image, false, false);
            view.IEditorToolFactory.IIEditorToolContextMenus = [new AlgorithmsContextMenu(view.EditorContext.ProcessingContext)];
            host.Show();
            await exercise(view, host, file);
        }
        finally
        {
            host.Close();
            File.Delete(file);
            foreach (var resource in resources) Application.Current.Resources.MergedDictionaries.Remove(resource);
            TestEnvironment.SetConfig(previous);
        }
    });
}
