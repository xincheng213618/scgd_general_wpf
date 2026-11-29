#pragma warning disable CA1507,CA1725,CA1859,CS8601,CS8602,CS8604

using ColorVision.Common.MVVM;
using ColorVision.Engine.Services;
using ColorVision.Database;
using ColorVision.ImageEditor.Draw;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace ColorVision.Engine.Templates.Jsons.DetectScreenDefects
{
    public class DetectScreenDefectItem
    {
        public int Id { get; set; }

        [JsonProperty("type")]
        public string Type { get; set; }

        [JsonProperty("x")]
        public double X { get; set; }

        [JsonProperty("y")]
        public double Y { get; set; }

        [JsonProperty("width")]
        public double Width { get; set; }

        [JsonProperty("height")]
        public double Height { get; set; }

        [JsonProperty("area")]
        public double Area { get; set; }

        [JsonProperty("contrast")]
        public double? Contrast { get; set; }

        [JsonProperty("mean_value")]
        public double? MeanValue { get; set; }

        [JsonProperty("local_mean")]
        public double? LocalMean { get; set; }
    }

    public class DetectScreenDefectsResult
    {
        [JsonProperty("AvgBrightness")]
        public double? AvgBrightness { get; set; }

        [JsonProperty("DefectCount")]
        public int DefectCount { get; set; }

        [JsonProperty("Defects")]
        public List<DetectScreenDefectItem> Defects { get; set; } = new();

        [JsonProperty("GradeLevel")]
        public string GradeLevel { get; set; }

        [JsonProperty("TimeStamp")]
        public string TimeStamp { get; set; }
    }

    public class DetectScreenDefectsDetailViewResult : IViewResult
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(DetectScreenDefectsDetailViewResult));
        public DetailCommonModel DetailCommonModel { get; set; }
        public string? ResultFileName { get; set; }
        public DetectScreenDefectsResult? DetectResult { get; set; }

        public DetectScreenDefectsDetailViewResult()
        {
        }

        public DetectScreenDefectsDetailViewResult(DetailCommonModel detailCommonModel)
        {
            DetailCommonModel = detailCommonModel;
            try
            {
                JObject payload = ReadResultObject(detailCommonModel.ResultJson);
                JToken? path = payload.GetValue(nameof(ResultFile.ResultFileName), StringComparison.OrdinalIgnoreCase);
                if (path != null && path.Type is not (JTokenType.Null or JTokenType.String))
                    throw new InvalidDataException("屏幕缺陷检测结果的 ResultFileName 必须是路径文本。");

                ResultFileName = path?.Value<string>();
                if (!string.IsNullOrWhiteSpace(ResultFileName))
                    payload = ReadResultObject(File.ReadAllText(ResultFileName));

                DetectResult = ParseInspection(payload);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
            {
                Log.Warn($"屏幕缺陷检测明细不可用：detailId={detailCommonModel.Id}, path={ResultFileName}", error);
            }
        }

        private static JObject ReadResultObject(string json)
        {
            using var text = new StringReader(json ?? string.Empty);
            using var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None };
            JObject payload = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            while (reader.Read())
            {
                // Reject invalid trailing content as well as an invalid result object.
            }
            return payload;
        }

        private static DetectScreenDefectsResult ParseInspection(JObject payload)
        {
            JToken? countToken = payload.GetValue(nameof(DetectScreenDefectsResult.DefectCount), StringComparison.OrdinalIgnoreCase);
            if (countToken?.Type is not (JTokenType.Integer or JTokenType.String)
                || !int.TryParse(countToken.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) || count < 0)
                throw new InvalidDataException("屏幕缺陷检测结果缺少有效的非负整数 DefectCount。");

            DetectScreenDefectsResult inspection = payload.ToObject<DetectScreenDefectsResult>()
                ?? throw new InvalidDataException("屏幕缺陷检测结果格式无效。");
            if (inspection.DefectCount != count || (count == 0 && inspection.Defects is { Count: > 0 }))
                throw new InvalidDataException("屏幕缺陷检测结果的 DefectCount 与明细矛盾。");

            inspection.Defects ??= [];
            for (int i = 0; i < inspection.Defects.Count; i++)
            {
                DetectScreenDefectItem defect = inspection.Defects[i]
                    ?? throw new InvalidDataException("屏幕缺陷检测明细包含空缺陷项。");
                defect.Id = i + 1;
            }
            return inspection;
        }
    }

    public class ViewHandleDetectScreenDefects : IResultHandleBase
    {
        private static readonly object DebugMenuTag = new();
        public override string Name => Properties.Resources.ScreenDefectDetection;
        public override List<ViewResultAlgType> CanHandle { get; } = new() { ViewResultAlgType.ARVR_DetectScreenDefects };

        public override void Load(ViewResultContext ctx, ViewResultAlg result)
        {
            if (result.ViewResults != null)
                return;

            if (!result.TryReadPersistedDetails(DeatilCommonDao.Instance, out var detailCommonModels) || detailCommonModels.Count == 0)
                return;

            var detectResult = new DetectScreenDefectsDetailViewResult(detailCommonModels[0]);
            result.SetResultFileCommands(detectResult.ResultFileName, Properties.Resources.ScreenDefect_SelectResultFile, Properties.Resources.ScreenDefect_OpenResultFile);
            if (!result.ContextMenu.Items.OfType<MenuItem>().Any(item => ReferenceEquals(item.Tag, DebugMenuTag)))
            {
                result.ContextMenu.Items.Add(new MenuItem
                {
                    Header = Properties.Resources.Debug,
                    Tag = DebugMenuTag,
                    Command = new RelayCommand(_ => DisplayAlgorithmManager.GetInstance().SetType(new DisplayAlgorithmParam { Type = typeof(AlgorithmDetectScreenDefects), ImageFilePath = result.FilePath })),
                });
            }

            if (detectResult.DetectResult != null)
                result.ViewResults = new ObservableCollection<IViewResult> { detectResult };
        }

        public override void Handle(ViewResultContext ctx, ViewResultAlg result)
        {
            OpenSourceImage(ctx, result);

            if (result.ViewResults?.Count != 1 || result.ViewResults[0] is not DetectScreenDefectsDetailViewResult detectView)
                return;

            var defects = detectView.DetectResult?.Defects ?? new List<DetectScreenDefectItem>();
            foreach (var item in defects)
                DrawDefect(ctx, item);

            if (ctx.ListView.View is GridView gridView)
            {
                ctx.LeftGridViewColumnVisibilitys.Clear();
                gridView.Columns.Clear();
                AddColumn(gridView, "id", nameof(DetectScreenDefectItem.Id));
                AddColumn(gridView, "type", nameof(DetectScreenDefectItem.Type));
                AddColumn(gridView, "x", nameof(DetectScreenDefectItem.X));
                AddColumn(gridView, "y", nameof(DetectScreenDefectItem.Y));
                AddColumn(gridView, "width", nameof(DetectScreenDefectItem.Width));
                AddColumn(gridView, "height", nameof(DetectScreenDefectItem.Height));
                AddColumn(gridView, "area", nameof(DetectScreenDefectItem.Area));
                AddColumn(gridView, "contrast", nameof(DetectScreenDefectItem.Contrast));
                AddColumn(gridView, "mean_value", nameof(DetectScreenDefectItem.MeanValue));
                AddColumn(gridView, "local_mean", nameof(DetectScreenDefectItem.LocalMean));
                ctx.ListView.ItemsSource = defects;
            }
        }

        public override void SideSave(ViewResultAlg result, string selectedPath)
        {
            var viewResults = result.ViewResults?.ToSpecificViewResults<DetectScreenDefectsDetailViewResult>();
            if (viewResults?.Count != 1 || viewResults[0].DetectResult is not { } detectResult)
                throw new InvalidDataException($"屏幕缺陷检测结果 {result.Id} 缺少可导出的明细。");

            string filePath = Path.Combine(selectedPath, $"{result.Batch}{result.ResultType}.csv");
            var csvBuilder = new StringBuilder();
            csvBuilder.AppendLine($"GradeLevel,{detectResult.GradeLevel}");
            csvBuilder.AppendLine($"DefectCount,{detectResult.DefectCount}");
            csvBuilder.AppendLine($"AvgBrightness,{FormatNumber(detectResult.AvgBrightness)}");
            csvBuilder.AppendLine($"TimeStamp,{detectResult.TimeStamp}");
            csvBuilder.AppendLine("id,type,x,y,width,height,area,contrast,mean_value,local_mean");
            foreach (var item in detectResult.Defects)
            {
                csvBuilder.AppendLine($"{item.Id},{item.Type},{item.X},{item.Y},{item.Width},{item.Height},{item.Area},{FormatNumber(item.Contrast)},{FormatNumber(item.MeanValue)},{FormatNumber(item.LocalMean)}");
            }
            Directory.CreateDirectory(selectedPath);
            File.AppendAllText(filePath, csvBuilder.ToString(), Encoding.UTF8);
        }

        private void DrawDefect(ViewResultContext ctx, DetectScreenDefectItem item)
        {
            DVRectangleText rectangle = new();
            rectangle.Attribute.Rect = new Rect(item.X, item.Y, item.Width, item.Height);
            rectangle.Attribute.Brush = Brushes.Transparent;
            rectangle.Attribute.Pen = new Pen(GetDefectBrush(item.Type), OverlayPenThickness);
            rectangle.Attribute.Id = item.Id;
            rectangle.Attribute.Text = item.Id.ToString();
            rectangle.Attribute.FontSize = OverlayFontSize;
            rectangle.Attribute.Msg =
                $"type:{item.Type}{Environment.NewLine}" +
                $"area:{FormatNumber(item.Area)}{Environment.NewLine}" +
                $"contrast:{FormatNumber(item.Contrast)}{Environment.NewLine}" +
                $"mean:{FormatNumber(item.MeanValue)}{Environment.NewLine}" +
                $"local:{FormatNumber(item.LocalMean)}";
            rectangle.Render();
            ctx.ImageView.AddVisual(rectangle);
        }

        private static Brush GetDefectBrush(string? defectType)
        {
            return string.Equals(defectType, "line", System.StringComparison.OrdinalIgnoreCase)
                ? Brushes.OrangeRed
                : Brushes.Red;
        }

        private static void AddColumn(GridView gridView, string header, string bindingPath)
        {
            gridView.Columns.Add(new GridViewColumn() { Header = header, DisplayMemberBinding = new Binding(bindingPath) });
        }
    }
}
