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

            int darkComponents;
            int brightComponents;
            using Mat darkMask = ShouldDetectDarkDust(options.Mode)
                ? CreateDustMask(yMat, options, darkSpot: true, out darkComponents)
                : CreateEmptyMask(yMat, out darkComponents);
            using Mat brightMask = ShouldDetectBrightDust(options.Mode)
                ? CreateDustMask(yMat, options, darkSpot: false, out brightComponents)
                : CreateEmptyMask(yMat, out brightComponents);

            int darkPixels = Cv2.CountNonZero(darkMask);
            int brightPixels = Cv2.CountNonZero(brightMask);
            if (darkPixels == 0 && brightPixels == 0)
            {
                return new DustRemovalSummary(darkComponents, brightComponents, darkPixels, brightPixels);
            }

            bool hasDarkDust = darkPixels > 0;
            bool hasBrightDust = brightPixels > 0;
            xMat = ReplaceChannelWithDustRepair(xMat, darkMask, brightMask, options, hasDarkDust, hasBrightDust);
            yMat = ReplaceChannelWithDustRepair(yMat, darkMask, brightMask, options, hasDarkDust, hasBrightDust);
            zMat = ReplaceChannelWithDustRepair(zMat, darkMask, brightMask, options, hasDarkDust, hasBrightDust);
            return new DustRemovalSummary(darkComponents, brightComponents, darkPixels, brightPixels);
        }

        public static DustRemovalSummary ApplyToSingleChannel(ref Mat? channelMat, Mat luminanceMat, DustRemovalOptions options)
        {
            if (channelMat == null)
            {
                return default;
            }

            int darkComponents;
            int brightComponents;
            using Mat darkMask = ShouldDetectDarkDust(options.Mode)
                ? CreateDustMask(luminanceMat, options, darkSpot: true, out darkComponents)
                : CreateEmptyMask(luminanceMat, out darkComponents);
            using Mat brightMask = ShouldDetectBrightDust(options.Mode)
                ? CreateDustMask(luminanceMat, options, darkSpot: false, out brightComponents)
                : CreateEmptyMask(luminanceMat, out brightComponents);

            int darkPixels = Cv2.CountNonZero(darkMask);
            int brightPixels = Cv2.CountNonZero(brightMask);
            if (darkPixels == 0 && brightPixels == 0)
            {
                return new DustRemovalSummary(darkComponents, brightComponents, darkPixels, brightPixels);
            }

            channelMat = ReplaceChannelWithDustRepair(channelMat, darkMask, brightMask, options, darkPixels > 0, brightPixels > 0);
            return new DustRemovalSummary(darkComponents, brightComponents, darkPixels, brightPixels);
        }

        private static bool ShouldDetectDarkDust(DustRemovalMode mode)
        {
            return mode is DustRemovalMode.DarkSpot or DustRemovalMode.Both;
        }

        private static bool ShouldDetectBrightDust(DustRemovalMode mode)
        {
            return mode is DustRemovalMode.BrightSpot or DustRemovalMode.Both;
        }

        private static Mat CreateEmptyMask(Mat source, out int componentCount)
        {
            componentCount = 0;
            return new Mat(source.Rows, source.Cols, MatType.CV_8UC1, Scalar.All(0));
        }

        private static Mat CreateDustMask(Mat luminance, DustRemovalOptions options, bool darkSpot, out int componentCount)
        {
            using Mat gray8 = NormalizeToGray8(luminance);
            int backgroundKernelSize = ConoscopeNumericHelper.NormalizeOddKernelSize(options.RepairRadius * 2 + 1);
            using Mat kernel = Cv2.GetStructuringElement(
                MorphShapes.Ellipse,
                new Size(backgroundKernelSize, backgroundKernelSize));
            using Mat background = new Mat();
            using Mat diff = new Mat();

            Cv2.MorphologyEx(gray8, background, darkSpot ? MorphTypes.Close : MorphTypes.Open, kernel);
            if (darkSpot)
            {
                Cv2.Subtract(background, gray8, diff);
            }
            else
            {
                Cv2.Subtract(gray8, background, diff);
            }

            var mask = new Mat();
            try
            {
                double threshold = Math.Max(1, Math.Min(255, 255.0 * options.ThresholdPercent / 100.0));
                Cv2.Threshold(diff, mask, threshold, 255, ThresholdTypes.Binary);
                componentCount = FilterMaskByArea(mask, options.MinArea, options.MaxArea);
                if (componentCount > 0)
                {
                    int dilateKernelSize = ConoscopeNumericHelper.NormalizeOddKernelSize(Math.Max(1, options.RepairRadius));
                    using Mat dilateKernel = Cv2.GetStructuringElement(
                        MorphShapes.Ellipse,
                        new Size(dilateKernelSize, dilateKernelSize));
                    Cv2.Dilate(mask, mask, dilateKernel);
                }

                return mask;
            }
            catch
            {
                mask.Dispose();
                throw;
            }
        }

        private static Mat NormalizeToGray8(Mat source)
        {
            Mat normalized = new Mat();
            Mat gray8 = new Mat();
            Cv2.Normalize(source, normalized, 0, 255, NormTypes.MinMax);
            normalized.ConvertTo(gray8, MatType.CV_8UC1);
            normalized.Dispose();
            return gray8;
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

            // The threshold mask already has the right pixels if no component was rejected.
            if (componentCount == labelsCount - 1)
            {
                return componentCount;
            }

            if (componentCount == 0)
            {
                mask.SetTo(Scalar.All(0));
                return 0;
            }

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
            Mat darkMask,
            Mat brightMask,
            DustRemovalOptions options,
            bool hasDarkDust,
            bool hasBrightDust)
        {
            Mat repaired = ApplyDustRepairToChannel(channel, darkMask, brightMask, options, hasDarkDust, hasBrightDust);
            channel.Dispose();
            return repaired;
        }

        private static Mat ApplyDustRepairToChannel(
            Mat source,
            Mat darkMask,
            Mat brightMask,
            DustRemovalOptions options,
            bool hasDarkDust,
            bool hasBrightDust)
        {
            Mat result = source.Clone();
            int backgroundKernelSize = ConoscopeNumericHelper.NormalizeOddKernelSize(options.RepairRadius * 2 + 1);
            using Mat kernel = Cv2.GetStructuringElement(
                MorphShapes.Ellipse,
                new Size(backgroundKernelSize, backgroundKernelSize));

            if (hasDarkDust)
            {
                using Mat darkBackground = new Mat();
                Cv2.MorphologyEx(source, darkBackground, MorphTypes.Close, kernel);
                darkBackground.CopyTo(result, darkMask);
            }

            if (hasBrightDust)
            {
                using Mat brightBackground = new Mat();
                Cv2.MorphologyEx(source, brightBackground, MorphTypes.Open, kernel);
                brightBackground.CopyTo(result, brightMask);
            }

            return result;
        }
    }
}
