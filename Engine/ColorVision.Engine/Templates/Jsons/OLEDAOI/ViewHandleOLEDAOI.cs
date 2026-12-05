#pragma warning disable CA1725,CS8601,CS8602,CS8604

using ColorVision.Common.MVVM;
using ColorVision.Database;
using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Services;
using ColorVision.ImageEditor.Draw;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace ColorVision.Engine.Templates.Jsons.OLEDAOI
{
    public class OLEDAOIItem
    {
        public string name { get; set; }
        public double? mtfValue { get; set; }
        public int x { get; set; }
        public int y { get; set; }
        public int w { get; set; }
        public int h { get; set; }
        public int id { get; set; } // 新增 id 字段
    }

    // 对应 resultChild.childRects
    public class OLEDAOIChildRect
    {
        public int h { get; set; }
        public int id { get; set; }
        public double? mtfValue { get; set; }
        public int w { get; set; }
        public int x { get; set; }
        public int y { get; set; }
    }

    // 对应 resultChild 每一项
    public class OLEDAOIResultChildItem
    {
        public string name { get; set; }
        public double Average { get; set; }
        public double horizontalAverage { get; set; }
        public double verticalAverage { get; set; }
        public List<OLEDAOIChildRect> childRects { get; set; }
    }

    public class OLEDAOIResult
    {
        public List<OLEDAOIItem> result { get; set; }
        public List<OLEDAOIResultChildItem> resultChild { get; set; }
    }


    public class OLEDAOIDetailViewReslut : IViewResult
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(OLEDAOIDetailViewReslut));
        public DetailCommonModel DetailCommonModel { get; set; }

        public OLEDAOIDetailViewReslut()
        {

        }

        public OLEDAOIDetailViewReslut(DetailCommonModel detailCommonModel)
        {
            DetailCommonModel = detailCommonModel;

            try
            {
                ResultFileName = JsonConvert.DeserializeObject<ResultFile>(detailCommonModel.ResultJson)?.ResultFileName;
                if (string.IsNullOrWhiteSpace(ResultFileName))
                    throw new InvalidDataException("OLED AOI 2.0 明细缺少 ResultFileName。");

                OLEDAOIResult = ReadResult(File.ReadAllText(ResultFileName));
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Log.Warn($"OLED AOI 2.0 明细不可用：detailId={detailCommonModel.Id}, path={ResultFileName}", error);
            }
        }
        public string? ResultFileName { get; set; }
        public OLEDAOIResult? OLEDAOIResult { get; set; }

        private static OLEDAOIResult ReadResult(string json)
        {
            JObject payload = JsonConvert.DeserializeObject<JObject>(json, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None })
                ?? throw new InvalidDataException("OLED AOI 2.0 结果必须是 JSON 对象。");
            JToken? flat = GetField(payload, nameof(OLEDAOIResult.result));
            JToken? groups = GetField(payload, nameof(OLEDAOIResult.resultChild));
            if (flat is not JArray && groups is not JArray)
                throw new InvalidDataException("OLED AOI 2.0 结果缺少 result 或 resultChild 数组。");

            if (flat is JArray flatRows && flatRows.Any(row => row is not JObject item || !IsFlatRow(item)))
                throw new InvalidDataException("OLED AOI 2.0 的 result 包含无效结果项。");
            if (groups is JArray groupRows && groupRows.Any(row => row is not JObject group || !IsGroupRow(group)))
                throw new InvalidDataException("OLED AOI 2.0 的 resultChild 包含无效分组。");

            OLEDAOIResult data = payload.ToObject<OLEDAOIResult>()!;
            if (data.result?.Any(item => item.w < 0 || item.h < 0) == true)
                throw new InvalidDataException("OLED AOI 2.0 的 result 包含负尺寸矩形。");
            return data;
        }

        private static bool IsFlatRow(JObject row) => HasName(row) || IsRectangleRow(row);

        private static bool IsGroupRow(JObject row)
        {
            JToken? children = GetField(row, nameof(OLEDAOIResultChildItem.childRects));
            if (children is JArray rectangles && rectangles.Any(rect => rect is not JObject item || !IsRectangleRow(item)))
                return false;

            return HasName(row) || children is JArray { Count: > 0 }
                || HasValue(row, nameof(OLEDAOIResultChildItem.Average))
                || HasValue(row, nameof(OLEDAOIResultChildItem.horizontalAverage))
                || HasValue(row, nameof(OLEDAOIResultChildItem.verticalAverage));
        }

        private static bool IsRectangleRow(JObject row) => HasValue(row, nameof(OLEDAOIChildRect.mtfValue))
            || HasValue(row, nameof(OLEDAOIChildRect.id))
            || (HasValue(row, nameof(OLEDAOIChildRect.x)) && HasValue(row, nameof(OLEDAOIChildRect.y))
                && HasValue(row, nameof(OLEDAOIChildRect.w)) && HasValue(row, nameof(OLEDAOIChildRect.h)));

        private static bool HasName(JObject row) => GetField(row, nameof(OLEDAOIItem.name)) is { Type: JTokenType.String } name
            && !string.IsNullOrWhiteSpace(name.Value<string>());

        private static bool HasValue(JObject row, string name) => GetField(row, name) is { Type: not (JTokenType.Null or JTokenType.Undefined) };

        private static JToken? GetField(JObject row, string name) => row.GetValue(name, StringComparison.OrdinalIgnoreCase);
    }


    public class ViewHandleOLEDAOI : IResultHandleBase
    {
        private static readonly object DebugMenuTag = new();
        private static readonly string[] ResultColumns = ["name", "x", "y", "w", "h", "mtfvalue"];

        public override string Name => "OLEDAOI";

        public override List<ViewResultAlgType> CanHandle { get; } = new List<ViewResultAlgType>() { ViewResultAlgType.OLEDAOI};
        public override bool CanHandle1(ViewResultAlg result)
        {
            if (result.Version != "2.0") return false;
            return base.CanHandle1(result);
        }


        public override void SideSave(ViewResultAlg result, string selectedPath)
        {
            if (GetLoadedResult(result) is not { } data)
                throw new InvalidDataException($"OLED AOI 2.0 结果 {result.Id} 需要一条可读取的 JSON 明细。");

            string filePath = Path.Combine(selectedPath, result.Batch + result.ResultType + ".csv");
            var csvBuilder = new StringBuilder();
            csvBuilder.AppendLine("name,x,y,w,h,mtfValue");
            if (data.resultChild is { Count: > 0 } groups)
            {
                foreach (var group in groups)
                {
                    if (group.childRects != null)
                    {
                        foreach (var rect in group.childRects)
                            csvBuilder.AppendLine($"{group.name},{rect.x},{rect.y},{rect.w},{rect.h},{rect.mtfValue},{rect.id}");
                    }
                    csvBuilder.AppendLine($"{group.name},,,,HorizontalAverage,{group.horizontalAverage}");
                    csvBuilder.AppendLine($"{group.name},,,,verticalAverage,{group.verticalAverage}");
                    csvBuilder.AppendLine($"{group.name},,,,Average,{group.Average}");
                }
            }
            else if (data.result != null)
            {
                foreach (var item in data.result)
                    csvBuilder.AppendLine($"{item.name},{item.x},{item.y},{item.w},{item.h},{item.mtfValue}");
            }

            File.AppendAllText(filePath, csvBuilder.ToString(), Encoding.UTF8);
        }


        public override void Load(ViewResultContext ctx, ViewResultAlg result)
        {
            if (result.ViewResults != null)
                return;

            OLEDAOIDetailViewReslut? detail = null;
            if (result.TryReadPersistedDetails(DeatilCommonDao.Instance, out var details) && details.Count == 1)
                detail = new OLEDAOIDetailViewReslut(details[0]);

            result.SetResultFileCommands(detail?.ResultFileName, string.Format(Properties.Resources.SelectResultSetFormat, "2.0"),
                string.Format(Properties.Resources.OpenResultSetFormat, "2.0"));

            if (detail?.OLEDAOIResult is { } data)
            {
                result.ViewResults = new ObservableCollection<IViewResult> { detail };
                if (data.result is { } rows)
                {
                    result.ContextMenu.Items.Add(new MenuItem
                    {
                        Header = Properties.Resources.CreateToPOI,
                        Command = new RelayCommand(_ => ExportToPoi(result.FilePath, rows)),
                    });
                }
            }

            if (!result.ContextMenu.Items.OfType<MenuItem>().Any(item => ReferenceEquals(item.Tag, DebugMenuTag)))
                result.ContextMenu.Items.Add(new MenuItem
                {
                    Header = Properties.Resources.Debug,
                    Tag = DebugMenuTag,
                    Command = new RelayCommand(_ => DisplayAlgorithmManager.GetInstance().SetType(new DisplayAlgorithmParam { Type = typeof(AlgorithmOLEDAOI), ImageFilePath = result.FilePath })),
                });
        }

        private static void ExportToPoi(string filePath, List<OLEDAOIItem> rows)
        {
            int oldCount = TemplatePoi.Params.Count;
            var template = new TemplatePoi();
            template.ImportTemp = new PoiParam { Name = template.NewCreateFileName("poi"), Height = 400, Width = 300 };
            template.ImportTemp.PoiConfig.BackgroundFilePath = filePath;
            foreach (var item in rows)
            {
                template.ImportTemp.PoiPoints.Add(new PoiPoint
                {
                    Name = item.name,
                    PixX = item.x,
                    PixY = item.y,
                    PixHeight = item.w,
                    PixWidth = item.h,
                    PointType = PoiShape.Rect,
                    Id = item.id,
                });
            }

            template.OpenCreate();
            if (TemplatePoi.Params.Count == oldCount + 1)
                new EditPoiParam(TemplatePoi.Params[oldCount].Value).ShowDialog();
        }

        public override void Handle(ViewResultContext ctx, ViewResultAlg result)
        {
            OpenSourceImage(ctx, result);
            if (GetLoadedResult(result) is not { } data)
                return;

            if (data.result is { } rows)
            {
                int id = 0;
                foreach (var item in rows)
                {
                    DVRectangleText rectangle = new();
                    rectangle.Attribute.Rect = new Rect(item.x, item.y, item.w, item.h);
                    rectangle.Attribute.Brush = Brushes.Transparent;
                    rectangle.Attribute.Pen = new Pen(Brushes.Red, OverlayPenThickness);
                    rectangle.Attribute.Id = ++id;
                    rectangle.Attribute.Text = item.name;
                    rectangle.Attribute.FontSize = OverlayFontSize;
                    rectangle.Attribute.Msg = FormatNumber(item.mtfValue);
                    rectangle.Render();
                    ctx.ImageView.AddVisual(rectangle);
                }
            }

            if (ctx.ListView.View is GridView gridView)
            {
                ctx.LeftGridViewColumnVisibilitys.Clear();
                gridView.Columns.Clear();
                foreach (string column in ResultColumns)
                {
                    string property = column == "mtfvalue" ? nameof(OLEDAOIItem.mtfValue) : column;
                    gridView.Columns.Add(new GridViewColumn { Header = column, DisplayMemberBinding = new Binding(property) });
                }
                ctx.ListView.ItemsSource = data.result;
            }
        }

        private static OLEDAOIResult? GetLoadedResult(ViewResultAlg result) =>
            result.ViewResults is { Count: 1 } rows && rows[0] is OLEDAOIDetailViewReslut detail ? detail.OLEDAOIResult : null;
    }
}
