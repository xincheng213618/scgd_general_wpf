using ColorVision.Algorithms;
using ColorVision.Engine.Media;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using ColorVision.ImageEditor.Tif;
using Newtonsoft.Json.Linq;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class PointProfileReviewTests
{
    [Fact]
    public async Task VerticalLineReviewMarksFittedColumnsOnTheCalibratedYCurve()
    {
        await WpfTestHost.Invoke(async () =>
        {
            using var view = CalibratedRawDisplayTests.CreateView();
            view.RegisterImageContentProvider(new CalibratedImageContentProvider());
            const int width = 48, height = 36;
            var raw = new byte[width * height * 3];
            // Only R varies. Y = R / 4, while the displayed green channel is flat.
            for (int y = 8; y < 28; y++)
            for (int x = 0; x < width; x++)
            {
                int index = (y * width + x) * 3;
                int shift = (y - 8) / 4 - 2;
                raw[index] = (x - shift) switch { 18 or 19 => 180, 27 or 28 => 64, _ => 8 };
                raw[index + 1] = raw[index + 2] = 100;
            }
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgb24, null, raw, width * 3);
            bitmap.Freeze();
            var calibration = new ColorCalibrationSnapshot
            {
                Width = width, Height = height, RawBpp = 8, Channels = 3, TransformKind = 0,
                Coefficients = [0, 1, 0, .25, 0, 0, 0, 0, 1], Exposure = [1, 1, 1]
            };
            var metadata = new ColorVisionTiffParameters
            {
                Rows = height, Cols = width, Bpp = 8, PixelChannels = 3, PixelLayout = bitmap.Format.ToString(),
                PixelSha256 = ColorVisionPixelBinding.ComputeSha256(bitmap), PixelRole = "calibration-input",
                Calibration = JToken.FromObject(calibration)
            };
            const string path = "line-profile.png";
            view.Config.SetImageMetadata(ImageViewPropertyKeys.FilePath, path);
            await view.PublishDecodedImageContentAsync(new(bitmap, metadata, path), bitmap, default);
            var image = view.EditorContext.ProcessingContext;
            var review = new PointProfileReview(new(image, TransientRoiSelectionSession.CaptureSourceScope(image)!),
                null, AlgorithmImageFormat.Gray32Float, true);
            var point = new LineGhostPoint(3, 4, 3, 40, 30, 8, 20, 18.5, 27.5, .25, 5);
            var curve = await review.ReadLineAsync(point, true, default);

            Assert.Contains("X", curve.XLabel);
            Assert.Contains("Y", curve.YLabel);
            AssertMarkers(curve, (18.5, 45), (27.5, 16));
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HorizontalLineReviewUsesGreenRowsAndRejectsAReplacedImage(bool hasGhost)
    {
        await WpfTestHost.Invoke(async () =>
        {
            using var view = CalibratedRawDisplayTests.CreateView();
            const int width = 40, height = 48;
            var raw = new byte[width * height * 3];
            for (int y = 0; y < height; y++)
            for (int x = 10; x < 30; x++)
                raw[(y * width + x) * 3 + 1] = y switch { 26 => 204, 14 when hasGhost => 51, _ => 5 };
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, raw, width * 3);
            view.SetImageSource(bitmap, false, false);
            var image = view.EditorContext.ProcessingContext;
            var review = new PointProfileReview(new(image, TransientRoiSelectionSession.CaptureSourceScope(image)!),
                null, AlgorithmImageFormat.Bgr24, false);
            var point = new LineGhostPoint(2, 5, 4, 30, 40, 10, 20, 26, hasGhost ? 14 : 26, 0, hasGhost ? 5 : 0);
            var curve = await review.ReadLineAsync(point, false, default);

            Assert.Contains("Y", curve.XLabel);
            Assert.Contains("G", curve.YLabel);
            if (hasGhost) AssertMarkers(curve, (26, .8), (14, .2));
            else AssertMarkers(curve, (26, .8));

            view.SetImageSource(new WriteableBitmap(bitmap), false, false);
            await Assert.ThrowsAsync<InvalidOperationException>(() => review.ReadLineAsync(point, false, default));
        });
    }

    private static void AssertMarkers(MeasurementCurve curve, params (double Position, double Signal)[] expected)
    {
        var values = Assert.Single(curve.Lines).Values;
        Assert.Equal(expected.Length, curve.Guides.Length);
        Assert.NotNull(curve.Points);
        var marks = curve.Points.SelectMany(points => points.Positions).ToArray();
        Assert.Equal(expected.Length, marks.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            var (position, signal) = expected[i];
            var guide = Assert.Single(curve.Guides, g => g.Position == position);
            Assert.Contains(DisplayText.Get(i == 0 ? "主像" : "重影"), guide.Label);
            var mark = Assert.Single(marks, p => p.X == position);
            Assert.Equal(signal, mark.Y, 6);
            Assert.Equal(mark.Y, values[Array.IndexOf(curve.X, position)]);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void ProfileParametersIgnoreLegacyChannelAndExponentAndOmitBothFromEditorsAndJson(int channel)
    {
        var catalog = StandardAlgorithmCatalog.Create();
        string legacy = $$"""{"Channel":{{channel}},"DecodeExponent":2.2,"MinimumContrast":0.07}""";
        foreach (var id in new[] { DisplayMetrologyIds.LineGhost, DisplayMetrologyIds.TrailingWidth })
        {
            var descriptor = catalog.Descriptors.Single(item => item.Id == id);
            Assert.DoesNotContain(descriptor.ParameterSchema.Fields, field => field.Name is "Channel" or "DecodeExponent");
            var invocation = Assert.IsAssignableFrom<DisplayMetrologyParameters>(
                JsonSerializer.Deserialize(legacy, descriptor.ParameterType, AlgorithmJson.Options));
            var preferences = Assert.IsAssignableFrom<DisplayMetrologyParameters>(
                Newtonsoft.Json.JsonConvert.DeserializeObject(legacy, descriptor.ParameterType));
            foreach (var parameters in new[] { invocation, preferences })
            {
                Assert.Equal(1, parameters.Channel);
                Assert.Equal(1d, parameters.DecodeExponent);
            }
            var saved = AlgorithmJson.ToElement(invocation);
            Assert.Equal(.07, saved.GetProperty("minimumContrast").GetDouble());
            Assert.DoesNotContain(saved.EnumerateObject(), p => p.Name is "channel" or "decodeExponent");
            var settings = JObject.FromObject(preferences);
            Assert.Equal(.07, settings.Value<double>("MinimumContrast"));
            Assert.DoesNotContain(settings.Properties(), p => p.Name is "Channel" or "DecodeExponent");
        }
    }
}
