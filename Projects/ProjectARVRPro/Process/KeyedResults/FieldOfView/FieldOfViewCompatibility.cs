using ProjectARVRPro.Process.W51;

namespace ProjectARVRPro.Process.KeyedResults.FieldOfView
{
    internal static class FieldOfViewCompatibility
    {
        // Customer reports group White under W255. A standalone FOV key named W51
        // only participates in that group when a W51 compatibility result exists.
        internal static FieldOfViewTestResult? FindKeyedWhite(ObjectiveTestResult objective)
        {
            var results = objective.FieldOfViewTestResults;
            if (KeyedTestResultDictionary.TryGetValue(results, "White", out var white))
                return white;
            return objective.W51TestResult != null && KeyedTestResultDictionary.TryGetValue(results, W51ProcessConfig.DefaultKey, out var w51)
                ? w51 : null;
        }

        internal static bool IsProjectionOf(W51TestResult? legacy, FieldOfViewTestResult source)
        {
            return legacy != null
                && ReferenceEquals(legacy.HorizontalFieldOfViewAngle, source.HorizontalFieldOfViewAngle)
                && ReferenceEquals(legacy.VerticalFieldOfViewAngle, source.VerticalFieldOfViewAngle)
                && ReferenceEquals(legacy.DiagonalFieldOfViewAngle, source.DiagonalFieldOfViewAngle);
        }

        public static W51TestResult ToW51TestResult(FieldOfViewTestResult source)
        {
            return new W51TestResult
            {
                HorizontalFieldOfViewAngle = source.HorizontalFieldOfViewAngle,
                VerticalFieldOfViewAngle = source.VerticalFieldOfViewAngle,
                DiagonalFieldOfViewAngle = source.DiagonalFieldOfViewAngle
            };
        }
    }
}
