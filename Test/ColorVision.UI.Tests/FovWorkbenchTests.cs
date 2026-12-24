using ColorVision.Core;
using ColorVision.Engine.Templates.Jsons.FOV2;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using ColorVision.ImageEditor.Tif;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class FovWorkbenchTests
{
    [Fact]
    public Task RectangleLimitsTheFovSearchButIsNotStoredWithTheCameraOptions() =>
        WithView(async (view, config) =>
        {
            var editor = new CMFovV2(view.EditorContext).CreateWorkbenchEditor("FOV2.Local")!;
            var draft = Assert.IsType<FovImageViewOptions>(editor.Parameters);
            draft.MeasurementMode = FovMeasurementMode.CurvedBoundary;
            draft.FovDist = 8150;
            Assert.NotNull(editor.RunWithRectangleAsync);
            bool? warning = null;
            void Report(string text, bool failed, Action? details, IReadOnlyList<AnalysisWorkbenchMetric>? metrics) => warning = failed;

            await editor.RunWithRectangleAsync(default, Report);
            Assert.True(warning);
            Assert.Equal(9410, config.GetRequiredService<FovImageViewOptions>().FovDist);

            warning = null;
            // This region contains only dark pixels. Passing the whole frame would locate the circle.
            await editor.RunWithRectangleAsync(new RoiRect(0, 0, 60, 60), Report);
            Assert.True(warning);
            Assert.Equal(8150, Reload(config).GetRequiredService<FovImageViewOptions>().FovDist);
            await RunSuccessfully(editor);
        });

    [Fact]
    public Task CameraDraftSavesOnlyOnRunAndRestoresGlobalWithoutChangingOtherCameras() =>
        WithView(async (view, config) =>
        {
            var global = config.GetRequiredService<FovImageViewOptions>();
            global.MeasurementMode = FovMeasurementMode.CurvedBoundary;
            var overrides = config.GetRequiredService<FovImageViewCameraOptions>().Overrides;
            overrides["camera:B"] = new FovImageViewOptions { FovDist = 7200 };
            SetCamera(view, "A");
            var provider = new CMFovV2(view.EditorContext);
            Assert.Null(provider.CreateWorkbenchEditor("other"));
            var editor = Assert.IsType<AnalysisWorkbenchEditor>(provider.CreateWorkbenchEditor("FOV2.Local"));
            Assert.Contains("Camera (A)", editor.Scope, StringComparison.Ordinal);
            var draft = Assert.IsType<FovImageViewOptions>(editor.Parameters);
            Assert.Equal(global.FovDist, draft.FovDist);
            draft.FovDist = 6000;
            Assert.Equal(9410, global.FovDist);
            Assert.False(overrides.ContainsKey("camera:A"));

            await RunSuccessfully(editor);
            Assert.True(editor.IsCurrent());
            var saved = ReadOverrides(config);
            Assert.Equal(6000, saved["camera:A"].FovDist);
            Assert.Equal(7200, saved["camera:B"].FovDist);
            Assert.Single(view.EditorContext.DrawCanvas.Visuals.OfType<DVPolygon>(),
                p => Equals(p.BaseAttribute.Tag, AlgorithmResultOverlay.FovTag));
            Assert.NotNull(editor.RestoreGlobal);
            editor.RestoreGlobal();
            Assert.Equal(global.FovDist, draft.FovDist);
            Assert.Equal(6000, ReadOverrides(config)["camera:A"].FovDist);
            await RunSuccessfully(editor);
            var restored = ReadOverrides(config);
            Assert.False(restored.ContainsKey("camera:A"));
            Assert.Equal(7200, restored["camera:B"].FovDist);
        });

    [Fact]
    public Task GlobalDraftValidatesBeforeSavingAndRejectsStaleConfiguration() =>
        WithView(async (view, config) =>
        {
            var global = config.GetRequiredService<FovImageViewOptions>();
            var provider = new CMFovV2(view.EditorContext);
            var editor = provider.CreateWorkbenchEditor("FOV2.Local")!;
            Assert.Null(editor.RestoreGlobal);
            var draft = Assert.IsType<FovImageViewOptions>(editor.Parameters);
            draft.CameraDegrees = 180;
            await ExpectFailure(editor);
            Assert.Equal(74.2, global.CameraDegrees);
            draft.CameraDegrees = 63;
            draft.MeasurementMode = FovMeasurementMode.CurvedBoundary;
            await RunSuccessfully(editor);
            Assert.True(editor.IsCurrent());
            Assert.Equal(63, global.CameraDegrees);
            Assert.Equal(63, Reload(config).GetRequiredService<FovImageViewOptions>().CameraDegrees);
            global.CameraDegrees = 70;
            Assert.False(editor.IsCurrent());
            await ExpectFailure(editor);
            Assert.Equal(70, global.CameraDegrees);
        });

    [Fact]
    public Task ChangingCameraOrLosingImageRejectsDraftBeforeSaving() =>
        WithView(async (view, config) =>
        {
            SetCamera(view, "A");
            var provider = new CMFovV2(view.EditorContext);
            var editor = provider.CreateWorkbenchEditor("FOV2.Local")!;
            ((FovImageViewOptions)editor.Parameters).FovDist = 8000;
            SetCamera(view, "B");
            Assert.False(editor.IsCurrent());
            await ExpectFailure(editor);
            Assert.Empty(config.GetRequiredService<FovImageViewCameraOptions>().Overrides);
            view.Clear();
            var empty = provider.CreateWorkbenchEditor("FOV2.Local")!;
            ((FovImageViewOptions)empty.Parameters).FovDist = 9000;
            await ExpectFailure(empty);
            Assert.Equal(9410, config.GetRequiredService<FovImageViewOptions>().FovDist);
        });

    private static async Task RunSuccessfully(AnalysisWorkbenchEditor editor)
    {
        string? result = null;
        Assert.NotNull(editor.RunWithMetricsAsync);
        await editor.RunWithMetricsAsync((text, error, details, metrics) =>
        {
            Assert.False(error, text);
            Assert.Null(details);
            Assert.NotNull(metrics);
            Assert.Equal(new[] { "HorizontalFieldOfViewAngle", "VerticalFieldOfViewAngle", "DiagonalFieldOfViewAngle",
                "H_Fov", "V_FOV", "LB-RT", "LT-RB" }, metrics.Select(m => m.Name));
            Assert.All(metrics, m => Assert.Equal("°", m.Unit));
            Assert.Equal((metrics[5].Value + metrics[6].Value) / 2, metrics[2].Value);
            result = text;
        });
        Assert.Contains("HorizontalFieldOfViewAngle", result, StringComparison.Ordinal);
        Assert.Contains("CurvedBoundary", result, StringComparison.Ordinal);
    }

    private static async Task ExpectFailure(AnalysisWorkbenchEditor editor)
    {
        bool failed = false;
        await editor.RunAsync((text, error, _) => failed = error && !string.IsNullOrWhiteSpace(text));
        Assert.True(failed);
    }

    private static Dictionary<string, FovImageViewOptions> ReadOverrides(ConfigHandler config) =>
        Reload(config).GetRequiredService<FovImageViewCameraOptions>().Overrides;

    private static ConfigHandler Reload(ConfigHandler config)
    {
        var reloaded = new ConfigHandler { IsAutoSave = false, ConfigFilePath = config.ConfigFilePath };
        reloaded.LoadConfigs();
        return reloaded;
    }

    private static void SetCamera(ImageView view, string id) => view.SetImageParameterRecord(new ColorVisionTiffParameters
    {
        Acquisition = new ImageAcquisitionRecord { Camera = new ImageCameraInformation { CameraId = id, DeviceName = "Camera", DeviceCode = "logical" } }
    });

    private static Task WithView(Func<ImageView, ConfigHandler, Task> test) => WpfTestHost.Invoke<Task>(async () =>
    {
        var previous = ConfigService.Instance;
        var config = new ConfigHandler { IsAutoSave = false };
        TestEnvironment.SetConfig(config);
        try
        {
            using var view = CalibratedRawDisplayTests.CreateView();
            const int width = 300, height = 260;
            byte[] pixels = new byte[width * height];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    if ((x - 150) * (x - 150) + (y - 130) * (y - 130) <= 80 * 80) pixels[y * width + x] = 230;
            WriteableBitmap image = new(width, height, 96, 96, PixelFormats.Gray8, null);
            image.WritePixels(new Int32Rect(0, 0, width, height), pixels, width, 0);
            view.SetImageSource(image, enableEditorImageServices: false, configureDefaultLayerController: false);
            await test(view, config);
        }
        finally
        {
            TestEnvironment.SetConfig(previous);
            File.Delete(config.ConfigFilePath);
        }
    });
}
