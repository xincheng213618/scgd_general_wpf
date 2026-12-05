#pragma warning disable CA1725,CS8601,CS8602

using ColorVision.Common.MVVM;
using ColorVision.Engine.Services;
using ColorVision.Common.Utilities;
using ColorVision.Database;
using ColorVision.ImageEditor.Draw;
using log4net;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace ColorVision.Engine.Templates.Jsons.LEDStripDetectionV2
{
    /// <summary>
    /// 单个端点坐标
    /// </summary>
    public class EndPoint
    {
        private int? _x;
        private int? _y;

        [JsonProperty("x")]
        public int X { get => _x.GetValueOrDefault(); set => _x = value; }

        [JsonProperty("y")]
        public int Y { get => _y.GetValueOrDefault(); set => _y = value; }

        internal bool HasCoordinates => _x.HasValue && _y.HasValue;
    }

    /// <summary>
    /// 单个检测结果条目
    /// </summary>
    public class LEDStripPointResult
    {
        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("physicalLength")]
        public double PhysicalLength { get; set; }

        [JsonProperty("pixLength")]
        public double PixLength { get; set; }

        [JsonProperty("endPoint")]
        public List<EndPoint> EndPoints { get; set; }
    }

    /// <summary>
    /// LED灯条检测V2的结果集
    /// </summary>
    public class LEDStripDetectionV2Result
    {
        [JsonProperty("result")]
        public List<LEDStripPointResult> Result { get; set; }
    }

    public class LEDStripDetailViewResult : IViewResult
    {
        public DetailCommonModel DetailCommonModel { get; set; }

        public LEDStripDetectionV2Result LEDStripResult { get; set; }
        public string? ResultFileName { get; set; }

        internal Exception? ReadError { get; }
        internal List<LEDStripPointResult>? UsableItems => LEDStripResult?.Result is { } items && items.TrueForAll(item =>
            item != null && item.EndPoints is { Count: >= 2 } points && points[0]?.HasCoordinates == true && points[1]?.HasCoordinates == true &&
            double.IsFinite(item.PhysicalLength) && double.IsFinite(item.PixLength)) ? items : null;

        public LEDStripDetailViewResult() { }

        public LEDStripDetailViewResult(DetailCommonModel detailCommonModel)
        {
            DetailCommonModel = detailCommonModel;
            if (string.IsNullOrWhiteSpace(detailCommonModel.ResultJson)) return;

            try
            {
                ResultFileName = JsonConvert.DeserializeObject<ResultFile>(detailCommonModel.ResultJson)?.ResultFileName;
                if (File.Exists(ResultFileName))
                    LEDStripResult = JsonConvert.DeserializeObject<LEDStripDetectionV2Result>(File.ReadAllText(ResultFileName));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                ReadError = error;
            }
        }
    }


    public class ViewHandleLEDStripDetectionV2 : IResultHandleBase
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ViewHandleLEDStripDetectionV2));
        private static readonly string[] Columns = ["name", "physicalLength", "pixLength", "x1", "y1", "x2", "y2"];

        public override List<ViewResultAlgType> CanHandle { get; } = new List<ViewResultAlgType>() { ViewResultAlgType.LEDStripDetection};
        public override bool CanHandle1(ViewResultAlg result)
        {
            if (result.Version != "2.0") return false;
            return base.CanHandle1(result);
        }

        public override void SideSave(ViewResultAlg result, string selectedPath)
        {
            var items = GetItems(result) ?? throw new InvalidDataException($"灯条检测 2.0 结果 {result.Id} 缺少可导出的明细。");

            var csvBuilder = new StringBuilder();
            using (var writer = new StringWriter(csvBuilder, CultureInfo.InvariantCulture))
            using (var csv = new CsvHelper.CsvWriter(writer, CultureInfo.InvariantCulture))
            {
                foreach (string column in Columns) csv.WriteField(column);
                csv.NextRecord();
                foreach (var item in items)
                {
                    var first = item.EndPoints[0];
                    var second = item.EndPoints[1];
                    csv.WriteField(item.Name);
                    csv.WriteField(item.PhysicalLength.ToString(CultureInfo.CurrentCulture));
                    csv.WriteField(item.PixLength.ToString(CultureInfo.CurrentCulture));
                    csv.WriteField(first.X.ToString(CultureInfo.CurrentCulture));
                    csv.WriteField(first.Y.ToString(CultureInfo.CurrentCulture));
                    csv.WriteField(second.X.ToString(CultureInfo.CurrentCulture));
                    csv.WriteField(second.Y.ToString(CultureInfo.CurrentCulture));
                    csv.NextRecord();
                }
            }

            Directory.CreateDirectory(selectedPath);
            string filePath = Path.Combine(selectedPath, Tool.SanitizeFileName($"{result.Batch}{result.ResultType}_LEDStripV2.csv"));
            File.AppendAllText(filePath, csvBuilder.ToString(), Encoding.UTF8);
        }


        public override void Load(ViewResultContext ctx, ViewResultAlg result)
        {
            if (result.ViewResults != null ||
                !result.TryReadPersistedDetails(DeatilCommonDao.Instance, out var detailCommonModels)) return;

            var detail = detailCommonModels.Count > 0 ? new LEDStripDetailViewResult(detailCommonModels[0]) : null;
            result.SetResultFileCommands(detail?.ResultFileName, string.Format(Properties.Resources.SelectResultSetFormat, "2.0"),
                string.Format(Properties.Resources.OpenResultSetFormat, "2.0"));
            if (detail == null) return;

            if (detail.UsableItems == null)
            {
                log.Warn($"灯条检测 2.0 结果 {result.Id} 的明细文件缺失或内容无效：{detail.ResultFileName}", detail.ReadError);
                return;
            }

            result.ViewResults = new ObservableCollection<IViewResult> { detail };
        }

        private static List<LEDStripPointResult>? GetItems(ViewResultAlg result) =>
            result.ViewResults is { Count: 1 } && result.ViewResults[0] is LEDStripDetailViewResult detail ? detail.UsableItems : null;

        public override void Handle(ViewResultContext ctx, ViewResultAlg result)
        {
            OpenSourceImage(ctx, result);

            var items = GetItems(result);
            if (items == null) return;

            foreach (var item in items)
            {
                var first = item.EndPoints[0];
                var second = item.EndPoints[1];
                var properties = new LineProperties { Pen = new Pen(Brushes.Red, 1 / ctx.ImageView.Zoombox1.ContentMatrix.M11) };
                properties.Points.Add(new Point(first.X, first.Y));
                properties.Points.Add(new Point(second.X, second.Y));

                var line = new DVLine(properties);
                line.Render();
                ctx.ImageView.AddVisual(line);
            }

            if (ctx.ListView.View is GridView gridView)
            {
                ctx.LeftGridViewColumnVisibilitys.Clear();
                gridView.Columns.Clear();
                foreach (string column in Columns)
                    gridView.Columns.Add(new GridViewColumn { Header = column, DisplayMemberBinding = new Binding(column) });

                var displayList = new List<object>();
                foreach (var item in items)
                {
                    displayList.Add(new
                    {
                        name = item.Name,
                        physicalLength = item.PhysicalLength,
                        pixLength = item.PixLength,
                        x1 = item.EndPoints[0].X,
                        y1 = item.EndPoints[0].Y,
                        x2 = item.EndPoints[1].X,
                        y2 = item.EndPoints[1].Y
                    });
                }
                ctx.ListView.ItemsSource = displayList;
            }
        }
    }
}
