#pragma warning disable

using ColorVision.Common.MVVM;
using ColorVision.Database;
using ColorVision.Engine.Services.Devices.Algorithm.Views;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.ImageEditor.Draw;
using ColorVision.UI;
using MQTTMessageLib.Algorithm;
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

namespace ColorVision.Engine.Templates.Jsons.FindCross
{
    // Add a new class for the FindCross result structure
    public class FindCrossItem
    {
        public Center center { get; set; }
        public double rotationAngle { get; set; }
        public Tilt tilt { get; set; }

        public string name { get; set; }

        public double x { get; set; }
        public double y { get; set; }
        public double w { get; set; }
        public double h { get; set; }
    }

    public class Center
    {
        public int x { get; set; }
        public int y { get; set; }
    }

    public class Tilt
    {
        public double tilt_x { get; set; }
        public double tilt_y { get; set; }
    }

    public class FindCrossResult
    {
        public List<FindCrossItem> result { get; set; }
    }


    public class FindCrossDetailViewReslut : IViewResult
    {
        public DetailCommonModel DetailCommonModel { get; set; }

        public FindCrossDetailViewReslut()
        {

        }
        public FindCrossDetailViewReslut(DetailCommonModel detailCommonModel)
        {
            DetailCommonModel = detailCommonModel;
            try
            {
                ResultFileName = JsonConvert.DeserializeObject<ResultFile>(detailCommonModel.ResultJson)?.ResultFileName;
                if (string.IsNullOrWhiteSpace(ResultFileName))
                    throw new InvalidDataException("十字定位结果明细缺少 JSON 文件路径。");
                FindCrossResult = JsonConvert.DeserializeObject<FindCrossResult>(File.ReadAllText(ResultFileName));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
            {
                ReadError = error;
            }
        }
        public string? ResultFileName { get; set; }

        public FindCrossResult? FindCrossResult { get; set; }
        internal Exception? ReadError { get; }
        internal bool HasUsableItems => FindCrossResult?.result is { Count: > 0 } items
            && items.All(item => item?.center != null && item.tilt != null);
    }


    public class ViewHandleFindCross : IResultHandleBase
    {
        private static readonly object DebugMenuTag = new();
        private const string CsvHeader = "WriteTime,id,name,x,y,w,h,center_x,center_y,rotationAngle,tilt_tilt_x,tilt_tilt_y";

        public override string Name => "FindCross";

        public override List<ViewResultAlgType> CanHandle { get; } = new List<ViewResultAlgType>() { ViewResultAlgType.FindCross };
        public override bool CanHandle1(ViewResultAlg result)
        {
            if (result.Version != "1.0") return false;
            return base.CanHandle1(result);
        }

        public override void SideSave(ViewResultAlg result, string selectedPath)
        {
            FindCrossDetailViewReslut detail = ReadExportDetail(result);
            if (detail.ReadError is { } error)
                throw new InvalidDataException($"无法读取十字定位结果 {result.Id} 的 JSON 文件：{error.Message}", error);
            if (detail.FindCrossResult?.result is not { Count: > 0 } items)
                throw new InvalidDataException($"十字定位结果 {result.Id} 的 JSON 没有结果项。");
            if (!detail.HasUsableItems)
                throw new InvalidDataException($"十字定位结果 {result.Id} 的 JSON 缺少中心或倾角字段。");

            var records = new StringBuilder();
            using (var writer = new StringWriter(records, CultureInfo.InvariantCulture))
            using (var csv = new CsvHelper.CsvWriter(writer, CultureInfo.InvariantCulture))
            {
                string writeTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                for (int i = 0; i < items.Count; i++)
                {
                    FindCrossItem item = items[i];
                    csv.WriteField(writeTime);
                    csv.WriteField(i + 1);
                    csv.WriteField(item.name);
                    csv.WriteField(item.x);
                    csv.WriteField(item.y);
                    csv.WriteField(item.w);
                    csv.WriteField(item.h);
                    csv.WriteField(item.center.x);
                    csv.WriteField(item.center.y);
                    csv.WriteField(item.rotationAngle);
                    csv.WriteField(item.tilt.tilt_x);
                    csv.WriteField(item.tilt.tilt_y);
                    csv.NextRecord();
                }
            }

            AlgorithmSideDataFiles.AppendCsvRecords(selectedPath, $"{result.Batch}{result.ResultType}.csv", CsvHeader, records.ToString());
        }

        private static FindCrossDetailViewReslut ReadExportDetail(ViewResultAlg result)
        {
            if (result.ViewResults is { } loaded)
            {
                var details = loaded.ToSpecificViewResults<FindCrossDetailViewReslut>();
                EnsureSingleDetail(result.Id, details.Count);
                return details[0];
            }
            if (!result.TryReadPersistedDetails(DeatilCommonDao.Instance, out var persisted))
                throw new InvalidDataException($"无法读取十字定位结果 {result.Id} 的数据库明细。");
            EnsureSingleDetail(result.Id, persisted.Count);
            return new FindCrossDetailViewReslut(persisted[0]);
        }

        private static void EnsureSingleDetail(int id, int count)
        {
            if (count == 0) throw new InvalidDataException($"十字定位结果 {id} 缺少数据库明细。");
            if (count > 1) throw new InvalidDataException($"十字定位结果 {id} 有 {count} 条数据库明细，应只有一条。");
        }

        public override void Load(ViewResultContext view, ViewResultAlg result)
        {
            if (result.ViewResults != null) return;
            FindCrossDetailViewReslut? detail = null;
            if (result.TryReadPersistedDetails(DeatilCommonDao.Instance, out var detailCommonModels) && detailCommonModels.Count == 1)
                detail = new FindCrossDetailViewReslut(detailCommonModels[0]);
            result.SetResultFileCommands(detail?.ResultFileName, string.Format(Properties.Resources.SelectResultSetFormat, "1.0"),
                string.Format(Properties.Resources.OpenResultSetFormat, "1.0"));
            if (detail?.HasUsableItems == true)
                result.ViewResults = new ObservableCollection<IViewResult> { detail };
            if (!result.ContextMenu.Items.OfType<MenuItem>().Any(item => ReferenceEquals(item.Tag, DebugMenuTag)))
                result.ContextMenu.Items.Add(new MenuItem() { Header = Properties.Resources.Debug, Tag = DebugMenuTag, Command = new RelayCommand(a => DisplayAlgorithmManager.GetInstance().SetType(new DisplayAlgorithmParam() { Type = typeof(AlgorithmFindCross), ImageFilePath = result.FilePath })) });
        }

        public override void Handle(ViewResultContext view, ViewResultAlg result)
        {
            OpenSourceImage(view, result);

            if (result.ViewResults?.Count == 1)
            {
                if (result.ViewResults[0] is FindCrossDetailViewReslut mTFDetailViewReslut)
                {
                    // Show FindCrossResult if available
                    if (mTFDetailViewReslut.FindCrossResult != null && mTFDetailViewReslut.FindCrossResult.result != null)
                    {
                        var header = new List<string> { "id","name", "x", "y", "w", "h", "center_x", "center_y", "rotationAngle", "tilt_tilt_x", "tilt_tilt_y" };
                        // For binding, you may want to use a value converter or custom object, or expose computed properties
                        if (view.ListView.View is GridView gridView)
                        {
                            view.LeftGridViewColumnVisibilitys.Clear();
                            gridView.Columns.Clear();
                            foreach (var h in header)
                                gridView.Columns.Add(new GridViewColumn() { Header = h, DisplayMemberBinding = new Binding(h) });

                            int id = 0;
                            foreach (var item in mTFDetailViewReslut.FindCrossResult.result)
                            {
                                id++;
                                Point overlayCenter = ResolveOverlayCenter(item, result.AlgResultMasterModel, out bool usesRawCenter);
                                DVCircleText cricle = new DVCircleText();
                                cricle.Attribute.Center = overlayCenter;
                                cricle.Attribute.Radius = 10;
                                cricle.Attribute.Brush = Brushes.Red;
                                cricle.Attribute.Pen = new Pen(Brushes.Red, OverlayPenThickness);
                                cricle.Attribute.Id = id;
                                cricle.Attribute.Text = id.ToString();
                                cricle.Attribute.FontSize = OverlayFontSize;
                                cricle.Attribute.Msg = usesRawCenter
                                    ? $"raw:({FormatNumber(overlayCenter.X)},{FormatNumber(overlayCenter.Y)}){Environment.NewLine}result:({FormatNumber(item.center.x)},{FormatNumber(item.center.y)}){Environment.NewLine}xtilt:{FormatNumber(item.tilt.tilt_x)}{Environment.NewLine}ytilt:{FormatNumber(item.tilt.tilt_y)}{Environment.NewLine}rotation:{FormatNumber(item.rotationAngle)}"
                                    : $"({FormatNumber(item.center.x)},{FormatNumber(item.center.y)}){Environment.NewLine}xtilt:{FormatNumber(item.tilt.tilt_x)}{Environment.NewLine}ytilt:{FormatNumber(item.tilt.tilt_y)}{Environment.NewLine}rotation:{FormatNumber(item.rotationAngle)}";
                                cricle.Render();
                                view.ImageView.AddVisual(cricle);
                            }

                            // Prepare a flat list for binding
                            var flatList = new List<dynamic>();
                            int id1 = 0;
                            foreach (var item in mTFDetailViewReslut.FindCrossResult.result)
                            {
                                id1++;
                                flatList.Add(new
                                {
                                    id =id1,
                                    name =item.name,
                                    x = item.x,
                                    y = item.y,
                                    w =item.w,
                                    h =item.h,
                                    center_x = item.center.x,
                                    center_y = item.center.y,
                                    rotationAngle = item.rotationAngle,
                                    tilt_tilt_x = item.tilt.tilt_x,
                                    tilt_tilt_y = item.tilt.tilt_y
                                });
                            }
                            view.ListView.ItemsSource = flatList;
                        }
                    }
                }
            }
        }

        internal static Point ResolveOverlayCenter(
            FindCrossItem item,
            AlgResultMasterModel? master,
            out bool usesRawCenter)
        {
            usesRawCenter = TryGetLocalRawCenter(master, out Point rawCenter);
            return usesRawCenter ? rawCenter : new Point(item.center.x, item.center.y);
        }

        internal static bool TryGetLocalRawCenter(
            AlgResultMasterModel? master,
            out Point rawCenter)
        {
            rawCenter = default;
            if (master == null || string.IsNullOrWhiteSpace(master.Params)) return false;

            try
            {
                JObject parameters = JObject.Parse(master.Params);
                string? algorithm = GetValue(parameters, "Algorithm")?.Value<string>();
                bool isLocalFindCross = string.Equals(master.TName, "LocalFindCross", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(algorithm, "LocalFindCross", StringComparison.OrdinalIgnoreCase);
                if (!isLocalFindCross) return false;

                if (TryReadRawCenter(GetValue(parameters, "Diagnostics"), out rawCenter)) return true;

                JToken? rawJsonToken = GetValue(parameters, "RawJson");
                if (rawJsonToken == null || rawJsonToken.Type == JTokenType.Null) return false;
                JToken rawResult = rawJsonToken.Type == JTokenType.String
                    ? JToken.Parse(rawJsonToken.Value<string>() ?? string.Empty)
                    : rawJsonToken;
                return rawResult is JObject rawResultObject
                    && TryReadRawCenter(GetValue(rawResultObject, "diagnostics"), out rawCenter);
            }
            catch (JsonException)
            {
                return false;
            }
            catch (FormatException)
            {
                return false;
            }
            catch (OverflowException)
            {
                return false;
            }
            catch (InvalidCastException)
            {
                return false;
            }
        }

        private static bool TryReadRawCenter(JToken? diagnosticsToken, out Point rawCenter)
        {
            rawCenter = default;
            if (diagnosticsToken is not JObject diagnostics) return false;
            if (GetValue(diagnostics, "RawGeometricCenter") is not JObject center) return false;

            double? x = GetValue(center, "x")?.Value<double?>();
            double? y = GetValue(center, "y")?.Value<double?>();
            if (!x.HasValue || !y.HasValue || !double.IsFinite(x.Value) || !double.IsFinite(y.Value)) return false;
            rawCenter = new Point(x.Value, y.Value);
            return true;
        }

        private static JToken? GetValue(JObject value, string propertyName) =>
            value.GetValue(propertyName, StringComparison.OrdinalIgnoreCase);
    }
}
