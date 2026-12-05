using Conoscope.Core;
using OpenCvSharp;
using System;

namespace Conoscope.Processing.Preprocess
{
    public sealed record DustRemovalOptions(
        DustRemovalMode Mode,
        double ThresholdPercent,
        int MinArea,
        int MaxArea,
        int RepairRadius);

    internal readonly record struct DustRemovalSummary(
        int DarkComponentCount,
        int BrightComponentCount,
        int DarkPixelCount,
        int BrightPixelCount)
    {
        public bool HasCandidates => DarkPixelCount > 0 || BrightPixelCount > 0;
    }

    internal static class DustRemovalProcessor
    {
        public static DustRemovalSummary Apply(ref Mat? xMat, ref Mat? yMat, ref Mat? zMat, DustRemovalOptions options)
        {
            if (xMat == null || yMat == null || zMat == null)
            {
                return default;
            }

            using Mat? kernel = CreateBackgroundKernel(options);
            if (kernel == null)
                return default;

            using Mat darkMask = new();
            using Mat brightMask = new();
            DustRemovalSummary summary = DetectDust(yMat, options, kernel, darkMask, brightMask);
            if (summary.HasCandidates)
            {
                using Mat background = new();
                Mat? darkRepairMask = summary.DarkPixelCount > 0 ? darkMask : null;
                Mat? brightRepairMask = summary.BrightPixelCount > 0 ? brightMask : null;
                xMat = ReplaceChannelWithDustRepair(xMat, darkRepairMask, brightRepairMask, kernel, background);
                yMat = ReplaceChannelWithDustRepair(yMat, darkRepairMask, brightRepairMask, kernel, background);
                zMat = ReplaceChannelWithDustRepair(zMat, darkRepairMask, brightRepairMask, kernel, background);
            }
            return summary;
        }

        public static DustRemovalSummary ApplyToSingleChannel(ref Mat? channelMat, Mat luminanceMat, DustRemovalOptions options)
        {
            if (channelMat == null)
            {
                return default;
            }

            using Mat? kernel = CreateBackgroundKernel(options);
            if (kernel == null)
                return default;

            using Mat darkMask = new();
            using Mat brightMask = new();
            DustRemovalSummary summary = DetectDust(luminanceMat, options, kernel, darkMask, brightMask);
            if (summary.HasCandidates)
            {
                using Mat background = new();
                Mat? darkRepairMask = summary.DarkPixelCount > 0 ? darkMask : null;
                Mat? brightRepairMask = summary.BrightPixelCount > 0 ? brightMask : null;
                channelMat = ReplaceChannelWithDustRepair(channelMat, darkRepairMask, brightRepairMask, kernel, background);
            }
            return summary;
        }

        private static Mat? CreateBackgroundKernel(DustRemovalOptions options)
        {
            return options.Mode is DustRemovalMode.DarkSpot or DustRemovalMode.BrightSpot or DustRemovalMode.Both
                ? CreateEllipseKernel(options.RepairRadius * 2 + 1)
                : null;
        }

        private static Mat CreateEllipseKernel(int size)
        {
            int oddSize = ConoscopeNumericHelper.NormalizeOddKernelSize(size);
            return Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(oddSize, oddSize));
        }

        private static DustRemovalSummary DetectDust(Mat luminance, DustRemovalOptions options, Mat kernel, Mat darkMask, Mat brightMask)
        {
            int darkComponents = 0;
            int brightComponents = 0;
            using (Mat gray8 = new())
            using (Mat difference = new())
            {
                NormalizeToGray8(luminance, gray8);
                if (options.Mode is DustRemovalMode.DarkSpot or DustRemovalMode.Both)
                    darkComponents = FillDustMask(gray8, kernel, difference, darkMask, options, darkSpot: true);
                if (options.Mode is DustRemovalMode.BrightSpot or DustRemovalMode.Both)
                    brightComponents = FillDustMask(gray8, kernel, difference, brightMask, options, darkSpot: false);
            }

            if (darkComponents == 0 && brightComponents == 0)
                return default;

            using Mat dilateKernel = CreateEllipseKernel(options.RepairRadius);
            int darkPixels = darkComponents > 0 ? DilateAndCount(darkMask, dilateKernel) : 0;
            int brightPixels = brightComponents > 0 ? DilateAndCount(brightMask, dilateKernel) : 0;
            return new DustRemovalSummary(darkComponents, brightComponents, darkPixels, brightPixels);
        }

        private static int FillDustMask(Mat gray8, Mat kernel, Mat difference, Mat mask, DustRemovalOptions options, bool darkSpot)
        {
            Cv2.MorphologyEx(gray8, difference, darkSpot ? MorphTypes.Close : MorphTypes.Open, kernel);
            if (darkSpot)
                Cv2.Subtract(difference, gray8, difference);
            else
                Cv2.Subtract(gray8, difference, difference);

            double threshold = Math.Max(1, Math.Min(255, 255.0 * options.ThresholdPercent / 100.0));
            Cv2.Threshold(difference, mask, threshold, 255, ThresholdTypes.Binary);
            return FilterMaskByArea(mask, options.MinArea, options.MaxArea);
        }

        private static int DilateAndCount(Mat mask, Mat kernel)
        {
            Cv2.Dilate(mask, mask, kernel);
            return Cv2.CountNonZero(mask);
        }

        private static void NormalizeToGray8(Mat source, Mat gray8)
        {
            using Mat normalized = new();
            Cv2.Normalize(source, normalized, 0, 255, NormTypes.MinMax);
            normalized.ConvertTo(gray8, MatType.CV_8UC1);
        }

        private static unsafe int FilterMaskByArea(Mat mask, int minArea, int maxArea)
        {
            using Mat labels = new Mat();
            using Mat stats = new Mat();
            using Mat centroids = new Mat();

            int labelsCount = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids);
            bool[] acceptedLabels = new bool[labelsCount];
            int componentCount = 0;
            for (int labelIndex = 1; labelIndex < labelsCount; labelIndex++)
            {
                int area = stats.At<int>(labelIndex, 4);
                if (area < minArea || area > maxArea)
                {
                    continue;
                }

                acceptedLabels[labelIndex] = true;
                componentCount++;
            }

            // Only a mix of accepted and rejected components needs the mask rewritten.
            if (componentCount == 0 || componentCount == labelsCount - 1)
                return componentCount;

            int rows = labels.Rows;
            int columns = labels.Cols;
            for (int row = 0; row < rows; row++)
            {
                int* labelsRow = (int*)labels.Ptr(row);
                byte* maskRow = (byte*)mask.Ptr(row);
                for (int column = 0; column < columns; column++)
                {
                    if (!acceptedLabels[labelsRow[column]])
                    {
                        maskRow[column] = 0;
                    }
                }
            }

            return componentCount;
        }

        private static Mat ReplaceChannelWithDustRepair(
            Mat channel,
            Mat? darkMask,
            Mat? brightMask,
            Mat kernel,
            Mat background)
        {
            Mat result = channel.Clone();
            try
            {
                if (darkMask != null)
                {
                    Cv2.MorphologyEx(channel, background, MorphTypes.Close, kernel);
                    background.CopyTo(result, darkMask);
                }

                if (brightMask != null)
                {
                    Cv2.MorphologyEx(channel, background, MorphTypes.Open, kernel);
                    background.CopyTo(result, brightMask);
                }
            }
            catch
            {
                result.Dispose();
                throw;
            }

            channel.Dispose();
            return result;
        }
    }
}
