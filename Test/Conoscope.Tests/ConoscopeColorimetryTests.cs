using Conoscope.Core;
using OpenCvSharp;
using System.Runtime.InteropServices;

namespace Conoscope.Tests;

public class ConoscopeColorimetryTests
{
    [Fact]
    public void ScalarReferenceColorDifferenceMatchesPointCalculation()
    {
        using Mat x = Mat.FromArray(new float[,] { { 1, 2, 0 }, { 4, 5, 6 } });
        using Mat y = Mat.FromArray(new float[,] { { 3, 4, 0 }, { 6, 7, 8 } });
        using Mat z = Mat.FromArray(new float[,] { { 5, 6, 0 }, { 8, 9, 10 } });
        const double referenceU = 0.1978;
        const double referenceV = 0.4684;

        using Mat result = ConoscopeColorimetry.CreateColorDifferenceMat(x, y, z, referenceU, referenceV);

        int rows = x.Rows;
        int columns = x.Cols;
        for (int row = 0; row < rows; row++)
        {
            for (int column = 0; column < columns; column++)
            {
                double expected = ConoscopeColorimetry.CalculateColorDifference(
                    x.At<float>(row, column),
                    y.At<float>(row, column),
                    z.At<float>(row, column),
                    referenceU,
                    referenceV);
                Assert.Equal(expected, result.At<float>(row, column), precision: 5);
            }
        }
    }

    [Fact]
    public void ImageReferenceColorDifferenceUsesPerPixelReferences()
    {
        using Mat x = new(2, 3, MatType.CV_32FC1, Scalar.All(2));
        using Mat y = new(2, 3, MatType.CV_32FC1, Scalar.All(3));
        using Mat z = new(2, 3, MatType.CV_32FC1, Scalar.All(4));
        ConoscopeChromaticity chromaticity = ConoscopeColorimetry.Calculate(2, 3, 4);
        using Mat referenceU = new(2, 3, MatType.CV_32FC1, Scalar.All(chromaticity.u));
        using Mat referenceV = new(2, 3, MatType.CV_32FC1, Scalar.All(chromaticity.v));

        using Mat result = ConoscopeColorimetry.CreateColorDifferenceMat(x, y, z, referenceU, referenceV);

        Assert.InRange(Math.Abs(result.At<float>(0, 0)), 0, 1e-6);
        Assert.InRange(Math.Abs(result.At<float>(1, 2)), 0, 1e-6);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeColorDifferenceMatchesFullImageAcrossBandEdges(bool useImageReference)
    {
        const int rows = 1025, cols = 8193;
        const double pointU = 0.1978, pointV = 0.4684;
        using Mat x = new(rows, cols, MatType.CV_32FC1, Scalar.All(1.125));
        using Mat yz = new(rows, cols, MatType.CV_32FC1, Scalar.All(2.75));
        using (Mat lastColumn = x.Col(cols - 1)) lastColumn.SetTo(Scalar.All(0));
        for (int row = 127; row < rows; row += 128)
        {
            using Mat before = x.Row(row), after = x.Row(row + 1);
            before.SetTo(Scalar.All(-49.5));
            after.SetTo(Scalar.All(row == 127 ? double.NaN : row / 37.0));
        }

        using Mat? reference = useImageReference ? new Mat(rows, cols, MatType.CV_32FC1, Scalar.All(0.375)) : null;
        using Mat u = new(), v = new(), expected = new();
        ConoscopeColorimetry.CreateUvChannelMats(x, yz, yz, u, v);
        if (reference != null)
        {
            Cv2.Subtract(u, reference, u);
            Cv2.Subtract(v, reference, v);
        }
        else
        {
            Cv2.Subtract(u, Scalar.All(pointU), u);
            Cv2.Subtract(v, Scalar.All(pointV), v);
        }
        Cv2.Magnitude(u, v, expected);

        using Mat actual = reference == null
            ? ConoscopeColorimetry.CreateColorDifferenceMat(x, yz, yz, pointU, pointV)
            : ConoscopeColorimetry.CreateColorDifferenceMat(x, yz, yz, reference, reference);
        Assert.Equal(expected.Size(), actual.Size());
        int[] expectedRow = new int[cols], actualRow = new int[cols];
        for (int row = 0; row < rows; row++)
        {
            Marshal.Copy(expected.Ptr(row), expectedRow, 0, cols);
            Marshal.Copy(actual.Ptr(row), actualRow, 0, cols);
            Assert.True(expectedRow.AsSpan().SequenceEqual(actualRow), $"Different Float32 bits at row {row}.");
        }
    }

    [Theory]
    [InlineData(ContrastReferenceKind.Black, 4, 2, 2)]
    [InlineData(ContrastReferenceKind.White, 4, 2, 0.5)]
    [InlineData(ContrastReferenceKind.Black, 4, 0, 0)]
    [InlineData(ContrastReferenceKind.White, 0, 2, 0)]
    public void ContrastMatrixMatchesScalarZeroGuard(
        ContrastReferenceKind kind,
        float current,
        float reference,
        double expected)
    {
        using Mat currentMat = new(1, 1, MatType.CV_32FC1, Scalar.All(current));
        using Mat referenceMat = new(1, 1, MatType.CV_32FC1, Scalar.All(reference));

        using Mat result = ConoscopeColorimetry.CreateContrastMat(currentMat, referenceMat, kind);

        Assert.Equal(expected, result.At<float>(0, 0), precision: 6);
    }

    [Theory]
    [InlineData(ContrastReferenceKind.Black)]
    [InlineData(ContrastReferenceKind.White)]
    public void PackedContrastMatchesOpenCvBitsIncludingTheScalarTail(ContrastReferenceKind kind)
    {
        const int rows = 37, cols = 263;
        using Mat current = new(rows, cols, MatType.CV_32FC1);
        using Mat reference = new(rows, cols, MatType.CV_32FC1);
        Span<uint> currentBits = MemoryMarshal.Cast<float, uint>(current.AsSpan<float>());
        Span<uint> referenceBits = MemoryMarshal.Cast<float, uint>(reference.AsSpan<float>());
        uint[] samples = [0, 0x80000000, 1, 0x80000001, 0x3f800000, 0xc0000000, 0x7f7fffff,
            0x7f800000, 0xff800000, 0x7f80beef, 0xffe12345, 0x7fc01234];
        for (int index = 0; index < currentBits.Length; index++)
        {
            currentBits[index] = samples[index % samples.Length];
            referenceBits[index] = samples[(index / samples.Length) % samples.Length];
        }

        Mat numerator = kind == ContrastReferenceKind.Black ? current : reference;
        Mat denominator = kind == ContrastReferenceKind.Black ? reference : current;
        using Mat mask = new(), expected = new();
        Cv2.Compare(denominator, Scalar.All(0), mask, CmpTypes.LE);
        Cv2.Divide(numerator, denominator, expected);
        expected.SetTo(Scalar.All(0), mask);

        using Mat actual = ConoscopeColorimetry.CreateContrastMat(current, reference, kind);

        Assert.True(MemoryMarshal.Cast<float, uint>(expected.AsSpan<float>())
            .SequenceEqual(MemoryMarshal.Cast<float, uint>(actual.AsSpan<float>())));
    }

    [Fact]
    public void ChromaticityMatrixKeepsLegacyInvalidDenominatorBehavior()
    {
        using Mat x = Mat.FromArray(new float[,] { { 0, -16, float.NaN } });
        using Mat y = Mat.FromArray(new float[,] { { 0, 1, 1 } });
        using Mat z = Mat.FromArray(new float[,] { { 0, 0, 0 } });

        using Mat result = ConoscopeColorimetry.CreateChannelMat(x, y, z, ExportChannel.CieU);

        Assert.Equal(0, result.At<float>(0, 0));
        Assert.Equal(0, result.At<float>(0, 1));
        Assert.True(float.IsNaN(result.At<float>(0, 2)));
    }

    [Fact]
    public void LargeChromaticityChannelsMatchFullImageAcrossBandEdges()
    {
        const int rows = 1025, cols = 8193;
        using Mat x = new(rows, cols, MatType.CV_32FC1, Scalar.All(1.125));
        using Mat y = new(rows, cols, MatType.CV_32FC1, Scalar.All(2.75));
        using Mat z = new(rows, cols, MatType.CV_32FC1, Scalar.All(3.125));
        var xRows = x.AsRows<float>();
        var yRows = y.AsRows<float>();
        for (int row = 0; row < rows; row++)
            yRows[row][cols - 1] = -0.0f;
        for (int row = 127; row < rows; row += 128)
        {
            xRows[row].Fill(-75f);
            xRows[row + 1].Fill(row == 127 ? float.NaN : row / 37f);
        }

        using Mat denominator = new(), mask = new(), expected = new();
        foreach (ExportChannel channel in new[] { ExportChannel.CieX, ExportChannel.CieY, ExportChannel.CieU, ExportChannel.CieV })
        {
            if (channel is ExportChannel.CieU or ExportChannel.CieV)
            {
                Cv2.AddWeighted(x, 1.0, y, 15.0, 0, denominator);
                Cv2.AddWeighted(denominator, 1.0, z, 3.0, 0, denominator);
            }
            else
            {
                Cv2.Add(x, y, denominator);
                Cv2.Add(denominator, z, denominator);
            }

            Cv2.Compare(denominator, Scalar.All(0), mask, CmpTypes.LE);
            Mat numerator = channel is ExportChannel.CieX or ExportChannel.CieU ? x : y;
            double scale = channel switch { ExportChannel.CieU => 4.0, ExportChannel.CieV => 9.0, _ => 1.0 };
            Cv2.Divide(numerator, denominator, expected, scale);
            expected.SetTo(Scalar.All(0), mask);

            using Mat actual = ConoscopeColorimetry.CreateChannelMat(x, y, z, channel);
            Assert.Equal(expected.Size(), actual.Size());
            var expectedRows = expected.AsRows<float>();
            var actualRows = actual.AsRows<float>();
            for (int row = 0; row < rows; row++)
            {
                Assert.True(MemoryMarshal.Cast<float, int>(expectedRows[row])
                    .SequenceEqual(MemoryMarshal.Cast<float, int>(actualRows[row])), $"Different {channel} bits at row {row}.");
            }
        }
    }

    [Fact]
    public void PairedReferenceChannelsMatchSeparateReferencePlanesBitForBit()
    {
        using Mat x = Mat.FromArray(new float[,] { { 2, -16, float.NaN, -0f, 0 }, { 1, 0, 8, float.PositiveInfinity, -4 } });
        using Mat y = Mat.FromArray(new float[,] { { 3, 1, 1, -0f, 0 }, { 0, 2, 4, 0, 1 } });
        using Mat z = Mat.FromArray(new float[,] { { 4, 0, 0, -0f, 0 }, { 2, 1, -2, 3, -5 } });
        using Mat expectedU = ConoscopeColorimetry.CreateChannelMat(x, y, z, ExportChannel.CieU);
        using Mat expectedV = ConoscopeColorimetry.CreateChannelMat(x, y, z, ExportChannel.CieV);
        using Mat u = new(), v = new();

        ConoscopeColorimetry.CreateUvChannelMats(x, y, z, u, v);

        for (int row = 0; row < 2; row++)
        for (int column = 0; column < 5; column++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(expectedU.At<float>(row, column)),
                BitConverter.SingleToInt32Bits(u.At<float>(row, column)));
            Assert.Equal(BitConverter.SingleToInt32Bits(expectedV.At<float>(row, column)),
                BitConverter.SingleToInt32Bits(v.At<float>(row, column)));
        }
    }

    [Theory]
    [InlineData(2, 3, 4)]
    [InlineData(1, 1, -2)]
    [InlineData(-16, 1, 0)]
    [InlineData(0, -0.0, 0)]
    [InlineData(double.NaN, 1, 2)]
    [InlineData(double.PositiveInfinity, 1, 2)]
    public void ScalarCoordinatesAndDifferenceKeepFullCalculationSemantics(double x, double y, double z)
    {
        const double referenceU = 0.1978, referenceV = 0.4684;
        ConoscopeChromaticity expected = ConoscopeColorimetry.Calculate(x, y, z);
        AssertBits(expected.x, ConoscopeColorimetry.GetChannelValue(x, y, z, ExportChannel.CieX));
        AssertBits(expected.y, ConoscopeColorimetry.GetChannelValue(x, y, z, ExportChannel.CieY));
        AssertBits(expected.u, ConoscopeColorimetry.GetChannelValue(x, y, z, ExportChannel.CieU));
        AssertBits(expected.v, ConoscopeColorimetry.GetChannelValue(x, y, z, ExportChannel.CieV));
        double deltaU = expected.u - referenceU, deltaV = expected.v - referenceV;
        AssertBits(Math.Sqrt(deltaU * deltaU + deltaV * deltaV),
            ConoscopeColorimetry.CalculateColorDifference(x, y, z, referenceU, referenceV));

        static void AssertBits(double expected, double actual)
            => Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(actual));
    }

    [Fact]
    public void ImageReferenceColorDifferenceAcceptsConvertibleReferenceType()
    {
        using Mat x = new(1, 1, MatType.CV_32FC1, Scalar.All(2));
        using Mat y = new(1, 1, MatType.CV_32FC1, Scalar.All(3));
        using Mat z = new(1, 1, MatType.CV_32FC1, Scalar.All(4));
        ConoscopeChromaticity chromaticity = ConoscopeColorimetry.Calculate(2, 3, 4);
        using Mat referenceU = new(1, 1, MatType.CV_64FC1, Scalar.All(chromaticity.u));
        using Mat referenceV = new(1, 1, MatType.CV_64FC1, Scalar.All(chromaticity.v));

        using Mat result = ConoscopeColorimetry.CreateColorDifferenceMat(x, y, z, referenceU, referenceV);

        Assert.InRange(Math.Abs(result.At<float>(0, 0)), 0, 1e-6);
    }
}
