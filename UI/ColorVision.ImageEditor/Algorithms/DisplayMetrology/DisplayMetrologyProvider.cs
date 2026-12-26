// Author: xincheng
// SPDX-License-Identifier: LicenseRef-ColorVision-Algorithm

using ColorVision.Algorithms;
using OpenCvSharp;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.ImageEditor.Algorithms;

/// <summary>Read-only display-pattern measurements. Each analysis documents its acquisition contract.</summary>
public sealed partial class DisplayMetrologyProvider : IImageAlgorithmProvider, IAlgorithmDescriptorSupport
{
    public AlgorithmProviderMetadata Metadata { get; } = new("colorvision.display-metrology.cpu", "ColorVision Display Metrology",
        AlgorithmProviderKind.Cpu, AlgorithmExecutionPlane.Local, 150,
        DisplayMetrologyCatalog.Capabilities | AlgorithmHostCapabilities.MultiInput | AlgorithmHostCapabilities.Roi,
        Enum.GetValues<AlgorithmImageFormat>().ToHashSet(), "1.0.0");

    public bool CanExecuteDescriptor(AlgorithmDescriptor descriptor, out string? reason)
        => StandardAlgorithmAdapterContract.IsCanonicalProviderContract(descriptor, DisplayMetrologyIds.All, out reason);

    public bool CanExecute(AlgorithmDescriptor descriptor, IReadOnlyList<AlgorithmInput> inputs, out string? reason)
    {
        bool valid = CanExecuteDescriptor(descriptor, out reason) && inputs.Count >= descriptor.MinimumInputCount
            && inputs.Count <= descriptor.MaximumInputCount && inputs.All(i => descriptor.SupportedFormats.Contains(i.Image.Format));
        if (!valid) reason ??= "display_input_contract_mismatch";
        return valid;
    }

    public ValueTask<AlgorithmResult> ExecuteAsync(AlgorithmExecutionContext context, CancellationToken cancellationToken)
    {
        var artifacts = new List<AlgorithmArtifact>();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var p = context.Parameters;
            if (!p.Validate().IsValid) throw new MeasurementException("invalid_parameters", "参数未通过校验。");
            var first = context.Inputs[0].Image;
            bool calibratedLuminance = (p is RingGhostMeasurementParameters or LineGhostParameters or TrailingWidthParameters or FieldSfrParameters)
                && context.Inputs[0].ColorSpace == AlgorithmInput.CieLuminance;
            if (calibratedLuminance && first.Format != AlgorithmImageFormat.Gray32Float)
                throw new MeasurementException("invalid_luminance_input", "校准亮度输入需要单平面 32 位浮点 Y。");
            if (context.Inputs.Any(i => i.Image.Width < 32 || i.Image.Height < 32))
                throw new MeasurementException("image_budget_exceeded", "图像最小为 32×32。");
            bool whiteFrame = context.Descriptor.Id == DisplayMetrologyIds.WhiteFrameChromaticAberration;
            if (context.Invocation.Roi != null && !context.Descriptor.SupportsRectangleRoi) throw new MeasurementException("roi_unsupported", "请先裁到完整测试图案；本算法不隐式裁剪 ROI。");
            if (context.Inputs.Any(i => i.Image.Width != first.Width || i.Image.Height != first.Height || i.Image.Format != first.Format))
                throw new MeasurementException("input_mismatch", "多帧必须具有相同尺寸和格式，不自动缩放或对齐。");
            if (context.Inputs.Count > 1 && (context.Inputs.Any(i => string.IsNullOrWhiteSpace(i.ColorSpace))
                || context.Inputs.Any(i => !string.Equals(i.ColorSpace, context.Inputs[0].ColorSpace, StringComparison.OrdinalIgnoreCase))))
                throw new MeasurementException("color_space_mismatch", "多帧必须明确使用相同的信号编码。");

            var roi = context.Invocation.Roi;
            if (context.Descriptor.Id == DisplayMetrologyIds.RgbRegistration) MeasureRgb(context, (RgbRegistrationParameters)p, artifacts, cancellationToken);
            else if (context.Descriptor.Id == DisplayMetrologyIds.RgbCrossRegistration) MeasureRgbCross(context, (RgbCrossRegistrationParameters)p, artifacts, cancellationToken);
            else if (whiteFrame) MeasureWhiteFrame(first, (WhiteFrameChromaticAberrationParameters)p, roi, artifacts, cancellationToken);
            else if (context.Descriptor.Id == DisplayMetrologyIds.Binocular) MeasureBinocular(context, (BinocularQualityParameters)p, artifacts, cancellationToken);
            else if (context.Descriptor.Id == DisplayMetrologyIds.Eyebox) MeasureEyebox(context, (EyeboxScanParameters)p, artifacts, cancellationToken);
            else if (context.Descriptor.Id == DisplayMetrologyIds.Dust) MeasureDust(new(first, roi), context, (DustDetectionParameters)p, artifacts, cancellationToken);
            else if (context.Descriptor.Id == DisplayMetrologyIds.TrailingWidth) MeasureTrailingWidth(first, roi, (TrailingWidthParameters)p, calibratedLuminance, artifacts, cancellationToken);
            else if (context.Descriptor.Id == DisplayMetrologyIds.LineGhost) MeasureLineGhost(first, roi, (LineGhostParameters)p, calibratedLuminance, artifacts, cancellationToken);
            else if (context.Descriptor.Id == DisplayMetrologyIds.FieldSfr) MeasureFieldSfr(first, roi, (FieldSfrParameters)p, calibratedLuminance, artifacts, cancellationToken);
            else if (context.Descriptor.Id == DisplayMetrologyIds.RingGhost) MeasureRingGhost(new(first, roi), (RingGhostMeasurementParameters)p, calibratedLuminance, artifacts, cancellationToken);
            else if (context.Descriptor.Id == DisplayMetrologyIds.Ghost) MeasureGhost(new(first, roi), (GhostMeasurementParameters)p, artifacts, cancellationToken);
            else if (context.Descriptor.Id == DisplayMetrologyIds.Defects) MeasureDefects(new(first, roi), (DisplayDefectParameters)p, artifacts, cancellationToken);
            else throw new MeasurementException("unsupported_algorithm", "不支持的显示计量算法。");
            artifacts.Add(new AlgorithmStructuredDataArtifact("measurement-context", "colorvision.display.context/v1", AlgorithmJson.ToElement(new
            {
                measurementDomain = calibratedLuminance ? AlgorithmInput.CieLuminance : "decoded-relative-device-signal",
                spatialUnit = p is WhiteFrameChromaticAberrationParameters { FovDist: > 0 } frameParameters
                    && (frameParameters.CalibrationImageWidth == 0 || frameParameters.CalibrationImageWidth == first.Width) ? "pixel-and-degree" : "pixel",
                validationScope = whiteFrame ? "algorithm" : "analytical-and-synthetic",
                parameters = context.Invocation.Parameters,
                inputs = context.Inputs.Select(i => new { i.Name, i.SourceUri, i.SourceRevision, i.ColorSpace }),
                note = "测量结果不构成现场检出率、绝对亮色度、标准符合性或产品 PASS/FAIL 结论。",
            })));
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new AlgorithmResult
            {
                InvocationId = context.Invocation.InvocationId, AlgorithmId = context.Descriptor.Id,
                AlgorithmVersion = context.Descriptor.Version, Status = AlgorithmResultStatus.Succeeded, Artifacts = artifacts,
            });
        }
        catch (MeasurementException error)
        {
            DisposeImages(artifacts);
            return ValueTask.FromResult(new AlgorithmResult
            {
                InvocationId = context.Invocation.InvocationId, AlgorithmId = context.Descriptor.Id,
                AlgorithmVersion = context.Descriptor.Version, Status = AlgorithmResultStatus.Failed,
                Failures = [new AlgorithmFailure(error.Code, error.Message)],
            });
        }
        catch { DisposeImages(artifacts); throw; }
    }

    private static void DisposeImages(IEnumerable<AlgorithmArtifact> artifacts)
    {
        foreach (var image in artifacts.OfType<AlgorithmImageArtifact>()) image.Dispose();
    }

    private sealed class MeasurementException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    // A view over the immutable input. Rows keep the source stride, even at the bottom-right corner.
    private readonly struct MeasurementRegion
    {
        private readonly AlgorithmImageBuffer _source;
        private readonly Rect _area;

        public MeasurementRegion(AlgorithmImageBuffer image, AlgorithmRoi? roi = null)
            : this(image, ResolveSearchRegion(roi, image)) { }

        // Paired images have already passed the common size/format check. Use the same pixels even if DPI differs.
        public MeasurementRegion(AlgorithmImageBuffer image, MeasurementRegion sameArea)
            : this(image, sameArea._area) { }

        private MeasurementRegion(AlgorithmImageBuffer image, Rect area)
        {
            _source = image;
            _area = area;
            int pixelBytes = image.Format.BytesPerPixel();
            Data = image.Data.Slice(area.Y * image.Stride + area.X * pixelBytes,
                (area.Height - 1) * image.Stride + area.Width * pixelBytes);
        }

        public int X => _area.X;
        public int Y => _area.Y;
        public int Width => _area.Width;
        public int Height => _area.Height;
        public int SourceWidth => _source.Width;
        public int SourceHeight => _source.Height;
        public int Stride => _source.Stride;
        public bool IsFullImage => Width == SourceWidth && Height == SourceHeight;
        public AlgorithmImageFormat Format => _source.Format;
        public double DpiX => _source.DpiX;
        public double DpiY => _source.DpiY;
        public ReadOnlyMemory<byte> Data { get; }
    }

    private static Rect ResolveSearchRegion(AlgorithmRoi? roi, AlgorithmImageBuffer input)
    {
        if (roi == null) return new Rect(0, 0, input.Width, input.Height);
        if (roi is not RectangleAlgorithmRoi rectangle || !rectangle.Validate().IsValid ||
            rectangle.CoordinateSpace is not (AlgorithmCoordinateSpace.Pixel or AlgorithmCoordinateSpace.Physical))
            throw new MeasurementException("rectangle_roi_required", "请选择有效的矩形搜索区域。");
        AlgorithmPoint start = AlgorithmCoordinates.ToPixel(new(rectangle.X, rectangle.Y), rectangle.CoordinateSpace, input.DpiX, input.DpiY);
        AlgorithmPoint end = AlgorithmCoordinates.ToPixel(new(rectangle.X + rectangle.Width, rectangle.Y + rectangle.Height), rectangle.CoordinateSpace, input.DpiX, input.DpiY);
        if (start.X < 0 || start.Y < 0 || end.X > input.Width || end.Y > input.Height || !double.IsFinite(end.X) || !double.IsFinite(end.Y))
            throw new MeasurementException("roi_out_of_bounds", "搜索区域必须完全位于原图内，不自动裁切。");
        int left = (int)Math.Floor(start.X), top = (int)Math.Floor(start.Y);
        int right = (int)Math.Ceiling(end.X), bottom = (int)Math.Ceiling(end.Y);
        if (right - left < 32 || bottom - top < 32)
            throw new MeasurementException("roi_too_small", "搜索区域至少为 32×32 像素。");
        return new Rect(left, top, right - left, bottom - top);
    }

    private sealed record UShortSignalDecoder(double Exponent, float[] Values);
    private static UShortSignalDecoder? LatestUShortSignalDecoder;

    private static float[]? CreateIntegerSignalDecoder(AlgorithmImageFormat format, double exponent, int entryBudget, bool validateAlphaSeparately = false)
    {
        // Alpha must be validated even at excluded reference positions.
        if (format.IsFloatingPoint() || (format.Channels() == 4 && !validateAlphaSeparately)) return null;
        int codes = 1 << format.BitsPerChannel();
        // Callers limit the table by both the available scratch space and the number of samples to decode.
        if (entryBudget < codes) return null;

        bool cacheable = codes == ushort.MaxValue + 1 && exponent != 1;
        if (cacheable && Volatile.Read(ref LatestUShortSignalDecoder) is { } cached && cached.Exponent == exponent)
            return cached.Values;
        var decoder = new float[codes];
        double peak = codes - 1;
        bool identity = codes > 256 && exponent == 1;
        for (int code = 0; code < codes; code++)
        {
            double sample = code / peak;
            decoder[code] = (float)(identity ? sample : Math.Pow(sample, exponent));
        }
        // The immutable entries are reusable across channels and integer formats.
        if (cacheable) Volatile.Write(ref LatestUShortSignalDecoder, new UShortSignalDecoder(exponent, decoder));
        return decoder;
    }

    private static float[] ReadSignal(MeasurementRegion image, int channel, double exponent, CancellationToken token, float[]? destination = null)
    {
        int channels = image.Format.Channels();
        if (channels == 1) channel = 0;
        int bytes = image.Format.BytesPerPixel() / channels;
        var signal = destination ?? new float[checked(image.Width * image.Height)];
        // Integer channels are always in [0,1] after normalization.
        if ((uint)channel < (uint)channels)
        {
            if (bytes == 1) return ReadByteSignal(image, channel, channels, exponent, token, signal);
            if (bytes == 2) return ReadUInt16Signal(image, channel, channels, exponent, token, signal);
        }
        ReadOnlySpan<byte> data = image.Data.Span;
        for (int y = 0; y < image.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < image.Width; x++)
            {
                int offset = y * image.Stride + x * channels * bytes;
                for (int c = 0; c < channels; c++)
                {
                    double value = bytes == 1 ? data[offset + c] / 255.0
                        : bytes == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + c * bytes, 2)) / 65535.0
                        : BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset + c * bytes, 4)));
                    if (!double.IsFinite(value) || value < 0 || value > 1)
                        throw new MeasurementException("invalid_signal", $"像素 ({image.X + x},{image.Y + y}) 通道 {c} 不在有限 [0,1] 标称范围内。");
                    if (channels == 4 && c == 3 && value != 1)
                        throw TransparentInput();
                    if (c == channel) signal[y * image.Width + x] = (float)Math.Pow(value, exponent);
                }
            }
        }
        return signal;
    }

    private static float[] ReadByteSignal(MeasurementRegion image, int channel, int channels, double exponent, CancellationToken token, float[] signal)
    {
        ReadOnlySpan<byte> data = image.Data.Span;
        bool hasAlpha = channels == 4;
        int rowBytes = image.Width * channels;
        Span<float> decoded = stackalloc float[256];
        for (int code = 0; code < decoded.Length; code++)
            decoded[code] = (float)Math.Pow(code / 255.0, exponent);

        int alphaOffset = 3 - channel;
        for (int y = 0; y < image.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> row = data.Slice(y * image.Stride, rowBytes);
            Span<float> output = signal.AsSpan(y * image.Width, image.Width);
            if (hasAlpha)
            {
                for (int x = 0, offset = channel; x < output.Length; x++, offset += 4)
                {
                    if (row[offset + alphaOffset] != byte.MaxValue)
                        throw TransparentInput();
                    output[x] = decoded[row[offset]];
                }
            }
            else
            {
                for (int x = 0, offset = channel; x < output.Length; x++, offset += channels)
                    output[x] = decoded[row[offset]];
            }
        }
        return signal;
    }

    private static float[] ReadUInt16Signal(MeasurementRegion image, int channel, int channels, double exponent, CancellationToken token, float[] signal)
    {
        token.ThrowIfCancellationRequested();
        ReadOnlySpan<byte> data = image.Data.Span;
        bool hasAlpha = channels == 4;
        int pixelBytes = channels * sizeof(ushort);
        int alphaOffset = (3 - channel) * sizeof(ushort);
        bool identity = exponent == 1;
        if (identity && channels == 1 && Vector256.IsHardwareAccelerated && BitConverter.IsLittleEndian
            && image.Width >= Vector256<ushort>.Count)
            return ReadLinearGray16Signal(image, data, token, signal);
        if (identity && channels == 3 && Avx2.IsSupported && Ssse3.IsSupported && BitConverter.IsLittleEndian
            && image.Width >= Vector256<int>.Count)
            return ReadLinearBgr48Signal(image, data, channel, token, signal);

        // Amortize the existing double-precision decoder over large nonlinear scans.
        float[]? decoder = identity ? null : CreateIntegerSignalDecoder(image.Format, exponent, image.Width * image.Height / 4, validateAlphaSeparately: true);
        if (decoder != null && hasAlpha)
            return ReadOpaqueUInt16Signal(image, channel, decoder, token, signal);
        if (decoder != null && BitConverter.IsLittleEndian && Avx2.IsSupported && Ssse3.IsSupported
            && image.Width >= Vector128<ushort>.Count)
            return ReadDecodedUInt16Signal(image, channel, channels, decoder, token, signal);

        for (int y = 0; y < image.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            int offset = y * image.Stride + channel * sizeof(ushort);
            Span<float> output = signal.AsSpan(y * image.Width, image.Width);
            if (decoder != null)
            {
                for (int x = 0; x < output.Length; x++, offset += pixelBytes)
                    output[x] = decoder[BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, sizeof(ushort)))];
                continue;
            }
            for (int x = 0; x < output.Length; x++, offset += pixelBytes)
            {
                if (hasAlpha && BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + alphaOffset, sizeof(ushort))) != ushort.MaxValue)
                    throw TransparentInput();
                double value = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, sizeof(ushort))) / 65535.0;
                output[x] = (float)(identity ? value : Math.Pow(value, exponent));
            }
        }
        return signal;
    }

    private static unsafe float[] ReadDecodedUInt16Signal(MeasurementRegion image, int channel, int channels,
        float[] decoder, CancellationToken token, float[] signal)
    {
        int pixelBytes = channels * sizeof(ushort);
        int channelOffset = channel * sizeof(ushort);
        const int lanes = 8, loadBytes = 16;
        Vector128<byte> firstMask = SelectBgr48ChannelBytes(channelOffset, 0);
        Vector128<byte> secondMask = SelectBgr48ChannelBytes(channelOffset, loadBytes);
        Vector128<byte> thirdMask = SelectBgr48ChannelBytes(channelOffset, loadBytes * 2);
        ReadOnlySpan<byte> data = image.Data.Span;
        fixed (float* table = decoder)
        {
            for (int y = 0; y < image.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> row = data.Slice(y * image.Stride, image.Width * pixelBytes);
                Span<float> output = signal.AsSpan(y * image.Width, image.Width);
                ref byte source = ref MemoryMarshal.GetReference(row);
                ref float destination = ref MemoryMarshal.GetReference(output);
                int x = 0;
                for (; x <= image.Width - lanes; x += lanes)
                {
                    int offset = x * pixelBytes;
                    Vector128<ushort> codes;
                    if (channels == 1)
                        codes = Vector128.LoadUnsafe(ref source, (nuint)offset).AsUInt16();
                    else
                    {
                        Vector128<byte> first = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)offset), firstMask);
                        Vector128<byte> second = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)(offset + loadBytes)), secondMask);
                        Vector128<byte> third = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)(offset + loadBytes * 2)), thirdMask);
                        codes = (first | second | third).AsUInt16();
                    }
                    Vector256<float> samples = Avx2.GatherVector256(table, Avx2.ConvertToVector256Int32(codes), sizeof(float));
                    samples.StoreUnsafe(ref destination, (nuint)x);
                }
                for (; x < image.Width; x++)
                {
                    ushort code = BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(x * pixelBytes + channelOffset, sizeof(ushort)));
                    output[x] = decoder[code];
                }
            }
        }
        return signal;
    }

    private static float[] ReadOpaqueUInt16Signal(MeasurementRegion image, int channel, float[] decoder, CancellationToken token, float[] signal)
    {
        const int pixelBytes = 4 * sizeof(ushort);
        int channelOffset = channel * sizeof(ushort);
        ReadOnlySpan<byte> data = image.Data.Span;
        for (int y = 0; y < image.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> row = data.Slice(y * image.Stride, image.Width * pixelBytes);
            Span<float> output = signal.AsSpan(y * image.Width, image.Width);
            for (int x = 0, offset = 0; x < output.Length; x++, offset += pixelBytes)
            {
                if (BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(offset + 3 * sizeof(ushort), sizeof(ushort))) != ushort.MaxValue)
                    throw TransparentInput();
                output[x] = decoder[BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(offset + channelOffset, sizeof(ushort)))];
            }
        }
        return signal;
    }

    private static float[] ReadLinearGray16Signal(MeasurementRegion image, ReadOnlySpan<byte> data, CancellationToken token, float[] signal)
    {
        int lanes = Vector256<ushort>.Count;
        Vector256<float> peak = Vector256.Create((float)ushort.MaxValue);
        for (int y = 0; y < image.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<ushort> row = MemoryMarshal.Cast<byte, ushort>(data.Slice(y * image.Stride, image.Width * sizeof(ushort)));
            Span<float> output = signal.AsSpan(y * image.Width, image.Width);
            ref ushort input = ref MemoryMarshal.GetReference(row);
            ref float destination = ref MemoryMarshal.GetReference(output);
            int x = 0;
            for (; x <= row.Length - lanes; x += lanes)
            {
                var (low, high) = Vector256.Widen(Vector256.LoadUnsafe(ref input, (nuint)x));
                // All UInt16 / 65535 ratios round identically to float via a double or a float division.
                (Vector256.ConvertToSingle(low.AsInt32()) / peak).StoreUnsafe(ref destination, (nuint)x);
                (Vector256.ConvertToSingle(high.AsInt32()) / peak).StoreUnsafe(ref destination, (nuint)(x + Vector256<float>.Count));
            }
            for (; x < row.Length; x++)
                output[x] = (float)(row[x] / (double)ushort.MaxValue);
        }
        return signal;
    }

    private static float[] ReadLinearBgr48Signal(MeasurementRegion image, ReadOnlySpan<byte> data, int channel, CancellationToken token, float[] signal)
    {
        int channelOffset = channel * sizeof(ushort);
        Vector128<byte> firstMask = SelectBgr48ChannelBytes(channelOffset, 0);
        Vector128<byte> secondMask = SelectBgr48ChannelBytes(channelOffset, Vector128<byte>.Count);
        Vector128<byte> thirdMask = SelectBgr48ChannelBytes(channelOffset, Vector128<byte>.Count * 2);
        for (int y = 0; y < image.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> row = data.Slice(y * image.Stride, image.Width * 6);
            ReadLinearBgr48Row(row, signal.AsSpan(y * image.Width, image.Width), channelOffset, firstMask, secondMask, thirdMask);
        }
        return signal;
    }

    private static void ReadLinearBgr48Row(ReadOnlySpan<byte> row, Span<float> output, int channelOffset,
        Vector128<byte> firstMask, Vector128<byte> secondMask, Vector128<byte> thirdMask)
    {
        const int pixelBytes = 6;
        int lanes = Vector256<int>.Count;
        int blockBytes = Vector128<byte>.Count;
        Vector256<float> peak = Vector256.Create((float)ushort.MaxValue);
        ref byte source = ref MemoryMarshal.GetReference(row);
        ref float destination = ref MemoryMarshal.GetReference(output);
        int x = 0;
        for (; x <= output.Length - lanes; x += lanes)
        {
            int offset = x * pixelBytes;
            // Eight packed BGR48 pixels occupy exactly three 16-byte loads.
            Vector128<byte> first = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)offset), firstMask);
            Vector128<byte> second = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)(offset + blockBytes)), secondMask);
            Vector128<byte> third = Ssse3.Shuffle(Vector128.LoadUnsafe(ref source, (nuint)(offset + blockBytes * 2)), thirdMask);
            Vector256<int> samples = Avx2.ConvertToVector256Int32((first | second | third).AsUInt16());
            (Avx.ConvertToVector256Single(samples) / peak).StoreUnsafe(ref destination, (nuint)x);
        }
        for (; x < output.Length; x++)
            output[x] = (float)(BinaryPrimitives.ReadUInt16LittleEndian(row.Slice(x * pixelBytes + channelOffset, sizeof(ushort))) / (double)ushort.MaxValue);
    }

    private static Vector128<byte> SelectBgr48ChannelBytes(int channelOffset, int loadOffset)
    {
        Span<byte> indices = stackalloc byte[Vector128<byte>.Count];
        for (int lane = 0; lane < Vector128<ushort>.Count; lane++)
        {
            int source = lane * 6 + channelOffset - loadOffset;
            // Shuffle clears output bytes whose selector has its high bit set.
            indices[lane * 2] = (uint)source < Vector128<byte>.Count ? (byte)source : (byte)0x80;
            indices[lane * 2 + 1] = (uint)source < Vector128<byte>.Count ? (byte)(source + 1) : (byte)0x80;
        }
        return Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(indices));
    }

    private static MeasurementException TransparentInput()
        => new("transparent_input", "显示计量要求不透明图像，不能把 Alpha 当作有效测量区。");

    private static double Median(List<double> values)
    {
        values.Sort(); int middle = values.Count / 2;
        return values.Count % 2 == 0 ? (values[middle - 1] + values[middle]) / 2 : values[middle];
    }

    // Group overlapping projections, irrespective of the dark margin around the array.
    private static List<List<Rect>> GroupGridBounds(IEnumerable<Rect> candidates, bool horizontal)
    {
        var groups = new List<List<Rect>>();
        int end = -1;
        foreach (Rect r in candidates.OrderBy(r => horizontal ? r.X : r.Y))
        {
            int start = horizontal ? r.X : r.Y;
            if (start >= end) groups.Add([]);
            groups[^1].Add(r);
            end = Math.Max(end, horizontal ? r.Right : r.Bottom);
        }
        return groups;
    }

    private static IEnumerable<(int Index, Rect Bounds)> Grid(int width, int height, DisplayGridParameters p)
    {
        if (width / p.Columns < 24 || height / p.Rows < 24)
            throw new MeasurementException("grid_too_small", "每格至少需要 24×24 像素。");
        for (int r = 0; r < p.Rows; r++)
            for (int c = 0; c < p.Columns; c++)
                yield return (r * p.Columns + c, new Rect(c * width / p.Columns, r * height / p.Rows,
                    (c + 1) * width / p.Columns - c * width / p.Columns, (r + 1) * height / p.Rows - r * height / p.Rows));
    }

    private static Dictionary<string, JsonElement> Row(params (string Name, object? Value)[] values)
        => values.ToDictionary(v => v.Name, v => AlgorithmJson.ToElement(v.Value));

    private static void Table(List<AlgorithmArtifact> artifacts, string name, string[] columns, List<IReadOnlyDictionary<string, JsonElement>> rows)
        => artifacts.Add(new AlgorithmTableArtifact(name, columns.Select(c => new AlgorithmTableColumn(c, "value")).ToArray(), rows));

    private static void Metrics(List<AlgorithmArtifact> artifacts, params (string Name, double Value, string Unit)[] values)
        => artifacts.Add(new AlgorithmMeasurementArtifact($"summary-{artifacts.OfType<AlgorithmMeasurementArtifact>().Count() + 1}", values.Select(v => new AlgorithmMeasurement(v.Name, v.Value, v.Unit)).ToArray()));

    private static void Overlay(List<AlgorithmArtifact> artifacts, List<AlgorithmGeometry> shapes)
    {
        artifacts.Add(new AlgorithmGeometryArtifact("display-regions", AlgorithmCoordinateSpace.Pixel, shapes));
        artifacts.Add(new AlgorithmOverlayArtifact("display-measurements", AlgorithmOverlayLifetime.Transient,
            shapes.Select(s => new AlgorithmOverlayItem(s.Id, new AlgorithmOverlayStyle(Label: s.Id))).ToArray()));
    }

    private static AlgorithmGeometry Box(string id, Rect bounds) => new(id, AlgorithmGeometryKind.Rectangle,
        [new AlgorithmPoint(bounds.X, bounds.Y), new AlgorithmPoint(bounds.Right, bounds.Bottom)]);

    private sealed record Component(Rect Bounds, int Area, double Sum, double Peak, double X, double Y);

    private interface IComponentSamples
    {
        float Read(int index, int x, int y);
    }

    private readonly struct ArrayComponentSamples(float[] values) : IComponentSamples
    {
        public float Read(int index, int x, int y) => values[index];
    }

    private static List<Component> Components(byte[] mask, float[] signal, int width, int height, CancellationToken token,
        int[]? scratchQueue = null, byte foregroundMarker = byte.MaxValue)
        => Components(mask, new ArrayComponentSamples(signal), width, height, token, scratchQueue, foregroundMarker);

    // Four-connected flood fill in raster order. Each measurement applies its own candidate criteria.
    private static List<Component> Components<TSamples>(byte[] mask, TSamples samples, int width, int height, CancellationToken token,
        int[]? scratchQueue = null, byte foregroundMarker = byte.MaxValue) where TSamples : struct, IComponentSamples, allows ref struct
    {
        const int scanBlockSize = 4096;
        int pixelCount = width * height;
        var components = new List<Component>();
        var queue = scratchQueue ?? new int[pixelCount];
        for (int start = 0; start < pixelCount; start++)
        {
            int blockOffset = start & (scanBlockSize - 1);
            if (blockOffset == 0) token.ThrowIfCancellationRequested();
            if (mask[start] != foregroundMarker)
            {
                // Skip empty spans in raster order without passing a cancellation checkpoint.
                int count = Math.Min(scanBlockSize - blockOffset, pixelCount - start);
                int distance = mask.AsSpan(start, count).IndexOf(foregroundMarker);
                if (distance < 0)
                {
                    start += count - 1;
                    continue;
                }
                start += distance;
            }
            int head = 0, tail = 1, minX = width, minY = height, maxX = 0, maxY = 0;
            double sum = 0, peak = 0, sx = 0, sy = 0;
            queue[0] = start; mask[start] = 0;
            while (head < tail)
            {
                if ((head & 4095) == 0) token.ThrowIfCancellationRequested();
                int index = queue[head++], x = index % width, y = index / width;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                double value = Math.Abs(samples.Read(index, x, y)); sum += value; peak = Math.Max(peak, value); sx += value * x; sy += value * y;
                if (x > 0) Visit(index - 1);
                if (x + 1 < width) Visit(index + 1);
                if (y > 0) Visit(index - width);
                if (y + 1 < height) Visit(index + width);
            }
            components.Add(new Component(new Rect(minX, minY, maxX - minX + 1, maxY - minY + 1), tail, sum, peak,
                sum > 0 ? sx / sum : (minX + maxX) / 2.0, sum > 0 ? sy / sum : (minY + maxY) / 2.0));
            void Visit(int index)
            {
                if (mask[index] != foregroundMarker) return;
                mask[index] = 0; queue[tail++] = index;
            }
        }
        return components;
    }
}
