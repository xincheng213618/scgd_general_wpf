#pragma warning disable CA1859,CA2249,CS8602,CS8604,CS8629
using ColorVision.Common.MVVM;
using ColorVision.Engine.Media;
using MQTTMessageLib.Algorithm;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Controls;

namespace ColorVision.Engine.Templates.POI.AlgorithmImp
{
    public class PoiResultCIEYData : PoiResultData, IViewResult
    {
        /// <summary>
        /// 保存仅包含 Y 的 CSV
        /// </summary>
        /// <param name="items">数据集合</param>
        /// <param name="fileName">文件名</param>
        /// <param name="includeLegacyStats">是否附加旧版“统计信息”表格</param>
        public static void SaveCsv(ObservableCollection<PoiResultCIEYData> items, string fileName, bool includeLegacyStats = true)
        {
            var culture = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();

            // --------------- 数据区列头 ---------------
            var headers = new[] { "Id", Properties.Resources.Name, Properties.Resources.Position, Properties.Resources.Size, Properties.Resources.Shape, "Y" };
            sb.AppendLine(string.Join(",", headers));

            if (items == null || items.Count == 0)
            {
                // 空数据也保持格式：空行 + Measurement + （可选）统计信息
                AppendBlankLines(sb, 3, headers.Length);
                AppendMeasurementSection(sb, null, default);
                if (includeLegacyStats) AppendLegacyStats(sb, null, default);
                File.WriteAllText(fileName, sb.ToString(), Encoding.UTF8);
                return;
            }

            // --------------- 数据行 ---------------
            foreach (var it in items)
            {
                PoiPoint point = it.Point;
                sb.Append(culture, $"{point?.Id},{EscapeCsv(it.Name)},");
                // Preserve the historical culture of the compound coordinate fields.
                if (point != null)
                    sb.Append($"{point.PixelX}|{point.PixelY},{point.Width}|{point.Height}");
                else
                    sb.Append("|,|");
                sb.Append(culture, $",{EscapeCsv(it.Shapes)},{it.Y}").AppendLine();
            }

            // --------------- 空行 ---------------
            AppendBlankLines(sb, 3, headers.Length - 1); // -1 -> (列数-1)个逗号

            // --------------- Measurement Section ---------------
            LuminanceExportStatistics stats = CalculateExportStatistics(items, includeLegacyStats);
            AppendMeasurementSection(sb, items, stats);

            // --------------- 旧版统计信息（可选）---------------
            if (includeLegacyStats)
                AppendLegacyStats(sb, items, stats);

            File.WriteAllText(fileName, sb.ToString(), Encoding.UTF8);
        }

        private readonly record struct LuminanceExportStatistics(double Average, double Maximum, double Minimum, double Variance,
            int MaximumIndex, int MinimumIndex);

        private static LuminanceExportStatistics CalculateExportStatistics(ObservableCollection<PoiResultCIEYData> items, bool includeLegacyStats)
        {
            var luminances = items.Select(item => item.Y).ToList();
            double average = luminances.Average();
            double maximum = luminances.Max();
            double minimum = luminances.Min();
            double variance = luminances.Sum(value => Math.Pow(value - average, 2)) / luminances.Count;
            return new(average, maximum, minimum, variance,
                includeLegacyStats ? luminances.IndexOf(maximum) : -1,
                includeLegacyStats ? luminances.IndexOf(minimum) : -1);
        }

        #region Measurement Section

        /// <summary>
        /// 输出 Measurement Item 统计块
        /// 仅包含 Y 相关：Center / Avg / Max / Min / Uniformities / Standard Deviation
        /// </summary>
        private static void AppendMeasurementSection(StringBuilder sb, ObservableCollection<PoiResultCIEYData>? items, LuminanceExportStatistics stats)
        {
            sb.AppendLine("Measurement Item,Value,Unit,,,,,,,,,,,,");
            if (items == null || items.Count == 0) return;

            var culture = CultureInfo.InvariantCulture;
            double avg = stats.Average;
            double max = stats.Maximum;
            double min = stats.Minimum;
            double std = Math.Sqrt(stats.Variance);

            var center = FindCenterPoint(items);

            double uniformityMinDivMax = max != 0 ? min / max * 100.0 : 0;
            double uniformityDiffDivAvg = avg != 0 ? (max - min) / avg * 100.0 : 0;
            double uniformityDiffDivMax = max != 0 ? (max - min) / max * 100.0 : 0;
            double stdPercent = avg != 0 ? std / avg * 100.0 : 0;

            void Row(string item, object? value, string unit = "")
            {
                sb.AppendLine(string.Join(",",
                    EscapeCsv(item),
                    value == null ? "" : Convert.ToString(value, culture),
                    unit,
                    "", "", "", "", "", "", "", "", "", ""));
            }

            Row("Center Luminance", center == null ? "" : center.Y.ToString(culture), "cd/m^2");
            Row("Average Luminance", avg.ToString(culture), "cd/m^2");
            Row("Max Luminance", max.ToString(culture), "cd/m^2");
            Row("Min Luminance", min.ToString(culture), "cd/m^2");
            Row("Luminance uniformity(Min/Max*100%)", uniformityMinDivMax.ToString(culture), "%");
            Row("Luminance uniformity((Max-Min)/Avg*100%)", uniformityDiffDivAvg.ToString(culture), "%");
            Row("Luminance uniformity(((Max-Min)/Max*100%)", uniformityDiffDivMax.ToString(culture), "%");
            Row("Standard Deviation Lv", std.ToString(culture), "STDEV(Lv)");
            Row("Standard Deviation Lv (%)", stdPercent.ToString(culture), "% (Stdev/Avg*100%)");

            // 色度 / CCT / 波长等因单通道缺失，不输出
        }

        #endregion

        #region Legacy Stats Section

        /// <summary>
        /// 旧版统计信息：仅 Y
        /// 表头：属性,最大值,最大值所在名称,最小值,最小值所在名称,平均值,方差,均匀性
        /// 均匀性 = (Min/Max)*100
        /// </summary>
        private static void AppendLegacyStats(StringBuilder sb, ObservableCollection<PoiResultCIEYData>? items, LuminanceExportStatistics stats)
        {
            sb.AppendLine();
            sb.AppendLine("统计信息");
            sb.AppendLine("属性,最大值,最大值所在名称,最小值,最小值所在名称,平均值,方差,均匀性");

            if (items == null || items.Count == 0) return;

            var culture = CultureInfo.InvariantCulture;
            double max = stats.Maximum;
            double min = stats.Minimum;
            double uniformity = max != 0 ? (min / max) * 100.0 : 0;

            string nameMax = GetDisplayName(items, stats.MaximumIndex);
            string nameMin = GetDisplayName(items, stats.MinimumIndex);

            string line = string.Join(",",
                "Y",
                max.ToString(culture),
                EscapeCsv(nameMax),
                min.ToString(culture),
                EscapeCsv(nameMin),
                stats.Average.ToString(culture),
                stats.Variance.ToString(culture),
                uniformity.ToString("F2", culture));

            sb.AppendLine(line);
        }

        #endregion

        #region Helpers

        private static void AppendBlankLines(StringBuilder sb, int count, int commaCountPerLine)
        {
            // commaCountPerLine = 列数 - 1
            string line = new string(',', commaCountPerLine);
            for (int i = 0; i < count; i++)
                sb.AppendLine(line);
        }

        private static PoiResultCIEYData? FindCenterPoint(IList<PoiResultCIEYData> list)
        {
            if (list == null || list.Count == 0) return null;

            // 1) 名称包含 Center
            var centerByName = list.FirstOrDefault(o =>
                !string.IsNullOrEmpty(o.Name) &&
                o.Name.IndexOf("Center", StringComparison.OrdinalIgnoreCase) >= 0);
            if (centerByName != null) return centerByName;

            // 2) 按几何中心
            double avgX = list.Average(o => (double)(o.Point?.PixelX ?? 0));
            double avgY = list.Average(o => (double)(o.Point?.PixelY ?? 0));

            PoiResultCIEYData? closest = null;
            double best = double.MaxValue;
            foreach (var it in list)
            {
                double dx = (it.Point?.PixelX ?? 0) - avgX;
                double dy = (it.Point?.PixelY ?? 0) - avgY;
                double d2 = dx * dx + dy * dy;
                if (d2 < best)
                {
                    best = d2;
                    closest = it;
                }
            }
            return closest;
        }

        private static string GetDisplayName(IList<PoiResultCIEYData> list, int index)
        {
            if (index < 0 || index >= list.Count) return "";
            var it = list[index];
            if (string.IsNullOrWhiteSpace(it.Name))
            {
                // 尝试用 POI Id 或 P_index
                if (it.Point != null)
                    return $"P_{it.Point.Id}";
                return $"P_{index}";
            }
            return it.Name;
        }

        private static string EscapeCsv(string? s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Contains('"')) s = s.Replace("\"", "\"\"");
            if (s.Contains(',') || s.Contains('\n') || s.Contains('\r'))
                return $"\"{s}\"";
            return s;
        }

        #endregion




        public double Y { get { return _Y; } set { _Y = value; OnPropertyChanged(); } }
        private double _Y;

        public PoiResultCIEYData(PoiPointResultModel pOIPointResultModel) : base(pOIPointResultModel)
        {
            if (pOIPointResultModel.Value != null)
            {
                POIResultDataCIEY pOIDataCIEY = JsonConvert.DeserializeObject<POIResultDataCIEY>(pOIPointResultModel.Value);
                Y = CVCIEShowConfig.Instance.CreateValueNormalizer()(pOIDataCIEY.Y);
            }
        }

        public PoiResultCIEYData() : base()
        {
        }

    }

    public class PoiResultData : ViewModelBase, IViewResult
    {
        public ContextMenu ContextMenu { get; set; }
        public PoiResultData()
        {

        }

        public PoiPointResultModel POIPointResultModel { get; set; }

        public PoiResultData(PoiPointResultModel pOIPointResultModel)
        {
            POIPointResultModel = pOIPointResultModel;
            Point = new PoiPoint(pOIPointResultModel.PoiId, pOIPointResultModel.Pid ?? -1, pOIPointResultModel.PoiName, pOIPointResultModel.PoiType.ToPoiShape(), pOIPointResultModel.PoiX ?? 0, pOIPointResultModel.PoiY ?? 0, pOIPointResultModel.PoiWidth ?? 0, pOIPointResultModel.PoiHeight ?? 0);
        }
        public int Id { get => _Id; set { _Id = value; OnPropertyChanged(); } }
        private int _Id;


        public PoiPoint Point { get => _point; set { _point = value; OnPropertyChanged(); } }
        private PoiPoint _point = new();

        public string Name { get => Point.Name; set { Point.Name = value; OnPropertyChanged(); } }

        public string PixelPos => string.Format("{0},{1}", Point.PixelX, Point.PixelY);

        public string PixelSize => string.Format("{0},{1}", Point.Width, Point.Height);

        public string Shapes => Point.RegionShapeName ?? (Point.PointType switch
        {
            PoiShape.None => "None",
            PoiShape.Point or PoiShape.LegacySolidPoint => "点",
            PoiShape.Rect or PoiShape.LeftTopRect => "矩形",
            PoiShape.Polygon => "多边形",
            PoiShape.Quadrilateral => "四边形",
            PoiShape.Circle or _ => "圆形 ",
        });
    }
}
