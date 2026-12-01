using Conoscope.Processing.Preprocess;
using OpenCvSharp;
using System.Runtime.InteropServices;

namespace Conoscope.Tests;

public sealed class XyzClampProcessorTests
{
    [Fact]
    public void LargeFloatPlaneKeepsOpenCvBitsAndNonPositiveCount()
    {
        const int size = 257;
        const float floor = 1e-6f;
        uint[] cases =
        [
            0x00000000, 0x80000000, 0x7f800000, 0xff800000,
            0x7fc01400, 0xffc08000, 0x00000001, 0x80000001,
            0x3f800000, 0xbf800000, 0x7f7fffff, 0xff7fffff,
        ];
        int[] bits = new int[size * size];
        for (int i = 0; i < bits.Length; ++i)
            bits[i] = unchecked((int)cases[i % cases.Length]);

        using Mat reference = new(size, size, MatType.CV_32FC1);
        Marshal.Copy(bits, 0, reference.Data, bits.Length);
        using Mat actual = reference.Clone();
        using Mat mask = new();
        Cv2.Compare(reference, Scalar.All(0), mask, CmpTypes.LE);
        int expectedCount = Cv2.CountNonZero(mask);
        reference.SetTo(Scalar.All(floor), mask);

        Assert.Equal(expectedCount, XyzClampProcessor.ClampNonPositive(actual, floor));
        int[] expectedBits = new int[bits.Length];
        Marshal.Copy(reference.Data, expectedBits, 0, expectedBits.Length);
        Marshal.Copy(actual.Data, bits, 0, bits.Length);
        Assert.Equal(expectedBits, bits);
    }
}
