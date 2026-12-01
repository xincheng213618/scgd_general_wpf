using ColorVision.Algorithms;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.ImageEditor.Algorithms
{
    /// <summary>CPU V1 reference-image correction provider; all caller inputs remain read-only.</summary>
    public sealed class ImagingCorrectionAlgorithmProvider : IImageAlgorithmProvider, IAlgorithmDescriptorSupport
    {
        public const string ResultSchema = "colorvision.calibration.imaging-correction/v1";
        private const string SourceName = "source";
        private const string DarkName = "dark-frame";
        private const string FlatName = "flat-field";
        private const string ShadingName = "shading-reference";
        private const string BadPixelName = "bad-pixel-map";
        private static readonly double[] ByteLevels = CreateNormalizedLevels(byte.MaxValue);
        private static readonly Lazy<double[]> WordLevels = new(() => CreateNormalizedLevels(ushort.MaxValue));

        private static readonly IReadOnlySet<AlgorithmImageFormat> Formats = new HashSet<AlgorithmImageFormat>
        {
            AlgorithmImageFormat.Gray8, AlgorithmImageFormat.Gray16, AlgorithmImageFormat.Gray32Float,
            AlgorithmImageFormat.Bgr24, AlgorithmImageFormat.Bgr48, AlgorithmImageFormat.Bgr96Float,
            AlgorithmImageFormat.Bgra32, AlgorithmImageFormat.Bgra64, AlgorithmImageFormat.Bgra128Float,
        };

        public AlgorithmProviderMetadata Metadata { get; } = new(
            "colorvision.cpu.imaging-correction.v1",
            "ColorVision CPU imaging correction",
            AlgorithmProviderKind.Cpu,
            AlgorithmExecutionPlane.Local,
            185,
            AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Batch | AlgorithmHostCapabilities.Flow
                | AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local
                | AlgorithmHostCapabilities.Deterministic | AlgorithmHostCapabilities.MultiInput,
            Formats,
            "1.0.0");

        public bool CanExecuteDescriptor(AlgorithmDescriptor descriptor, out string? reason)
        {
            return StandardAlgorithmAdapterContract.IsCanonicalProviderContract(descriptor, StandardAlgorithmIds.ImagingCorrection, out reason);
        }

        public bool CanExecute(AlgorithmDescriptor descriptor, IReadOnlyList<AlgorithmInput> inputs, out string? reason)
        {
            reason = descriptor.Id == StandardAlgorithmIds.ImagingCorrection ? null : "The provider implements only imaging correction.";
            return reason == null;
        }

        public ValueTask<AlgorithmResult> ExecuteAsync(AlgorithmExecutionContext context, CancellationToken cancellationToken)
        {
            ImagingCorrectionParameters parameters = (ImagingCorrectionParameters)context.Parameters;
            if (!TryIndexInputs(context, out Dictionary<string, AlgorithmInput>? inputs, out AlgorithmResult? failure))
                return ValueTask.FromResult(failure!);

            AlgorithmInput sourceInput = inputs![SourceName];
            AlgorithmImageBuffer source = sourceInput.Image;
            if (!TryResolveReference(context, inputs, DarkName, parameters.EnableDarkFrame, source, exactSourceFormat: true, out AlgorithmImageBuffer? dark, out failure)
                || !TryResolveReference(context, inputs, FlatName, parameters.EnableFlatField, source, exactSourceFormat: true, out AlgorithmImageBuffer? flat, out failure)
                || !TryResolveReference(context, inputs, ShadingName, parameters.EnableShading, source, exactSourceFormat: true, out AlgorithmImageBuffer? shading, out failure)
                || !TryResolveReference(context, inputs, BadPixelName, parameters.EnableBadPixelCorrection, source, exactSourceFormat: false, out AlgorithmImageBuffer? badMap, out failure))
            {
                return ValueTask.FromResult(failure!);
            }
            if (badMap != null && badMap.Format != AlgorithmImageFormat.Gray8)
                return ValueTask.FromResult(Failure(context, "bad_pixel_map_format_mismatch", "Input 'bad-pixel-map' must use Gray8; nonzero mask samples mark bad pixels.", "inputs.bad-pixel-map"));

            cancellationToken.ThrowIfCancellationRequested();
            context.Progress?.Report(new AlgorithmProgress(0.05, "imaging-correction.references"));
            int sourceChannels = source.Format.Channels();
            int correctedChannels = sourceChannels == 4 && !parameters.CorrectAlpha ? 3 : sourceChannels;
            StageStatistics darkStatistics = dark == null
                ? StageStatistics.Disabled("dark-frame", correctedChannels)
                : ScanDark(dark, correctedChannels, parameters, cancellationToken);
            StageStatistics flatStatistics = flat == null
                ? StageStatistics.Disabled("flat-field", correctedChannels)
                : ScanFlat(source, dark, flat, correctedChannels, parameters, cancellationToken);
            StageStatistics shadingStatistics = shading == null
                ? StageStatistics.Disabled("shading", correctedChannels)
                : ScanShading(source, dark, flat, shading, correctedChannels, parameters, flatStatistics.Targets, cancellationToken);

            foreach (StageStatistics stage in new[] { darkStatistics, flatStatistics, shadingStatistics })
            {
                if (!stage.Enabled) continue;
                if (stage.ValidPixels == 0)
                {
                    return ValueTask.FromResult(Failure(context, "reference_valid_fraction_too_low",
                        $"Reference stage '{stage.Name}' has no pixel for which every corrected channel is valid.",
                        $"inputs.{stage.Name}", new Dictionary<string, string>
                        {
                            ["stage"] = stage.Name,
                            ["validPixels"] = "0",
                            ["invalidPixels"] = stage.InvalidPixels.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        }));
                }
                if (stage.ValidFraction < parameters.MinimumValidReferenceFraction)
                {
                    return ValueTask.FromResult(Failure(context, "reference_valid_fraction_too_low",
                        $"Reference stage '{stage.Name}' valid fraction {stage.ValidFraction:G8} is below {parameters.MinimumValidReferenceFraction:G8}.",
                        $"inputs.{stage.Name}", new Dictionary<string, string>
                        {
                            ["stage"] = stage.Name,
                            ["validFraction"] = stage.ValidFraction.ToString("G17", System.Globalization.CultureInfo.InvariantCulture),
                        }));
                }
                if (parameters.InvalidReferencePolicy == InvalidReferencePixelPolicy.RejectInvocation && stage.InvalidSamples > 0)
                    return ValueTask.FromResult(Failure(context, "invalid_reference_pixel", $"Reference stage '{stage.Name}' contains {stage.InvalidSamples} invalid samples.", $"inputs.{stage.Name}"));
            }

            int stride = checked(source.Width * source.Format.BytesPerPixel());
            byte[] outputBytes = new byte[checked(stride * source.Height)];
            byte[] validityBytes = new byte[checked(source.Width * source.Height)];
            Array.Fill(validityBytes, byte.MaxValue);
            CorrectionStatistics correction = new();
            try
            {
                if (dark == null && flat == null && shading == null && badMap == null)
                {
                    int rowBytes = checked(source.Width * source.Format.BytesPerPixel());
                    for (int y = 0; y < source.Height; y++)
                    {
                        if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                        source.Data.Span.Slice(y * source.Stride, rowBytes).CopyTo(outputBytes.AsSpan(y * rowBytes, rowBytes));
                    }
                }
                else if (dark != null && flat == null && shading == null && darkStatistics.InvalidSamples == 0
                    && !source.Format.IsFloatingPoint() && BitConverter.IsLittleEndian)
                {
                    bool preserveAlpha = correctedChannels != sourceChannels;
                    correction.ClippedLowSamples = source.Format.BitsPerChannel() == 8
                        ? ApplyIntegerDark<byte>(source, dark, outputBytes, preserveAlpha, cancellationToken, context.Progress)
                        : ApplyIntegerDark<ushort>(source, dark, outputBytes, preserveAlpha, cancellationToken, context.Progress);
                }
                else
                {
                    ApplyRadiometric(
                        source, dark, flat, shading, outputBytes, validityBytes, correctedChannels,
                        parameters, flatStatistics.Targets, shadingStatistics.Targets[0], correction,
                        cancellationToken, context.Progress);
                }
                if (badMap != null)
                {
                    ApplyBadPixels(source, badMap, outputBytes, validityBytes, correctedChannels, parameters, correction, cancellationToken, context.Progress);
                }
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (InvalidReferenceException exception)
            {
                return ValueTask.FromResult(Failure(context, exception.Code, exception.Message, exception.Path));
            }

            long validOutputPixels = validityBytes.Length - validityBytes.AsSpan().Count((byte)0);
            long totalOutputPixels = (long)source.Width * source.Height;
            double validOutputFraction = validOutputPixels / (double)totalOutputPixels;
            bool hasRadiometricReference = dark != null || flat != null || shading != null;
            if (hasRadiometricReference && (validOutputPixels == 0 || validOutputFraction < parameters.MinimumValidReferenceFraction))
            {
                return ValueTask.FromResult(Failure(
                    context,
                    validOutputPixels == 0 ? "correction_no_valid_pixels" : "correction_valid_fraction_too_low",
                    validOutputPixels == 0
                        ? "The enabled correction stages produced no pixel for which every corrected channel is valid."
                        : $"The corrected output valid fraction {validOutputFraction:G8} is below {parameters.MinimumValidReferenceFraction:G8}.",
                    "output", new Dictionary<string, string>
                    {
                        ["validPixels"] = validOutputPixels.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["totalPixels"] = totalOutputPixels.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["validFraction"] = validOutputFraction.ToString("G17", System.Globalization.CultureInfo.InvariantCulture),
                    }));
            }

            AlgorithmImageBuffer output = new(source.Width, source.Height, stride, source.Format, outputBytes, source.DpiX, source.DpiY);
            AlgorithmImageBuffer validity = new(source.Width, source.Height, source.Width, AlgorithmImageFormat.Gray8, validityBytes, source.DpiX, source.DpiY);
            List<AlgorithmArtifact> artifacts = new();
            try
            {
                artifacts.Add(new AlgorithmImageArtifact("corrected-image", "primary", output, BuildImageMetadata(context, parameters, inputs)));
                artifacts.Add(new AlgorithmImageArtifact("correction-validity-mask", "validity-mask", validity,
                    new Dictionary<string, string> { ["valid"] = "255", ["invalid"] = "0" }));
                artifacts.Add(BuildMeasurements(source, parameters, darkStatistics, flatStatistics, shadingStatistics, correction, validOutputPixels));
                artifacts.Add(BuildStageTable(darkStatistics, flatStatistics, shadingStatistics));
                artifacts.Add(BuildProvenanceTable(inputs));
                artifacts.Add(new AlgorithmStructuredDataArtifact("imaging-correction", ResultSchema, AlgorithmJson.ToElement(new
                {
                    stageOrder = new[] { "dark-frame subtraction", "per-channel flat-field gain", "shared-channel residual shading gain", "bad-pixel neighborhood median" },
                    sampleSemantics = "integer inputs are normalized by their nominal peak; float inputs retain native values and references are expected in the calibrated 0..1 range",
                    invalidReferencePolicy = parameters.InvalidReferencePolicy.ToString(),
                    outputRangePolicy = parameters.OutputRangePolicy.ToString(),
                    parameters.CorrectAlpha,
                    source = new { source.Width, source.Height, format = source.Format.ToString(), source.DpiX, source.DpiY },
                    stages = new[] { StageData(darkStatistics), StageData(flatStatistics), StageData(shadingStatistics) },
                    badPixels = new { enabled = badMap != null, correction.BadPixelsMarked, correction.BadPixelsCorrected, correction.BadPixelsUnresolved, parameters.BadPixelRadius },
                    output = new { correction.InvalidOutputPixels, correction.ClippedLowSamples, correction.ClippedHighSamples, correction.NonFiniteOutputSamples, validPixels = validOutputPixels },
                    calibration = new { source = parameters.CalibrationSource, version = parameters.CalibrationVersion, checksum = parameters.CalibrationChecksum },
                    referenceLocators = new { parameters.DarkFramePath, parameters.FlatFieldPath, parameters.ShadingReferencePath, parameters.BadPixelMapPath },
                    inputs = inputs.Values.Select(value => new { value.Name, value.SourceUri, value.SourceRevision, value.Checksum, value.ColorSpace }).ToArray(),
                    presetId = context.Invocation.PresetId,
                    parameterSchemaVersion = context.Invocation.ParameterSchemaVersion,
                })));
                context.Progress?.Report(new AlgorithmProgress(1, "imaging-correction.complete"));
                return ValueTask.FromResult(new AlgorithmResult
                {
                    InvocationId = context.Invocation.InvocationId,
                    AlgorithmId = context.Descriptor.Id,
                    AlgorithmVersion = context.Descriptor.Version,
                    Status = AlgorithmResultStatus.Succeeded,
                    Artifacts = artifacts,
                    Diagnostics = BuildDiagnostics(parameters, darkStatistics, flatStatistics, shadingStatistics, correction),
                });
            }
            catch
            {
                foreach (IDisposable disposable in artifacts.OfType<IDisposable>()) disposable.Dispose();
                if (artifacts.Count == 0)
                {
                    output.Dispose();
                    validity.Dispose();
                }
                throw;
            }
        }

        private static bool TryIndexInputs(
            AlgorithmExecutionContext context,
            out Dictionary<string, AlgorithmInput>? inputs,
            out AlgorithmResult? failure)
        {
            inputs = new Dictionary<string, AlgorithmInput>(StringComparer.Ordinal);
            failure = null;
            HashSet<string> supported = new(StringComparer.Ordinal) { SourceName, DarkName, FlatName, ShadingName, BadPixelName };
            foreach (AlgorithmInput input in context.Inputs)
            {
                if (!supported.Contains(input.Name))
                {
                    failure = Failure(context, "unknown_input_role", $"Input role '{input.Name}' is unsupported.", "inputs");
                    return false;
                }
                if (!inputs.TryAdd(input.Name, input))
                {
                    failure = Failure(context, "duplicate_input_role", $"Input role '{input.Name}' occurs more than once.", $"inputs.{input.Name}");
                    return false;
                }
            }
            if (!inputs.ContainsKey(SourceName))
            {
                failure = Failure(context, "source_input_missing", "Input 'source' is required.", "inputs.source");
                return false;
            }
            return true;
        }

        private static bool TryResolveReference(
            AlgorithmExecutionContext context,
            IReadOnlyDictionary<string, AlgorithmInput> inputs,
            string name,
            bool enabled,
            AlgorithmImageBuffer source,
            bool exactSourceFormat,
            out AlgorithmImageBuffer? reference,
            out AlgorithmResult? failure)
        {
            reference = null;
            failure = null;
            bool present = inputs.TryGetValue(name, out AlgorithmInput? input);
            if (!enabled && present)
            {
                failure = Failure(context, "disabled_reference_supplied", $"Input '{name}' was supplied while its correction stage is disabled.", $"inputs.{name}");
                return false;
            }
            if (!enabled) return true;
            if (!present)
            {
                failure = Failure(context, "reference_input_missing", $"Enabled correction stage requires input '{name}'.", $"inputs.{name}");
                return false;
            }
            reference = input!.Image;
            if (reference.Width != source.Width || reference.Height != source.Height)
            {
                failure = Failure(context, "reference_size_mismatch", $"Input '{name}' must have the same dimensions as 'source'.", $"inputs.{name}");
                return false;
            }
            if (exactSourceFormat && reference.Format != source.Format)
            {
                failure = Failure(context, "reference_format_mismatch", $"Input '{name}' format {reference.Format} does not match source format {source.Format}.", $"inputs.{name}");
                return false;
            }
            string? sourceColor = inputs[SourceName].ColorSpace;
            if (exactSourceFormat && !string.Equals(sourceColor, input.ColorSpace, StringComparison.Ordinal))
            {
                failure = Failure(context, "reference_color_space_mismatch", $"Input '{name}' color space does not match 'source'.", $"inputs.{name}");
                return false;
            }
            return true;
        }

        private static StageStatistics ScanDark(
            AlgorithmImageBuffer dark,
            int channels,
            ImagingCorrectionParameters parameters,
            CancellationToken cancellationToken)
        {
            int pixelChannels = dark.Format.Channels();
            int sampleBits = dark.Format.BitsPerChannel();
            long[] channelValid = new long[channels];
            double[] sums = new double[channels];
            long validPixels = 0;
            if (BitConverter.IsLittleEndian && sampleBits is 8 or 16)
            {
                validPixels = sampleBits == 8
                    ? ScanIntegerDark<byte>(dark, channelValid, sums, ByteLevels, parameters, cancellationToken)
                    : ScanIntegerDark<ushort>(dark, channelValid, sums, WordLevels.Value, parameters, cancellationToken);
            }
            else
            {
                for (int y = 0; y < dark.Height; y++)
                {
                    if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                    ReadOnlySpan<byte> row = dark.Data.Span.Slice(y * dark.Stride, dark.Stride);
                    for (int x = 0; x < dark.Width; x++)
                    {
                        bool pixelValid = true;
                        for (int channel = 0; channel < channels; channel++)
                        {
                            double value = ReadSample(row, sampleBits, x * pixelChannels + channel);
                            if (ValidDarkReference(value, parameters))
                            {
                                channelValid[channel]++;
                                sums[channel] += value;
                            }
                            else pixelValid = false;
                        }
                        if (pixelValid) validPixels++;
                    }
                }
            }

            long totalPixels = (long)dark.Width * dark.Height;
            long validSamples = 0;
            for (int channel = 0; channel < channels; channel++)
            {
                long count = channelValid[channel];
                validSamples += count;
                sums[channel] = count == 0 ? 0 : sums[channel] / count;
            }
            return new StageStatistics("dark-frame", true, validPixels, totalPixels - validPixels, validSamples,
                totalPixels * channels - validSamples, sums);
        }

        private static double[] CreateNormalizedLevels(int peak)
        {
            double[] levels = new double[peak + 1];
            for (int code = 0; code < levels.Length; code++)
                levels[code] = code / (double)peak;
            return levels;
        }

        private static long ScanIntegerDark<T>(AlgorithmImageBuffer dark, long[] channelValid, double[] sums, double[] levels,
            ImagingCorrectionParameters parameters, CancellationToken cancellationToken)
            where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        {
            int firstRejectedCode = levels.Length;
            if (parameters.RejectSaturatedReferencePixels)
            {
                firstRejectedCode = FirstCodeAtOrAbove(levels, parameters.ReferenceSaturationThresholdNormalized);
            }

            int pixelChannels = dark.Format.Channels();
            int rowBytes = dark.Width * dark.Format.BytesPerPixel();
            int correctedChannels = sums.Length;
            if (correctedChannels == 3)
                return ScanIntegerColorReference<T, ReferenceCodeUpperBound>(dark, channelValid, sums, levels,
                    new(firstRejectedCode), pixelChannels, rowBytes, cancellationToken);

            long validPixels = 0;
            for (int y = 0; y < dark.Height; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                ReadOnlySpan<T> row = MemoryMarshal.Cast<byte, T>(dark.Data.Span.Slice(y * dark.Stride, rowBytes));
                for (int index = 0; index < row.Length; index += pixelChannels)
                {
                    bool pixelValid = true;
                    for (int channel = 0; channel < correctedChannels; channel++)
                    {
                        int code = int.CreateChecked(row[index + channel]);
                        if (code < firstRejectedCode)
                        {
                            channelValid[channel]++;
                            sums[channel] += levels[code];
                        }
                        else pixelValid = false;
                    }
                    if (pixelValid) validPixels++;
                }
            }
            return validPixels;
        }

        private static int FirstCodeAtOrAbove(double[] levels, double threshold)
        {
            // Search the original normalized values to keep the strict threshold boundaries.
            int position = Array.BinarySearch(levels, threshold);
            return position < 0 ? ~position : position;
        }

        private interface IReferenceCodeRange
        {
            bool Contains(int code);
        }

        private readonly struct ReferenceCodeUpperBound(int end) : IReferenceCodeRange
        {
            public bool Contains(int code) => code < end;
        }

        private readonly struct ReferenceCodeInterval(int start, int end) : IReferenceCodeRange
        {
            private readonly uint _count = (uint)Math.Max(0, end - start);

            public bool Contains(int code) => (uint)(code - start) < _count;
        }

        private static long ScanIntegerColorReference<T, TRange>(AlgorithmImageBuffer reference, long[] channelValid, double[] sums, double[] levels,
            TRange allowedCodes, int pixelChannels, int rowBytes, CancellationToken cancellationToken)
            where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
            where TRange : struct, IReferenceCodeRange
        {
            double blueSum = 0, greenSum = 0, redSum = 0;
            long invalidBlue = 0, invalidGreen = 0, invalidRed = 0, invalidPixels = 0;
            for (int y = 0; y < reference.Height; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                var row = MemoryMarshal.Cast<byte, T>(reference.Data.Span.Slice(y * reference.Stride, rowBytes));
                for (int index = 0; index < row.Length; index += pixelChannels)
                {
                    int blue = int.CreateChecked(row[index]);
                    int green = int.CreateChecked(row[index + 1]);
                    int red = int.CreateChecked(row[index + 2]);
                    bool blueValid = allowedCodes.Contains(blue);
                    bool greenValid = allowedCodes.Contains(green);
                    bool redValid = allowedCodes.Contains(red);
                    // Each channel keeps its original raster-order sum, including on partially invalid pixels.
                    if (blueValid & greenValid & redValid)
                    {
                        blueSum += levels[blue];
                        greenSum += levels[green];
                        redSum += levels[red];
                        continue;
                    }
                    if (blueValid) blueSum += levels[blue];
                    else invalidBlue++;
                    if (greenValid) greenSum += levels[green];
                    else invalidGreen++;
                    if (redValid) redSum += levels[red];
                    else invalidRed++;
                    invalidPixels++;
                }
            }
            sums[0] = blueSum;
            sums[1] = greenSum;
            sums[2] = redSum;
            long total = (long)reference.Width * reference.Height;
            channelValid[0] = total - invalidBlue;
            channelValid[1] = total - invalidGreen;
            channelValid[2] = total - invalidRed;
            return total - invalidPixels;
        }

        private static StageStatistics ScanFlat(
            AlgorithmImageBuffer source,
            AlgorithmImageBuffer? dark,
            AlgorithmImageBuffer flat,
            int channels,
            ImagingCorrectionParameters parameters,
            CancellationToken cancellationToken)
        {
            int pixelChannels = flat.Format.Channels();
            int sampleBits = flat.Format.BitsPerChannel();
            long[] channelValid = new long[channels];
            double[] sums = new double[channels];
            long validPixels = 0;
            if (BitConverter.IsLittleEndian && sampleBits is 8 or 16)
            {
                validPixels = sampleBits == 8
                    ? ScanIntegerFlat<byte>(flat, dark, channelValid, sums, ByteLevels, parameters, cancellationToken)
                    : ScanIntegerFlat<ushort>(flat, dark, channelValid, sums, WordLevels.Value, parameters, cancellationToken);
            }
            else
            {
                for (int y = 0; y < source.Height; y++)
                {
                    if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                    ReadOnlySpan<byte> flatRow = flat.Data.Span.Slice(y * flat.Stride, flat.Stride);
                    ReadOnlySpan<byte> darkRow = dark == null ? ReadOnlySpan<byte>.Empty : dark.Data.Span.Slice(y * dark.Stride, dark.Stride);
                    for (int x = 0; x < source.Width; x++)
                    {
                        bool pixelValid = true;
                        for (int channel = 0; channel < channels; channel++)
                        {
                            int sampleIndex = x * pixelChannels + channel;
                            double raw = ReadSample(flatRow, sampleBits, sampleIndex);
                            double darkValue = dark == null ? 0 : ReadSample(darkRow, sampleBits, sampleIndex);
                            double response = raw - darkValue;
                            if (ValidReference(raw, response, parameters))
                            {
                                channelValid[channel]++;
                                sums[channel] += response;
                            }
                            else pixelValid = false;
                        }
                        if (pixelValid) validPixels++;
                    }
                }
            }

            long totalPixels = (long)source.Width * source.Height;
            long validSamples = 0;
            for (int channel = 0; channel < channels; channel++)
            {
                long count = channelValid[channel];
                validSamples += count;
                sums[channel] = count == 0 ? 0 : sums[channel] / count;
            }
            return new StageStatistics("flat-field", true, validPixels, totalPixels - validPixels, validSamples,
                totalPixels * channels - validSamples, sums);
        }

        private static long ScanIntegerFlat<T>(AlgorithmImageBuffer flat, AlgorithmImageBuffer? dark, long[] channelValid,
            double[] sums, double[] levels, ImagingCorrectionParameters parameters, CancellationToken cancellationToken)
            where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        {
            double zeroThreshold = parameters.ReferenceZeroThresholdNormalized;
            double saturation = parameters.RejectSaturatedReferencePixels
                ? parameters.ReferenceSaturationThresholdNormalized
                : double.PositiveInfinity;
            int pixelChannels = flat.Format.Channels();
            int rowBytes = flat.Width * flat.Format.BytesPerPixel();
            int correctedChannels = sums.Length;
            if (dark == null && correctedChannels == 3 && !double.IsNaN(zeroThreshold))
            {
                int zeroPosition = Array.BinarySearch(levels, zeroThreshold);
                int firstAcceptedCode = zeroPosition < 0 ? ~zeroPosition : zeroPosition + 1;
                int firstRejectedCode = FirstCodeAtOrAbove(levels, saturation);
                return ScanIntegerColorReference<T, ReferenceCodeInterval>(flat, channelValid, sums, levels,
                    new(firstAcceptedCode, firstRejectedCode), pixelChannels, rowBytes, cancellationToken);
            }
            long validPixels = 0;
            for (int y = 0; y < flat.Height; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                ReadOnlySpan<T> flatRow = MemoryMarshal.Cast<byte, T>(flat.Data.Span.Slice(y * flat.Stride, rowBytes));
                ReadOnlySpan<T> darkRow = dark == null ? [] : MemoryMarshal.Cast<byte, T>(dark.Data.Span.Slice(y * dark.Stride, rowBytes));
                for (int index = 0; index < flatRow.Length; index += pixelChannels)
                {
                    bool pixelValid = true;
                    for (int channel = 0; channel < correctedChannels; channel++)
                    {
                        int sampleIndex = index + channel;
                        double raw = levels[int.CreateChecked(flatRow[sampleIndex])];
                        double darkValue = dark == null ? 0 : levels[int.CreateChecked(darkRow[sampleIndex])];
                        double response = raw - darkValue;
                        // Keep normalized subtraction and row-major accumulation identical to the general path.
                        if (response > zeroThreshold && raw < saturation)
                        {
                            channelValid[channel]++;
                            sums[channel] += response;
                        }
                        else pixelValid = false;
                    }
                    if (pixelValid) validPixels++;
                }
            }
            return validPixels;
        }

        private static StageStatistics ScanShading(
            AlgorithmImageBuffer source,
            AlgorithmImageBuffer? dark,
            AlgorithmImageBuffer? flat,
            AlgorithmImageBuffer shading,
            int channels,
            ImagingCorrectionParameters parameters,
            double[] flatTargets,
            CancellationToken cancellationToken)
        {
            int pixelChannels = shading.Format.Channels();
            int sampleBits = shading.Format.BitsPerChannel();
            long validPixels = 0;
            long invalidPixels = 0;
            long validSamples = 0;
            long invalidSamples = 0;
            double sum = 0;
            for (int y = 0; y < source.Height; y++)
            {
                if ((y & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> shadingRow = shading.Data.Span.Slice(y * shading.Stride, shading.Stride);
                ReadOnlySpan<byte> darkRow = dark == null ? ReadOnlySpan<byte>.Empty : dark.Data.Span.Slice(y * dark.Stride, dark.Stride);
                ReadOnlySpan<byte> flatRow = flat == null ? ReadOnlySpan<byte>.Empty : flat.Data.Span.Slice(y * flat.Stride, flat.Stride);
                for (int x = 0; x < source.Width; x++)
                {
                    double pixelSum = 0;
                    bool pixelValid = true;
                    for (int channel = 0; channel < channels; channel++)
                    {
                        int sampleIndex = x * pixelChannels + channel;
                        double raw = ReadSample(shadingRow, sampleBits, sampleIndex);
                        double darkValue = dark == null ? 0 : ReadSample(darkRow, sampleBits, sampleIndex);
                        double value = raw - darkValue;
                        bool channelIsValid = ValidReference(raw, value, parameters);
                        if (flat != null)
                        {
                            double flatRaw = ReadSample(flatRow, sampleBits, sampleIndex);
                            double flatResponse = flatRaw - darkValue;
                            if (!ValidReference(flatRaw, flatResponse, parameters)) channelIsValid = false;
                            else if (channelIsValid) value *= ClampGain(flatTargets[channel] / flatResponse, parameters);
                        }
                        if (channelIsValid)
                        {
                            validSamples++;
                            pixelSum += value;
                        }
                        else
                        {
                            invalidSamples++;
                            pixelValid = false;
                        }
                    }
                    if (pixelValid)
                    {
                        validPixels++;
                        sum += pixelSum / channels;
                    }
                    else invalidPixels++;
                }
            }
            double target = validPixels == 0 ? 0 : sum / validPixels;
            return new StageStatistics("shading", true, validPixels, invalidPixels, validSamples, invalidSamples, Enumerable.Repeat(target, channels).ToArray());
        }

        private static void ApplyRadiometric(
            AlgorithmImageBuffer source,
            AlgorithmImageBuffer? dark,
            AlgorithmImageBuffer? flat,
            AlgorithmImageBuffer? shading,
            byte[] destination,
            byte[] validity,
            int correctedChannels,
            ImagingCorrectionParameters parameters,
            double[] flatTargets,
            double shadingTarget,
            CorrectionStatistics statistics,
            CancellationToken cancellationToken,
            IProgress<AlgorithmProgress>? progress)
        {
            double[]? levels = null;
            double[][]? gains = null;
            int sampleBits = source.Format.BitsPerChannel();
            if (dark == null && flat != null && shading == null && BitConverter.IsLittleEndian && sampleBits is 8 or 16
                && (long)source.Width * source.Height >= (4L << sampleBits))
            {
                // Amortize the gain table over the packed integer flat-field pass.
                levels = sampleBits == 8 ? ByteLevels : WordLevels.Value;
                gains = BuildIntegerFlatGains(levels, flatTargets, parameters, cancellationToken);
            }

            bool packedBgr = gains != null && source.Format == AlgorithmImageFormat.Bgr48
                && parameters.InvalidReferencePolicy != InvalidReferencePixelPolicy.RejectInvocation;

            // Integer radiometric output rows are independent. Keep rejecting invocations in raster order.
            int workers = Math.Min(source.Height, Math.Min(Environment.ProcessorCount, 4));
            bool useParallel = workers > 1
                && !source.Format.IsFloatingPoint()
                && (long)source.Width * source.Height >= 1024 * 1024
                && (dark != null || flat != null || shading != null)
                && parameters.InvalidReferencePolicy != InvalidReferencePixelPolicy.RejectInvocation;
            if (!useParallel)
            {
                ApplyRows(statistics, 0, source.Height, progress);
                return;
            }

            var workerStatistics = new CorrectionStatistics[workers];
            progress?.Report(new AlgorithmProgress(0.2, "imaging-correction.apply"));
            Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cancellationToken }, worker =>
            {
                int start = (int)((long)source.Height * worker / workers);
                int end = (int)((long)source.Height * (worker + 1) / workers);
                var local = new CorrectionStatistics();
                ApplyRows(local, start, end, null);
                workerStatistics[worker] = local;
            });
            foreach (CorrectionStatistics local in workerStatistics)
            {
                statistics.InvalidOutputPixels += local.InvalidOutputPixels;
                statistics.ClippedLowSamples += local.ClippedLowSamples;
                statistics.ClippedHighSamples += local.ClippedHighSamples;
                statistics.NonFiniteOutputSamples += local.NonFiniteOutputSamples;
            }
            progress?.Report(new AlgorithmProgress(0.75, "imaging-correction.apply"));

            void ApplyRows(CorrectionStatistics local, int start, int end, IProgress<AlgorithmProgress>? rowProgress)
            {
                if (gains == null)
                {
                    ApplyRadiometricRows(source, dark, flat, shading, destination, validity, correctedChannels, parameters,
                        flatTargets, shadingTarget, local, start, end, cancellationToken, rowProgress);
                }
                else if (packedBgr)
                {
                    ApplyBgr48FlatRows(source, flat!, destination, validity, levels!, gains, parameters,
                        local, start, end, cancellationToken, rowProgress);
                }
                else if (levels!.Length == 256)
                {
                    ApplyIntegerFlatRows<byte>(source, flat!, destination, validity, levels, gains, parameters,
                        local, start, end, cancellationToken, rowProgress);
                }
                else
                {
                    ApplyIntegerFlatRows<ushort>(source, flat!, destination, validity, levels, gains, parameters,
                        local, start, end, cancellationToken, rowProgress);
                }
            }
        }

        private static double[][] BuildIntegerFlatGains(double[] levels, double[] targets,
            ImagingCorrectionParameters parameters, CancellationToken cancellationToken)
        {
            var gains = new double[targets.Length][];
            for (int channel = 0; channel < gains.Length; channel++)
            {
                double target = targets[channel];
                double[] table = GC.AllocateUninitializedArray<double>(levels.Length);
                for (int code = 0; code < table.Length; code++)
                {
                    if ((code & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                    double normalized = levels[code];
                    table[code] = ValidReference(normalized, normalized, parameters) ? ClampGain(target / normalized, parameters) : -1;
                }
                gains[channel] = table;
            }
            return gains;
        }

        private static void ApplyIntegerFlatRows<T>(AlgorithmImageBuffer source, AlgorithmImageBuffer flat, byte[] destination,
            byte[] validity, double[] levels, double[][] gains, ImagingCorrectionParameters parameters, CorrectionStatistics statistics,
            int firstRow, int endRow, CancellationToken cancellationToken, IProgress<AlgorithmProgress>? progress)
            where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        {
            int sourceChannels = source.Format.Channels();
            int correctedChannels = gains.Length;
            int rowBytes = checked(source.Width * source.Format.BytesPerPixel());
            double peak = levels.Length - 1;
            T fill = T.CreateTruncating(QuantizeIntegerSample(parameters.InvalidReferenceFillNormalized, peak));
            bool fillInvalid = parameters.InvalidReferencePolicy == InvalidReferencePixelPolicy.FillConstant;
            bool rejectInvalid = parameters.InvalidReferencePolicy == InvalidReferencePixelPolicy.RejectInvocation;
            ReadOnlySpan<byte> sourceBytes = source.Data.Span;
            ReadOnlySpan<byte> flatBytes = flat.Data.Span;
            for (int y = firstRow; y < endRow; y++)
            {
                if ((y & 15) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress?.Report(new AlgorithmProgress(0.2 + 0.55 * y / Math.Max(1, source.Height), "imaging-correction.apply"));
                }
                var original = MemoryMarshal.Cast<byte, T>(sourceBytes.Slice(y * source.Stride, rowBytes));
                var reference = MemoryMarshal.Cast<byte, T>(flatBytes.Slice(y * flat.Stride, rowBytes));
                var output = MemoryMarshal.Cast<byte, T>(destination.AsSpan(y * rowBytes, rowBytes));
                var mask = validity.AsSpan(y * source.Width, source.Width);
                for (int index = 0, x = 0; index < output.Length; index += sourceChannels, x++)
                {
                    bool pixelValid = true;
                    for (int channel = 0; channel < correctedChannels; channel++)
                    {
                        int sample = index + channel;
                        double gain = gains[channel][int.CreateChecked(reference[sample])];
                        if (gain < 0)
                        {
                            if (rejectInvalid)
                                throw new InvalidReferenceException("invalid_reference_pixel", InvalidSampleMessage(x, y, channel), "inputs");
                            output[sample] = fillInvalid ? fill : original[sample];
                            pixelValid = false;
                            continue;
                        }

                        double corrected = levels[int.CreateChecked(original[sample])] * gain;
                        if (corrected > 1) statistics.ClippedHighSamples++;
                        output[sample] = T.CreateTruncating(QuantizeIntegerSample(corrected, peak));
                    }
                    if (sourceChannels != correctedChannels)
                        output[index + correctedChannels] = original[index + correctedChannels];
                    if (!pixelValid)
                    {
                        mask[x] = 0;
                        statistics.InvalidOutputPixels++;
                    }
                }
            }
        }

        private static void ApplyBgr48FlatRows(AlgorithmImageBuffer source, AlgorithmImageBuffer flat, byte[] destination,
            byte[] validity, double[] levels, double[][] gains, ImagingCorrectionParameters parameters, CorrectionStatistics statistics,
            int firstRow, int endRow, CancellationToken token, IProgress<AlgorithmProgress>? progress)
        {
            const int channels = 3;
            int samples = source.Width * channels;
            int rowBytes = samples * sizeof(ushort);
            ushort fill = (ushort)QuantizeIntegerSample(parameters.InvalidReferenceFillNormalized, ushort.MaxValue);
            bool fillInvalid = parameters.InvalidReferencePolicy == InvalidReferencePixelPolicy.FillConstant;
            var sourceBytes = source.Data.Span;
            var flatBytes = flat.Data.Span;
            double[] blue = gains[0], green = gains[1], red = gains[2];
            // The existing UInt16 level table has one entry for every possible sample code.
            ref double levelTable = ref MemoryMarshal.GetArrayDataReference(levels);
            long clipped = 0, invalidPixels = 0;
            for (int y = firstRow; y < endRow; y++)
            {
                if ((y & 15) == 0)
                {
                    token.ThrowIfCancellationRequested();
                    progress?.Report(new AlgorithmProgress(0.2 + 0.55 * y / Math.Max(1, source.Height), "imaging-correction.apply"));
                }
                var original = MemoryMarshal.Cast<byte, ushort>(sourceBytes.Slice(y * source.Stride, rowBytes));
                var reference = MemoryMarshal.Cast<byte, ushort>(flatBytes.Slice(y * flat.Stride, rowBytes));
                var output = MemoryMarshal.Cast<byte, ushort>(destination.AsSpan(y * rowBytes, rowBytes));
                var mask = validity.AsSpan(y * source.Width, source.Width);
                int sample = 0;
                for (int x = 0; x < mask.Length; x++, sample += channels)
                {
                    ushort b = original[sample], g = original[sample + 1], r = original[sample + 2];
                    double gainB = blue[reference[sample]], gainG = green[reference[sample + 1]], gainR = red[reference[sample + 2]];
                    bool invalid = (gainB < 0) | (gainG < 0) | (gainR < 0);
                    if (invalid)
                    {
                        output[sample] = gainB < 0 ? (fillInvalid ? fill : b) : ApplyBgr48FlatGain(b, gainB, ref levelTable, ref clipped);
                        output[sample + 1] = gainG < 0 ? (fillInvalid ? fill : g) : ApplyBgr48FlatGain(g, gainG, ref levelTable, ref clipped);
                        output[sample + 2] = gainR < 0 ? (fillInvalid ? fill : r) : ApplyBgr48FlatGain(r, gainR, ref levelTable, ref clipped);
                        mask[x] = 0;
                        invalidPixels++;
                        continue;
                    }

                    output[sample] = ApplyBgr48FlatGain(b, gainB, ref levelTable, ref clipped);
                    output[sample + 1] = ApplyBgr48FlatGain(g, gainG, ref levelTable, ref clipped);
                    output[sample + 2] = ApplyBgr48FlatGain(r, gainR, ref levelTable, ref clipped);
                }
            }
            statistics.InvalidOutputPixels += invalidPixels;
            statistics.ClippedHighSamples += clipped;
        }

        private static ushort ApplyBgr48FlatGain(ushort source, double gain, ref double levelTable, ref long clipped)
        {
            double corrected = Unsafe.Add(ref levelTable, source) * gain;
            if (corrected > 1)
            {
                clipped++;
                return ushort.MaxValue;
            }
            // Valid gains and normalized UInt16 levels are nonnegative.
            return (ushort)Math.Round(corrected * ushort.MaxValue, MidpointRounding.AwayFromZero);
        }

        private static void ApplyRadiometricRows(
            AlgorithmImageBuffer source,
            AlgorithmImageBuffer? dark,
            AlgorithmImageBuffer? flat,
            AlgorithmImageBuffer? shading,
            byte[] destination,
            byte[] validity,
            int correctedChannels,
            ImagingCorrectionParameters parameters,
            double[] flatTargets,
            double shadingTarget,
            CorrectionStatistics statistics,
            int firstRow,
            int endRow,
            CancellationToken cancellationToken,
            IProgress<AlgorithmProgress>? progress)
        {
            int sourceChannels = source.Format.Channels();
            int sampleBits = source.Format.BitsPerChannel();
            int rowBytes = checked(source.Width * sourceChannels * (sampleBits / 8));
            bool copyIntegerRows = (sampleBits is 8 or 16) && dark == null && flat == null && shading == null;
            for (int y = firstRow; y < endRow; y++)
            {
                if ((y & 15) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress?.Report(new AlgorithmProgress(0.2 + 0.55 * y / Math.Max(1, source.Height), "imaging-correction.apply"));
                }
                ReadOnlySpan<byte> sourceRow = source.Data.Span.Slice(y * source.Stride, source.Stride);
                ReadOnlySpan<byte> darkRow = dark == null ? ReadOnlySpan<byte>.Empty : dark.Data.Span.Slice(y * dark.Stride, dark.Stride);
                ReadOnlySpan<byte> flatRow = flat == null ? ReadOnlySpan<byte>.Empty : flat.Data.Span.Slice(y * flat.Stride, flat.Stride);
                ReadOnlySpan<byte> shadingRow = shading == null ? ReadOnlySpan<byte>.Empty : shading.Data.Span.Slice(y * shading.Stride, shading.Stride);
                Span<byte> outputRow = destination.AsSpan(y * rowBytes, rowBytes);
                // With only a bad-pixel map, integer samples round-trip through normalization unchanged.
                if (copyIntegerRows)
                {
                    sourceRow[..rowBytes].CopyTo(outputRow);
                    continue;
                }
                for (int x = 0; x < source.Width; x++)
                {
                    bool pixelValid = true;
                    double shadingGain = 1;
                    if (shading != null)
                    {
                        double responseSum = 0;
                        bool valid = true;
                        for (int channel = 0; channel < correctedChannels; channel++)
                        {
                            int sampleIndex = x * sourceChannels + channel;
                            double raw = ReadSample(shadingRow, sampleBits, sampleIndex);
                            double darkValue = dark == null ? 0 : ReadSample(darkRow, sampleBits, sampleIndex);
                            double response = raw - darkValue;
                            if (!ValidReference(raw, response, parameters)) { valid = false; break; }
                            if (flat != null)
                            {
                                double flatRaw = ReadSample(flatRow, sampleBits, sampleIndex);
                                double flatResponse = flatRaw - darkValue;
                                if (!ValidReference(flatRaw, flatResponse, parameters)) { valid = false; break; }
                                response *= ClampGain(flatTargets[channel] / flatResponse, parameters);
                            }
                            responseSum += response;
                        }
                        if (valid) shadingGain = ClampGain(shadingTarget / (responseSum / correctedChannels), parameters);
                        else pixelValid = false;
                    }

                    for (int channel = 0; channel < sourceChannels; channel++)
                    {
                        int sampleIndex = x * sourceChannels + channel;
                        double original = ReadSample(sourceRow, sampleBits, sampleIndex);
                        double corrected = original;
                        bool valid = double.IsFinite(original);
                        if (channel < correctedChannels && valid)
                        {
                            double darkValue = 0;
                            if (dark != null)
                            {
                                darkValue = ReadSample(darkRow, sampleBits, sampleIndex);
                                if (!ValidDarkReference(darkValue, parameters)) valid = false;
                                else corrected -= darkValue;
                            }
                            if (flat != null && valid)
                            {
                                double flatRaw = ReadSample(flatRow, sampleBits, sampleIndex);
                                double response = flatRaw - darkValue;
                                if (!ValidReference(flatRaw, response, parameters)) valid = false;
                                else corrected *= ClampGain(flatTargets[channel] / response, parameters);
                            }
                            if (shading != null)
                            {
                                if (!pixelValid) valid = false;
                                else corrected *= shadingGain;
                            }
                        }
                        if (!valid) corrected = ResolveInvalid(parameters, original, x, y, channel);
                        if (!TryWriteSample(outputRow, sampleBits, sampleIndex, corrected, parameters.OutputRangePolicy, statistics))
                        {
                            statistics.NonFiniteOutputSamples++;
                            if (valid) corrected = ResolveInvalid(parameters, original, x, y, channel);
                            if (!TryWriteSample(outputRow, sampleBits, sampleIndex, corrected, parameters.OutputRangePolicy, statistics))
                            {
                                // PreserveSource cannot preserve NaN/Infinity. A finite zero is the only
                                // format-independent safe representation; the validity mask and diagnostics
                                // retain the loss instead of publishing a non-finite sample as valid.
                                if (!TryWriteSample(outputRow, sampleBits, sampleIndex, 0, parameters.OutputRangePolicy, statistics))
                                    throw new InvalidReferenceException("invalid_output_sample", InvalidSampleMessage(x, y, channel), "output");
                            }
                            valid = false;
                        }
                        if (!valid) pixelValid = false;
                    }
                    if (!pixelValid)
                    {
                        validity[y * source.Width + x] = 0;
                        statistics.InvalidOutputPixels++;
                    }
                }
            }
        }

        private static long ApplyIntegerDark<T>(
            AlgorithmImageBuffer source,
            AlgorithmImageBuffer dark,
            byte[] destination,
            bool preserveAlpha,
            CancellationToken cancellationToken,
            IProgress<AlgorithmProgress>? progress)
            where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
        {
            // For 8- and 16-bit samples, normalizing, subtracting and rounding back to the
            // original depth gives the exact saturated integer difference.
            int rowBytes = source.Width * source.Format.BytesPerPixel();
            int lanes = Vector256<T>.Count;
            Vector256<T> correctionMask = Vector256<T>.AllBitsSet;
            if (preserveAlpha && Vector256.IsHardwareAccelerated)
            {
                Vector256<T> alphaIndex = Vector256.Create(T.CreateChecked(3));
                correctionMask = ~Vector256.Equals(Vector256<T>.Indices & alphaIndex, alphaIndex);
            }

            long clipped = 0;
            for (int y = 0; y < source.Height; y++)
            {
                if ((y & 15) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress?.Report(new AlgorithmProgress(0.2 + 0.55 * y / source.Height, "imaging-correction.apply"));
                }
                ReadOnlySpan<T> original = MemoryMarshal.Cast<byte, T>(source.Data.Span.Slice(y * source.Stride, rowBytes));
                ReadOnlySpan<T> reference = MemoryMarshal.Cast<byte, T>(dark.Data.Span.Slice(y * dark.Stride, rowBytes));
                Span<T> output = MemoryMarshal.Cast<byte, T>(destination.AsSpan(y * rowBytes, rowBytes));
                int index = 0;
                if (Vector256.IsHardwareAccelerated)
                {
                    ref T originalStart = ref MemoryMarshal.GetReference(original);
                    ref T referenceStart = ref MemoryMarshal.GetReference(reference);
                    ref T outputStart = ref MemoryMarshal.GetReference(output);
                    for (; index <= original.Length - lanes; index += lanes)
                    {
                        Vector256<T> samples = Vector256.LoadUnsafe(ref originalStart, (nuint)index);
                        Vector256<T> offsets = Vector256.LoadUnsafe(ref referenceStart, (nuint)index) & correctionMask;
                        (Vector256.Max(samples, offsets) - offsets).StoreUnsafe(ref outputStart, (nuint)index);
                        clipped += BitOperations.PopCount(Vector256.LessThan(samples, offsets).ExtractMostSignificantBits());
                    }
                }
                for (; index < original.Length; index++)
                {
                    T value = original[index];
                    T offset = preserveAlpha && (index & 3) == 3 ? T.Zero : reference[index];
                    if (value < offset)
                    {
                        output[index] = T.Zero;
                        clipped++;
                    }
                    else
                    {
                        output[index] = value - offset;
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new AlgorithmProgress(0.75, "imaging-correction.apply"));
            return clipped;
        }

        private static void ApplyBadPixels(
            AlgorithmImageBuffer source,
            AlgorithmImageBuffer badMap,
            byte[] destination,
            byte[] validity,
            int correctedChannels,
            ImagingCorrectionParameters parameters,
            CorrectionStatistics statistics,
            CancellationToken cancellationToken,
            IProgress<AlgorithmProgress>? progress)
        {
            int channels = source.Format.Channels();
            int sampleBits = source.Format.BitsPerChannel();
            int rowBytes = checked(source.Width * channels * (sampleBits / 8));
            double threshold = parameters.BadPixelThresholdNormalized;
            // Compare normalized byte codes once to preserve the strict threshold at code boundaries.
            int firstMarkedValue = 0;
            while (firstMarkedValue <= byte.MaxValue && firstMarkedValue / 255d <= threshold)
                firstMarkedValue++;

            // The original neighbor comparison excludes no samples when the threshold is NaN.
            int firstInvalidNeighbor = double.IsNaN(threshold) ? byte.MaxValue + 1 : firstMarkedValue;
            int radius = parameters.BadPixelRadius;
            int diameter = radius * 2 + 1;
            List<double> neighborhood = new(diameter * diameter);
            int[] neighborSamples = new int[diameter * diameter];
            ReadOnlySpan<byte> map = badMap.Data.Span;
            for (int y = 0; y < source.Height; y++)
            {
                if ((y & 15) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress?.Report(new AlgorithmProgress(0.76 + 0.18 * y / Math.Max(1, source.Height), "imaging-correction.bad-pixels"));
                }
                if (firstMarkedValue > byte.MaxValue) continue;
                int neighborTop = Math.Max(0, y - radius);
                int neighborBottom = y + Math.Min(radius, source.Height - 1 - y);
                ReadOnlySpan<byte> mapRow = map.Slice(y * badMap.Stride, source.Width);
                for (int x = 0; x < source.Width; x++)
                {
                    if (mapRow[x] < firstMarkedValue)
                    {
                        int next = mapRow[(x + 1)..].IndexOfAnyInRange((byte)firstMarkedValue, byte.MaxValue);
                        if (next < 0) break;
                        x += next + 1;
                    }
                    statistics.BadPixelsMarked++;
                    int neighborCount = 0;
                    int neighborLeft = Math.Max(0, x - radius);
                    int neighborRight = x + Math.Min(radius, source.Width - 1 - x);
                    for (int neighborY = neighborTop; neighborY <= neighborBottom; neighborY++)
                    {
                        ReadOnlySpan<byte> neighborMap = map.Slice(neighborY * badMap.Stride, source.Width);
                        int neighborRow = neighborY * source.Width;
                        for (int neighborX = neighborLeft; neighborX <= neighborRight; neighborX++)
                        {
                            if (neighborX == x && neighborY == y) continue;
                            if (neighborMap[neighborX] >= firstInvalidNeighbor) continue;
                            int neighborPixel = neighborRow + neighborX;
                            if (validity[neighborPixel] == 0) continue;
                            neighborSamples[neighborCount++] = neighborPixel * channels;
                        }
                    }

                    bool resolved = neighborCount != 0;
                    for (int channel = 0; resolved && channel < correctedChannels; channel++)
                    {
                        neighborhood.Clear();
                        foreach (int sample in neighborSamples.AsSpan(0, neighborCount))
                            neighborhood.Add(ReadSample(destination, sampleBits, sample + channel));
                        neighborhood.Sort();
                        int middle = neighborhood.Count / 2;
                        double median = neighborhood.Count % 2 == 0
                            ? (neighborhood[middle - 1] + neighborhood[middle]) / 2
                            : neighborhood[middle];
                        Span<byte> targetRow = destination.AsSpan(y * rowBytes, rowBytes);
                        WriteSample(targetRow, sampleBits, x * channels + channel, median, parameters.OutputRangePolicy, statistics);
                    }
                    if (resolved)
                    {
                        statistics.BadPixelsCorrected++;
                        validity[y * source.Width + x] = byte.MaxValue;
                    }
                    else
                    {
                        statistics.BadPixelsUnresolved++;
                        validity[y * source.Width + x] = 0;
                        if (parameters.InvalidReferencePolicy == InvalidReferencePixelPolicy.RejectInvocation)
                            throw new InvalidReferenceException("bad_pixel_unresolved", $"Bad pixel ({x}, {y}) has no valid neighbor within radius {parameters.BadPixelRadius}.", "inputs.bad-pixel-map");
                        Span<byte> targetRow = destination.AsSpan(y * rowBytes, rowBytes);
                        ReadOnlySpan<byte> sourceRow = source.Data.Span.Slice(y * source.Stride, source.Stride);
                        for (int channel = 0; channel < correctedChannels; channel++)
                        {
                            double value = parameters.InvalidReferencePolicy == InvalidReferencePixelPolicy.FillConstant
                                ? parameters.InvalidReferenceFillNormalized
                                : ReadSample(sourceRow, sampleBits, x * channels + channel);
                            WriteSample(targetRow, sampleBits, x * channels + channel, value, parameters.OutputRangePolicy, statistics);
                        }
                    }
                }
            }
        }

        private static bool ValidReference(double raw, double response, ImagingCorrectionParameters parameters)
            => double.IsFinite(raw) && double.IsFinite(response)
                && response > parameters.ReferenceZeroThresholdNormalized
                && (!parameters.RejectSaturatedReferencePixels || raw < parameters.ReferenceSaturationThresholdNormalized);

        private static bool ValidDarkReference(double value, ImagingCorrectionParameters parameters)
            => double.IsFinite(value)
                && (!parameters.RejectSaturatedReferencePixels || value < parameters.ReferenceSaturationThresholdNormalized);

        private static double ClampGain(double value, ImagingCorrectionParameters parameters)
            => Math.Clamp(value, parameters.MinimumGain, parameters.MaximumGain);

        private static string InvalidSampleMessage(int x, int y, int channel)
            => $"Invalid source/reference or non-representable output sample at ({x}, {y}), channel {channel}.";

        private static double ResolveInvalid(ImagingCorrectionParameters parameters, double original, int x, int y, int channel)
            => parameters.InvalidReferencePolicy switch
            {
                InvalidReferencePixelPolicy.RejectInvocation => throw new InvalidReferenceException("invalid_reference_pixel", InvalidSampleMessage(x, y, channel), "inputs"),
                InvalidReferencePixelPolicy.FillConstant => parameters.InvalidReferenceFillNormalized,
                _ => original,
            };

        private static double ReadSample(ReadOnlySpan<byte> row, int sampleBits, int sampleIndex)
        {
            return sampleBits switch
            {
                8 => row[sampleIndex] / 255d,
                16 => BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(sampleIndex * 2, 2)) / 65535d,
                32 => BinaryPrimitives.ReadSingleLittleEndian(row.Slice(sampleIndex * 4, 4)),
                _ => throw new ArgumentOutOfRangeException(nameof(sampleBits)),
            };
        }

        private static void WriteSample(
            Span<byte> row,
            int sampleBits,
            int sampleIndex,
            double value,
            ImagingCorrectionOutputRangePolicy rangePolicy,
            CorrectionStatistics statistics)
        {
            if (!TryWriteSample(row, sampleBits, sampleIndex, value, rangePolicy, statistics))
                throw new InvalidReferenceException("invalid_output_sample", "The correction produced a sample that cannot be represented by the target format.", "output");
        }

        private static bool TryWriteSample(
            Span<byte> row,
            int sampleBits,
            int sampleIndex,
            double value,
            ImagingCorrectionOutputRangePolicy rangePolicy,
            CorrectionStatistics statistics)
        {
            if (!double.IsFinite(value)) return false;
            if (sampleBits == 32)
            {
                if (rangePolicy == ImagingCorrectionOutputRangePolicy.ClampToNominalRange)
                {
                    if (value < 0) statistics.ClippedLowSamples++;
                    if (value > 1) statistics.ClippedHighSamples++;
                    value = Math.Clamp(value, 0, 1);
                }
                else if (value is < -float.MaxValue or > float.MaxValue)
                {
                    return false;
                }
                float single = (float)value;
                if (!float.IsFinite(single)) return false;
                BinaryPrimitives.WriteSingleLittleEndian(row.Slice(sampleIndex * 4, 4), single);
                return true;
            }
            double peak = sampleBits == 8 ? byte.MaxValue : ushort.MaxValue;
            if (value < 0) statistics.ClippedLowSamples++;
            if (value > 1) statistics.ClippedHighSamples++;
            ulong integer = QuantizeIntegerSample(value, peak);
            if (sampleBits == 8) row[sampleIndex] = (byte)integer;
            else BinaryPrimitives.WriteUInt16LittleEndian(row.Slice(sampleIndex * 2, 2), (ushort)integer);
            return true;
        }

        private static ulong QuantizeIntegerSample(double value, double peak)
            => (ulong)Math.Round(Math.Clamp(value, 0, 1) * peak, MidpointRounding.AwayFromZero);

        private static IReadOnlyDictionary<string, string> BuildImageMetadata(
            AlgorithmExecutionContext context,
            ImagingCorrectionParameters parameters,
            IReadOnlyDictionary<string, AlgorithmInput> inputs)
            => new Dictionary<string, string>
            {
                ["calibrationSource"] = parameters.CalibrationSource,
                ["calibrationVersion"] = parameters.CalibrationVersion,
                ["calibrationChecksum"] = parameters.CalibrationChecksum,
                ["presetId"] = context.Invocation.PresetId ?? string.Empty,
                ["referenceCount"] = (inputs.Count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            };

        private static AlgorithmMeasurementArtifact BuildMeasurements(
            AlgorithmImageBuffer source,
            ImagingCorrectionParameters parameters,
            StageStatistics dark,
            StageStatistics flat,
            StageStatistics shading,
            CorrectionStatistics correction,
            long validPixels)
        {
            long totalPixels = (long)source.Width * source.Height;
            return new AlgorithmMeasurementArtifact("imaging-correction-summary",
            [
                new("imaging-correction.valid_pixel_count", validPixels, "px"),
                new("imaging-correction.invalid_pixel_count", totalPixels - validPixels, "px"),
                new("imaging-correction.valid_fraction", validPixels / (double)totalPixels, "ratio"),
                new("imaging-correction.dark_valid_fraction", dark.ValidFraction, "ratio"),
                new("imaging-correction.flat_valid_fraction", flat.ValidFraction, "ratio"),
                new("imaging-correction.shading_valid_fraction", shading.ValidFraction, "ratio"),
                new("imaging-correction.dark_valid_sample_fraction", dark.ValidSampleFraction, "ratio"),
                new("imaging-correction.flat_valid_sample_fraction", flat.ValidSampleFraction, "ratio"),
                new("imaging-correction.shading_valid_sample_fraction", shading.ValidSampleFraction, "ratio"),
                new("imaging-correction.bad_pixels_marked", correction.BadPixelsMarked, "px"),
                new("imaging-correction.bad_pixels_corrected", correction.BadPixelsCorrected, "px"),
                new("imaging-correction.bad_pixels_unresolved", correction.BadPixelsUnresolved, "px"),
                new("imaging-correction.clipped_low_samples", correction.ClippedLowSamples, "sample"),
                new("imaging-correction.clipped_high_samples", correction.ClippedHighSamples, "sample"),
                new("imaging-correction.non_finite_output_sample_count", correction.NonFiniteOutputSamples, "sample"),
                new("imaging-correction.alpha_corrected", parameters.CorrectAlpha ? 1 : 0, "boolean"),
            ]);
        }

        private static AlgorithmTableArtifact BuildStageTable(
            StageStatistics dark,
            StageStatistics flat,
            StageStatistics shading)
        {
            StageStatistics[] stages = [dark, flat, shading];
            IReadOnlyDictionary<string, JsonElement>[] rows = stages.Select(stage =>
                (IReadOnlyDictionary<string, JsonElement>)new Dictionary<string, JsonElement>
                {
                    ["Stage"] = AlgorithmJson.ToElement(stage.Name),
                    ["Enabled"] = AlgorithmJson.ToElement(stage.Enabled),
                    ["ValidPixels"] = AlgorithmJson.ToElement(stage.ValidPixels),
                    ["InvalidPixels"] = AlgorithmJson.ToElement(stage.InvalidPixels),
                    ["ValidSamples"] = AlgorithmJson.ToElement(stage.ValidSamples),
                    ["InvalidSamples"] = AlgorithmJson.ToElement(stage.InvalidSamples),
                    ["ValidFraction"] = AlgorithmJson.ToElement(stage.ValidFraction),
                    ["ValidSampleFraction"] = AlgorithmJson.ToElement(stage.ValidSampleFraction),
                    ["Target0"] = AlgorithmJson.ToElement(stage.Targets.ElementAtOrDefault(0)),
                    ["Target1"] = AlgorithmJson.ToElement(stage.Targets.ElementAtOrDefault(1)),
                    ["Target2"] = AlgorithmJson.ToElement(stage.Targets.ElementAtOrDefault(2)),
                    ["Target3"] = AlgorithmJson.ToElement(stage.Targets.ElementAtOrDefault(3)),
                }).ToArray();
            return new AlgorithmTableArtifact("imaging-correction-stages",
            [
                new("Stage", "string"), new("Enabled", "boolean"), new("ValidPixels", "integer"), new("InvalidPixels", "integer"),
                new("ValidSamples", "integer"), new("InvalidSamples", "integer"), new("ValidFraction", "number", "ratio"),
                new("ValidSampleFraction", "number", "ratio"),
                new("Target0", "number"), new("Target1", "number"), new("Target2", "number"), new("Target3", "number"),
            ], rows);
        }

        private static AlgorithmTableArtifact BuildProvenanceTable(IReadOnlyDictionary<string, AlgorithmInput> inputs)
        {
            IReadOnlyDictionary<string, JsonElement>[] rows = inputs.Values.OrderBy(value => value.Name, StringComparer.Ordinal).Select(value =>
                (IReadOnlyDictionary<string, JsonElement>)new Dictionary<string, JsonElement>
                {
                    ["Role"] = AlgorithmJson.ToElement(value.Name),
                    ["Uri"] = AlgorithmJson.ToElement(value.SourceUri ?? string.Empty),
                    ["Revision"] = AlgorithmJson.ToElement(value.SourceRevision ?? string.Empty),
                    ["Checksum"] = AlgorithmJson.ToElement(value.Checksum ?? string.Empty),
                    ["ColorSpace"] = AlgorithmJson.ToElement(value.ColorSpace ?? string.Empty),
                    ["Format"] = AlgorithmJson.ToElement(value.Image.Format.ToString()),
                }).ToArray();
            return new AlgorithmTableArtifact("imaging-correction-provenance",
                [new("Role", "string"), new("Uri", "string"), new("Revision", "string"), new("Checksum", "string"), new("ColorSpace", "string"), new("Format", "string")], rows);
        }

        private static AlgorithmExecutionDiagnostics BuildDiagnostics(
            ImagingCorrectionParameters parameters,
            StageStatistics dark,
            StageStatistics flat,
            StageStatistics shading,
            CorrectionStatistics correction)
        {
            List<AlgorithmDiagnosticMessage> messages = new();
            if (!dark.Enabled && !flat.Enabled && !shading.Enabled && !parameters.EnableBadPixelCorrection)
                messages.Add(new("imaging_correction_identity", "No correction stage was enabled; the source was copied unchanged.", "info"));
            foreach (StageStatistics stage in new[] { dark, flat, shading })
                if (stage.Enabled && stage.InvalidSamples > 0)
                    messages.Add(new("imaging_correction_invalid_reference_samples", $"Stage '{stage.Name}' contains {stage.InvalidSamples} invalid reference samples handled by {parameters.InvalidReferencePolicy}.", "warning"));
            if (correction.BadPixelsUnresolved > 0)
                messages.Add(new("imaging_correction_unresolved_bad_pixels", $"{correction.BadPixelsUnresolved} bad pixels could not be resolved from the configured neighborhood.", "warning"));
            if (correction.NonFiniteOutputSamples > 0)
                messages.Add(new("imaging_correction_non_finite_output", $"{correction.NonFiniteOutputSamples} output samples were not finite or representable by the target format and were marked invalid.", "warning"));
            return new AlgorithmExecutionDiagnostics { Messages = messages };
        }

        private static object StageData(StageStatistics stage) => new
        {
            name = stage.Name,
            stage.Enabled,
            stage.ValidPixels,
            stage.InvalidPixels,
            stage.ValidSamples,
            stage.InvalidSamples,
            stage.ValidFraction,
            stage.ValidSampleFraction,
            targets = stage.Targets,
        };

        private static AlgorithmResult Failure(
            AlgorithmExecutionContext context,
            string code,
            string message,
            string? path,
            IReadOnlyDictionary<string, string>? details = null)
            => new()
            {
                InvocationId = context.Invocation.InvocationId,
                AlgorithmId = context.Descriptor.Id,
                AlgorithmVersion = context.Descriptor.Version,
                Status = AlgorithmResultStatus.Failed,
                Failures = [new AlgorithmFailure(code, message, path, details)],
            };

        private sealed record StageStatistics(
            string Name,
            bool Enabled,
            long ValidPixels,
            long InvalidPixels,
            long ValidSamples,
            long InvalidSamples,
            double[] Targets)
        {
            public double ValidFraction => !Enabled || ValidPixels + InvalidPixels == 0 ? 1 : ValidPixels / (double)(ValidPixels + InvalidPixels);
            public double ValidSampleFraction => !Enabled || ValidSamples + InvalidSamples == 0 ? 1 : ValidSamples / (double)(ValidSamples + InvalidSamples);

            public static StageStatistics Disabled(string name, int channels) => new(name, false, 0, 0, 0, 0, new double[channels]);
        }

        private sealed class CorrectionStatistics
        {
            public long InvalidOutputPixels;
            public long BadPixelsMarked;
            public long BadPixelsCorrected;
            public long BadPixelsUnresolved;
            public long ClippedLowSamples;
            public long ClippedHighSamples;
            public long NonFiniteOutputSamples;
        }

        private sealed class InvalidReferenceException(string code, string message, string path) : Exception(message)
        {
            public string Code { get; } = code;
            public string Path { get; } = path;
        }
    }
}
