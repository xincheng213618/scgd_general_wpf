using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Diagnostics;
using System.Windows;

namespace Conoscope.Core
{
    public readonly record struct ConoscopeXyzValue(double X, double Y, double Z);

    public sealed class ConoscopeCrossSectionExportOptions
    {
        public double StepDegrees { get; init; } = ConoscopeExportService.MinimumStepDegrees;
        public bool IncludeMetadata { get; init; } = true;
        public int DecimalPlaces { get; init; } = 4;
    }

    public readonly record struct ConoscopeExportProgress(long CompletedSamples, long TotalSamples);

    public sealed class ConoscopeExportContext
    {
        public CancellationToken CancellationToken { get; init; }
        public IProgress<ConoscopeExportProgress>? Progress { get; init; }

        internal ConoscopeExportContext ForExecution(CancellationToken token, IProgress<ConoscopeExportProgress> progress) => new()
        {
            ModelName = ModelName, ImageWidth = ImageWidth, ImageHeight = ImageHeight, Center = Center,
            MaxAngle = MaxAngle, PixelsPerDegree = PixelsPerDegree, ReadXyz = ReadXyz,
            Channels = Channels, ReadX = ReadX, ReadY = ReadY, ReadZ = ReadZ,
            ReadColorDifference = ReadColorDifference, ReadContrast = ReadContrast, CancellationToken = token, Progress = progress
        };

        public required string ModelName { get; init; }
        public required int ImageWidth { get; init; }
        public required int ImageHeight { get; init; }
        public required Point Center { get; init; }
        public required double MaxAngle { get; init; }
        public required double PixelsPerDegree { get; init; }
        public required Func<int, int, ConoscopeXyzValue> ReadXyz { get; init; }
        internal ConoscopeChannels Channels { get; init; }
        internal Func<int, int, double>? ReadX { get; init; }
        internal Func<int, int, double>? ReadY { get; init; }
        internal Func<int, int, double>? ReadZ { get; init; }
        public Func<int, int, double>? ReadColorDifference { get; init; }
        public Func<int, int, double>? ReadContrast { get; init; }
    }

    public static class ConoscopeExportService
    {
        public const double MinimumStepDegrees = 0.1;

        public static void ExportAngleModeToCsv(string filePath, ExportChannel channel, ConoscopeExportContext context, int decimalPlaces = 4)
        {
            double[] columns = MatrixAxis(0, 180, 1, true);
            double[] positions = MatrixAxis(-context.MaxAngle, context.MaxAngle, 1);
            WriteMatrix(filePath, "Azimuth Export Data (Phi \\ Theta Format)", channel, context,
                "# Phi (Column): Diameter line direction (0°-179°, 180 columns)",
                "# Theta (Row): Sample point position along the full diameter (-MaxAngle to MaxAngle)",
                "Phi \\ Theta",
                columns, positions, false, "F0",
                decimalPlaces);
        }

        public static void ExportCircleModeToCsv(string filePath, ExportChannel channel, ConoscopeExportContext context, int decimalPlaces = 4)
        {
            double[] columns = MatrixAxis(0, context.MaxAngle, 1);
            double[] positions = MatrixAxis(0, 360, 1);
            WriteMatrix(filePath, "Polar Angle Export Data (Phi \\ Theta Format)", channel, context,
                FormattableString.Invariant($"# Polar Angle Count: {columns.Length} (including 0-degree center point)\n# Phi (Column): Radius angle (viewing angle, 0-{context.MaxAngle}°)"),
                "# Theta (Row): Circumferential angle (0-360°)",
                "Phi \\ Theta",
                columns, positions, true, "F0",
                decimalPlaces);
        }

        public static void ExportAzimuthWithStep(string filePath, ExportChannel channel, ConoscopeExportContext context, double azimuthStep, double radialStep, int decimalPlaces = 4)
        {
            double[] columns = MatrixAxis(0, 180, azimuthStep, true);
            double[] positions = MatrixAxis(-context.MaxAngle, context.MaxAngle, radialStep);
            WriteMatrix(filePath, FormattableString.Invariant($"Azimuth Export Data (azimuth step = {azimuthStep}°, radial step = {radialStep}°)"), channel, context,
                FormattableString.Invariant($"# Phi (Column): Azimuth angle (0°-<180°, step={azimuthStep}°)"),
                FormattableString.Invariant($"# Theta (Row): Full-diameter sample position (-MaxAngle to MaxAngle, step={radialStep}°)"),
                "Phi \\ Theta",
                columns, positions, false, "F2",
                decimalPlaces);
        }

        public static void ExportPolarWithStep(string filePath, ExportChannel channel, ConoscopeExportContext context, double polarStep, double circumStep, int decimalPlaces = 4)
        {
            double[] columns = MatrixAxis(0, context.MaxAngle, polarStep);
            double[] positions = MatrixAxis(0, 360, circumStep);
            WriteMatrix(filePath, FormattableString.Invariant($"Polar Angle Export Data (ring step = {polarStep}°, circumferential step = {circumStep}°)"), channel, context,
                FormattableString.Invariant($"# Phi (Column): Polar radius angle (0-{context.MaxAngle}°, step={polarStep}°)"),
                FormattableString.Invariant($"# Theta (Row): Circumferential angle (0-360°, step={circumStep}°)"),
                "Phi \\ Theta",
                columns, positions, true, "F2",
                decimalPlaces);
        }

        public static void ExportAzimuthCrossSection(string filePath, ExportChannel channel, ConoscopeExportContext context, double azimuthAngle, ConoscopeCrossSectionExportOptions options)
        {
            options ??= new ConoscopeCrossSectionExportOptions();
            var direction = CalculateDirection(azimuthAngle, polar: false);
            var readScalar = GetScalarReader(channel, context);
            WriteCrossSection(filePath, channel, context, options,
                FormattableString.Invariant($"Azimuth Cross-Section Export (Angle = {azimuthAngle}°)"),
                "Azimuth Position (degrees)", EnumerateRange(-context.MaxAngle, context.MaxAngle, options.StepDegrees),
                position => ReadSample(channel, context, readScalar, position * context.PixelsPerDegree, direction));
        }

        public static void ExportPolarCrossSection(string filePath, ExportChannel channel, ConoscopeExportContext context, double polarAngle, ConoscopeCrossSectionExportOptions options)
        {
            options ??= new ConoscopeCrossSectionExportOptions();
            double radius = polarAngle * context.PixelsPerDegree;
            var readScalar = GetScalarReader(channel, context);
            WriteCrossSection(filePath, channel, context, options,
                FormattableString.Invariant($"Polar Cross-Section Export (Radius Angle = {polarAngle}°)"),
                "Circumferential Angle (degrees)", EnumerateRange(0, 360, options.StepDegrees),
                position => ReadSample(channel, context, readScalar, radius, CalculateDirection(position, polar: true)));
        }

        internal static void ExportHorizontalVerticalCrossSection(string path, ExportChannel channel, ConoscopeExportContext context,
            ConoscopeCoordinateSystem coordinateSystem, ConoscopeFixedAxis axis, double angle, ConoscopeCrossSectionExportOptions options,
            string sourceName, string metadata)
        {
            ValidateStep(options.StepDegrees);
            var samples = ConoscopeHorizontalVerticalCrossSection.Sample(context, coordinateSystem, axis, angle, options.StepDegrees);
            ConoscopeAtomicFile.Write(path, writer =>
            {
                if (options.IncludeMetadata)
                {
                    WriteMetadata("Source", sourceName);
                    WriteMetadata("Model", context.ModelName);
                    WriteMetadata("CoordinateSystem", coordinateSystem.ToString());
                    WriteMetadata("FixedCoordinate", FormattableString.Invariant($"{(axis == ConoscopeFixedAxis.Horizontal ? "H" : "V")}={angle:R} degrees"));
                    WriteMetadata("Channel", channel.ToString());
                    WriteMetadata("Unit", ConoscopeColorimetry.GetCurveUnit(channel));
                    WriteMetadata("Sampling", FormattableString.Invariant($"StepDegrees={options.StepDegrees:R}; SourceXYZ=Bilinear; ReferenceImages=Bilinear; DerivedChannels=AfterInterpolation; Invalid=NaN; FinalEndpointIncluded=True"));
                    WriteMetadata("Context", metadata);
                }
                writer.WriteLine("H (degrees),V (degrees),Value,Valid,SourceX,SourceY");
                string format = $"F{Math.Clamp(options.DecimalPlaces, 0, 8)}";
                foreach (var sample in samples)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    double value = ConoscopeHorizontalVerticalCrossSection.GetValue(sample, channel, context.Channels);
                    writer.WriteLine(string.Join(",", sample.HorizontalAngle.ToString("R", CultureInfo.InvariantCulture), sample.VerticalAngle.ToString("R", CultureInfo.InvariantCulture),
                        value.ToString(format, CultureInfo.InvariantCulture), sample.IsValid && double.IsFinite(value) ? "1" : "0",
                        sample.SourceX.ToString("R", CultureInfo.InvariantCulture), sample.SourceY.ToString("R", CultureInfo.InvariantCulture)));
                }
                void WriteMetadata(string key, string value) => writer.WriteLine($"# {key},\"{value.Replace("\"", "\"\"")}\"");
            }, context.CancellationToken);
        }

        private static void WriteCrossSection(string path, ExportChannel channel, ConoscopeExportContext context,
            ConoscopeCrossSectionExportOptions options, string title, string axis, IEnumerable<double> range, Func<double, double> sampleAt)
        {
            double[] positions = range.ToArray();
            int digits = Math.Clamp(options.DecimalPlaces, 0, 8);
            ConoscopeAtomicFile.Write(path, writer =>
            {
                if (options.IncludeMetadata) WriteHeader(writer, title, channel, context);
                writer.WriteLine($"{axis},{GetExportValueHeader(channel)}");
                Stopwatch timer = Stopwatch.StartNew();
                for (int index = 0; index < positions.Length; index++)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    double position = positions[index];
                    double value = sampleAt(position);
                    writer.WriteLine($"{position.ToString("F2", CultureInfo.InvariantCulture)},{ConoscopeColorimetry.FormatChannelValue(value, channel, digits)}");
                    if (timer.ElapsedMilliseconds >= 100 || index == positions.Length - 1)
                    {
                        context.Progress?.Report(new(index + 1, positions.Length));
                        timer.Restart();
                    }
                }
            }, context.CancellationToken);
        }

        // Accumulate exactly as the legacy exporter did, including its endpoint tolerance.
        internal static double[] MatrixAxis(double start, double end, double step, bool exclusiveEnd = false)
        {
            ValidateStep(step);
            if (!double.IsFinite(start) || !double.IsFinite(end) || start > end || end - start > 360)
                throw new ArgumentOutOfRangeException(nameof(end));
            double normalized = Math.Max(0.0001, step);
            List<double> values = new();
            for (double value = start; exclusiveEnd ? value < end - 0.0001 : value <= end + 0.0001; value += normalized)
                values.Add(value);
            return values.ToArray();
        }

        internal static long EstimateMatrixSamples(double maxAngle, double columnStep, double rowStep, bool polar)
            => (long)MatrixAxis(0, polar ? maxAngle : 180, columnStep, !polar).Length
                * MatrixAxis(polar ? 0 : -maxAngle, polar ? 360 : maxAngle, rowStep).Length;

        internal static long EstimateCrossSectionSamples(double maxAngle, double step, bool diameter) =>
            EnumerateRange(diameter ? -maxAngle : 0, diameter ? maxAngle : 360, step).LongCount();

        private static void ValidateStep(double step)
        {
            if (!double.IsFinite(step) || step < MinimumStepDegrees) throw new ArgumentOutOfRangeException(nameof(step), "Export step must be at least 0.1 degrees.");
        }

        private static (double Cos, double Sin) CalculateDirection(double angle, bool polar)
        {
            double normalizedAngle = polar ? angle % 360.0 : ConoscopeCoordinateAxisParam.NormalizeAzimuthAngle(angle);
            if (polar && normalizedAngle < 0)
                normalizedAngle += 360.0;
            double radians = normalizedAngle * Math.PI / 180.0;
            return (Math.Cos(radians), Math.Sin(radians));
        }

        private static double ReadSample(ExportChannel channel, ConoscopeExportContext context, Func<int, int, double>? readScalar,
            double radiusPixels, (double Cos, double Sin) direction)
        {
            int imageX = Math.Clamp((int)Math.Round(context.Center.X + radiusPixels * direction.Cos), 0, context.ImageWidth - 1);
            int imageY = Math.Clamp((int)Math.Round(context.Center.Y - radiusPixels * direction.Sin), 0, context.ImageHeight - 1);
            if (readScalar != null)
                return readScalar(imageX, imageY);

            ConoscopeXyzValue xyz = context.ReadXyz(imageX, imageY);
            return ConoscopeColorimetry.GetChannelValue(xyz.X, xyz.Y, xyz.Z, channel);
        }

        private static void WriteMatrix(string path, string title, ExportChannel channel, ConoscopeExportContext context,
            string firstAxisComment, string secondAxisComment, string headerTitle, double[] columns, double[] positions,
            bool polar, string headerFormat, int decimalPlaces)
        {
            string valueFormat = $"F{Math.Clamp(decimalPlaces, 0, 8)}";
            long total = (long)columns.Length * positions.Length;
            var readScalar = GetScalarReader(channel, context);
            ConoscopeAtomicFile.Write(path, writer =>
            {
                WriteHeader(writer, title, channel, context);
                foreach (string line in firstAxisComment.Split('\n')) writer.WriteLine(line);
                writer.WriteLine(secondAxisComment);
                writer.WriteLine();
                writer.Write(headerTitle);
                foreach (double column in columns) writer.Write($",{column.ToString(headerFormat, CultureInfo.InvariantCulture)}");
                writer.WriteLine();
                // Direction and radius each depend on only one axis. Keep the original
                // coordinate arithmetic and sample order while reusing those axis values.
                var directions = Array.ConvertAll(polar ? positions : columns, angle => CalculateDirection(angle, polar));
                var radii = Array.ConvertAll(polar ? columns : positions, angle => angle * context.PixelsPerDegree);
                Span<char> valueBuffer = stackalloc char[64];
                Stopwatch timer = Stopwatch.StartNew();
                long completed = 0;
                for (int row = 0; row < positions.Length; row++)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    double position = positions[row];
                    writer.Write(position.ToString("F2", CultureInfo.InvariantCulture));
                    for (int column = 0; column < columns.Length; column++)
                    {
                        if ((completed & 255) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                        double value = ReadSample(channel, context, readScalar, radii[polar ? column : row], directions[polar ? row : column]);
                        writer.Write(',');
                        if (!double.IsFinite(value))
                            writer.Write("--");
                        else if (value.TryFormat(valueBuffer, out int count, valueFormat, CultureInfo.InvariantCulture))
                            writer.Write(valueBuffer[..count]);
                        else
                            writer.Write(value.ToString(valueFormat, CultureInfo.InvariantCulture));
                        completed++;
                    }
                    writer.WriteLine();
                    if (timer.ElapsedMilliseconds >= 100 || completed == total)
                    {
                        context.Progress?.Report(new(completed, total));
                        timer.Restart();
                    }
                }
            }, context.CancellationToken);
        }

        private static void WriteHeader(StreamWriter writer, string title, ExportChannel channel, ConoscopeExportContext context)
        {
            writer.WriteLine($"# {title}");
            writer.WriteLine(FormattableString.Invariant($"# Export Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}"));
            writer.WriteLine($"# Export Channel: {channel}");
            writer.WriteLine($"# Model: {context.ModelName}");
            writer.WriteLine(FormattableString.Invariant($"# Max Angle: {context.MaxAngle}°"));
        }

        private static string GetExportValueHeader(ExportChannel channel)
        {
            string label = ConoscopeColorimetry.GetChannelLabel(channel);
            return channel is ExportChannel.X or ExportChannel.Y or ExportChannel.Z
                ? $"{label} (cd/m2)"
                : label;
        }

        private static Func<int, int, double>? GetScalarReader(ExportChannel channel, ConoscopeExportContext context) => channel switch
        {
            ExportChannel.X => context.ReadX,
            ExportChannel.Y => context.ReadY,
            ExportChannel.Z => context.ReadZ,
            ExportChannel.ColorDifference => context.ReadColorDifference ?? (static (_, _) =>
                throw new InvalidOperationException(Properties.Resources.MsgColorDifferenceReferenceRequired)),
            ExportChannel.Contrast => context.ReadContrast ?? (static (_, _) =>
                throw new InvalidOperationException(Properties.Resources.MsgContrastReferenceRequired)),
            _ => null
        };

        private static IEnumerable<double> EnumerateRange(double start, double end, double step)
        {
            ValidateStep(step);
            if (!double.IsFinite(start) || !double.IsFinite(end) || start > end || end - start > 360)
                throw new ArgumentOutOfRangeException(nameof(end));
            double normalizedStep = Math.Max(0.0001, step);
            double epsilon = normalizedStep / 1000.0;
            double current = start;

            while (current < end - epsilon)
            {
                yield return current;
                current += normalizedStep;
            }

            yield return end;
        }
    }
}
