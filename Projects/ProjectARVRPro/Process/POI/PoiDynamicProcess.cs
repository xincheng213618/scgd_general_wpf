#pragma warning disable CS8601, CS8602
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Media;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Newtonsoft.Json;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;

namespace ProjectARVRPro.Process.POI
{
    public class PoiDynamicProcess : ProcessBase<PoiDynamicProcessConfig>
    {
        public override async Task<bool> Execute(IProcessExecutionContext ctx)
        {
            if (ctx?.Batch == null || ctx.Result == null || ctx.ObjectiveTestResult == null) return false;

            var log = ctx.Log;
            string outputName = GetOutputName();
            string templateName = Config.TemplateName ?? string.Empty;
            bool filterByTemplate = !string.IsNullOrWhiteSpace(templateName);
            var testResult = new PoiDynamicTestResult();

            try
            {
                var values = ctx.GetMeasureResults();
                if (values.Count > 0)
                    ctx.Result.FileName = values[0].FileUrl;

                var masters = ctx.ReadMasterResults();
                foreach (var master in masters)
                {
                    if (master.ImgFileType != ViewResultAlgType.POI_XYZ
                        || (filterByTemplate && master.TName?.Contains(templateName, StringComparison.OrdinalIgnoreCase) != true))
                        continue;

                    foreach (var item in ctx.ReadDetails(PoiPointResultDao.Instance, master.Id))
                    {
                        var poi = new PoiResultCIExyuvData(item) { Id = testResult.ViewPoixyuvDatas.Count };
                        testResult.ViewPoixyuvDatas.Add(poi);
                        testResult.PoixyuvDatas.Add(ToPoixyuvData(poi));
                    }
                }

                if (Config.FailWhenEmpty && testResult.PoixyuvDatas.Count == 0)
                {
                    string message = filterByTemplate
                        ? $"当前批次没有模板名称包含“{templateName}”的 POI_XYZ 点位。"
                        : "当前批次没有 POI_XYZ 点位。";
                    log?.Warn(message);
                    return Fail(ctx, outputName, message);
                }

                ctx.Result.ViewResultJson = JsonConvert.SerializeObject(testResult);
                ctx.ObjectiveTestResult.DynamicPoixyuvDatas ??= new Dictionary<string, ObservableCollection<PoixyuvData>>();
                ctx.ObjectiveTestResult.DynamicPoixyuvDatas[outputName] = new ObservableCollection<PoixyuvData>(testResult.PoixyuvDatas);

                if (Config.SaveCsv)
                    SavePoixyuvDatas(testResult.ViewPoixyuvDatas, ctx, outputName);

                return true;
            }
            catch (Exception ex)
            {
                log?.Error(ex);
                return Fail(ctx, outputName, ex.Message);
            }
        }

        private static bool Fail(IProcessExecutionContext ctx, string outputName, string message)
        {
            ctx.ObjectiveTestResult.DynamicPoixyuvDatas?.Remove(outputName);
            ctx.ObjectiveTestResult.TotalResult = false;
            ctx.Result.ViewResultJson = null;
            ctx.Result.Result = false;
            ctx.Result.Msg = message;
            return false;
        }

        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
            GetObjectiveCsvRows<PoiDynamicTestResult>(result, string.IsNullOrWhiteSpace(Config.Name) ? "POI" : Config.Name.Trim());

        public override void Render(IProcessExecutionContext ctx)
        {
            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) return;

            PoiDynamicTestResult? testResult = JsonConvert.DeserializeObject<PoiDynamicTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) return;

            foreach (var poiResultCIExyuvData in testResult.ViewPoixyuvDatas)
            {
                var item = poiResultCIExyuvData.Point;
                PoiOverlayRenderer.Add(ctx.ImageView, item, CVRawOpen.FormatMessage(Config.DisplayTemplate, poiResultCIExyuvData));
            }
        }

        public override void GenText(IProcessExecutionContext ctx, System.Windows.Documents.Paragraph paragraph, System.Windows.Media.Brush foreground, double fontSize)
        {
            string heading = $"{GetOutputName()} 关注点结果" + Environment.NewLine;

            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) { AppendPlainText(paragraph, heading, foreground, fontSize); return; }

            var testResult = JsonConvert.DeserializeObject<PoiDynamicTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) { AppendPlainText(paragraph, heading, foreground, fontSize); return; }

            var output = new StringBuilder(heading);
            foreach (var item in testResult.PoixyuvDatas)
            {
                output.AppendLine($"{item.Name} X:{Format(item.X)} Y:{Format(item.Y)} Z:{Format(item.Z)} x:{Format(item.x)} y:{Format(item.y)} u:{Format(item.u)} v:{Format(item.v)} cct:{Format(item.CCT)} wave:{Format(item.Wave)}");
            }

            AppendPlainText(paragraph, output.ToString(), foreground, fontSize);
        }

        internal string GetOutputName()
        {
            return string.IsNullOrWhiteSpace(Config.Name) ? "POI" : Config.Name.Trim();
        }

        private string Format(double value)
        {
            return value.ToString(Config.ShowConfig);
        }

        internal static PoixyuvData ToPoixyuvData(PoiResultCIExyuvData poi)
        {
            return new PoixyuvData
            {
                Id = poi.Id,
                Name = poi.Name,
                CCT = poi.CCT,
                Wave = poi.Wave,
                X = poi.X,
                Y = poi.Y,
                Z = poi.Z,
                u = poi.u,
                v = poi.v,
                x = poi.x,
                y = poi.y
            };
        }

        internal static void SavePoixyuvDatas(IEnumerable<PoiResultCIExyuvData>? poixyuvDatas, IProcessExecutionContext ctx, string outputName)
        {
            try
            {
                ObservableCollection<PoiResultCIExyuvData> items = new ObservableCollection<PoiResultCIExyuvData>();
                if (poixyuvDatas != null)
                {
                    foreach (var item in poixyuvDatas)
                    {
                        items.Add(item);
                    }
                }

                string exportDir = GetExportDirectory(ctx);
                string safeOutputName = SanitizeFileName(string.IsNullOrWhiteSpace(outputName) ? "POI" : outputName);
                string filePath = Path.Combine(exportDir, $"{safeOutputName}_PoixyuvDatas_{DateTime.Now:yyyyMMdd_HHmmssfff}.csv");
                items.SaveCsv(filePath);
                ctx.Log.Info($"POI PoixyuvDatas CSV saved: {filePath}");
            }
            catch (Exception ex)
            {
                ctx.Log.Error("POI PoixyuvDatas CSV save failed", ex);
            }
        }

        private static string GetExportDirectory(IProcessExecutionContext ctx)
        {
            var config = ViewResultManager.GetInstance().Config;
            string exportDir = string.IsNullOrWhiteSpace(config.CsvSavePath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "ARVR")
                : config.CsvSavePath;

            if (config.SaveByDate)
            {
                exportDir = Path.Combine(exportDir, DateTime.Now.ToString("yyyy-MM-dd"));
            }

            string? batchName = ctx.Batch?.Name;
            if (string.IsNullOrWhiteSpace(batchName))
                batchName = ctx.Result?.SN;
            if (string.IsNullOrWhiteSpace(batchName))
                batchName = ctx.Batch?.Id.ToString();

            batchName = SanitizeFileName(batchName);
            if (!string.IsNullOrWhiteSpace(batchName))
            {
                exportDir = Path.Combine(exportDir, batchName);
            }

            Directory.CreateDirectory(exportDir);
            return exportDir;
        }

        private static string SanitizeFileName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return string.Empty;

            foreach (char invalidChar in Path.GetInvalidFileNameChars())
            {
                fileName = fileName.Replace(invalidChar, '_');
            }

            return fileName.Trim();
        }
    }
}
