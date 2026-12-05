using ColorVision.Algorithms;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.ImageEditor.Algorithms
{
    /// <summary>Deterministic, precision-preserving two-input comparison for identically encoded images.</summary>
    public sealed class ImageComparisonAlgorithmProvider : IImageAlgorithmProvider, IAlgorithmDescriptorSupport
    {
        private const string ResultSchema = "colorvision.analysis.image-comparison/v2";
        internal const long MaximumRetainedOutputBytes = 192L * 1024 * 1024;
        private static readonly HashSet<AlgorithmImageFormat> Formats = Enum.GetValues<AlgorithmImageFormat>().ToHashSet();

        public AlgorithmProviderMetadata Metadata { get; } = new(
            "colorvision.image-comparison.cpu",
            "ColorVision Image Comparison CPU",
            AlgorithmProviderKind.Cpu,
            AlgorithmExecutionPlane.Local,
            110,
            AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local
                | AlgorithmHostCapabilities.Deterministic | AlgorithmHostCapabilities.MultiInput
                | AlgorithmHostCapabilities.Roi,
            Formats,
            "1.0.0");

        public bool CanExecuteDescriptor(AlgorithmDescriptor descriptor, out string? reason)
        {
            return StandardAlgorithmAdapterContract.IsCanonicalProviderContract(descriptor, StandardAlgorithmIds.ImageComparison, out reason);
        }

        public bool CanExecute(AlgorithmDescriptor descriptor, IReadOnlyList<AlgorithmInput> inputs, out string? reason)
        {
            bool supported = descriptor.Id == StandardAlgorithmIds.ImageComparison
                && inputs.Count == 2
                && inputs.All(input => Formats.Contains(input.Image.Format));
            reason = supported ? null : "algorithm_input_or_format_not_implemented";
            return supported;
        }

        public ValueTask<AlgorithmResult> ExecuteAsync(AlgorithmExecutionContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AlgorithmInput[] references = context.Inputs.Where(input => string.Equals(input.Name, "reference", StringComparison.OrdinalIgnoreCase)).ToArray();
            AlgorithmInput[] candidates = context.Inputs.Where(input => string.Equals(input.Name, "candidate", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (references.Length != 1 || candidates.Length != 1)
                return ValueTask.FromResult(Failure(context, "invalid_input_names", "Exactly one 'reference' and one 'candidate' input are required.", "inputs"));
            AlgorithmInput referenceInput = references[0];
            AlgorithmInput candidateInput = candidates[0];
            AlgorithmImageBuffer reference = referenceInput.Image;
            AlgorithmImageBuffer candidate = candidateInput.Image;
            if (reference.Width != candidate.Width || reference.Height != candidate.Height)
            {
                return ValueTask.FromResult(Failure(context, "dimension_mismatch",
                    $"Reference is {reference.Width}x{reference.Height}; candidate is {candidate.Width}x{candidate.Height}.", "inputs"));
            }
            if (reference.Format != candidate.Format)
            {
                return ValueTask.FromResult(Failure(context, "format_mismatch",
                    $"Reference format {reference.Format} does not match candidate format {candidate.Format}; implicit bit-depth or channel conversion is forbidden.", "inputs"));
            }
            if (string.IsNullOrWhiteSpace(referenceInput.ColorSpace) || string.IsNullOrWhiteSpace(candidateInput.ColorSpace))
                return ValueTask.FromResult(Failure(context, "color_space_unspecified", "Both inputs require an explicit encoded color-space label.", "inputs"));
            if (!string.Equals(referenceInput.ColorSpace, candidateInput.ColorSpace, StringComparison.OrdinalIgnoreCase))
            {
                return ValueTask.FromResult(Failure(context, "color_space_mismatch",
                    $"Reference color space '{referenceInput.ColorSpace}' does not match candidate color space '{candidateInput.ColorSpace}'; implicit conversion is forbidden.", "inputs"));
            }

            ImageComparisonParameters parameters = (ImageComparisonParameters)context.Parameters;
            if (context.Invocation.Roi is not null and not RectangleAlgorithmRoi and not CircleAlgorithmRoi and not PolygonAlgorithmRoi)
                return ValueTask.FromResult(Failure(context, "comparison_roi_unsupported", "Image comparison supports rectangle, circle and polygon ROI only.", "roi"));
            AlgorithmPixelRoi region = context.Invocation.Roi == null
                ? AlgorithmPixelRoi.WholeImage(reference)
                : AlgorithmPixelRoi.Create(context.Invocation.Roi, reference);
            if (region.IsEmpty)
                return ValueTask.FromResult(Failure(context, "comparison_roi_empty", "The comparison ROI contains no reference pixel centers after clipping.", "roi"));
            if (!ImageComparisonOutputPlan.TryResolve(context.Invocation, out ImageComparisonArtifactOutputs requestedOutputs, out string? outputPlanReason))
                return ValueTask.FromResult(Failure(context, "comparison_output_plan_invalid", outputPlanReason!, "metadata"));

            cancellationToken.ThrowIfCancellationRequested();
            int channels = reference.Format.Channels();
            int bytesPerChannel = reference.Format.BitsPerChannel() / 8;
            int pixelBytes = channels * bytesPerChannel;
            int exactStride = checked(reference.Width * pixelBytes);
            AlgorithmImageFormat signedFormat = SignedFormat(channels);
            int signedStride = checked(reference.Width * signedFormat.BytesPerPixel());
            int visualStride = checked(reference.Width * 3);
            long exactBytes = checked((long)exactStride * reference.Height);
            long signedBytes = checked((long)signedStride * reference.Height);
            long visualBytes = checked((long)visualStride * reference.Height);
            long retainedOutputBytes = EstimateRetainedOutputBytes(requestedOutputs, exactBytes, signedBytes, visualBytes);
            if (retainedOutputBytes > MaximumRetainedOutputBytes
                || RequestedArrayExceedsRuntimeLimit(requestedOutputs, exactBytes, signedBytes, visualBytes))
            {
                return ValueTask.FromResult(Failure(
                    context,
                    "comparison_output_budget_exceeded",
                    $"Requested comparison image artifacts require {retainedOutputBytes.ToString(CultureInfo.InvariantCulture)} bytes; "
                        + $"the retained-output budget is {MaximumRetainedOutputBytes.ToString(CultureInfo.InvariantCulture)} bytes.",
                    "metadata"));
            }

            context.Progress?.Report(new AlgorithmProgress(0.04, "comparison.prepare", "Allocating requested comparison artifacts"));
            byte[]? absoluteData = Has(requestedOutputs, ImageComparisonArtifactOutputs.AbsoluteDifference)
                ? AllocateOutput(exactBytes, cancellationToken)
                : null;
            byte[]? signedData = Has(requestedOutputs, ImageComparisonArtifactOutputs.SignedDifference)
                ? AllocateOutput(signedBytes, cancellationToken)
                : null;
            byte[]? absoluteVisualData = Has(requestedOutputs, ImageComparisonArtifactOutputs.AbsoluteVisualization)
                ? AllocateOutput(visualBytes, cancellationToken)
                : null;
            byte[]? signedVisualData = Has(requestedOutputs, ImageComparisonArtifactOutputs.SignedVisualization)
                ? AllocateOutput(visualBytes, cancellationToken)
                : null;
            byte[]? heatmapData = Has(requestedOutputs, ImageComparisonArtifactOutputs.Heatmap)
                ? AllocateOutput(visualBytes, cancellationToken)
                : null;
            ChannelMetrics[] perChannel = Enumerable.Range(0, channels).Select(_ => new ChannelMetrics()).ToArray();
            ChannelMetrics aggregate = new();
            bool isFloat = reference.Format.IsFloatingPoint();
            double nominalPeak = isFloat ? parameters.FloatPeakValue : bytesPerChannel == 1 ? byte.MaxValue : ushort.MaxValue;
            double displayMaximum = parameters.HeatmapMaximum > 0 ? parameters.HeatmapMaximum : nominalPeak;
            ReadOnlySpan<byte> left = reference.Data.Span;
            ReadOnlySpan<byte> right = candidate.Data.Span;
            Span<double> differences = stackalloc double[4];
            long floatArtifactOverflowCount = 0;
            bool metricsOnly = requestedOutputs == ImageComparisonArtifactOutputs.None;
            bool writeDifferenceVisual = absoluteVisualData != null || signedVisualData != null;
            bool trackArtifactOverflow = isFloat && signedData != null;
            // Amortize the larger UInt16 tables over megapixel visualizations.
            bool useWordVisualTables = bytesPerChannel == 2 && (long)reference.Width * reference.Height >= 1_048_576;
            int differenceColorBias = useWordVisualTables ? ushort.MaxValue : byte.MaxValue;
            bool useIntegerVisualTables = bytesPerChannel == 1 || useWordVisualTables;
            int differenceColorCount = 2 * differenceColorBias + 1;
            int heatmapColorCount = differenceColorBias + 1;
            using IMemoryOwner<ushort>? rentedDifferenceColors = useWordVisualTables && writeDifferenceVisual
                ? MemoryPool<ushort>.Shared.Rent(differenceColorCount)
                : null;
            using IMemoryOwner<uint>? rentedHeatmapColors = useWordVisualTables && heatmapData != null
                ? MemoryPool<uint>.Shared.Rent(heatmapColorCount)
                : null;
            Span<ushort> differenceColors = useIntegerVisualTables && writeDifferenceVisual
                ? rentedDifferenceColors == null ? stackalloc ushort[2 * byte.MaxValue + 1] : rentedDifferenceColors.Memory.Span[..differenceColorCount]
                : [];
            Span<uint> heatmapColors = useIntegerVisualTables && heatmapData != null
                ? rentedHeatmapColors == null ? stackalloc uint[byte.MaxValue + 1] : rentedHeatmapColors.Memory.Span[..heatmapColorCount]
                : [];
            for (int i = 0; i < differenceColors.Length; i++)
            {
                if (useWordVisualTables && (i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                int difference = i - differenceColorBias;
                differenceColors[i] = (ushort)(VisualChannel(difference, displayMaximum, false)
                    | VisualChannel(difference, displayMaximum, true) << 8);
            }
            for (int i = 0; i < heatmapColors.Length; i++)
            {
                if (useWordVisualTables && (i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                heatmapColors[i] = HeatmapColor(i, displayMaximum);
            }
            int comparedChannelCount = channels == 4 && !parameters.IncludeAlphaInMetrics ? 3 : channels;
            int scannedChannelCount = metricsOnly ? comparedChannelCount : channels;
            var samplingBounds = region.GetSamplingBounds(reference);
            if ((long)reference.Width * reference.Height >= 32 * 1024)
            {
                // Reuse membership throughout pixel metrics, SSIM and alignment. Prepare
                // the tolerance-expanded bounds while leaving requested geometry intact.
                region = region.WithCircleScanlines(cancellationToken, samplingBounds).WithPolygonScanlines(cancellationToken, samplingBounds);
            }
            int minimumX = metricsOnly ? samplingBounds.MinimumX : 0;
            int minimumY = metricsOnly ? samplingBounds.MinimumY : 0;
            int maximumXExclusive = metricsOnly ? samplingBounds.MaximumXExclusive : reference.Width;
            int maximumYExclusive = metricsOnly ? samplingBounds.MaximumYExclusive : reference.Height;
            bool coversScan = region.Geometry.Kind == AlgorithmGeometryKind.Rectangle
                && region.Contains(minimumX, minimumY)
                && region.Contains(maximumXExclusive - 1, maximumYExclusive - 1);

            if (metricsOnly && coversScan && bytesPerChannel == 2 && channels is 1 or 3
                && Avx2.IsSupported && Ssse3.IsSupported && BitConverter.IsLittleEndian
                && maximumXExclusive - minimumX >= 128
                && (long)(maximumXExclusive - minimumX) * (maximumYExclusive - minimumY) >= 262_144)
            {
                ScanWordMetrics(reference, candidate, minimumX, minimumY, maximumXExclusive, maximumYExclusive,
                    perChannel, cancellationToken, context.Progress);
            }
            else if (!metricsOnly && reference.Format == AlgorithmImageFormat.Bgr48 && useWordVisualTables
                && BitConverter.IsLittleEndian)
            {
                ScanBgr48Artifacts(reference, candidate, region, coversScan, perChannel,
                    absoluteData, signedData, absoluteVisualData, signedVisualData, heatmapData,
                    rentedDifferenceColors?.Memory ?? Memory<ushort>.Empty,
                    rentedHeatmapColors?.Memory ?? Memory<uint>.Empty,
                    cancellationToken, context.Progress);
            }
            else
            {
                for (int y = minimumY; y < maximumYExclusive; y++)
                {
                    if (y == minimumY || (y & 15) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        context.Progress?.Report(new AlgorithmProgress(0.05 + 0.75 * y / Math.Max(1, reference.Height), "comparison.scan"));
                    }
                    int referenceRow = y * reference.Stride;
                    int candidateRow = y * candidate.Stride;
                    int absoluteRow = y * exactStride;
                    int signedRow = y * signedStride;
                    int visualRow = y * visualStride;
                    for (int x = minimumX; x < maximumXExclusive; x++)
                    {
                        bool inRegion = coversScan || region.Contains(x, y);
                        if (metricsOnly && !inRegion) continue;
                        bool displayInvalid = false;
                        bool heatmapInvalid = false;
                        double pixelMaximum = 0;
                        int pixelOffset = x * pixelBytes;
                        int signedPixelOffset = x * channels * sizeof(float);
                        for (int channel = 0; channel < scannedChannelCount; channel++)
                        {
                            int sampleOffset = pixelOffset + channel * bytesPerChannel;
                            double leftValue = ReadSample(left, referenceRow + sampleOffset, bytesPerChannel);
                            double rightValue = ReadSample(right, candidateRow + sampleOffset, bytesPerChannel);
                            double difference = leftValue - rightValue;
                            bool finite = !isFloat || double.IsFinite(difference);
                            if (writeDifferenceVisual)
                            {
                                differences[channel] = difference;
                                displayInvalid |= !finite;
                            }
                            double absolute = Math.Abs(difference);
                            if (trackArtifactOverflow && finite && absolute > float.MaxValue)
                            {
                                floatArtifactOverflowCount++;
                            }
                            if (absoluteData != null)
                                WriteAbsolute(absoluteData, absoluteRow + sampleOffset, bytesPerChannel, absolute);
                            if (signedData != null)
                                BinaryPrimitives.WriteSingleLittleEndian(signedData.AsSpan(signedRow + signedPixelOffset + channel * sizeof(float), sizeof(float)), (float)difference);

                            if (channel >= comparedChannelCount || !inRegion) continue;
                            if (!isFloat)
                            {
                                perChannel[channel].AddInteger((uint)absolute);
                            }
                            else if (finite)
                            {
                                perChannel[channel].AddFloat(difference, absolute);
                                aggregate.AddFloat(difference, absolute);
                            }
                            else
                            {
                                perChannel[channel].AddInvalid();
                                aggregate.AddInvalid();
                                heatmapInvalid = true;
                                continue;
                            }
                            if (heatmapData != null) pixelMaximum = Math.Max(pixelMaximum, absolute);
                        }
                        if (absoluteVisualData != null)
                        {
                            if (useIntegerVisualTables)
                                WriteIntegerVisualPixel(absoluteVisualData, visualRow + x * 3, differences, channels, differenceColors, differenceColorBias, 0);
                            else
                                WriteVisualPixel(absoluteVisualData, visualRow + x * 3, differences, channels, displayMaximum, false, displayInvalid);
                        }
                        if (signedVisualData != null)
                        {
                            if (useIntegerVisualTables)
                                WriteIntegerVisualPixel(signedVisualData, visualRow + x * 3, differences, channels, differenceColors, differenceColorBias, 8);
                            else
                                WriteVisualPixel(signedVisualData, visualRow + x * 3, differences, channels, displayMaximum, true, displayInvalid);
                        }
                        if (heatmapData != null)
                        {
                            if (useIntegerVisualTables)
                                WritePackedColor(heatmapData, visualRow + x * 3, inRegion ? heatmapColors[(int)pixelMaximum] : 0);
                            else
                                WriteHeatmapPixel(heatmapData, visualRow + x * 3, pixelMaximum, displayMaximum, inRegion, heatmapInvalid);
                        }
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!isFloat)
            {
                for (int channel = 0; channel < comparedChannelCount; channel++)
                    aggregate.MergeIntegers(perChannel[channel]);
            }
            if (aggregate.Count == 0)
                return ValueTask.FromResult(Failure(context, "no_finite_samples", "The two inputs contain no finite sample pairs in the selected channels.", "inputs"));

            Span<long> identicalIntegerSampleCounts = stackalloc long[comparedChannelCount];
            for (int channel = 0; channel < comparedChannelCount; channel++)
            {
                ChannelMetrics metrics = perChannel[channel];
                identicalIntegerSampleCounts[channel] = !isFloat && metrics.MaximumAbsoluteDifference == 0 ? metrics.Count : 0;
            }
            ImageComparisonQualityResult quality = ImageComparisonQualityAnalyzer.Analyze(
                reference, candidate, region, parameters, identicalIntegerSampleCounts, cancellationToken, context.Progress);
            context.Progress?.Report(new AlgorithmProgress(0.96, "comparison.artifacts", "Building metrics and images"));
            List<AlgorithmArtifact> artifacts = new();
            try
            {
                if (absoluteData != null)
                    artifacts.Add(new AlgorithmImageArtifact("absolute-difference", "absolute-difference",
                        new AlgorithmImageBuffer(reference.Width, reference.Height, exactStride, reference.Format, absoluteData, reference.DpiX, reference.DpiY),
                        ExactMetadata(reference, candidate, "absolute")));
                if (signedData != null)
                    artifacts.Add(new AlgorithmImageArtifact("signed-difference", "signed-difference",
                        new AlgorithmImageBuffer(reference.Width, reference.Height, signedStride, signedFormat, signedData, reference.DpiX, reference.DpiY),
                        ExactMetadata(reference, candidate, "reference-minus-candidate")));
                if (absoluteVisualData != null)
                    artifacts.Add(new AlgorithmImageArtifact("absolute-difference-visualization", "visualization",
                        new AlgorithmImageBuffer(reference.Width, reference.Height, visualStride, AlgorithmImageFormat.Bgr24, absoluteVisualData, reference.DpiX, reference.DpiY),
                        DisplayMetadata(displayMaximum, "absolute")));
                if (signedVisualData != null)
                    artifacts.Add(new AlgorithmImageArtifact("signed-difference-visualization", "visualization",
                        new AlgorithmImageBuffer(reference.Width, reference.Height, visualStride, AlgorithmImageFormat.Bgr24, signedVisualData, reference.DpiX, reference.DpiY),
                        DisplayMetadata(displayMaximum, "signed-midpoint")));
                if (heatmapData != null)
                    artifacts.Add(new AlgorithmImageArtifact("difference-heatmap", "heatmap",
                        new AlgorithmImageBuffer(reference.Width, reference.Height, visualStride, AlgorithmImageFormat.Bgr24, heatmapData, reference.DpiX, reference.DpiY),
                        DisplayMetadata(displayMaximum, "heatmap")));
                artifacts.Add(BuildMeasurements(perChannel, aggregate, reference.Format, parameters.IncludeAlphaInMetrics, nominalPeak, quality));
                artifacts.Add(BuildTable(perChannel, reference.Format, parameters.IncludeAlphaInMetrics, nominalPeak, quality));
                artifacts.Add(BuildAlignmentTable(quality.Alignment));
                if (context.Invocation.Roi != null)
                {
                    artifacts.Add(new AlgorithmGeometryArtifact("comparison-roi", AlgorithmCoordinateSpace.Pixel, [region.Geometry]));
                    artifacts.Add(new AlgorithmOverlayArtifact("comparison-roi-overlay", AlgorithmOverlayLifetime.Transient,
                        [new AlgorithmOverlayItem(region.Geometry.Id, new AlgorithmOverlayStyle("#FFFFA500", StrokeWidth: 1.5, Label: "Comparison ROI"))]));
                }
                if (quality.Alignment.Status == "ok")
                {
                    artifacts.Add(new AlgorithmGeometryArtifact("alignment-precheck", AlgorithmCoordinateSpace.Pixel,
                    [
                        new AlgorithmGeometry(
                            "alignment-precheck-shift",
                            AlgorithmGeometryKind.Transform,
                            [],
                            Matrix:
                            [
                                1, 0, quality.Alignment.EstimatedShiftX,
                                0, 1, quality.Alignment.EstimatedShiftY,
                                0, 0, 1,
                            ],
                            Residual: 1 - quality.Alignment.BestCorrelation,
                            Confidence: quality.Alignment.Confidence,
                            Measurements: new Dictionary<string, double>
                            {
                                ["shiftX"] = quality.Alignment.EstimatedShiftX,
                                ["shiftY"] = quality.Alignment.EstimatedShiftY,
                                ["correlation"] = quality.Alignment.BestCorrelation,
                                ["overlapFraction"] = quality.Alignment.OverlapFraction,
                            })
                    ]));
                }
                artifacts.Add(new AlgorithmStructuredDataArtifact("image-comparison", ResultSchema, AlgorithmJson.ToElement(new
                {
                    width = reference.Width,
                    height = reference.Height,
                    format = reference.Format.ToString(),
                    colorSpace = referenceInput.ColorSpace,
                    comparedChannels = ComparedChannels(reference.Format, parameters.IncludeAlphaInMetrics),
                    referenceDpi = new { x = reference.DpiX, y = reference.DpiY },
                    candidateDpi = new { x = candidate.DpiX, y = candidate.DpiY },
                    peakValue = nominalPeak,
                    heatmapMaximum = displayMaximum,
                    requestedImageArtifacts = ImageComparisonOutputPlan.Describe(requestedOutputs),
                    retainedOutputBytes,
                    retainedOutputBudgetBytes = MaximumRetainedOutputBytes,
                    region = new
                    {
                        isRoi = context.Invocation.Roi != null,
                        region.MinimumX,
                        region.MinimumY,
                        region.MaximumXExclusive,
                        region.MaximumYExclusive,
                        region.WasClipped,
                    },
                    finiteSampleCount = aggregate.Count,
                    invalidSampleCount = aggregate.InvalidCount,
                    mse = aggregate.MeanSquaredError,
                    rmse = aggregate.RootMeanSquaredError,
                    psnrDb = aggregate.Psnr(nominalPeak),
                    ssim = new
                    {
                        enabled = parameters.EnableSsim,
                        value = quality.Ssim,
                        validWindowCount = quality.ValidSsimWindowCount,
                        invalidWindowCount = quality.InvalidSsimWindowCount,
                        channels = quality.Channels,
                    },
                    alignmentPrecheck = quality.Alignment,
                })));
            }
            catch
            {
                foreach (IDisposable disposable in artifacts.OfType<IDisposable>()) disposable.Dispose();
                throw;
            }

            List<AlgorithmDiagnosticMessage> diagnostics = new();
            if (Math.Abs(reference.DpiX - candidate.DpiX) > 0.01 || Math.Abs(reference.DpiY - candidate.DpiY) > 0.01)
                diagnostics.Add(new AlgorithmDiagnosticMessage("dpi_mismatch", "Pixel arrays were compared directly although their DPI metadata differs.", "warning"));
            if (region.WasClipped)
                diagnostics.Add(new AlgorithmDiagnosticMessage("comparison_roi_clipped", "The requested comparison ROI was intersected with the image bounds.", "warning"));
            if (aggregate.InvalidCount > 0)
            {
                diagnostics.Add(new AlgorithmDiagnosticMessage("nonfinite_samples_excluded",
                    $"Excluded {aggregate.InvalidCount.ToString(CultureInfo.InvariantCulture)} non-finite sample pairs from metrics; exact difference artifacts retain NaN."));
            }
            if (floatArtifactOverflowCount > 0)
            {
                diagnostics.Add(new AlgorithmDiagnosticMessage(
                    "float_difference_artifact_overflow",
                    $"{floatArtifactOverflowCount.ToString(CultureInfo.InvariantCulture)} finite double-domain difference sample(s) exceed Float32 artifact range and are stored as IEEE infinity; metrics remain finite double precision.",
                    "warning"));
            }
            if (parameters.EnableSsim && quality.ValidSsimWindowCount == 0)
                diagnostics.Add(new AlgorithmDiagnosticMessage("ssim_unavailable", "No SSIM window met the finite-sample requirement.", "warning"));
            else if (quality.InvalidSsimWindowCount > 0)
                diagnostics.Add(new AlgorithmDiagnosticMessage("ssim_windows_excluded",
                    $"Excluded {quality.InvalidSsimWindowCount.ToString(CultureInfo.InvariantCulture)} SSIM windows with insufficient finite sample pairs."));
            if (quality.Alignment.Status != "ok" && quality.Alignment.Status != "disabled")
                diagnostics.Add(new AlgorithmDiagnosticMessage("alignment_precheck_inconclusive", $"Alignment precheck status: {quality.Alignment.Status}.", "warning"));
            else if (quality.Alignment.Status == "ok"
                     && quality.Alignment.ShiftMagnitudePixels > parameters.AlignmentWarningThresholdPixels)
            {
                diagnostics.Add(new AlgorithmDiagnosticMessage(
                    "alignment_shift_suspected",
                    $"Best sampled correlation occurs at candidate offset ({quality.Alignment.EstimatedShiftX}, {quality.Alignment.EstimatedShiftY}).",
                    "warning",
                    new Dictionary<string, string>
                    {
                        ["shiftMagnitudePixels"] = quality.Alignment.ShiftMagnitudePixels.ToString("R", CultureInfo.InvariantCulture),
                        ["confidence"] = quality.Alignment.Confidence.ToString("R", CultureInfo.InvariantCulture),
                    }));
            }

            return ValueTask.FromResult(new AlgorithmResult
            {
                InvocationId = context.Invocation.InvocationId,
                AlgorithmId = context.Descriptor.Id,
                AlgorithmVersion = context.Descriptor.Version,
                Status = AlgorithmResultStatus.Succeeded,
                Artifacts = artifacts,
                Diagnostics = new AlgorithmExecutionDiagnostics { Messages = diagnostics },
            });
        }

        private static AlgorithmMeasurementArtifact BuildMeasurements(
            ChannelMetrics[] channels,
            ChannelMetrics aggregate,
            AlgorithmImageFormat format,
            bool includeAlpha,
            double peak,
            ImageComparisonQualityResult quality)
        {
            List<AlgorithmMeasurement> values =
            [
                new("comparison.mse", aggregate.MeanSquaredError, "DN^2"),
                new("comparison.rmse", aggregate.RootMeanSquaredError, "DN"),
                new("comparison.psnr_db", aggregate.Psnr(peak), "dB"),
                new("comparison.max_abs_difference", aggregate.MaximumAbsoluteDifference, "DN"),
                new("comparison.finite_sample_count", aggregate.Count, "samples"),
                new("comparison.invalid_sample_count", aggregate.InvalidCount, "samples"),
            ];
            if (double.IsFinite(quality.Ssim)) values.Add(new AlgorithmMeasurement("comparison.ssim", quality.Ssim, "ratio"));
            values.Add(new AlgorithmMeasurement("comparison.ssim.valid_window_count", quality.ValidSsimWindowCount, "windows"));
            values.Add(new AlgorithmMeasurement("comparison.ssim.invalid_window_count", quality.InvalidSsimWindowCount, "windows"));
            values.Add(new AlgorithmMeasurement("comparison.alignment.shift_x", quality.Alignment.EstimatedShiftX, "px"));
            values.Add(new AlgorithmMeasurement("comparison.alignment.shift_y", quality.Alignment.EstimatedShiftY, "px"));
            values.Add(new AlgorithmMeasurement("comparison.alignment.shift_magnitude", quality.Alignment.ShiftMagnitudePixels, "px", Confidence: quality.Alignment.Confidence));
            if (double.IsFinite(quality.Alignment.BestCorrelation))
                values.Add(new AlgorithmMeasurement("comparison.alignment.best_correlation", quality.Alignment.BestCorrelation, "ratio", Confidence: quality.Alignment.Confidence));
            foreach (int channel in ComparedChannelIndexes(format, includeAlpha))
            {
                IReadOnlyDictionary<string, string> qualifiers = new Dictionary<string, string> { ["channelName"] = ChannelName(format, channel) };
                values.Add(new AlgorithmMeasurement("comparison.channel.mse", channels[channel].MeanSquaredError, "DN^2", channel, Qualifiers: qualifiers));
                values.Add(new AlgorithmMeasurement("comparison.channel.rmse", channels[channel].RootMeanSquaredError, "DN", channel, Qualifiers: qualifiers));
                values.Add(new AlgorithmMeasurement("comparison.channel.psnr_db", channels[channel].Psnr(peak), "dB", channel, Qualifiers: qualifiers));
                ImageComparisonChannelSsim? ssim = quality.Channels.SingleOrDefault(item => item.Channel == channel);
                if (ssim != null && double.IsFinite(ssim.Value))
                    values.Add(new AlgorithmMeasurement("comparison.channel.ssim", ssim.Value, "ratio", channel, Qualifiers: qualifiers));
            }
            return new AlgorithmMeasurementArtifact("image-comparison", values);
        }

        private static AlgorithmTableArtifact BuildTable(
            ChannelMetrics[] channels,
            AlgorithmImageFormat format,
            bool includeAlpha,
            double peak,
            ImageComparisonQualityResult quality)
        {
            AlgorithmTableColumn[] columns =
            [
                new("Channel", "string"), new("Index", "integer"), new("MSE", "number", "DN^2"),
                new("RMSE", "number", "DN"), new("PSNRdB", "number", "dB"),
                new("SSIM", "number", "ratio"), new("ValidSsimWindows", "integer", "windows"),
                new("InvalidSsimWindows", "integer", "windows"),
                new("MaxAbsDifference", "number", "DN"), new("FiniteCount", "integer", "samples"),
                new("InvalidCount", "integer", "samples"),
            ];
            IReadOnlyDictionary<string, JsonElement>[] rows = ComparedChannelIndexes(format, includeAlpha).Select(channel =>
            {
                ImageComparisonChannelSsim? ssim = quality.Channels.SingleOrDefault(item => item.Channel == channel);
                return (IReadOnlyDictionary<string, JsonElement>)new Dictionary<string, JsonElement>
                {
                    ["Channel"] = AlgorithmJson.ToElement(ChannelName(format, channel)),
                    ["Index"] = AlgorithmJson.ToElement(channel),
                    ["MSE"] = AlgorithmJson.ToElement(channels[channel].MeanSquaredError),
                    ["RMSE"] = AlgorithmJson.ToElement(channels[channel].RootMeanSquaredError),
                    ["PSNRdB"] = AlgorithmJson.ToElement(channels[channel].Psnr(peak)),
                    ["SSIM"] = AlgorithmJson.ToElement(ssim?.Value ?? double.NaN),
                    ["ValidSsimWindows"] = AlgorithmJson.ToElement(ssim?.ValidWindowCount ?? 0),
                    ["InvalidSsimWindows"] = AlgorithmJson.ToElement(ssim?.InvalidWindowCount ?? 0),
                    ["MaxAbsDifference"] = AlgorithmJson.ToElement(channels[channel].MaximumAbsoluteDifference),
                    ["FiniteCount"] = AlgorithmJson.ToElement(channels[channel].Count),
                    ["InvalidCount"] = AlgorithmJson.ToElement(channels[channel].InvalidCount),
                };
            }).ToArray();
            return new AlgorithmTableArtifact("image-comparison-channels", columns, rows);
        }

        private static AlgorithmTableArtifact BuildAlignmentTable(ImageComparisonAlignmentPrecheck alignment)
        {
            AlgorithmTableColumn[] columns =
            [
                new("Status", "string"), new("EstimatedShiftX", "integer", "px"), new("EstimatedShiftY", "integer", "px"),
                new("ShiftMagnitude", "number", "px"), new("BestCorrelation", "number", "ratio"),
                new("ZeroShiftCorrelation", "number", "ratio"), new("PeakMargin", "number", "ratio"),
                new("Confidence", "number", "ratio"), new("OverlapFraction", "number", "ratio"),
                new("SampleCount", "integer", "samples"), new("SampleStep", "integer", "px"),
            ];
            IReadOnlyDictionary<string, JsonElement> row = new Dictionary<string, JsonElement>
            {
                ["Status"] = AlgorithmJson.ToElement(alignment.Status),
                ["EstimatedShiftX"] = AlgorithmJson.ToElement(alignment.EstimatedShiftX),
                ["EstimatedShiftY"] = AlgorithmJson.ToElement(alignment.EstimatedShiftY),
                ["ShiftMagnitude"] = AlgorithmJson.ToElement(alignment.ShiftMagnitudePixels),
                ["BestCorrelation"] = AlgorithmJson.ToElement(alignment.BestCorrelation),
                ["ZeroShiftCorrelation"] = AlgorithmJson.ToElement(alignment.ZeroShiftCorrelation),
                ["PeakMargin"] = AlgorithmJson.ToElement(alignment.PeakMargin),
                ["Confidence"] = AlgorithmJson.ToElement(alignment.Confidence),
                ["OverlapFraction"] = AlgorithmJson.ToElement(alignment.OverlapFraction),
                ["SampleCount"] = AlgorithmJson.ToElement(alignment.SampleCount),
                ["SampleStep"] = AlgorithmJson.ToElement(alignment.SampleStep),
            };
            return new AlgorithmTableArtifact("image-comparison-alignment", columns, [row]);
        }

        private static Dictionary<string, string> ExactMetadata(AlgorithmImageBuffer reference, AlgorithmImageBuffer candidate, string semantics)
            => new Dictionary<string, string>
            {
                ["semantics"] = semantics,
                ["referenceFormat"] = reference.Format.ToString(),
                ["candidateFormat"] = candidate.Format.ToString(),
                ["precision"] = "unscaled-device-values",
                ["metricPrecision"] = reference.Format.IsFloatingPoint() ? "float32-input; float64-difference-and-accumulation" : "exact-integer-input; float64-accumulation",
                ["floatingArtifactOverflow"] = reference.Format.IsFloatingPoint() ? "finite values outside Float32 range are encoded as signed IEEE infinity" : "not-applicable",
            };

        private static Dictionary<string, string> DisplayMetadata(double maximum, string semantics)
            => new()
            {
                ["semantics"] = semantics,
                ["normalizationMaximum"] = maximum.ToString("R", CultureInfo.InvariantCulture),
                ["finiteOutOfRange"] = "saturate-to-display-range",
                ["nonFinite"] = "magenta",
            };

        private static long EstimateRetainedOutputBytes(
            ImageComparisonArtifactOutputs outputs,
            long exactBytes,
            long signedBytes,
            long visualBytes)
        {
            long total = 0;
            if (Has(outputs, ImageComparisonArtifactOutputs.AbsoluteDifference)) total = checked(total + exactBytes);
            if (Has(outputs, ImageComparisonArtifactOutputs.SignedDifference)) total = checked(total + signedBytes);
            if (Has(outputs, ImageComparisonArtifactOutputs.AbsoluteVisualization)) total = checked(total + visualBytes);
            if (Has(outputs, ImageComparisonArtifactOutputs.SignedVisualization)) total = checked(total + visualBytes);
            if (Has(outputs, ImageComparisonArtifactOutputs.Heatmap)) total = checked(total + visualBytes);
            return total;
        }

        private static bool RequestedArrayExceedsRuntimeLimit(
            ImageComparisonArtifactOutputs outputs,
            long exactBytes,
            long signedBytes,
            long visualBytes)
        {
            return (Has(outputs, ImageComparisonArtifactOutputs.AbsoluteDifference) && exactBytes > Array.MaxLength)
                || (Has(outputs, ImageComparisonArtifactOutputs.SignedDifference) && signedBytes > Array.MaxLength)
                || (Has(outputs, ImageComparisonArtifactOutputs.InteractiveVisualizations) && visualBytes > Array.MaxLength);
        }

        private static byte[] AllocateOutput(long bytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Requested images are written across the whole frame before publication.
            return GC.AllocateUninitializedArray<byte>(checked((int)bytes));
        }

        private static bool Has(ImageComparisonArtifactOutputs outputs, ImageComparisonArtifactOutputs requested)
            => (outputs & requested) != 0;

        private static void WriteIntegerVisualPixel(byte[] output, int offset, ReadOnlySpan<double> differences, int channels, ReadOnlySpan<ushort> colors, int bias, int shift)
        {
            byte first = (byte)(colors[(int)differences[0] + bias] >> shift);
            output[offset] = first;
            output[offset + 1] = channels == 1 ? first : (byte)(colors[(int)differences[1] + bias] >> shift);
            output[offset + 2] = channels == 1 ? first : (byte)(colors[(int)differences[2] + bias] >> shift);
        }

        private static void WriteVisualPixel(byte[] output, int offset, ReadOnlySpan<double> differences, int channels, double maximum, bool signed, bool invalid)
        {
            if (invalid)
            {
                output[offset] = 255;
                output[offset + 1] = 0;
                output[offset + 2] = 255;
                return;
            }
            for (int color = 0; color < 3; color++)
            {
                int sourceChannel = channels == 1 ? 0 : color;
                output[offset + color] = VisualChannel(differences[sourceChannel], maximum, signed);
            }
        }

        private static byte VisualChannel(double difference, double maximum, bool signed)
        {
            double normalized = difference / maximum;
            double mapped = signed ? 127.5 + Math.Clamp(normalized, -1, 1) * 127.5 : Math.Clamp(Math.Abs(normalized), 0, 1) * 255;
            return (byte)Math.Round(mapped, MidpointRounding.AwayFromZero);
        }

        private static void WriteHeatmapPixel(byte[] output, int offset, double value, double maximum, bool included, bool invalid)
        {
            if (!included)
            {
                output[offset] = 0;
                output[offset + 1] = 0;
                output[offset + 2] = 0;
                return;
            }
            if (invalid)
            {
                output[offset] = 255;
                output[offset + 1] = 0;
                output[offset + 2] = 255;
                return;
            }
            WritePackedColor(output, offset, HeatmapColor(value, maximum));
        }

        private static void WritePackedColor(byte[] output, int offset, uint color)
        {
            output[offset] = (byte)color;
            output[offset + 1] = (byte)(color >> 8);
            output[offset + 2] = (byte)(color >> 16);
        }

        private static uint HeatmapColor(double value, double maximum)
        {
            double t = Math.Clamp(value / maximum, 0, 1);
            return Color(1.5 - Math.Abs(4 * t - 1))
                | (uint)Color(1.5 - Math.Abs(4 * t - 2)) << 8
                | (uint)Color(1.5 - Math.Abs(4 * t - 3)) << 16;
        }

        private static byte Color(double value) => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255, MidpointRounding.AwayFromZero);

        private static double ReadSample(ReadOnlySpan<byte> data, int offset, int bytesPerChannel) => bytesPerChannel switch
        {
            1 => data[offset],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2)),
            4 => BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset, 4)),
            _ => throw new ArgumentOutOfRangeException(nameof(bytesPerChannel)),
        };

        private static void WriteAbsolute(byte[] output, int offset, int bytesPerChannel, double value)
        {
            if (bytesPerChannel == 4) BinaryPrimitives.WriteSingleLittleEndian(output.AsSpan(offset, 4), (float)value);
            else if (bytesPerChannel == 2) BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(offset, 2), checked((ushort)value));
            else output[offset] = checked((byte)value);
        }

        private static AlgorithmImageFormat SignedFormat(int channels) => channels switch
        {
            1 => AlgorithmImageFormat.Gray32Float,
            3 => AlgorithmImageFormat.Bgr96Float,
            4 => AlgorithmImageFormat.Bgra128Float,
            _ => throw new ArgumentOutOfRangeException(nameof(channels)),
        };

        private static IEnumerable<int> ComparedChannelIndexes(AlgorithmImageFormat format, bool includeAlpha)
            => Enumerable.Range(0, includeAlpha || format.Channels() < 4 ? format.Channels() : 3);

        private static string[] ComparedChannels(AlgorithmImageFormat format, bool includeAlpha)
            => ComparedChannelIndexes(format, includeAlpha).Select(channel => ChannelName(format, channel)).ToArray();

        private static string ChannelName(AlgorithmImageFormat format, int channel) => format.Channels() switch
        {
            1 => "Gray",
            3 => channel switch { 0 => "B", 1 => "G", _ => "R" },
            4 => channel switch { 0 => "B", 1 => "G", 2 => "R", _ => "A" },
            _ => channel.ToString(CultureInfo.InvariantCulture),
        };

        private static AlgorithmResult Failure(AlgorithmExecutionContext context, string code, string message, string? path = null) => new()
        {
            InvocationId = context.Invocation.InvocationId,
            AlgorithmId = context.Descriptor.Id,
            AlgorithmVersion = context.Descriptor.Version,
            Status = AlgorithmResultStatus.Failed,
            Failures = [new AlgorithmFailure(code, message, path)],
        };

        private static void ScanBgr48Artifacts(AlgorithmImageBuffer reference, AlgorithmImageBuffer candidate,
            AlgorithmPixelRoi region, bool coversScan, ChannelMetrics[] perChannel,
            byte[]? absoluteData, byte[]? signedData, byte[]? absoluteVisualData, byte[]? signedVisualData, byte[]? heatmapData,
            ReadOnlyMemory<ushort> differenceColors, ReadOnlyMemory<uint> heatmapColors,
            CancellationToken cancellationToken, IProgress<AlgorithmProgress>? progress)
        {
            int width = reference.Width, height = reference.Height;
            int rowSamples = checked(width * 3);
            int rowBytes = checked(rowSamples * sizeof(ushort));
            int workers = (int)Math.Clamp((long)width * height / (512 * 1024), 1,
                Math.Min(height, Math.Min(8, Environment.ProcessorCount)));
            var partitions = new ChannelMetrics[workers][];
            ReadOnlyMemory<byte> leftData = reference.Data;
            ReadOnlyMemory<byte> rightData = candidate.Data;
            object progressLock = new();
            int completedRows = 0;
            progress?.Report(new AlgorithmProgress(0.05, "comparison.scan"));
            Parallel.For(0, workers, new ParallelOptions
            {
                MaxDegreeOfParallelism = workers,
                CancellationToken = cancellationToken,
                TaskScheduler = TaskScheduler.Default
            }, worker =>
            {
                ChannelMetrics blue = new(), green = new(), red = new();
                int top = (int)((long)height * worker / workers);
                int end = (int)((long)height * (worker + 1) / workers);
                ReadOnlySpan<ushort> colors = differenceColors.Span;
                ReadOnlySpan<uint> heatmap = heatmapColors.Span;
                for (int y = top; y < end; y++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var left = MemoryMarshal.Cast<byte, ushort>(leftData.Span.Slice(y * reference.Stride, rowBytes));
                    var right = MemoryMarshal.Cast<byte, ushort>(rightData.Span.Slice(y * candidate.Stride, rowBytes));
                    Span<ushort> absolute = absoluteData == null ? []
                        : MemoryMarshal.Cast<byte, ushort>(absoluteData.AsSpan(y * rowBytes, rowBytes));
                    Span<float> signed = signedData == null ? []
                        : MemoryMarshal.Cast<byte, float>(signedData.AsSpan(y * rowSamples * sizeof(float), rowSamples * sizeof(float)));
                    int visual = y * rowSamples;
                    for (int x = 0, pixel = 0; x < width; x++, pixel += 3)
                    {
                        int db = left[pixel] - right[pixel];
                        int dg = left[pixel + 1] - right[pixel + 1];
                        int dr = left[pixel + 2] - right[pixel + 2];
                        int ab = Math.Abs(db), ag = Math.Abs(dg), ar = Math.Abs(dr);
                        bool inRegion = coversScan || region.Contains(x, y);
                        if (inRegion)
                        {
                            blue.AddInteger((uint)ab);
                            green.AddInteger((uint)ag);
                            red.AddInteger((uint)ar);
                        }

                        if (absoluteData != null)
                        {
                            absolute[pixel] = (ushort)ab;
                            absolute[pixel + 1] = (ushort)ag;
                            absolute[pixel + 2] = (ushort)ar;
                        }
                        if (signedData != null)
                        {
                            signed[pixel] = db;
                            signed[pixel + 1] = dg;
                            signed[pixel + 2] = dr;
                        }
                        int index = visual + pixel;
                        if (!colors.IsEmpty)
                        {
                            ushort b = colors[db + ushort.MaxValue];
                            ushort g = colors[dg + ushort.MaxValue];
                            ushort r = colors[dr + ushort.MaxValue];
                            if (absoluteVisualData != null)
                            {
                                absoluteVisualData[index] = (byte)b;
                                absoluteVisualData[index + 1] = (byte)g;
                                absoluteVisualData[index + 2] = (byte)r;
                            }
                            if (signedVisualData != null)
                            {
                                signedVisualData[index] = (byte)(b >> 8);
                                signedVisualData[index + 1] = (byte)(g >> 8);
                                signedVisualData[index + 2] = (byte)(r >> 8);
                            }
                        }
                        if (heatmapData != null)
                            WritePackedColor(heatmapData, index, inRegion ? heatmap[Math.Max(Math.Max(ab, ag), ar)] : 0);
                    }
                }

                partitions[worker] = [blue, green, red];
                if (progress != null)
                {
                    lock (progressLock)
                    {
                        completedRows += end - top;
                        progress.Report(new AlgorithmProgress(0.05 + 0.75 * completedRows / height, "comparison.scan"));
                    }
                }
            });
            for (int worker = 0; worker < workers; worker++)
                for (int channel = 0; channel < perChannel.Length; channel++)
                    perChannel[channel].MergeIntegers(partitions[worker][channel]);
        }

        private static void ScanWordMetrics(AlgorithmImageBuffer reference, AlgorithmImageBuffer candidate,
            int minimumX, int minimumY, int maximumXExclusive, int maximumYExclusive, ChannelMetrics[] perChannel,
            CancellationToken cancellationToken, IProgress<AlgorithmProgress>? progress)
        {
            int pixelBytes = reference.Format.BytesPerPixel();
            int offset = minimumX * pixelBytes;
            int rowBytes = (maximumXExclusive - minimumX) * pixelBytes;
            ReadOnlySpan<byte> left = reference.Data.Span;
            ReadOnlySpan<byte> right = candidate.Data.Span;
            var scan = new WordDifferenceScan(reference.Format.Channels());
            for (int y = minimumY; y < maximumYExclusive; y++)
            {
                if (y == minimumY || (y & 15) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    progress?.Report(new AlgorithmProgress(0.05 + 0.75 * y / Math.Max(1, reference.Height), "comparison.scan"));
                }
                scan.AddRow(left.Slice(y * reference.Stride + offset, rowBytes),
                    right.Slice(y * candidate.Stride + offset, rowBytes), perChannel);
            }
            scan.MergeInto(perChannel);
        }

        private sealed class WordDifferenceScan(int channels)
        {
            private const int Lanes = 8;
            private const int LoadBytes = 16;
            private static readonly ChannelBytes Blue = ChannelBytes.Create(0);
            private static readonly ChannelBytes Green = ChannelBytes.Create(sizeof(ushort));
            private static readonly ChannelBytes Red = ChannelBytes.Create(2 * sizeof(ushort));
            private WordDifferenceTotals _blue, _green, _red;
            private long _vectorPixels;

            public void AddRow(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, ChannelMetrics[] perChannel)
            {
                int pixelBytes = channels * sizeof(ushort);
                int pixels = left.Length / pixelBytes;
                int x = 0;
                ref byte leftStart = ref MemoryMarshal.GetReference(left);
                ref byte rightStart = ref MemoryMarshal.GetReference(right);
                if (channels == 1)
                {
                    for (; x <= pixels - Lanes; x += Lanes)
                        _blue.Add(AbsoluteWords(ref leftStart, ref rightStart, x * sizeof(ushort)));
                }
                else
                {
                    for (; x <= pixels - Lanes; x += Lanes)
                    {
                        int offset = x * pixelBytes;
                        Vector128<byte> first = AbsoluteWords(ref leftStart, ref rightStart, offset).AsByte();
                        Vector128<byte> second = AbsoluteWords(ref leftStart, ref rightStart, offset + LoadBytes).AsByte();
                        Vector128<byte> third = AbsoluteWords(ref leftStart, ref rightStart, offset + 2 * LoadBytes).AsByte();
                        _blue.Add(Blue.Extract(first, second, third));
                        _green.Add(Green.Extract(first, second, third));
                        _red.Add(Red.Extract(first, second, third));
                    }
                }
                _vectorPixels += x;
                for (int offset = x * pixelBytes; x < pixels; x++)
                    for (int channel = 0; channel < channels; channel++, offset += sizeof(ushort))
                    {
                        int a = BinaryPrimitives.ReadUInt16LittleEndian(left[offset..]);
                        int b = BinaryPrimitives.ReadUInt16LittleEndian(right[offset..]);
                        perChannel[channel].AddInteger((uint)Math.Abs(a - b));
                    }
            }

            public void MergeInto(ChannelMetrics[] perChannel)
            {
                _blue.MergeInto(perChannel[0], _vectorPixels);
                if (channels == 3)
                {
                    _green.MergeInto(perChannel[1], _vectorPixels);
                    _red.MergeInto(perChannel[2], _vectorPixels);
                }
            }

            private static Vector128<ushort> AbsoluteWords(ref byte left, ref byte right, int offset)
            {
                Vector128<ushort> a = Vector128.LoadUnsafe(ref left, (nuint)offset).AsUInt16();
                Vector128<ushort> b = Vector128.LoadUnsafe(ref right, (nuint)offset).AsUInt16();
                return Sse2.SubtractSaturate(a, b) | Sse2.SubtractSaturate(b, a);
            }

            private readonly record struct ChannelBytes(Vector128<byte> First, Vector128<byte> Second, Vector128<byte> Third)
            {
                public static ChannelBytes Create(int channelOffset)
                    => new(Select(channelOffset, 0), Select(channelOffset, LoadBytes), Select(channelOffset, 2 * LoadBytes));

                private static Vector128<byte> Select(int channelOffset, int loadOffset)
                {
                    Span<byte> indices = stackalloc byte[LoadBytes];
                    for (int lane = 0; lane < Lanes; lane++)
                    {
                        int source = lane * 6 + channelOffset - loadOffset;
                        indices[lane * 2] = (uint)source < LoadBytes ? (byte)source : (byte)0x80;
                        indices[lane * 2 + 1] = (uint)source < LoadBytes ? (byte)(source + 1) : (byte)0x80;
                    }
                    return Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(indices));
                }

                public Vector128<ushort> Extract(Vector128<byte> first, Vector128<byte> second, Vector128<byte> third)
                    => (Ssse3.Shuffle(first, First) | Ssse3.Shuffle(second, Second) | Ssse3.Shuffle(third, Third)).AsUInt16();
            }

            private struct WordDifferenceTotals
            {
                private Vector256<ulong> _sumLow, _sumHigh;
                private Vector128<ushort> _maximum;

                public void Add(Vector128<ushort> absolute)
                {
                    _maximum = Vector128.Max(_maximum, absolute);
                    Vector256<int> samples = Avx2.ConvertToVector256Int32(absolute);
                    // Squaring any UInt16 fits in UInt32. Widen before summing.
                    var (low, high) = Vector256.Widen(Avx2.MultiplyLow(samples, samples).AsUInt32());
                    _sumLow += low;
                    _sumHigh += high;
                }

                public void MergeInto(ChannelMetrics target, long count)
                {
                    ushort maximum = 0;
                    for (int lane = 0; lane < Lanes; lane++)
                        maximum = Math.Max(maximum, _maximum.GetElement(lane));
                    target.AddIntegerTotals(Vector256.Sum(_sumLow + _sumHigh), maximum, count);
                }
            }
        }

        private sealed class ChannelMetrics
        {
            // Each sample occupies at least one byte in an int-sized buffer.
            // The squared UInt16 difference times the sample count fits in UInt64.
            private ulong _integerSumSquared;
            private uint _integerMaximum;
            private double _sumSquared;
            private double _compensation;
            private double _floatMaximum;

            public long Count { get; private set; }
            public long InvalidCount { get; private set; }
            public double MaximumAbsoluteDifference => _integerMaximum != 0 ? _integerMaximum : _floatMaximum;
            public double MeanSquaredError => Count == 0 ? double.NaN : (_integerSumSquared != 0 ? (double)_integerSumSquared : _sumSquared) / Count;
            public double RootMeanSquaredError => Math.Sqrt(MeanSquaredError);

            public void AddInteger(uint absolute)
            {
                _integerSumSquared += (ulong)absolute * absolute;
                _integerMaximum = Math.Max(_integerMaximum, absolute);
                Count++;
            }

            public void AddIntegerTotals(ulong sumSquared, uint maximum, long count)
            {
                _integerSumSquared += sumSquared;
                _integerMaximum = Math.Max(_integerMaximum, maximum);
                Count += count;
            }

            public void MergeIntegers(ChannelMetrics channel)
            {
                _integerSumSquared += channel._integerSumSquared;
                _integerMaximum = Math.Max(_integerMaximum, channel._integerMaximum);
                Count += channel.Count;
            }

            public void AddFloat(double difference, double absolute)
            {
                double squared = difference * difference;
                double adjusted = squared - _compensation;
                double total = _sumSquared + adjusted;
                _compensation = (total - _sumSquared) - adjusted;
                _sumSquared = total;
                _floatMaximum = Math.Max(_floatMaximum, absolute);
                Count++;
            }

            public void AddInvalid() => InvalidCount++;

            public double Psnr(double peak) => MeanSquaredError == 0 ? double.PositiveInfinity : 20 * Math.Log10(peak / RootMeanSquaredError);
        }
    }
}
