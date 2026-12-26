using ProjectARVRPro.Process.W255;

namespace ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity
{
    internal static class LuminanceChromaticityCompatibility
    {
        internal static bool IsProjectionOf(W255TestResult? legacy, LuminanceChromaticityTestResult? source)
        {
            return legacy != null && source != null
                && ReferenceEquals(legacy.PoixyuvDatas, source.PoixyuvDatas)
                && ReferenceEquals(legacy.CenterLunimance, source.CenterLuminance);
        }

        public static W255TestResult ToW255TestResult(LuminanceChromaticityTestResult source)
        {
            return new W255TestResult
            {
                PoixyuvDatas = source.PoixyuvDatas,
                LuminanceUniformity = source.LuminanceUniformity,
                ColorUniformity = source.ColorUniformity,
                ColorCenterRmsToD65 = source.ColorCenterRmsToD65,
                CenterCorrelatedColorTemperature = source.CenterCorrelatedColorTemperature,
                CenterLunimance = source.CenterLuminance,
                AverageLuminance = source.AverageLuminance,
                MaximumLuminance = source.MaximumLuminance,
                MinimumLuminance = source.MinimumLuminance,
                WaveguideEfficiency = source.WaveguideEfficiency,
                WaveguideUniformity = source.WaveguideUniformity,
                CenterCIE1931ChromaticCoordinatesx = source.CenterCIE1931ChromaticCoordinatesx,
                CenterCIE1931ChromaticCoordinatesy = source.CenterCIE1931ChromaticCoordinatesy,
                CenterCIE1976ChromaticCoordinatesu = source.CenterCIE1976ChromaticCoordinatesu,
                CenterCIE1976ChromaticCoordinatesv = source.CenterCIE1976ChromaticCoordinatesv
            };
        }
    }
}
