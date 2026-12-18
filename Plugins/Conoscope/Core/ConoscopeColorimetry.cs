using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using OpenCvSharp;

namespace Conoscope.Core
{
    public readonly record struct ConoscopeChromaticity(double x, double y, double u, double v, double Cct);
    public readonly record struct ConoscopeUvReference(double U, double V);

    public static class ConoscopeColorimetry
    {
        private const int PlaneBandRows = 128;

        // Preserve the mean of per-pixel chromaticities, including the boundary of the 25 px disc.
        internal static ConoscopeUvReference? CalculateCenterReference(Mat xPlane, Mat yPlane, Mat zPlane)
        {
            const int radius = 25;
            int cx = xPlane.Width / 2, cy = xPlane.Height / 2;
            double sumU = 0, sumV = 0;
            int count = 0;
            int lastX = Math.Min(xPlane.Width - 1, cx + radius);
            int lastY = Math.Min(xPlane.Height - 1, cy + radius);
            for (int y = Math.Max(0, cy - radius); y <= lastY; y++)
            {
                for (int x = Math.Max(0, cx - radius); x <= lastX; x++)
                {
                    int dx = x - cx, dy = y - cy;
                    if (dx * dx + dy * dy > radius * radius) continue;
                    var (u, v) = CalculateUv(xPlane.At<float>(y, x), yPlane.At<float>(y, x), zPlane.At<float>(y, x));
                    sumU += u;
                    sumV += v;
                    count++;
                }
            }
            return count == 0 ? null : new ConoscopeUvReference(sumU / count, sumV / count);
        }

        public static ConoscopeChromaticity Calculate(double X, double Y, double Z)
        {
            var (x, y) = CalculateXy(X, Y, Z);
            var (u, v) = CalculateUv(X, Y, Z);
            double cct = 0;

            if (Math.Abs(0.1858 - y) > double.Epsilon)
            {
                double n = (x - 0.3320) / (0.1858 - y);
                cct = 449.0 * Math.Pow(n, 3) + 3525.0 * Math.Pow(n, 2) + 6823.3 * n + 5520.33;
            }

            if (!double.IsFinite(cct) || cct < 0)
            {
                cct = 0;
            }

            return new ConoscopeChromaticity(x, y, u, v, cct);
        }

        private static (double X, double Y) CalculateXy(double X, double Y, double Z)
        {
            double sum = X + Y + Z;
            return Math.Abs(sum) > double.Epsilon ? (X / sum, Y / sum) : (0.0, 0.0);
        }

        private static (double U, double V) CalculateUv(double X, double Y, double Z)
        {
            double denominator = X + 15 * Y + 3 * Z;
            return Math.Abs(denominator) > double.Epsilon ? (4 * X / denominator, 9 * Y / denominator) : (0.0, 0.0);
        }

        public static double GetChannelValue(double X, double Y, double Z, ExportChannel channel)
        {
            if (channel is ExportChannel.ColorDifference or ExportChannel.Contrast)
            {
                throw new InvalidOperationException(channel == ExportChannel.ColorDifference
                    ? Properties.Resources.ColorDiffNeedsUVRef
                    : Properties.Resources.Conoscope_ContrastNeedsReference);
            }

            if (channel is ExportChannel.CieX or ExportChannel.CieY)
            {
                var (x, y) = CalculateXy(X, Y, Z);
                return channel == ExportChannel.CieX ? x : y;
            }
            if (channel is ExportChannel.CieU or ExportChannel.CieV)
            {
                var (u, v) = CalculateUv(X, Y, Z);
                return channel == ExportChannel.CieU ? u : v;
            }

            return channel switch
            {
                ExportChannel.X => X,
                ExportChannel.Y => Y,
                ExportChannel.Z => Z,
                _ => Y
            };
        }

        public static OpenCvSharp.Mat CreateChannelMat(OpenCvSharp.Mat XMat, OpenCvSharp.Mat YMat, OpenCvSharp.Mat ZMat, ExportChannel channel)
        {
            return channel switch
            {
                ExportChannel.X => XMat.Clone(),
                ExportChannel.Y => YMat.Clone(),
                ExportChannel.Z => ZMat.Clone(),
                ExportChannel.CieX or ExportChannel.CieY or ExportChannel.CieU or ExportChannel.CieV
                    => CreateChromaticityChannelMat(XMat, YMat, ZMat, channel),
                ExportChannel.ColorDifference => throw new InvalidOperationException(Conoscope.Properties.Resources.ColorDiffNeedsUVRef),
                ExportChannel.Contrast => throw new InvalidOperationException(Conoscope.Properties.Resources.MsgContrastReferenceRequired),
                _ => YMat.Clone()
            };
        }

        public static double CalculateColorDifference(double X, double Y, double Z, double referenceU, double referenceV)
        {
            var (u, v) = CalculateUv(X, Y, Z);
            double deltaU = u - referenceU;
            double deltaV = v - referenceV;
            return Math.Sqrt(deltaU * deltaU + deltaV * deltaV);
        }

        public static OpenCvSharp.Mat CreateColorDifferenceMat(OpenCvSharp.Mat XMat, OpenCvSharp.Mat YMat, OpenCvSharp.Mat ZMat, double referenceU, double referenceV)
        {
            if (CanBandXyz(XMat, YMat, ZMat))
            {
                return CreateBandedColorDifferenceMat(XMat, YMat, ZMat, (u, v, _, _) =>
                {
                    Cv2.Subtract(u, Scalar.All(referenceU), u);
                    Cv2.Subtract(v, Scalar.All(referenceV), v);
                });
            }

            using OpenCvSharp.Mat deltaU = new OpenCvSharp.Mat();
            using OpenCvSharp.Mat deltaV = new OpenCvSharp.Mat();
            CreateUvChannelMats(XMat, YMat, ZMat, deltaU, deltaV);
            OpenCvSharp.Cv2.Subtract(deltaU, OpenCvSharp.Scalar.All(referenceU), deltaU);
            OpenCvSharp.Cv2.Subtract(deltaV, OpenCvSharp.Scalar.All(referenceV), deltaV);

            OpenCvSharp.Mat result = new OpenCvSharp.Mat();
            OpenCvSharp.Cv2.Magnitude(deltaU, deltaV, result);
            return result;
        }

        public static OpenCvSharp.Mat CreateColorDifferenceMat(OpenCvSharp.Mat XMat, OpenCvSharp.Mat YMat, OpenCvSharp.Mat ZMat, OpenCvSharp.Mat referenceUMat, OpenCvSharp.Mat referenceVMat)
        {
            EnsureSameSize(XMat, referenceUMat, Properties.Resources.UReferenceImage);
            EnsureSameSize(XMat, referenceVMat, Properties.Resources.Conoscope_VReferenceImage);

            if (CanBandXyz(XMat, YMat, ZMat)
                && IsPackedFloatPlane(referenceUMat) && IsPackedFloatPlane(referenceVMat))
            {
                return CreateBandedColorDifferenceMat(XMat, YMat, ZMat, (u, v, first, end) =>
                {
                    using Mat referenceU = referenceUMat.RowRange(first, end);
                    using Mat referenceV = referenceVMat.RowRange(first, end);
                    Cv2.Subtract(u, referenceU, u);
                    Cv2.Subtract(v, referenceV, v);
                });
            }

            using OpenCvSharp.Mat deltaU = new OpenCvSharp.Mat();
            using OpenCvSharp.Mat deltaV = new OpenCvSharp.Mat();
            CreateUvChannelMats(XMat, YMat, ZMat, deltaU, deltaV);

            OpenCvSharp.Mat? convertedReferenceU = ConvertReferenceIfRequired(referenceUMat, deltaU.Type());
            OpenCvSharp.Mat? convertedReferenceV = ConvertReferenceIfRequired(referenceVMat, deltaV.Type());
            try
            {
                OpenCvSharp.Cv2.Subtract(deltaU, convertedReferenceU ?? referenceUMat, deltaU);
                OpenCvSharp.Cv2.Subtract(deltaV, convertedReferenceV ?? referenceVMat, deltaV);

                OpenCvSharp.Mat result = new OpenCvSharp.Mat();
                OpenCvSharp.Cv2.Magnitude(deltaU, deltaV, result);
                return result;
            }
            finally
            {
                convertedReferenceU?.Dispose();
                convertedReferenceV?.Dispose();
            }
        }

        private static bool CanBandXyz(Mat x, Mat y, Mat z)
        {
            const long minimumBandedPixels = 8L * 1024 * 1024;
            return x is not null && y is not null && z is not null
                && x.Total() >= minimumBandedPixels && x.Rows > PlaneBandRows && x.Cols <= 32768
                && IsPackedFloatPlane(x) && IsPackedFloatPlane(y) && IsPackedFloatPlane(z)
                && y.Rows == x.Rows && z.Rows == x.Rows && y.Cols == x.Cols && z.Cols == x.Cols;
        }

        private static bool IsPackedFloatPlane(Mat mat)
            => mat.Dims == 2 && mat.Type() == MatType.CV_32FC1 && mat.IsContinuous();

        private static Mat CreateBandedColorDifferenceMat(Mat x, Mat y, Mat z, Action<Mat, Mat, int, int> subtractReference)
        {
            int rows = x.Rows, cols = x.Cols;
            Mat result = new(rows, cols, MatType.CV_32FC1);
            try
            {
                using Mat deltaU = new(), deltaV = new(), denominator = new(), nonPositiveMask = new();
                for (int first = 0; first < rows;)
                {
                    // Complete bands keep packed arithmetic tails on the same pixels as the full image.
                    int end = first + Math.Min(PlaneBandRows, rows - first);
                    using Mat xBand = x.RowRange(first, end), yBand = y.RowRange(first, end), zBand = z.RowRange(first, end);
                    using Mat output = result.RowRange(first, end);
                    PopulateUvChannelMats(xBand, yBand, zBand, deltaU, deltaV, denominator, nonPositiveMask);
                    subtractReference(deltaU, deltaV, first, end);
                    nint buffer = output.Data;
                    Cv2.Magnitude(deltaU, deltaV, output);
                    if (output.Data != buffer)
                    {
                        using Mat destination = result.RowRange(first, end);
                        output.CopyTo(destination);
                    }
                    first = end;
                }

                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        public static OpenCvSharp.Mat CreateContrastMat(OpenCvSharp.Mat currentYMat, OpenCvSharp.Mat referenceYMat, ContrastReferenceKind referenceKind)
        {
            EnsureSameSize(currentYMat, referenceYMat, Properties.Resources.Conoscope_ContrastReferenceImage);
            Mat numerator = referenceKind == ContrastReferenceKind.Black ? currentYMat : referenceYMat;
            Mat denominator = referenceKind == ContrastReferenceKind.Black ? referenceYMat : currentYMat;
            if (Vector256.IsHardwareAccelerated && numerator.Total() is >= 4096 and <= int.MaxValue
                && IsPackedFloatPlane(numerator) && IsPackedFloatPlane(denominator))
                return CreatePackedContrastMat(numerator, denominator);

            return DivideWithZeroGuard(numerator, denominator);
        }

        private static Mat CreatePackedContrastMat(Mat numerator, Mat denominator)
        {
            Mat result = new(numerator.Rows, numerator.Cols, MatType.CV_32FC1);
            try
            {
                ReadOnlySpan<float> left = numerator.AsSpan<float>(), right = denominator.AsSpan<float>();
                Span<float> output = result.AsSpan<float>();
                var leftVectors = MemoryMarshal.Cast<float, Vector256<float>>(left);
                var rightVectors = MemoryMarshal.Cast<float, Vector256<float>>(right);
                var outputVectors = MemoryMarshal.Cast<float, Vector256<float>>(output);
                var zero = Vector256<float>.Zero;
                for (int index = 0; index < outputVectors.Length; index++)
                {
                    var divisor = rightVectors[index];
                    // The OpenCV mask clears only denominators that compare <= 0, preserving NaN quotients.
                    outputVectors[index] = Vector256.ConditionalSelect(
                        Vector256.LessThanOrEqual(divisor, zero), zero, leftVectors[index] / divisor);
                }
                for (int index = outputVectors.Length * Vector256<float>.Count; index < output.Length; index++)
                    output[index] = right[index] <= 0 ? 0 : left[index] / right[index];

                GC.KeepAlive(numerator);
                GC.KeepAlive(denominator);
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        public static double CalculateContrast(double currentY, double referenceY, ContrastReferenceKind referenceKind)
        {
            double numerator = referenceKind == ContrastReferenceKind.Black ? currentY : referenceY;
            double denominator = referenceKind == ContrastReferenceKind.Black ? referenceY : currentY;
            return denominator > double.Epsilon ? numerator / denominator : 0;
        }

        private static void EnsureSameSize(OpenCvSharp.Mat source, OpenCvSharp.Mat reference, string referenceName)
        {
            if (source.Width != reference.Width || source.Height != reference.Height)
            {
                throw new InvalidOperationException(CompositeFormatCache.Format(Properties.Resources.SizeMismatchFormat, referenceName));
            }
        }

        private static OpenCvSharp.Mat? ConvertReferenceIfRequired(OpenCvSharp.Mat source, OpenCvSharp.MatType targetType)
        {
            if (source.Type() == targetType)
            {
                return null;
            }

            OpenCvSharp.Mat converted = new OpenCvSharp.Mat();
            source.ConvertTo(converted, targetType);
            return converted;
        }

        private static Mat CreateChromaticityChannelMat(Mat x, Mat y, Mat z, ExportChannel channel)
        {
            bool useUvDenominator = channel is ExportChannel.CieU or ExportChannel.CieV;
            bool useX = channel is ExportChannel.CieX or ExportChannel.CieU;
            double scale = channel switch { ExportChannel.CieU => 4.0, ExportChannel.CieV => 9.0, _ => 1.0 };
            using Mat denominator = new();
            if (!CanBandXyz(x, y, z))
            {
                ComputeChromaticityDenominator(x, y, z, useUvDenominator, denominator);
                return DivideWithZeroGuard(useX ? x : y, denominator, scale);
            }

            int rows = x.Rows, cols = x.Cols;
            Mat result = new(rows, cols, MatType.CV_32FC1);
            try
            {
                using Mat zeroMask = new();
                for (int first = 0; first < rows;)
                {
                    // A complete band leaves the scalar tails at the same pixels as the full image.
                    int end = first + Math.Min(PlaneBandRows, rows - first);
                    using Mat xBand = x.RowRange(first, end), yBand = y.RowRange(first, end), zBand = z.RowRange(first, end);
                    using Mat output = result.RowRange(first, end);
                    ComputeChromaticityDenominator(xBand, yBand, zBand, useUvDenominator, denominator);
                    nint target = output.Data;
                    DivideWithZeroGuardInto(useX ? xBand : yBand, denominator, output, zeroMask, scale);
                    if (output.Data != target)
                    {
                        using Mat destination = result.RowRange(first, end);
                        output.CopyTo(destination);
                    }

                    first = end;
                }

                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        internal static void CreateUvChannelMats(
            OpenCvSharp.Mat XMat,
            OpenCvSharp.Mat YMat,
            OpenCvSharp.Mat ZMat,
            OpenCvSharp.Mat uMat,
            OpenCvSharp.Mat vMat)
        {
            using Mat denominator = new(), nonPositiveMask = new();
            PopulateUvChannelMats(XMat, YMat, ZMat, uMat, vMat, denominator, nonPositiveMask);
        }

        private static void PopulateUvChannelMats(Mat x, Mat y, Mat z, Mat u, Mat v, Mat denominator, Mat nonPositiveMask)
        {
            ComputeChromaticityDenominator(x, y, z, useUvDenominator: true, denominator);
            Cv2.Compare(denominator, Scalar.All(0), nonPositiveMask, CmpTypes.LE);
            Cv2.Divide(x, denominator, u, 4.0);
            Cv2.Divide(y, denominator, v, 9.0);
            u.SetTo(Scalar.All(0), nonPositiveMask);
            v.SetTo(Scalar.All(0), nonPositiveMask);
        }

        private static void ComputeChromaticityDenominator(Mat x, Mat y, Mat z, bool useUvDenominator, Mat denominator)
        {
            if (useUvDenominator)
            {
                Cv2.AddWeighted(x, 1.0, y, 15.0, 0, denominator);
                Cv2.AddWeighted(denominator, 1.0, z, 3.0, 0, denominator);
            }
            else
            {
                Cv2.Add(x, y, denominator);
                Cv2.Add(denominator, z, denominator);
            }
        }

        private static OpenCvSharp.Mat DivideWithZeroGuard(OpenCvSharp.Mat numerator, OpenCvSharp.Mat denominator, double scale = 1.0)
        {
            OpenCvSharp.Mat result = new OpenCvSharp.Mat();
            using OpenCvSharp.Mat zeroMask = new OpenCvSharp.Mat();
            DivideWithZeroGuardInto(numerator, denominator, result, zeroMask, scale);
            return result;
        }

        private static void DivideWithZeroGuardInto(Mat numerator, Mat denominator, Mat result, Mat zeroMask, double scale)
        {
            Cv2.Compare(denominator, Scalar.All(0), zeroMask, CmpTypes.LE);
            Cv2.Divide(numerator, denominator, result, scale);
            result.SetTo(Scalar.All(0), zeroMask);
        }

        internal static string GetCurveUnit(ExportChannel channel) => channel switch
        {
            ExportChannel.X or ExportChannel.Y or ExportChannel.Z => "cd/m²",
            ExportChannel.CieX or ExportChannel.CieY => "CIE xy",
            ExportChannel.CieU or ExportChannel.CieV => "CIE u′v′",
            ExportChannel.ColorDifference => "Δu′v′",
            ExportChannel.Contrast => "ratio",
            _ => channel.ToString()
        };

        public static string GetChannelLabel(ExportChannel channel)
        {
            return channel switch
            {
                ExportChannel.X => "X",
                ExportChannel.Y => "Y",
                ExportChannel.Z => "Z",
                ExportChannel.CieX => "x",
                ExportChannel.CieY => "y",
                ExportChannel.CieU => "u",
                ExportChannel.CieV => "v",
                ExportChannel.ColorDifference => "Δuv",
                ExportChannel.Contrast => Properties.Resources.Conoscope_ContrastChannel,
                _ => "Y"
            };
        }

        public static string FormatChannelValue(double value, ExportChannel channel)
        {
            if (!double.IsFinite(value))
            {
                return "--";
            }

            if (channel == ExportChannel.Contrast)
            {
                return value.ToString("F3", CultureInfo.InvariantCulture);
            }

            return channel is ExportChannel.CieX or ExportChannel.CieY or ExportChannel.CieU or ExportChannel.CieV or ExportChannel.ColorDifference
                ? value.ToString("F6", CultureInfo.InvariantCulture)
                : value.ToString("F2", CultureInfo.InvariantCulture);
        }

        public static string FormatChannelValue(double value, ExportChannel channel, int decimalPlaces)
        {
            if (!double.IsFinite(value))
            {
                return "--";
            }

            int normalizedDecimalPlaces = Math.Clamp(decimalPlaces, 0, 8);
            return value.ToString($"F{normalizedDecimalPlaces}", CultureInfo.InvariantCulture);
        }

    }
}
