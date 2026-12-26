using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace ProjectARVRPro.Process.Chessboard
{
    [JsonConverter(typeof(StringEnumConverter))]
    public enum ChessboardFirstPointColor
    {
        Auto,
        Black,
        White
    }

    [JsonConverter(typeof(StringEnumConverter))]
    public enum ChessboardCellColor
    {
        Black,
        White
    }

    public sealed class ChessboardPoiClassification
    {
        public PoiResultCIExyuvData Point { get; init; } = null!;
        public int RowIndex { get; init; }
        public int ColumnIndex { get; init; }
        public ChessboardCellColor CellColor { get; init; }
    }

    public sealed class ChessboardContrastCalculationResult
    {
        public bool Success { get; init; }
        public string ErrorMessage { get; init; } = string.Empty;
        public int RowCount { get; init; }
        public int ColumnCount { get; init; }
        public ChessboardFirstPointColor RequestedFirstPointColor { get; init; }
        public ChessboardCellColor ResolvedFirstPointColor { get; init; }
        public IReadOnlyList<ChessboardPoiClassification> ClassifiedPoints { get; init; } = Array.Empty<ChessboardPoiClassification>();
        public double BrightLuminance { get; init; }
        public double BrightMinLuminance { get; init; }
        public double BrightMaxLuminance { get; init; }
        public double BrightUniformity { get; init; }
        public double RawDarkLuminance { get; init; }
        public double DarkMinLuminance { get; init; }
        public double DarkMaxLuminance { get; init; }
        public double DarkUniformity { get; init; }
        public double StrayLightCoefficient { get; init; }
        public double StrayLightOffset { get; init; }
        public double CorrectedDarkLuminance { get; init; }
        public double CorrectedContrast { get; init; }
        public bool AllowNegativeCorrectedDarkLuminance { get; init; }
    }

    public static class ChessboardContrastCalculator
    {
        // 服务只提供亮暗比。本地也先取比值，避免等对比度时暗格相减的舍入残差被放大。
        internal static string? CompensateContrast(double measured, double engineContrast, bool allowNegative, out double corrected)
        {
            corrected = 0;
            if (!double.IsFinite(measured) || measured <= 0)
                return "光机补偿要求实测棋盘格对比度为大于 0 的有限值。";
            if (!double.IsFinite(engineContrast) || engineContrast <= 0 || !double.IsFinite(1 / engineContrast))
                return "光机棋盘格对比度无效。";
            double denominator = 1 - measured / engineContrast;
            if (denominator == 0 || !double.IsFinite(denominator))
                return "光机补偿后的暗格亮度为零或无效，请检查光机棋盘格对比度。";
            if (denominator < 0 && !allowNegative)
                return "光机补偿后的暗格亮度为负值，请检查光机棋盘格对比度。";
            corrected = measured / denominator;
            return double.IsFinite(corrected) ? null : "光机补偿后的棋盘格对比度无效。";
        }

        public static ChessboardContrastCalculationResult Calculate(
            IReadOnlyList<PoiResultCIExyuvData>? points,
            int configuredRowCount,
            int configuredColumnCount,
            ChessboardFirstPointColor firstPointColor,
            double strayLightCoefficient,
            bool allowNegativeCorrectedDarkLuminance) =>
            Calculate(points, configuredRowCount, configuredColumnCount, firstPointColor, strayLightCoefficient, allowNegativeCorrectedDarkLuminance, null);

        internal static ChessboardContrastCalculationResult Calculate(
            IReadOnlyList<PoiResultCIExyuvData>? points, int configuredRowCount, int configuredColumnCount,
            ChessboardFirstPointColor firstPointColor, double strayLightCoefficient, bool allowNegativeCorrectedDarkLuminance,
            double? engineContrast)
        {
            if (points == null || points.Count == 0)
                return Fail("未找到可用于本地计算的POI数据。");

            if (engineContrast == null && (!double.IsFinite(strayLightCoefficient) || strayLightCoefficient < 0))
                return Fail("杂散光系数必须是大于或等于0的有限数值。");

            GridLuminance? grid = MeasureGrid(points, configuredRowCount, configuredColumnCount, firstPointColor, out string error);
            if (grid is not { } measured)
                return Fail(error);

            var (rowCount, columnCount, resolvedFirstPointColor, spatiallyOrderedPoints, bright, dark) = measured;
            bool firstPatternIsBlack = resolvedFirstPointColor == ChessboardCellColor.Black;
            double brightLuminance = bright.Average;
            double rawDarkLuminance = dark.Average;
            double brightMinLuminance = bright.Minimum;
            double brightMaxLuminance = bright.Maximum;
            double darkMinLuminance = dark.Minimum;
            double darkMaxLuminance = dark.Maximum;
            double offset, correctedDarkLuminance, correctedContrast;
            if (engineContrast is double baseline)
            {
                if (CompensateContrast(brightLuminance / rawDarkLuminance, baseline, allowNegativeCorrectedDarkLuminance, out correctedContrast) is { } message)
                    return Fail(message);
                strayLightCoefficient = 1 / baseline;
                offset = brightLuminance / baseline;
                correctedDarkLuminance = brightLuminance / correctedContrast;
                if (!double.IsFinite(offset) || !double.IsFinite(correctedDarkLuminance) || correctedDarkLuminance == 0)
                    return Fail("光机补偿后的暗格亮度为零或无效，请检查光机棋盘格对比度。");
            }
            else
            {
                offset = brightLuminance * strayLightCoefficient;
                if (!double.IsFinite(brightLuminance) || !double.IsFinite(rawDarkLuminance) || !double.IsFinite(offset))
                    return Fail("棋盘格亮暗区均值或补偿量无效。");
                correctedDarkLuminance = rawDarkLuminance - offset;
                if (!double.IsFinite(correctedDarkLuminance) || correctedDarkLuminance == 0)
                    return Fail("修正后的暗格平均亮度不能为0，请检查杂散光系数和POI数据。");
                if (correctedDarkLuminance < 0 && !allowNegativeCorrectedDarkLuminance)
                    return Fail("修正后的暗格平均亮度为负值，如需保留并显示该结果，请启用负值修正结果开关。");
                correctedContrast = brightLuminance / correctedDarkLuminance;
            }
            if (!double.IsFinite(correctedContrast))
                return Fail("修正后的棋盘格对比度无效。");

            var classifiedPoints = new List<ChessboardPoiClassification>(spatiallyOrderedPoints.Count);
            for (int row = 0; row < rowCount; row++)
            {
                for (int column = 0; column < columnCount; column++)
                {
                    bool usesFirstPattern = ((row + column) & 1) == 0;
                    classifiedPoints.Add(new ChessboardPoiClassification
                    {
                        Point = spatiallyOrderedPoints[row * columnCount + column],
                        RowIndex = row,
                        ColumnIndex = column,
                        CellColor = usesFirstPattern == firstPatternIsBlack ? ChessboardCellColor.Black : ChessboardCellColor.White
                    });
                }
            }

            return new ChessboardContrastCalculationResult
            {
                Success = true,
                RowCount = rowCount,
                ColumnCount = columnCount,
                RequestedFirstPointColor = firstPointColor,
                ResolvedFirstPointColor = resolvedFirstPointColor,
                ClassifiedPoints = classifiedPoints,
                BrightLuminance = brightLuminance,
                BrightMinLuminance = brightMinLuminance,
                BrightMaxLuminance = brightMaxLuminance,
                BrightUniformity = CalculateUniformity(brightMinLuminance, brightMaxLuminance),
                RawDarkLuminance = rawDarkLuminance,
                DarkMinLuminance = darkMinLuminance,
                DarkMaxLuminance = darkMaxLuminance,
                DarkUniformity = CalculateUniformity(darkMinLuminance, darkMaxLuminance),
                StrayLightCoefficient = strayLightCoefficient,
                StrayLightOffset = offset,
                CorrectedDarkLuminance = correctedDarkLuminance,
                CorrectedContrast = correctedContrast,
                AllowNegativeCorrectedDarkLuminance = allowNegativeCorrectedDarkLuminance
            };
        }

        internal static (double White, double Black)? MeasureAverages(IReadOnlyList<PoiResultCIExyuvData> points,
            int rowCount, int columnCount, ChessboardFirstPointColor firstPointColor)
        {
            if (MeasureGrid(points, rowCount, columnCount, firstPointColor, out _) is not { } grid)
                return null;
            double white = grid.Bright.Average, black = grid.Dark.Average;
            return double.IsFinite(white) && double.IsFinite(black) ? (white, black) : null;
        }

        private readonly record struct GridLuminance(int RowCount, int ColumnCount, ChessboardCellColor FirstPointColor,
            IReadOnlyList<PoiResultCIExyuvData> Points, LuminanceMetrics Bright, LuminanceMetrics Dark);

        private static GridLuminance? MeasureGrid(IReadOnlyList<PoiResultCIExyuvData> points,
            int configuredRowCount, int configuredColumnCount, ChessboardFirstPointColor firstPointColor, out string error)
        {
            if (!TryResolveDimensions(points.Count, configuredRowCount, configuredColumnCount, out int rowCount, out int columnCount, out string dimensionError))
            {
                error = dimensionError;
                return null;
            }

            if (points.Any(point => point?.Point == null || !double.IsFinite(point.Y)))
            {
                error = "POI中存在无效的位置或亮度数据。";
                return null;
            }

            var spatiallyOrderedPoints = points
                .OrderBy(point => point.Point.PixelY)
                .ThenBy(point => point.Point.PixelX)
                .Chunk(columnCount)
                .SelectMany(row => row.OrderBy(point => point.Point.PixelX))
                .ToList();

            LuminanceMetrics firstPattern = default;
            LuminanceMetrics secondPattern = default;
            for (int row = 0; row < rowCount; row++)
            {
                for (int column = 0; column < columnCount; column++)
                {
                    double luminance = spatiallyOrderedPoints[row * columnCount + column].Y;
                    if (((row + column) & 1) == 0)
                        firstPattern.Add(luminance);
                    else
                        secondPattern.Add(luminance);
                }
            }

            if (firstPattern.Count == 0 || secondPattern.Count == 0)
            {
                error = "棋盘格必须同时包含黑格和白格。";
                return null;
            }

            ChessboardCellColor resolvedFirstPointColor;
            if (firstPointColor == ChessboardFirstPointColor.Auto)
            {
                double firstAverage = firstPattern.Average;
                double secondAverage = secondPattern.Average;
                if (AreNearlyEqual(firstAverage, secondAverage))
                {
                    error = "Auto无法根据亮度判断左上角黑白属性，请检查POI数据或手动指定左上角颜色。";
                    return null;
                }

                resolvedFirstPointColor = firstAverage < secondAverage
                    ? ChessboardCellColor.Black
                    : ChessboardCellColor.White;
            }
            else
            {
                resolvedFirstPointColor = firstPointColor == ChessboardFirstPointColor.Black
                    ? ChessboardCellColor.Black
                    : ChessboardCellColor.White;
            }

            bool firstPatternIsBlack = resolvedFirstPointColor == ChessboardCellColor.Black;
            LuminanceMetrics dark = firstPatternIsBlack ? firstPattern : secondPattern;
            LuminanceMetrics bright = firstPatternIsBlack ? secondPattern : firstPattern;
            error = string.Empty;
            return new(rowCount, columnCount, resolvedFirstPointColor, spatiallyOrderedPoints, bright, dark);
        }

        private struct LuminanceMetrics
        {
            private double _sum;

            internal int Count { get; private set; }
            internal double Average => _sum / Count;
            internal double Minimum { get; private set; }
            internal double Maximum { get; private set; }

            internal void Add(double value)
            {
                if (Count == 0)
                {
                    _sum = value;
                    Minimum = value;
                    Maximum = value;
                }
                else
                {
                    _sum += value;
                    if (value < Minimum)
                        Minimum = value;
                    if (value > Maximum)
                        Maximum = value;
                }
                Count++;
            }
        }

        private static bool AreNearlyEqual(double left, double right)
        {
            double scale = Math.Max(1, Math.Max(Math.Abs(left), Math.Abs(right)));
            return Math.Abs(left - right) <= scale * 1e-9;
        }

        private static double CalculateUniformity(double minimum, double maximum) => maximum == 0 ? 0 : minimum / maximum;

        private static bool TryResolveDimensions(int pointCount, int configuredRowCount, int configuredColumnCount, out int rowCount, out int columnCount, out string errorMessage)
        {
            rowCount = configuredRowCount;
            columnCount = configuredColumnCount;
            errorMessage = string.Empty;

            if (configuredRowCount == 0 && configuredColumnCount == 0)
            {
                int squareSize = (int)Math.Sqrt(pointCount);
                if (squareSize * squareSize != pointCount)
                {
                    errorMessage = $"{pointCount}个POI不能自动推断为方阵，请显式设置棋盘格行数和列数。";
                    return false;
                }

                rowCount = squareSize;
                columnCount = squareSize;
                return true;
            }

            if (configuredRowCount <= 0 || configuredColumnCount <= 0)
            {
                errorMessage = "棋盘格行数和列数必须同时为0（自动方阵）或同时大于0。";
                return false;
            }

            if ((long)configuredRowCount * configuredColumnCount != pointCount)
            {
                errorMessage = $"棋盘格配置为{configuredRowCount}x{configuredColumnCount}，但实际有{pointCount}个POI。";
                return false;
            }

            return true;
        }

        private static ChessboardContrastCalculationResult Fail(string errorMessage) => new()
        {
            Success = false,
            ErrorMessage = errorMessage
        };
    }
}
