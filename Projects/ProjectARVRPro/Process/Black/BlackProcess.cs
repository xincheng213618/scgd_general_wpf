#pragma warning disable CS8601
using ColorVision.Database;
using ColorVision.Engine; // DAOs
using ColorVision.Engine.Media;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ProjectARVRPro.Process.KeyedResults;
using System.Globalization;
using System.IO;

namespace ProjectARVRPro.Process.Black
{
    public class BlackProcess : ProcessWithRecipeBase<BlackProcessConfig, BlackRecipeConfig>
    {
        public override Task<bool> Execute(IProcessExecutionContext ctx)
        {
            if (ctx?.Result == null || ctx.ObjectiveTestResult == null)
                return Task.FromResult(false);

            string outputKey = Config.GetOutputKey();
            var objective = ctx.ObjectiveTestResult;
            var white = objective.W255TestResult;
            var testResult = new BlackViewTestResult();
            try
            {
                if (ctx.Batch == null)
                    throw new InvalidDataException("黑场缺少测量批次。");

                ctx.Log.Info("开始 Black 流程");
                var images = ctx.GetMeasureResults();
                if (images.Count > 0)
                    ctx.Result.FileName = images[0].FileUrl;

                var masters = ctx.ReadMasterResults()
                    .Where(master => master.ImgFileType == ViewResultAlgType.POI_XYZ).ToList();
                if (masters.Count == 0)
                    throw new InvalidDataException("黑场缺少 POI 实测结果。");

                foreach (var master in masters)
                {
                    if (master.ResultCode is int code && code != 0)
                        throw new InvalidDataException($"黑场 POI 记录 {master.Id} 执行失败，ResultCode={code}。");
                }

                foreach (var master in masters)
                {
                    var poiPoints = ctx.TryReadDetails(PoiPointResultDao.Instance, master.Id)
                        ?? throw new InvalidDataException($"无法读取黑场 POI 记录 {master.Id} 的明细。");
                    if (poiPoints.Count == 0)
                        throw new InvalidDataException($"黑场 POI 记录 {master.Id} 缺少实测点位。");

                    int id = 0;
                    foreach (var item in poiPoints)
                    {
                        var poi = new PoiResultCIExyuvData(item) { Id = id++ };
                        testResult.ViewPoixyuvDatas.Add(poi);
                        testResult.PoixyuvDatas.Add(new PoixyuvData { Id = poi.Id, Name = poi.Name, X = poi.X, Y = poi.Y, Z = poi.Z, x = poi.x, y = poi.y, u = poi.u, v = poi.v, CCT = poi.CCT, Wave = poi.Wave });
                    }
                }

                if (white == null)
                {
                    foreach (var point in testResult.ViewPoixyuvDatas)
                        ReadMeasuredLuminance(point, $"黑场点位 [{point.Name}]");
                    ctx.Log.Info("计算对比度前需要白画面亮度");
                }
                else if (Config.IsUsingNing)
                {
                    if (white.PoixyuvDatas is not { Count: > 0 } whitePoints)
                        throw new InvalidDataException("FOFO 缺少白场实测点位。");
                    double whiteLuminance = whitePoints.Sum(point => point?.Y ?? double.NaN);
                    double blackLuminance = testResult.ViewPoixyuvDatas.Sum(point => ReadMeasuredLuminance(point, $"黑场点位 [{point.Name}]"));
                    ctx.Log.Info($"白画面Sum:{whiteLuminance},黑画面Sum:{blackLuminance}");
                    ApplyContrast(ctx, testResult, whiteLuminance, blackLuminance);
                }
                else
                {
                    if (white.CenterLunimance == null || !double.IsFinite(white.CenterLunimance.Value))
                        throw new InvalidDataException("FOFO 缺少有效的白场中心亮度。");
                    ApplyContrast(ctx, testResult, white.CenterLunimance.Value, ReadCenterLuminance(testResult.ViewPoixyuvDatas));
                }

                string snapshot = JsonConvert.SerializeObject(testResult);
                var objectiveResult = JsonConvert.DeserializeObject<BlackTestResult>(snapshot)
                    ?? throw new JsonSerializationException("无法生成黑场测量结果。");
                KeyedTestResultDictionary.Set(objective.BlackTestResults ??= new(), outputKey, objectiveResult);
                if (KeyedTestResultDictionary.IsKey(outputKey, BlackProcessConfig.DefaultKey))
                    objective.BlackTestResult = objectiveResult;
                ctx.Result.ViewResultJson = snapshot;
                return Task.FromResult(true);
            }
            catch (Exception error)
            {
                string message = $"黑场解析失败 [{outputKey}]：{error.Message}";
                ctx.Log.Error(message, error);
                Reject(ctx, outputKey, message);
                return Task.FromResult(false);
            }
        }

        public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
        {
            if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
                Reject(ctx, Config.GetOutputKey(), string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "黑场流程未成功完成。" : ctx.Result.Msg);
            return Task.FromResult(false);
        }

        private static void Reject(IProcessExecutionContext ctx, string outputKey, string message)
        {
            ctx.Result.Result = false;
            ctx.Result.Msg = message;
            ctx.Result.ViewResultJson = string.Empty;
            var objective = ctx.ObjectiveTestResult;
            objective.TotalResult = false;
            if (KeyedTestResultDictionary.IsKey(outputKey, BlackProcessConfig.DefaultKey))
                objective.BlackTestResult = null!;
            var results = objective.BlackTestResults;
            if (results == null) return;
            foreach (string key in results.Keys.Where(key => KeyedTestResultDictionary.IsKey(key, outputKey)).ToArray())
                results.Remove(key);
        }

        private double ReadCenterLuminance(List<PoiResultCIExyuvData> points)
        {
            string key = Config.Key_Center;
            var center = string.IsNullOrWhiteSpace(key) ? null : points.FirstOrDefault(point =>
                string.Equals(point.POIPointResultModel.PoiName, key, StringComparison.OrdinalIgnoreCase));
            if (center == null)
                throw new InvalidDataException($"缺少已配置黑场中心点 [{key}] 的实测亮度。");

            return ReadMeasuredLuminance(center, $"黑场中心点 [{key}]");
        }

        private static double ReadMeasuredLuminance(PoiResultCIExyuvData point, string description)
        {
            string? payload = point.POIPointResultModel.Value;
            var luminance = string.IsNullOrWhiteSpace(payload) ? null : JObject.Parse(payload).GetValue("Y", StringComparison.Ordinal);
            bool hasMeasurement = luminance?.Type switch
            {
                JTokenType.Integer or JTokenType.Float => double.IsFinite(luminance.Value<double>()),
                JTokenType.String => double.TryParse(luminance.Value<string>(), NumberStyles.Float | NumberStyles.AllowThousands,
                    CultureInfo.InvariantCulture, out double value) && double.IsFinite(value),
                _ => false,
            };
            if (!hasMeasurement || !double.IsFinite(point.Y))
                throw new InvalidDataException($"{description} 缺少有限的实测亮度 Y。");

            return point.Y;
        }

        private void ApplyContrast(IProcessExecutionContext ctx, BlackTestResult testResult, double whiteLuminance, double blackLuminance)
        {
            double contrast = whiteLuminance / blackLuminance;
            if (!double.IsFinite(whiteLuminance) || !double.IsFinite(blackLuminance) || !double.IsFinite(contrast))
                throw new InvalidDataException("FOFO 的白场亮度、黑场亮度或比值无效。");

            var recipe = Config.RecipeConfig.FOFOContrast;
            double corrected = recipe.Apply(contrast);
            if (!double.IsFinite(corrected))
                throw new InvalidDataException("FOFO 配方修正值无效。");

            var item = new ObjectiveTestItem
            {
                Name = nameof(BlackTestResult.FOFOContrast), Unit = "%", LowLimit = recipe.Min, UpLimit = recipe.Max,
                Value = corrected, TestValue = corrected.ToString(Config.FormatString),
            };
            testResult.FOFOContrast = item;
            ctx.Result.Result &= item.TestResult;
        }

        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
            GetObjectiveCsvRows<BlackTestResult>(result, Config.GetOutputKey());

        public override void Render(IProcessExecutionContext ctx)
        {
            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) return;
            BlackViewTestResult testResult = JsonConvert.DeserializeObject<BlackViewTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) return;


            foreach (var poiResultCIExyuvData in testResult.ViewPoixyuvDatas)
            {
                var item = poiResultCIExyuvData.Point;
                PoiOverlayRenderer.Add(ctx.ImageView, item, CVRawOpen.FormatMessage(Config.DisplayTemplate, poiResultCIExyuvData));
            }
        }

        public override void GenText(IProcessExecutionContext ctx, System.Windows.Documents.Paragraph paragraph, System.Windows.Media.Brush foreground, double fontSize)
        {
            string outputKey = Config.GetOutputKey();
            string outtext = (outputKey == BlackProcessConfig.DefaultKey ? "黑画面" : $"黑画面 ({outputKey})") + Environment.NewLine;
            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) return;
            BlackViewTestResult testResult = JsonConvert.DeserializeObject<BlackViewTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) return;

            if (testResult.FOFOContrast is { } contrast)
                outtext += $"FOFOContrast:{contrast.TestValue}  LowLimit:{contrast.LowLimit} UpLimit:{contrast.UpLimit},Rsult{(contrast.TestResult ? "PASS" : "Fail")}{Environment.NewLine}";
            AppendPlainText(paragraph, outtext, foreground, fontSize); return;
        }

    }
}
