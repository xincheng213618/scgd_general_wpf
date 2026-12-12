#pragma warning disable CA1725,CS8601,CS8602,CS8604

using ColorVision.Common.MVVM;
using ColorVision.Database;
using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Devices.Algorithm;
using ColorVision.Engine.Services.Results;
using ColorVision.ImageEditor.Draw;
using log4net;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace ColorVision.Engine.Templates.Jsons.MTF2
{
    public class MTFItem
    {
        public string name { get; set; }
        public double? mtfValue { get; set; }
        public int x { get; set; }
        public int y { get; set; }
        public int w { get; set; }
        public int h { get; set; }
        public int id { get; set; } // 新增 id 字段

        // MTF 的 x、y 是左上角，矩形 POI 使用中心点。奇数边长需要保留半像素。
        internal PoiPoint ToPoiPoint() => new()
        {
            Name = name, Id = id, PointType = PoiShape.Rect,
            PixX = x + w / 2d, PixY = y + h / 2d,
            PixWidth = w, PixHeight = h,
        };
    }

    // 对应 resultChild.childRects
    public class ChildRect
    {
        public int h { get; set; }
        public int id { get; set; }
        public double? mtfValue { get; set; }
        public int w { get; set; }
        public int x { get; set; }
        public int y { get; set; }
    }

    // 对应 resultChild 每一项
    public class ResultChildItem
    {
        public string name { get; set; }
        public double Average { get; set; }
        public double horizontalAverage { get; set; }
        public double verticalAverage { get; set; }
        public List<ChildRect> childRects { get; set; }
    }

    public class MTFResult
    {
        public List<MTFItem> result { get; set; }
        public List<ResultChildItem> resultChild { get; set; }
    }


    public class MTFDetailViewReslut : IViewResult
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(TemplateInitializer));
        public DetailCommonModel DetailCommonModel { get; set; }

        public MTFDetailViewReslut()
        {

        }

        public MTFDetailViewReslut(DetailCommonModel detailCommonModel)
        {
            DetailCommonModel = detailCommonModel;
            ReadResultFile();
        }

        internal void ReadResultFile()
        {
            var restfile = JsonConvert.DeserializeObject<ResultFile>(DetailCommonModel.ResultJson);
            ResultFileName = restfile?.ResultFileName;

            if (File.Exists(ResultFileName))
            {
                log.Info($"加载MTF结果文件: {ResultFileName}");
                MTFResult = JsonConvert.DeserializeObject<MTFResult>(File.ReadAllText(ResultFileName));
            }
            else
            {
                log.Info($"找不到MTF结果文件: {ResultFileName}");
            }

        }
        public string? ResultFileName { get; set; }
        public MTFResult? MTFResult { get; set; }
    }


    public class ViewHandleMTF2 : IResultHandleBase
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ViewHandleMTF2));
        private static readonly object DebugMenuTag = new();

        public override string Name => "MTF";

        public override List<ViewResultAlgType> CanHandle { get; } = new List<ViewResultAlgType>() { ViewResultAlgType.MTF};
        public override bool CanHandle1(ViewResultAlg result)
        {
            if (result.Version != "2.0") return false;
            return base.CanHandle1(result);
        }


        public override void SideSave(ViewResultAlg result, string selectedPath)
        {
            var details = result.ViewResults?.ToSpecificViewResults<MTFDetailViewReslut>();
            if (details?.Count != 1 || details[0].MTFResult is not { } data || !HasExportData(data))
                throw new InvalidDataException($"MTF 结果 {result.Id} 缺少可导出的明细。");

            IEnumerable<string?[]> rows = data.resultChild is { Count: > 0 } grouped
                ? GetGroupedExportRows(grouped)
                : (data.result ?? [])
                    .Select(item => new[] { item.name, item.x.ToString(), item.y.ToString(), item.w.ToString(), item.h.ToString(), item.mtfValue?.ToString() });
            AlgorithmSideDataFiles.WriteCsv(result, selectedPath, $"{result.Batch}{result.ResultType}.csv", ["name", "x", "y", "w", "h", "mtfValue"], rows);
        }

        private static List<MTFItem>? GetFlatItems(MTFResult? data) =>
            data?.result is { } items && items.TrueForAll(item => item != null) ? items : null;

        private static bool HasExportData(MTFResult? data)
        {
            if (data?.resultChild is { Count: > 0 } groups)
                return groups.TrueForAll(group => group != null && group.childRects?.TrueForAll(rect => rect != null) != false);
            return data?.result != null ? GetFlatItems(data) != null : data?.resultChild != null;
        }

        private static IEnumerable<string?[]> GetGroupedExportRows(IEnumerable<ResultChildItem> groups)
        {
            foreach (var child in groups)
            {
                foreach (var rect in child.childRects ?? [])
                    yield return [child.name, rect.x.ToString(), rect.y.ToString(), rect.w.ToString(), rect.h.ToString(), rect.mtfValue?.ToString(), rect.id.ToString()];
                yield return [child.name, "", "", "", "HorizontalAverage", child.horizontalAverage.ToString()];
                yield return [child.name, "", "", "", "verticalAverage", child.verticalAverage.ToString()];
                yield return [child.name, "", "", "", "Average", child.Average.ToString()];
            }
        }


        public override void Load(ViewResultContext ctx, ViewResultAlg result)
        {
            if (result.ViewResults != null) return;
            MTFDetailViewReslut? detail = null;
            if (result.TryReadPersistedDetails(DeatilCommonDao.Instance, out var detailCommonModels) && detailCommonModels.Count > 0)
            {
                detail = new MTFDetailViewReslut { DetailCommonModel = detailCommonModels[0] };
                try { detail.ReadResultFile(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                {
                    log.Warn($"无法读取 MTF 2.0 结果 {result.Id} 的明细。", error);
                }
            }
            result.SetResultFileCommands(detail?.ResultFileName, string.Format(Properties.Resources.SelectResultSetFormat, "2.0"),
                string.Format(Properties.Resources.OpenResultSetFormat, "2.0"));

            if (detail?.MTFResult is { } data && HasExportData(data))
            {
                result.ViewResults = new ObservableCollection<IViewResult> { detail };
                if (GetFlatItems(data) is { Count: > 0 } items && items.TrueForAll(IsPoiRectangle))
                    result.ContextMenu.Items.Add(new MenuItem { Header = Properties.Resources.CreateToPOI, Command = new RelayCommand(_ => ExportToPoi(result, items)) });
            }
            if (!result.ContextMenu.Items.OfType<MenuItem>().Any(item => ReferenceEquals(item.Tag, DebugMenuTag)))
                result.ContextMenu.Items.Add(new MenuItem { Header = Properties.Resources.Debug, Tag = DebugMenuTag, Command = new RelayCommand(_ => DisplayAlgorithmManager.GetInstance().SetType(new DisplayAlgorithmParam { Type = typeof(AlgorithmMTF2), ImageFilePath = result.FilePath })) });
        }

        internal static ObservableCollection<PoiPoint> CreatePoiPoints(IEnumerable<MTFItem> items)
        {
            var points = new ObservableCollection<PoiPoint>(items.Select(item => item.ToPoiPoint()));
            // Reserve original names first so a child cannot take a later measurement's name.
            var reserved = points.Select(point => point.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var group in points.GroupBy(point => point.Name, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(group.Key) || group.Count() == 1) continue;
                // Older results can omit the child ID on every rectangle.
                var nextSuffix = new Dictionary<int, int>();
                foreach (PoiPoint point in group)
                    point.Name = ReserveChildName(group.Key, point.Id, reserved, nextSuffix);
            }
            return points;
        }

        private static string ReserveChildName(string name, int id, HashSet<string> reserved, Dictionary<int, int> nextSuffix)
        {
            const int MaxLength = 255; // PoiDetailModel.Name
            for (int index = nextSuffix.GetValueOrDefault(id); ; index++)
            {
                string suffix = index == 0 ? FormattableString.Invariant($"_{id}") : FormattableString.Invariant($"_{id}_{index}");
                int length = Math.Min(name.Length, MaxLength - suffix.Length);
                if (char.IsHighSurrogate(name[length - 1])) length--;
                string candidate = string.Concat(name.AsSpan(0, length), suffix);
                if (!reserved.Add(candidate)) continue;
                nextSuffix[id] = index + 1;
                return candidate;
            }
        }

        private static bool IsPoiRectangle(MTFItem item) => item.x >= 0 && item.y >= 0 && item.w > 0 && item.h > 0
            && item.x <= int.MaxValue - item.w && item.y <= int.MaxValue - item.h;

        internal static PoiParam CreatePoiTemplate(ViewResultAlg result, IReadOnlyList<MTFItem> items)
        {
            // A malformed measurement is still part of the historical CSV.
            // Do not turn a partial set of rectangles into a new template.
            if (items.Count == 0 || !items.All(IsPoiRectangle))
                throw new InvalidDataException("MTF 测量框缺失或超出有效范围，无法创建 POI 模板。");
            var points = new PoiParam { PoiPoints = CreatePoiPoints(items) };
            points.PoiConfig.BackgroundFilePath = result.FilePath;
            // The editor uses the image size when it can open the original.
            // Batch metadata may describe another exposure. Its fallback
            // canvas must still contain the boxes or saving drops them.
            if (File.Exists(result.FilePath) || result.AlgResultMasterModel?.DatabaseEndpoint == null
                || !AlgorithmResultImageDimensions.TryRecoverFromMeasureResults(result, out int width, out int height))
            {
                width = 300;
                height = 400;
            }
            foreach (var item in items)
            {
                width = Math.Max(width, item.x + item.w);
                height = Math.Max(height, item.y + item.h);
            }
            points.Width = width;
            points.Height = height;
            return points;
        }

        private static void ExportToPoi(ViewResultAlg result, IReadOnlyList<MTFItem> items)
        {
            int previousCount = TemplatePoi.Params.Count;
            var template = new TemplatePoi();
            var points = CreatePoiTemplate(result, items);
            points.Name = template.NewCreateFileName("poi");
            template.ImportTemp = points;
            template.OpenCreate();
            if (TemplatePoi.Params.Count == previousCount + 1)
                new EditPoiParam(TemplatePoi.Params[^1].Value).ShowDialog();
        }

        public override void Handle(ViewResultContext ctx, ViewResultAlg result)
        {
            OpenSourceImage(ctx, result);

            List<MTFItem>? items = result.ViewResults is { Count: 1 } && result.ViewResults[0] is MTFDetailViewReslut detail
                ? GetFlatItems(detail.MTFResult) : null;
            if (items == null)
            {
                ctx.ListView.ItemsSource = null;
                return;
            }

            for (int index = 0; index < items.Count; index++)
            {
                MTFItem item = items[index];
                if (item.w < 0 || item.h < 0) continue;
                DVRectangleText rectangle = new();
                rectangle.Attribute.Rect = new Rect(item.x, item.y, item.w, item.h);
                rectangle.Attribute.Brush = Brushes.Transparent;
                rectangle.Attribute.Pen = new Pen(Brushes.Red, OverlayPenThickness);
                rectangle.Attribute.Id = index + 1;
                rectangle.Attribute.Text = item.name;
                rectangle.Attribute.FontSize = OverlayFontSize;
                rectangle.Attribute.Msg = FormatNumber(item.mtfValue);
                rectangle.Render();
                ctx.ImageView.AddVisual(rectangle);
            }

            if (ctx.ListView.View is GridView gridView)
            {
                ctx.LeftGridViewColumnVisibilitys.Clear();
                gridView.Columns.Clear();
                foreach (string property in new[] { "mtfValue", "name", "x", "y", "w", "h" })
                    gridView.Columns.Add(new GridViewColumn { Header = property == "mtfValue" ? "mtfvalue" : property, DisplayMemberBinding = new Binding(property) });
                ctx.ListView.ItemsSource = items;
            }
        }
    }
}
