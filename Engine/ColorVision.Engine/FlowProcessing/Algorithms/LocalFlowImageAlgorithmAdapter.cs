using ColorVision.Algorithms;
using ColorVision.Core;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.ImageEditor.Algorithms;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ColorVision.Engine.FlowProcessing.Algorithms
{
    /// <summary>
    /// Executes local pixel algorithms against the process-local camera frame plane.
    /// The legacy remote MQTT/device <c>AlgorithmNode</c> remains a separate execution plane.
    /// </summary>
    public static class LocalFlowImageAlgorithmAdapter
    {
        public static ValueTask<AlgorithmResult> ExecuteRawAsync(
            LocalFlowFrameLease frame,
            AlgorithmInvocation invocation,
            IProgress<AlgorithmProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => ExecuteRawAsync(ImageAlgorithmPlatform.Runtime, frame, invocation, progress, cancellationToken);

        public static ValueTask<AlgorithmResult> ExecuteRawAsync(
            AlgorithmRuntime runtime,
            LocalFlowFrameLease frame,
            AlgorithmInvocation invocation,
            IProgress<AlgorithmProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(runtime);
            ArgumentNullException.ThrowIfNull(frame);
            ArgumentNullException.ThrowIfNull(invocation);
            cancellationToken.ThrowIfCancellationRequested();

            bool orientToResult = invocation.AlgorithmId == DisplayMetrologyIds.WhiteFrameChromaticAberration
                || invocation.AlgorithmId == DisplayMetrologyIds.LineGhost
                || invocation.AlgorithmId == DisplayMetrologyIds.TrailingWidth;
            AlgorithmInput input = CreateRawInput(frame, "source", orientToResult);
            return runtime.Runner.RunAsync(new AlgorithmRunRequest
            {
                Invocation = invocation,
                Inputs = [input],
                RequiredCapabilities = AlgorithmHostCapabilities.Flow
                    | AlgorithmHostCapabilities.Headless
                    | AlgorithmHostCapabilities.Local,
                Progress = progress,
            }, cancellationToken);
        }

        /// <summary>Explicit two-frame local execution path for multi-input algorithms such as image registration.</summary>
        public static ValueTask<AlgorithmResult> ExecuteRawPairAsync(
            LocalFlowFrameLease reference,
            LocalFlowFrameLease moving,
            AlgorithmInvocation invocation,
            IProgress<AlgorithmProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => ExecuteRawPairAsync(ImageAlgorithmPlatform.Runtime, reference, moving, invocation, progress, cancellationToken);

        public static ValueTask<AlgorithmResult> ExecuteRawPairAsync(
            AlgorithmRuntime runtime,
            LocalFlowFrameLease reference,
            LocalFlowFrameLease moving,
            AlgorithmInvocation invocation,
            IProgress<AlgorithmProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(runtime);
            ArgumentNullException.ThrowIfNull(reference);
            ArgumentNullException.ThrowIfNull(moving);
            ArgumentNullException.ThrowIfNull(invocation);
            cancellationToken.ThrowIfCancellationRequested();
            AlgorithmInput? referenceInput = null;
            AlgorithmInput? movingInput = null;
            try
            {
                referenceInput = CreateRawInput(reference, "reference");
                movingInput = CreateRawInput(moving, "moving");
                return runtime.Runner.RunAsync(new AlgorithmRunRequest
                {
                    Invocation = invocation,
                    Inputs = [referenceInput, movingInput],
                    RequiredCapabilities = AlgorithmHostCapabilities.Flow
                        | AlgorithmHostCapabilities.Headless
                        | AlgorithmHostCapabilities.Local
                        | AlgorithmHostCapabilities.MultiInput,
                    Progress = progress,
                }, cancellationToken);
            }
            catch
            {
                referenceInput?.Image.Dispose();
                movingInput?.Image.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Explicit named multi-frame local path for calibrated algorithms. The dictionary must
        /// contain a <c>source</c> lease; remote MQTT/device algorithms remain on their legacy plane.
        /// </summary>
        public static ValueTask<AlgorithmResult> ExecuteRawSetAsync(
            IReadOnlyDictionary<string, LocalFlowFrameLease> frames,
            AlgorithmInvocation invocation,
            IProgress<AlgorithmProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => ExecuteRawSetAsync(ImageAlgorithmPlatform.Runtime, frames, invocation, progress, cancellationToken);

        public static ValueTask<AlgorithmResult> ExecuteRawSetAsync(
            AlgorithmRuntime runtime,
            IReadOnlyDictionary<string, LocalFlowFrameLease> frames,
            AlgorithmInvocation invocation,
            IProgress<AlgorithmProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(runtime);
            ArgumentNullException.ThrowIfNull(frames);
            ArgumentNullException.ThrowIfNull(invocation);
            cancellationToken.ThrowIfCancellationRequested();
            if (!frames.ContainsKey("source")) throw new ArgumentException("A named 'source' frame is required.", nameof(frames));
            if (frames.Count == 0) throw new ArgumentException("At least one frame is required.", nameof(frames));
            List<AlgorithmInput> inputs = new(frames.Count);
            try
            {
                foreach ((string name, LocalFlowFrameLease frame) in frames.OrderBy(value => value.Key, StringComparer.Ordinal))
                {
                    ArgumentException.ThrowIfNullOrWhiteSpace(name);
                    ArgumentNullException.ThrowIfNull(frame);
                    inputs.Add(CreateRawInput(frame, name));
                }
                return runtime.Runner.RunAsync(new AlgorithmRunRequest
                {
                    Invocation = invocation,
                    Inputs = inputs,
                    RequiredCapabilities = AlgorithmHostCapabilities.Flow
                        | AlgorithmHostCapabilities.Headless
                        | AlgorithmHostCapabilities.Local
                        | (inputs.Count > 1 ? AlgorithmHostCapabilities.MultiInput : AlgorithmHostCapabilities.None),
                    Progress = progress,
                }, cancellationToken);
            }
            catch
            {
                foreach (AlgorithmInput input in inputs) input.Image.Dispose();
                throw;
            }
        }

        /// <summary>Measures the available luminance. Keep the frame lease alive until measurement and RAW saturation checks finish.</summary>
        public static ValueTask<AlgorithmResult> ExecuteLuminanceOrRawAsync(
            LocalFlowFrameLease frame,
            AlgorithmInvocation invocation,
            IProgress<AlgorithmProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => ExecuteLuminanceOrRawAsync(ImageAlgorithmPlatform.Runtime, frame, invocation, progress, cancellationToken);

        public static async ValueTask<AlgorithmResult> ExecuteLuminanceOrRawAsync(
            AlgorithmRuntime runtime,
            LocalFlowFrameLease frame,
            AlgorithmInvocation invocation,
            IProgress<AlgorithmProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(runtime);
            ArgumentNullException.ThrowIfNull(frame);
            ArgumentNullException.ThrowIfNull(invocation);
            cancellationToken.ThrowIfCancellationRequested();

            bool orientRawToResult = invocation.AlgorithmId == DisplayMetrologyIds.LineGhost
                || invocation.AlgorithmId == DisplayMetrologyIds.TrailingWidth;
            AlgorithmInput input = CreateLuminanceOrRawInput(frame, orientRawToResult);
            bool checkSaturation = invocation.AlgorithmId == DisplayMetrologyIds.RingGhost
                && input.ColorSpace == AlgorithmInput.CieLuminance && frame.HasRaw;
            var result = await runtime.Runner.RunAsync(new AlgorithmRunRequest
            {
                Invocation = invocation,
                Inputs = [input],
                RequiredCapabilities = AlgorithmHostCapabilities.Flow
                    | AlgorithmHostCapabilities.Headless
                    | AlgorithmHostCapabilities.Local,
                Progress = progress,
            }, cancellationToken).ConfigureAwait(false);
            if (!checkSaturation || result.Status != AlgorithmResultStatus.Succeeded) return result;
            try
            {
                return LocalRingGhostRawSaturation.Apply(result, frame, cancellationToken);
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        internal static AlgorithmInput CreateLuminanceOrRawInput(LocalFlowFrameLease frame, bool orientRawToResult = false)
            => TryCreateLuminanceInput(frame) ?? CreateRawInput(frame, "source", orientRawToResult);

        internal static unsafe AlgorithmInput? TryCreateLuminanceInput(LocalFlowFrameLease frame)
        {
            LocalFrameMetadata metadata = frame.Metadata;
            bool useCieBuffer = frame.HasCie || metadata.PrimaryBufferKind == LocalFrameBufferKind.CvCie;
            if (!useCieBuffer && frame.ColorCalibration == null)
            {
                var provenance = frame.CalibrationProvenance;
                if (provenance?.TransformKind.HasValue == true || (provenance?.CalibrationType is int type
                    && LocalFrameCalibrationService.IsColorCalibration((cvColorVision.CalibrationType)type)))
                    throw new InvalidOperationException("当前帧记录了亮度或色度校正，但缺少可用于回放的校正参数。");
                return null;
            }

            int stride = checked(metadata.Width * sizeof(float));
            int planeBytes = checked(stride * metadata.Height);
            byte[] luminance;
            if (useCieBuffer)
            {
                if (!frame.HasCie || frame.CiePointer == IntPtr.Zero || !frame.IsCieFlipApplied)
                    throw new InvalidOperationException("当前 CIE 帧缺少亮度数据或尚未完成方向变换。");
                if (metadata.CieBpp is not (32 or 64) || metadata.Channels is not (1 or 3))
                    throw new NotSupportedException("本地亮度测量支持单平面 Y 或三平面 XYZ 的 32/64 位浮点 CIE。");
                long sourcePlaneBytes = (long)planeBytes * (metadata.CieBpp / 32);
                if (planeBytes <= 0 || frame.CieLength != sourcePlaneBytes * metadata.Channels)
                    throw new InvalidOperationException("CIE 缓冲区长度与图像尺寸、平面数不匹配。");
                IntPtr source = metadata.Channels == 3 ? IntPtr.Add(frame.CiePointer, (int)sourcePlaneBytes) : frame.CiePointer;
                luminance = GC.AllocateUninitializedArray<byte>(planeBytes);
                if (metadata.CieBpp == 32)
                    Marshal.Copy(source, luminance, 0, planeBytes);
                else
                {
                    var destination = MemoryMarshal.Cast<byte, float>(luminance.AsSpan());
                    var samples = new ReadOnlySpan<double>(source.ToPointer(), destination.Length);
                    for (int index = 0; index < samples.Length; index++)
                    {
                        double value = samples[index];
                        if (!double.IsFinite(value) || Math.Abs(value) > float.MaxValue)
                            throw new InvalidOperationException("CIE 亮度 Y 含非有限值或超出单精度测量范围。");
                        destination[index] = (float)value;
                    }
                }
            }
            else
            {
                luminance = ReplayLuminance(frame, frame.ColorCalibration!, planeBytes);
            }

            return new AlgorithmInput
            {
                Name = "source",
                Image = new AlgorithmImageBuffer(metadata.Width, metadata.Height, stride, AlgorithmImageFormat.Gray32Float, luminance),
                Ownership = AlgorithmInputOwnership.Transferred,
                SourceRevision = frame.FrameId.ToString("N", CultureInfo.InvariantCulture),
                SourceUri = string.IsNullOrWhiteSpace(metadata.SourceFilePath) ? null : metadata.SourceFilePath,
                ColorSpace = AlgorithmInput.CieLuminance,
            };
        }

        private static unsafe byte[] ReplayLuminance(LocalFlowFrameLease frame, ColorCalibrationSnapshot snapshot, int planeBytes)
        {
            LocalFrameMetadata metadata = frame.Metadata;
            if (!snapshot.CanReplay)
                throw new InvalidOperationException("当前 RAW 的色度参数要求先完成基础校正，无法直接生成校准亮度 Y。");
            if (!frame.HasRaw || frame.RawPointer == IntPtr.Zero || frame.IsBufferFlipFailed(LocalFrameBufferKind.CvRaw)
                || snapshot.Width != metadata.Width || snapshot.Height != metadata.Height
                || snapshot.RawBpp != metadata.SourceBpp || snapshot.Channels != metadata.Channels)
                throw new InvalidOperationException("RAW 缓冲区、方向或像素布局与色度校正快照不匹配。");
            var transform = snapshot.ToNative();
            var luminance = GC.AllocateUninitializedArray<byte>(planeBytes);
            fixed (byte* destination = luminance)
            {
                // The snapshot already incorporates the acquisition exposure and follows any basic corrections.
                int status = OpenCVMediaHelper.M_TransformRawColorV1(metadata.Width, metadata.Height, metadata.SourceBpp,
                    frame.RawPointer, (ulong)frame.RawLength, in transform, metadata.Channels == 3 ? 1 : 0,
                    (IntPtr)destination, (ulong)planeBytes / sizeof(float));
                if (status != OpenCVCalibration.PoiOk)
                    throw new InvalidOperationException($"RAW 亮度 Y 回放失败，错误码：{status}。");
                if (!frame.IsRawFlipApplied)
                    LocalFrameMirrorService.FlipPlanarCie((IntPtr)destination, planeBytes, metadata.Width, metadata.Height, 1, metadata.FlipMode);
            }
            return luminance;
        }

        private static unsafe AlgorithmInput CreateRawInput(LocalFlowFrameLease frame, string name, bool orientToResult = false)
        {
            LocalFrameMetadata metadata = frame.Metadata;
            AlgorithmImageFormat format = ResolveRawFormat(metadata.SourceBpp, metadata.Channels);
            int stride = checked(metadata.Width * format.BytesPerPixel());
            int requiredLength = checked(stride * metadata.Height);
            byte[] raw = frame.CopyRawToArray();
            if (raw.Length < requiredLength)
                throw new InvalidOperationException($"RAW frame {frame.FrameId:N} contains {raw.Length} bytes; {requiredLength} are required by its metadata.");
            if (raw.Length != requiredLength) Array.Resize(ref raw, requiredLength);
            if (orientToResult && !frame.IsRawFlipApplied)
            {
                if (frame.IsBufferFlipFailed(LocalFrameBufferKind.CvRaw)) throw new InvalidOperationException("RAW 方向变换失败。");
                fixed (byte* pixels = raw)
                    LocalFrameMirrorService.FlipRaw((IntPtr)pixels, raw.Length, metadata.Width, metadata.Height, metadata.SourceBpp, metadata.Channels, metadata.FlipMode);
            }
            return new AlgorithmInput
            {
                Name = name,
                Image = new AlgorithmImageBuffer(metadata.Width, metadata.Height, stride, format, raw),
                Ownership = AlgorithmInputOwnership.Transferred,
                SourceRevision = frame.FrameId.ToString("N", CultureInfo.InvariantCulture),
                SourceUri = string.IsNullOrWhiteSpace(metadata.SourceFilePath) ? null : metadata.SourceFilePath,
                ColorSpace = "encoded-device-values",
            };
        }

        public static AlgorithmImageFormat ResolveRawFormat(int bitsPerChannel, int channels) => (bitsPerChannel, channels) switch
        {
            (8, 1) => AlgorithmImageFormat.Gray8,
            (16, 1) => AlgorithmImageFormat.Gray16,
            (8, 3) => AlgorithmImageFormat.Bgr24,
            (16, 3) => AlgorithmImageFormat.Bgr48,
            (8, 4) => AlgorithmImageFormat.Bgra32,
            (16, 4) => AlgorithmImageFormat.Bgra64,
            _ => throw new NotSupportedException($"Local Flow pixel algorithms do not support {bitsPerChannel}-bit, {channels}-channel RAW frames."),
        };
    }
}
