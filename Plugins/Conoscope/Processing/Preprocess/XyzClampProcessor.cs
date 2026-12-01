using OpenCvSharp;
using System;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Conoscope.Processing.Preprocess
{
    internal static class XyzClampProcessor
    {
        public static unsafe int ClampNonPositive(Mat mat, float lowerBound)
        {
            const int minimumVectorSamples = 65_536;
            if (Avx.IsSupported && lowerBound > 0f && float.IsNormal(lowerBound)
                && mat.Dims == 2 && mat.Type() == MatType.CV_32FC1 && mat.IsContinuous()
                && mat.Total() is long total and >= minimumVectorSamples and <= int.MaxValue)
            {
                int changed = ClampContiguous((float*)mat.Data, (int)total, lowerBound);
                GC.KeepAlive(mat);
                return changed;
            }

            using Mat mask = new Mat();
            Cv2.Compare(mat, Scalar.All(0), mask, CmpTypes.LE);
            int count = Cv2.CountNonZero(mask);
            if (count > 0)
            {
                mat.SetTo(Scalar.All(lowerBound), mask);
            }

            return count;
        }

        private static unsafe int ClampContiguous(float* data, int count, float lowerBound)
        {
            // Process on the caller's thread so subnormal comparisons follow its FP controls.
            int changed = 0;
            int index = 0;
            var floor = Vector256.Create(lowerBound);
            for (; index <= count - Vector256<float>.Count; index += Vector256<float>.Count)
            {
                var values = Avx.LoadVector256(data + index);
                var replace = Avx.Compare(values, Vector256<float>.Zero, FloatComparisonMode.OrderedLessThanOrEqualNonSignaling);
                uint mask = (uint)Avx.MoveMask(replace);
                if (mask == 0) continue;
                Avx.Store(data + index, Avx.BlendVariable(values, floor, replace));
                changed += BitOperations.PopCount(mask);
            }

            for (; index < count; ++index)
            {
                if (!(data[index] <= 0f)) continue;
                data[index] = lowerBound;
                ++changed;
            }
            return changed;
        }
    }
}
