#pragma warning disable CA1725,CS8602,CS8604

using ColorVision.Common.MVVM;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Database;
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
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Engine.Templates.Jsons.PoiAnalysis
{
    public class PoiAnalysisItem
    {
        private double? _value;

        public string Content { get; set; }
        public double Value { get => _value.GetValueOrDefault(); set => _value = value; }
        internal bool HasMeasuredValue => _value is double value && double.IsFinite(value);
    }

    public class PoiAnalysisResult
    {
        public PoiAnalysisItem result { get; set; }
    }


    public class PoiAnalysisDetailViewReslut : IViewResult
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(PoiAnalysisDetailViewReslut));

        public DetailCommonModel DetailCommonModel { get; set; }

        public PoiAnalysisDetailViewReslut()
        {

        }

        public PoiAnalysisDetailViewReslut(DetailCommonModel detailCommonModel)
        {
            DetailCommonModel = detailCommonModel;
            if (string.IsNullOrWhiteSpace(detailCommonModel.ResultJson)) return;

            try
            {
                ResultFileName = JsonConvert.DeserializeObject<ResultFile>(detailCommonModel.ResultJson)?.ResultFileName;
                if (string.IsNullOrWhiteSpace(ResultFileName)) return;
                PoiAnalysisResult = ReadMeasurement(File.ReadAllText(ResultFileName));
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException
                or ArgumentException or InvalidCastException or OverflowException or NotSupportedException)
            {
                Log.Warn($"POI 分析明细不可用：detailId={detailCommonModel.Id}, path={ResultFileName}", error);
            }

        }
        public string? ResultFileName { get; set; }

        public PoiAnalysisResult? PoiAnalysisResult { get; set; }

        private static PoiAnalysisResult ReadMeasurement(string json)
        {
            using var text = new StringReader(json);
            using var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None };
            var document = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            while (reader.Read())
            {
                // Read through the end so the reader rejects additional JSON values.
            }
            if (ReadField(document, nameof(PoiAnalysisResult.result)) is not JObject result)
                throw new InvalidDataException("POI 分析结果缺少 result 对象。");

            double? measured = ReadField(result, nameof(PoiAnalysisItem.Value)) switch
            {
                { Type: JTokenType.Float or JTokenType.Integer } token => token.Value<double>(),
                { Type: JTokenType.String } token when double.TryParse(token.Value<string>(), NumberStyles.Float | NumberStyles.AllowThousands,
                    CultureInfo.InvariantCulture, out double numeric) => numeric,
                _ => null,
            };
            if (measured is not double value || !double.IsFinite(value))
                throw new InvalidDataException("POI 分析结果缺少有限的实测字段 Value。");

            var item = new PoiAnalysisItem { Content = ReadField(result, nameof(PoiAnalysisItem.Content))?.ToObject<string>()!, Value = value };
            return new PoiAnalysisResult { result = item };
        }

        private static JToken? ReadField(JObject result, string field)
        {
            var matches = result.Properties().Where(property => string.Equals(property.Name, field, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length > 1)
                throw new InvalidDataException($"POI 分析结果包含重复字段 {field}。");
            return matches.FirstOrDefault()?.Value;
        }
    }


    public class ViewHandlePoiAnalysis : IResultHandleBase
    {
        private const string CsvHeader = "Content,Value";

        public override List<ViewResultAlgType> CanHandle { get; } = new List<ViewResultAlgType>() { ViewResultAlgType.PoiAnalysis };
        public override bool CanHandle1(ViewResultAlg result)
        {
            if (result.Version != "1.0") return false;
            return base.CanHandle1(result);
        }


        public override void SideSave(ViewResultAlg result, string selectedPath)
        {
            var details = result.ViewResults?.ToSpecificViewResults<PoiAnalysisDetailViewReslut>();
            if (details?.Count != 1 || details[0].PoiAnalysisResult?.result is not { HasMeasuredValue: true } measurement)
                throw new InvalidDataException($"POI 分析结果 {result.Id} 缺少可导出的明细。");

            var record = new StringBuilder();
            using (var writer = new StringWriter(record, CultureInfo.InvariantCulture))
            using (var csv = new CsvHelper.CsvWriter(writer, CultureInfo.InvariantCulture))
            {
                csv.WriteField(measurement.Content);
                csv.WriteField(measurement.Value.ToString(CultureInfo.CurrentCulture));
                csv.NextRecord();
            }
            AlgorithmSideDataFiles.AppendCsvRecords(selectedPath, $"{result.ResultType}_{result.Batch}.csv", CsvHeader, record.ToString());
        }


        public override void Load(ViewResultContext ctx, ViewResultAlg result)
        {
            if (result.ViewResults != null || !result.TryReadPersistedDetails(DeatilCommonDao.Instance, out var details)) return;

            var detail = details.Count == 1 ? new PoiAnalysisDetailViewReslut(details[0]) : null;
            result.SetResultFileCommands(detail?.ResultFileName, string.Format(Properties.Resources.SelectResultSetFormat, "1.0"),
                string.Format(Properties.Resources.OpenResultSetFormat, "1.0"));
            if (detail?.PoiAnalysisResult?.result is { HasMeasuredValue: true })
                result.ViewResults = new ObservableCollection<IViewResult> { detail };
        }

        public override void Handle(ViewResultContext ctx, ViewResultAlg result)
        {
            OpenSourceImage(ctx, result);
            if (result.ViewResults?.Count != 1 || ctx.ListView.View is not GridView gridView) return;

            ctx.LeftGridViewColumnVisibilitys.Clear();
            gridView.Columns.Clear();
            gridView.Columns.Add(new GridViewColumn { Header = "Content", DisplayMemberBinding = new Binding("PoiAnalysisResult.result.Content") });
            gridView.Columns.Add(new GridViewColumn { Header = "Value", DisplayMemberBinding = new Binding("PoiAnalysisResult.result.Value") });
            ctx.ListView.ItemsSource = result.ViewResults;
        }



    }
}
