#pragma warning disable CA1725,CS8602,CS8604,CS8629
using ColorVision.Common.MVVM;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Engine.Templates.POI.AlgorithmImp
{

    public class ColorInformation
    {
        public double KeyLv { get; set; }
        public int HaloLv { get; set; }
        public CieColor KeyCIE { get; set; }
        public CieColor HaloCIE { get; set; }
    }

    public class CieColor
    {
        public double U { get; set; }
        public double V { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double CCT { get; set; }
        public double Wave { get; set; }
    }





    public class ViewHandleRealPOI : IResultHandleBase
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ViewHandleRealPOI));
        private readonly Func<int, IReadOnlyList<PoiPointResultModel>?> _readDetails;

        public ViewHandleRealPOI() : this(PoiHistoryDetails.Read) { }

        internal ViewHandleRealPOI(Func<int, IReadOnlyList<PoiPointResultModel>?> readDetails) => _readDetails = readDetails;

        public override List<ViewResultAlgType> CanHandle { get;  } = new List<ViewResultAlgType>() { ViewResultAlgType.RealPOI, ViewResultAlgType.POI_XYZ_V2, ViewResultAlgType.POI_Y_V2 , ViewResultAlgType.KB_Output_Lv, ViewResultAlgType.KB_Output_CIE };

        public override void SideSave(ViewResultAlg result, string selectedPath)
        {
            IEnumerable<PoiPointResultModel> points = PoiHistoryDetails.RequireForExport(result).OfType<PoiPointResultModel>();
            string[] headers;
            IEnumerable<string?[]> rows;
            if (result.ResultType == ViewResultAlgType.KB_Output_CIE)
            {
                headers =
                [
                    "PoiName", "KeyLv", "HaloLv", "KeyCIE_U", "KeyCIE_V", "KeyCIE_X", "KeyCIE_Y", "KeyCIE_CCT", "KeyCIE_Wave",
                    "HaloCIE_U", "HaloCIE_V", "HaloCIE_X", "HaloCIE_Y", "HaloCIE_CCT", "HaloCIE_Wave",
                ];
                try
                {
                    rows = points.Select(CreateColorRow).ToArray();
                }
                catch (Exception error) when (error is JsonException or InvalidDataException)
                {
                    result.ViewResults = null!;
                    throw;
                }
            }
            else
            {
                headers = ["PoiName", "Value"];
                rows = points.Select(item => new[] { item.PoiName, item.Value });
            }

            AlgorithmSideDataFiles.WriteCsv(result, selectedPath, $"{result.Batch}.csv", headers, rows);
        }

        private static string?[] CreateColorRow(PoiPointResultModel item)
        {
            if (item.PoiName == null || string.IsNullOrWhiteSpace(item.Value))
                throw new InvalidDataException($"键盘亮色度明细 {item.Id} 缺少点位或测量内容。");

            JObject payload = JObject.Parse(item.Value);
            if (payload.GetValue(nameof(ColorInformation.KeyCIE), StringComparison.OrdinalIgnoreCase) is not JObject key
                || payload.GetValue(nameof(ColorInformation.HaloCIE), StringComparison.OrdinalIgnoreCase) is not JObject halo)
                throw new InvalidDataException($"键盘亮色度明细 {item.Id} 的 KeyCIE 或 HaloCIE 不是对象。");

            string?[] row =
            [
                item.PoiName,
                Measurement(payload, nameof(ColorInformation.KeyLv)),
                Measurement(payload, nameof(ColorInformation.HaloLv), requireInteger: true),
                Measurement(key, nameof(CieColor.U)),
                Measurement(key, nameof(CieColor.V)),
                Measurement(key, nameof(CieColor.X)),
                Measurement(key, nameof(CieColor.Y)),
                Measurement(key, nameof(CieColor.CCT)),
                Measurement(key, nameof(CieColor.Wave)),
                Measurement(halo, nameof(CieColor.U)),
                Measurement(halo, nameof(CieColor.V)),
                Measurement(halo, nameof(CieColor.X)),
                Measurement(halo, nameof(CieColor.Y)),
                Measurement(halo, nameof(CieColor.CCT)),
                Measurement(halo, nameof(CieColor.Wave)),
            ];
            if (!row.Skip(1).Any(value => value != null))
                throw new InvalidDataException($"键盘亮色度明细 {item.Id} 没有实测值。");
            return row;

            string? Measurement(JObject group, string field, bool requireInteger = false)
            {
                JToken? token = group.GetValue(field, StringComparison.OrdinalIgnoreCase);
                if (token == null) return null;
                string? text = token.Type switch
                {
                    JTokenType.String => token.Value<string>(),
                    JTokenType.Integer or JTokenType.Float => token.ToString(Formatting.None),
                    _ => null,
                };

                if (requireInteger)
                {
                    if (token.Type is JTokenType.Integer or JTokenType.String
                        && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int integer))
                        return integer.ToString(CultureInfo.CurrentCulture);
                }
                else if (token.Type is JTokenType.Integer or JTokenType.Float or JTokenType.String
                    && double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double number)
                    && double.IsFinite(number))
                {
                    return number.ToString(CultureInfo.CurrentCulture);
                }

                throw new InvalidDataException($"键盘亮色度明细 {item.Id} 字段 {field} 无有效实测数值。");
            }
        }
        public override void Load(ViewResultContext ctx, ViewResultAlg result)
        {
            PoiHistoryDetails.TryLoad(result, _readDetails);
        }

        public override void Handle(ViewResultContext ctx, ViewResultAlg result)
        {
            OpenSourceImage(ctx, result);
            var details = PoiHistoryDetails.GetForDisplay(ctx, result);
            if (details == null) return;

            if (details.Count < 1000)
            {
                List<PoiPoint> poiPoints = new();
                foreach (var item in details)
                {
                    if (item is PoiPointResultModel poiPointResultModel)
                    {
                        poiPoints.Add(new PoiPoint(poiPointResultModel.PoiId, -1, poiPointResultModel.PoiName, poiPointResultModel.PoiType.ToPoiShape(), poiPointResultModel.PoiX ?? 0, poiPointResultModel.PoiY ?? 0, poiPointResultModel.PoiWidth ?? 0, poiPointResultModel.PoiHeight ?? 0));
                    }

                }
                PoiOverlayRenderer.AddRange(ctx.ImageView, poiPoints);
            }
            else
            {
                log.Info($"点阵信息太多{details.Count}");
            }


            List<string> header;
            List<string> bdHeader;
            header = new() { "PoiName", "Value" };
            bdHeader = new() { "PoiName", "Value" };

            if (ctx.ListView.View is GridView gridView)
            {
                ctx.LeftGridViewColumnVisibilitys.Clear();
                gridView.Columns.Clear();
                for (int i = 0; i < header.Count; i++)
                    gridView.Columns.Add(new GridViewColumn() { Header = header[i], DisplayMemberBinding = new Binding(bdHeader[i]) });
                ctx.ListView.ItemsSource = details;
            }
        }
    }
}
