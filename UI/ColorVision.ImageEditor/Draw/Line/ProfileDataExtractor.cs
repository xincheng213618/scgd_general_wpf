using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.Draw.Line
{
    /// <summary>Compatibility façade over the catalog-backed image-profile algorithm.</summary>
    public static class ProfileDataExtractor
    {
        public static bool IsMultiChannelFormat(PixelFormat format)
            => format == PixelFormats.Indexed8
                || format == PixelFormats.Bgr24
                || format == PixelFormats.Rgb24
                || format == PixelFormats.Bgr32
                || format == PixelFormats.Bgra32
                || format == PixelFormats.Pbgra32
                || format == PixelFormats.Rgb48
                || format == PixelFormats.Rgba64;

        public static ProfileData ExtractAlongPath(IList<Point> points, WriteableBitmap bitmap, int totalSteps = 500, bool closePath = false)
            => ExtractAlongPath(points, bitmap, ImageAlgorithmPlatform.Runtime, totalSteps, closePath);

        public static ProfileData ExtractAlongPath(
            IList<Point> points,
            WriteableBitmap bitmap,
            AlgorithmRuntime runtime,
            int totalSteps = 500,
            bool closePath = false)
        {
            ArgumentNullException.ThrowIfNull(points);
            ArgumentNullException.ThrowIfNull(bitmap);
            ArgumentNullException.ThrowIfNull(runtime);
            if (points.Count < 2 || totalSteps < 2) return ProfileData.CreateSingleChannel([]);

            double scaleX = SafeDpi(bitmap.DpiX) / 96;
            double scaleY = SafeDpi(bitmap.DpiY) / 96;
            AlgorithmPoint[] pixelPoints = points.Select(point => new AlgorithmPoint(point.X * scaleX, point.Y * scaleY)).ToArray();
            double totalLength = Length(pixelPoints, closePath);
            if (totalLength <= 0) return ProfileData.CreateSingleChannel([]);

            ImageProfileParameters parameters = new()
            {
                SampleSpacingPixels = totalLength / (totalSteps - 1),
                Interpolation = ImageProfileInterpolation.Nearest,
                BoundaryMode = ImageProfileBoundaryMode.Skip,
                ClosePath = closePath,
                IncludeLuminance = true,
                IncludeAlpha = false,
                MaximumSamples = Math.Max(totalSteps + 1, 2),
            };
            PolylineAlgorithmRoi path = new(pixelPoints);
            AlgorithmInvocation invocation = AlgorithmInvocation.Create(StandardAlgorithmIds.ImageProfile, parameters, path);
            ImageSelectionScope scope = new(Guid.Empty, 0, bitmap.PixelWidth, bitmap.PixelHeight, bitmap.DpiX, bitmap.DpiY);
            bool useStandardProvider = ReferenceEquals(runtime, ImageAlgorithmPlatform.Runtime);
            Int32Rect? slice = useStandardProvider ? ImageProfileAlgorithmProvider.GetDisplaySlice(path, parameters, scope) : null;

            ImageProfileAlgorithmProvider.DisplaySampleSnapshot? samples;
            AlgorithmImageBuffer? input;
            try
            {
                samples = useStandardProvider ? ImageProfileAlgorithmProvider.TryCaptureDisplaySamples(bitmap, path, parameters, scope, slice) : null;
                input = samples == null ? ImageAlgorithmInputFactory.Copy(bitmap, slice) : null;
            }
            catch (NotSupportedException) { return ProfileData.CreateSingleChannel([]); }
            using AlgorithmImageBuffer? inputLease = input;
            using AlgorithmResult result = RunProfile(runtime, invocation, parameters, input, scope, slice, samples).AsTask().GetAwaiter().GetResult();
            if (result.Status != AlgorithmResultStatus.Succeeded) return ProfileData.CreateSingleChannel([]);

            AlgorithmTableArtifact table = result.GetArtifact<AlgorithmTableArtifact>("image-profile-samples")!;
            if (!IsMultiChannelFormat(bitmap.Format))
                return ProfileData.CreateSingleChannel(table.Rows.Select(row => Read(row, "Gray")).ToList());
            return ProfileData.CreateMultiChannel(
                table.Rows.Select(row => Read(row, "R")).ToList(),
                table.Rows.Select(row => Read(row, "G")).ToList(),
                table.Rows.Select(row => Read(row, "B")).ToList(),
                table.Rows.Select(row => Read(row, "Luminance")).ToList());
        }

        private static ValueTask<AlgorithmResult> RunProfile(AlgorithmRuntime runtime, AlgorithmInvocation invocation,
            ImageProfileParameters parameters, AlgorithmImageBuffer? input, ImageSelectionScope scope, Int32Rect? slice,
            ImageProfileAlgorithmProvider.DisplaySampleSnapshot? samples)
        {
            if (samples != null)
            {
                ImageProfileAlgorithmProvider provider = new();
                return runtime.Scheduler.ScheduleAsync(provider.Metadata, token =>
                    ValueTask.FromResult(provider.ExecuteDisplaySamples(invocation, parameters, samples, scope, token)), default);
            }
            if (slice is { } bounds)
            {
                ImageProfileAlgorithmProvider provider = new();
                return runtime.Scheduler.ScheduleAsync(provider.Metadata, token =>
                    ValueTask.FromResult(provider.ExecuteDisplaySlice(invocation, parameters, input!, bounds, scope, token)), default);
            }
            return runtime.Runner.RunAsync(new AlgorithmRunRequest
            {
                Invocation = invocation,
                Inputs = [new AlgorithmInput { Name = "source", Image = input! }],
                RequiredCapabilities = AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.Roi,
            });
        }

        private static double Read(IReadOnlyDictionary<string, JsonElement> row, string name)
        {
            JsonElement value = row[name];
            if (value.ValueKind == JsonValueKind.Number) return value.GetDouble();
            string? status = row[name + "Status"].GetString();
            return status switch
            {
                "NaN" => double.NaN,
                "+Infinity" => double.PositiveInfinity,
                "-Infinity" => double.NegativeInfinity,
                _ => double.NaN,
            };
        }

        private static double Length(IReadOnlyList<AlgorithmPoint> points, bool closed)
        {
            double length = 0;
            int count = closed ? points.Count : points.Count - 1;
            for (int index = 0; index < count; index++)
            {
                AlgorithmPoint start = points[index];
                AlgorithmPoint end = points[(index + 1) % points.Count];
                double x = end.X - start.X;
                double y = end.Y - start.Y;
                length += Math.Sqrt(x * x + y * y);
            }
            return length;
        }

        private static double SafeDpi(double dpi) => double.IsFinite(dpi) && dpi > 0 ? dpi : 96;
    }
}
