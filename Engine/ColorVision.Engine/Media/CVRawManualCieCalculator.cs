#pragma warning disable CA1707
using ColorVision.Common.MVVM;
using ColorVision.FileIO;
using ColorVision.Core;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.UI;
using FlowEngineLib.Algorithm;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace ColorVision.Engine.Media
{
    public sealed class CVRawManualCieConfig : ViewModelBase, IConfig
    {
        private const double DefaultA = 0.4123907992659595d;
        private const double DefaultB = 0.3575843393838780d;
        private const double DefaultC = 0.1804807884018343d;
        private const double DefaultD = 0.2126390058715104d;
        private const double DefaultE = 0.7151686787677560d;
        private const double DefaultF = 0.0721923153607337d;
        private const double DefaultG = 0.0193308187155919d;
        private const double DefaultH = 0.1191947797946260d;
        private const double DefaultI = 0.9505321522496607d;

        public static CVRawManualCieConfig Instance => ConfigService.Instance.GetRequiredService<CVRawManualCieConfig>();

        [Display(GroupName = nameof(Properties.Resources.Engine_PG_InputNormalization), Description = nameof(Properties.Resources.Engine_PG_GainXDesc), ResourceType = typeof(Properties.Resources))]
        public double Gain_x { get; set; } = 1d;

        [Display(GroupName = nameof(Properties.Resources.Engine_PG_InputNormalization), Description = nameof(Properties.Resources.Engine_PG_GainYDesc), ResourceType = typeof(Properties.Resources))]
        public double Gain_y { get; set; } = 1d;

        [Display(GroupName = nameof(Properties.Resources.Engine_PG_InputNormalization), Description = nameof(Properties.Resources.Engine_PG_GainZDesc), ResourceType = typeof(Properties.Resources))]
        public double Gain_z { get; set; } = 1d;

        [Display(GroupName = nameof(Properties.Resources.Engine_PG_InputNormalization), Description = nameof(Properties.Resources.Engine_PG_TexpXDesc), ResourceType = typeof(Properties.Resources))]
        public double Texp_x { get; set; }

        [Display(GroupName = nameof(Properties.Resources.Engine_PG_InputNormalization), Description = nameof(Properties.Resources.Engine_PG_TexpYDesc), ResourceType = typeof(Properties.Resources))]
        public double Texp_y { get; set; }

        [Display(GroupName = nameof(Properties.Resources.Engine_PG_InputNormalization), Description = nameof(Properties.Resources.Engine_PG_TexpZDesc), ResourceType = typeof(Properties.Resources))]
        public double Texp_z { get; set; }

        [Display(GroupName = nameof(Properties.Resources.Engine_PG_MatrixXRow), ResourceType = typeof(Properties.Resources))]
        [DisplayName("a")]
        public double A { get; set; } = DefaultA;

        [Display(GroupName = nameof(Properties.Resources.Engine_PG_MatrixXRow), ResourceType = typeof(Properties.Resources))]
        [DisplayName("b")]
        public double B { get; set; } = DefaultB;

        [Display(GroupName = nameof(Properties.Resources.Engine_PG_MatrixXRow), ResourceType = typeof(Properties.Resources))]
        [DisplayName("c")]
        public double C { get; set; } = DefaultC;

        [Display(GroupName = nameof(Properties.Resources.Engine_PG_MatrixYRow), ResourceType = typeof(Properties.Resources))]
        [DisplayName("d")]
        public double D { get; set; } = DefaultD;

        [Display(GroupName = nameof(Properties.Resources.Engine_PG_MatrixYRow), ResourceType = typeof(Properties.Resources))]
        [DisplayName("e")]
        public double E { get; set; } = DefaultE;

        [Display(GroupName = nameof(Properties.Resources.Engine_PG_MatrixYRow), ResourceType = typeof(Properties.Resources))]
        [DisplayName("f")]
        public double F { get; set; } = DefaultF;

        [Display(GroupName = nameof(Properties.Resources.Engine_PG_MatrixZRow), ResourceType = typeof(Properties.Resources))]
        [DisplayName("g")]
        public double G { get; set; } = DefaultG;

        [Display(GroupName = nameof(Properties.Resources.Engine_PG_MatrixZRow), ResourceType = typeof(Properties.Resources))]
        [DisplayName("h")]
        public double H { get; set; } = DefaultH;

        [Display(GroupName = nameof(Properties.Resources.Engine_PG_MatrixZRow), ResourceType = typeof(Properties.Resources))]
        [DisplayName("i")]
        public double I { get; set; } = DefaultI;

        public static CVRawManualCieConfig CreateFactoryDefaults() => new();
    }

    internal static class CVRawManualCieCalculator
    {
        internal readonly record struct CalculationResult(byte[] XyzData, int Width, int Height, float[] Exposure, ColorCalibrationSnapshot Snapshot);

        public static bool TryLoadLumFourColorCalibrationDefaults(string filePath, out CVRawManualCieConfig config, out string? errorMessage)
        {
            config = CVRawManualCieConfig.CreateFactoryDefaults();
            errorMessage = null;

            if (string.IsNullOrWhiteSpace(filePath) || !(CVFileReadCache.GetCachedLength(filePath).HasValue || File.Exists(filePath)))
            {
                return false;
            }

            try
            {
                JObject root = JObject.Parse(File.ReadAllText(filePath));
                return TryParseLumFourColorConfig(root, out config, out errorMessage);
            }
            catch (JsonException ex)
            {
                config = CVRawManualCieConfig.CreateFactoryDefaults();
                errorMessage = $"四色校正文件格式不正确: {Path.GetFileName(filePath)}。{ex.Message}";
                return false;
            }
            catch (Exception ex)
            {
                config = CVRawManualCieConfig.CreateFactoryDefaults();
                errorMessage = $"读取四色校正文件失败: {ex.Message}";
                return false;
            }
        }

        internal static CalculationResult CalculateAndSave(string filePath, CVCIEFile rawFile, CVRawManualCieConfig config)
        {
            ColorCalibrationSnapshot? previous = ColorCalibrationSnapshot.ReadOptionalRaw(filePath, CVFileMetadata.Read(filePath),
                new(rawFile.Cols, rawFile.Rows, rawFile.Bpp, rawFile.Channels));
            var result = Calculate(rawFile, config, previous?.InterleavedBgr ?? true);
            var snapshot = result.Snapshot with { AppliedRawFlip = previous?.AppliedRawFlip ?? CVImageFlipMode.None };
            snapshot.UpdateRawFile(filePath, canReplay: true);
            return result with { Snapshot = snapshot };
        }

        public static CalculationResult Calculate(CVCIEFile rawFile, CVRawManualCieConfig config, bool interleavedBgr = true)
        {
            ArgumentNullException.ThrowIfNull(rawFile);
            ArgumentNullException.ThrowIfNull(config);

            if (rawFile.FileExtType != CVType.Raw)
            {
                throw new InvalidOperationException("仅支持从 CVRAW 文件计算 CIE。");
            }

            if (rawFile.Channels != 3)
            {
                throw new InvalidOperationException("手动 CIE 仅支持三通道 CVRAW。");
            }

            if (rawFile.Data == null || rawFile.Data.Length == 0)
            {
                throw new InvalidOperationException("CVRAW 数据为空，无法计算 CIE。");
            }

            if (rawFile.Bpp != 8 && rawFile.Bpp != 16)
            {
                throw new InvalidOperationException("手动 CIE 当前仅支持 8bit 或 16bit 三通道 CVRAW。");
            }

            if (rawFile.Rows <= 0 || rawFile.Cols <= 0)
            {
                throw new InvalidOperationException("CVRAW 图像尺寸无效，无法计算 CIE。");
            }

            int pixelCount = checked(rawFile.Rows * rawFile.Cols);
            int expectedLength = checked(pixelCount * 3 * (rawFile.Bpp / 8));
            if (rawFile.Data.Length != expectedLength)
            {
                throw new InvalidOperationException($"CVRAW 数据长度与图像尺寸不一致：需要 {expectedLength} 字节，实际 {rawFile.Data.Length} 字节。");
            }

            ReadOnlySpan<double> matrix = [config.A, config.B, config.C, config.D, config.E, config.F, config.G, config.H, config.I];
            foreach (double coefficient in matrix)
            {
                if (!double.IsFinite(coefficient))
                {
                    throw new InvalidOperationException("CIE 校正矩阵包含非有限数值，无法计算 CIE。");
                }
            }

            float[] exposure =
            {
                ResolveExposure(config.Texp_x, rawFile.Exp, 0),
                ResolveExposure(config.Texp_y, rawFile.Exp, 1),
                ResolveExposure(config.Texp_z, rawFile.Exp, 2),
            };

            double gainX = ResolveGain(config.Gain_x, rawFile.Gain);
            double gainY = ResolveGain(config.Gain_y, rawFile.Gain);
            double gainZ = ResolveGain(config.Gain_z, rawFile.Gain);

            double xFrom0 = config.A / exposure[0] / gainX;
            double xFrom1 = config.B / exposure[1] / gainY;
            double xFrom2 = config.C / exposure[2] / gainZ;
            double yFrom0 = config.D / exposure[0] / gainX;
            double yFrom1 = config.E / exposure[1] / gainY;
            double yFrom2 = config.F / exposure[2] / gainZ;
            double zFrom0 = config.G / exposure[0] / gainX;
            double zFrom1 = config.H / exposure[1] / gainY;
            double zFrom2 = config.I / exposure[2] / gainZ;

            byte[] xyzData = GC.AllocateUninitializedArray<byte>(checked(pixelCount * 3 * sizeof(float)));
            RawColorTransformV1 transform = RawColorTransformV1.Create();
            transform.CalibrationType = 8;
            transform.InterleavedBgr = interleavedBgr ? 1 : 0;
            transform.Coefficients = [xFrom0, xFrom1, xFrom2, yFrom0, yFrom1, yFrom2, zFrom0, zFrom1, zFrom2];
            if (rawFile.Bpp == 8)
                CalculateXyz<byte>(rawFile.Data, xyzData, pixelCount, transform.Coefficients, interleavedBgr);
            else
                CalculateXyz<ushort>(rawFile.Data, xyzData, pixelCount, transform.Coefficients, interleavedBgr);

            var snapshot = ColorCalibrationSnapshot.Create(transform, rawFile.Cols, rawFile.Rows, rawFile.Bpp, exposure, "Manual CIE");
            return new CalculationResult(xyzData, rawFile.Cols, rawFile.Rows, exposure, snapshot);
        }

        private static void CalculateXyz<T>(byte[] raw, byte[] xyz, int pixelCount, double[] coefficients, bool interleavedBgr)
            where T : unmanaged, INumberBase<T>
        {
            const int pixelsPerChunk = 256 * 1024;
            int workers = Math.Min(8, Math.Min(Environment.ProcessorCount, pixelCount / pixelsPerChunk));
            if (workers <= 1)
            {
                WriteXyzRange<T>(raw, xyz, pixelCount, coefficients, interleavedBgr, 0, pixelCount);
                return;
            }

            // Each chunk owns a disjoint range in every output plane.
            int chunks = (pixelCount - 1) / pixelsPerChunk + 1;
            try
            {
                Parallel.For(0, chunks, new ParallelOptions { MaxDegreeOfParallelism = workers }, chunk =>
                {
                    int start = chunk * pixelsPerChunk;
                    WriteXyzRange<T>(raw, xyz, pixelCount, coefficients, interleavedBgr, start, Math.Min(pixelsPerChunk, pixelCount - start));
                });
            }
            catch (AggregateException error) when (error.InnerExceptions.All(exception => exception is InvalidOperationException))
            {
                // Keep the calculator's validation error at the caller boundary.
                ExceptionDispatchInfo.Throw(error.InnerExceptions[0]);
            }
        }

        private static void WriteXyzRange<T>(byte[] raw, byte[] xyz, int pixelCount, double[] coefficients, bool interleavedBgr, int start, int count)
            where T : unmanaged, INumberBase<T>
        {
            ReadOnlySpan<T> source = MemoryMarshal.Cast<byte, T>(raw.AsSpan());
            int stride = interleavedBgr ? 3 : 1;
            int firstPixel = start * stride;
            var redChannel = source[(firstPixel + (interleavedBgr ? 2 : 0))..];
            var greenChannel = source[(firstPixel + (interleavedBgr ? 1 : pixelCount))..];
            var blueChannel = source[(firstPixel + (interleavedBgr ? 0 : pixelCount * 2))..];
            Span<float> xyzPlanes = MemoryMarshal.Cast<byte, float>(xyz.AsSpan());
            Span<float> x = xyzPlanes.Slice(start, count);
            Span<float> y = xyzPlanes.Slice(pixelCount + start, count);
            Span<float> z = xyzPlanes.Slice(2 * pixelCount + start, count);
            double xFrom0 = coefficients[0], xFrom1 = coefficients[1], xFrom2 = coefficients[2];
            double yFrom0 = coefficients[3], yFrom1 = coefficients[4], yFrom2 = coefficients[5];
            double zFrom0 = coefficients[6], zFrom1 = coefficients[7], zFrom2 = coefficients[8];
            for (int index = 0, sample = 0; index < count; index++, sample += stride)
            {
                double red = double.CreateChecked(redChannel[sample]);
                double green = double.CreateChecked(greenChannel[sample]);
                double blue = double.CreateChecked(blueChannel[sample]);
                x[index] = ToFiniteSingle(xFrom0 * red + xFrom1 * green + xFrom2 * blue);
                y[index] = ToFiniteSingle(yFrom0 * red + yFrom1 * green + yFrom2 * blue);
                z[index] = ToFiniteSingle(zFrom0 * red + zFrom1 * green + zFrom2 * blue);
            }
        }

        private static float ResolveExposure(double configuredValue, float[]? sourceExposure, int index)
        {
            if (!double.IsFinite(configuredValue))
            {
                throw new InvalidOperationException($"第 {index + 1} 个输入通道曝光必须是有限数值。");
            }

            if (configuredValue > 0)
            {
                float exposure = (float)configuredValue;
                if (float.IsFinite(exposure) && exposure > 0) return exposure;
                throw new InvalidOperationException($"第 {index + 1} 个输入通道曝光超出有效范围。");
            }

            if (sourceExposure != null)
            {
                if (index < sourceExposure.Length && float.IsFinite(sourceExposure[index]) && sourceExposure[index] > 0)
                {
                    return sourceExposure[index];
                }

                if (sourceExposure.Length == 1 && float.IsFinite(sourceExposure[0]) && sourceExposure[0] > 0)
                {
                    return sourceExposure[0];
                }
            }

            throw new InvalidOperationException($"第 {index + 1} 个输入通道曝光无效，请在计算窗口里填写大于 0 的曝光值。");
        }

        private static double ResolveGain(double configuredValue, float rawGain)
        {
            if (!double.IsFinite(configuredValue))
            {
                throw new InvalidOperationException("输入通道增益必须是有限数值。");
            }

            if (configuredValue > 0)
            {
                return configuredValue;
            }

            if (float.IsFinite(rawGain) && rawGain > 0)
            {
                return rawGain;
            }

            throw new InvalidOperationException("输入通道增益无效，请在计算窗口里填写大于 0 的增益值。");
        }

        private static float ToFiniteSingle(double value)
        {
            float result = (float)value;
            if (!float.IsFinite(result))
            {
                throw new InvalidOperationException("CIE 计算结果包含非有限数值或超出 32 位浮点范围。");
            }
            return result;
        }

        internal static bool TryParseLumFourColorConfig(JObject root, out CVRawManualCieConfig config, out string? errorMessage)
        {
            config = CVRawManualCieConfig.CreateFactoryDefaults();
            errorMessage = null;

            if (!TryReadRequiredDouble(root, nameof(CVRawManualCieConfig.Gain_x), out double gainX, out errorMessage)
                || !TryReadRequiredDouble(root, nameof(CVRawManualCieConfig.Gain_y), out double gainY, out errorMessage)
                || !TryReadRequiredDouble(root, nameof(CVRawManualCieConfig.Gain_z), out double gainZ, out errorMessage)
                || !TryReadRequiredDouble(root, nameof(CVRawManualCieConfig.Texp_x), out double texpX, out errorMessage)
                || !TryReadRequiredDouble(root, nameof(CVRawManualCieConfig.Texp_y), out double texpY, out errorMessage)
                || !TryReadRequiredDouble(root, nameof(CVRawManualCieConfig.Texp_z), out double texpZ, out errorMessage)
                || !TryReadRequiredDouble(root, "a", out double a, out errorMessage)
                || !TryReadRequiredDouble(root, "b", out double b, out errorMessage)
                || !TryReadRequiredDouble(root, "c", out double c, out errorMessage)
                || !TryReadRequiredDouble(root, "d", out double d, out errorMessage)
                || !TryReadRequiredDouble(root, "e", out double e, out errorMessage)
                || !TryReadRequiredDouble(root, "f", out double f, out errorMessage)
                || !TryReadRequiredDouble(root, "g", out double g, out errorMessage)
                || !TryReadRequiredDouble(root, "h", out double h, out errorMessage)
                || !TryReadRequiredDouble(root, "i", out double i, out errorMessage))
            {
                return false;
            }

            config = new CVRawManualCieConfig
            {
                Gain_x = gainX,
                Gain_y = gainY,
                Gain_z = gainZ,
                Texp_x = texpX,
                Texp_y = texpY,
                Texp_z = texpZ,
                A = a,
                B = b,
                C = c,
                D = d,
                E = e,
                F = f,
                G = g,
                H = h,
                I = i,
            };

            return true;
        }

        private static bool TryReadRequiredDouble(JObject root, string propertyName, out double value, out string? errorMessage)
        {
            value = 0d;
            errorMessage = null;

            if (!root.TryGetValue(propertyName, StringComparison.Ordinal, out JToken? token))
            {
                errorMessage = $"四色校正文件格式不正确，缺少字段 {propertyName}。";
                return false;
            }

            string text = token.ToString();
            if (!double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value))
            {
                errorMessage = $"四色校正文件格式不正确，字段 {propertyName} 不是有限数字。";
                return false;
            }

            return true;
        }
    }
}
