#pragma warning disable CS8601,CS8602
using ColorVision.Engine;
using ColorVision.Engine.Media;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using Newtonsoft.Json;
using ProjectARVRPro.Process.Uniformity;
using ProjectARVRPro.Recipe;
using System.IO;
using System.Text;
using System.Windows.Documents;
using System.Windows.Media;

namespace ProjectARVRPro.Process.KeyedResults.LuminanceChromaticity
{
    public class LuminanceChromaticityProcess : ProcessBase<LuminanceChromaticityProcessConfig>
    {
        internal LuminanceChromaticityBatchResults BatchResults { get; init; } = new();

        public override IRecipeConfig GetRecipeConfig() => Config.RecipeConfig;

        public override Task<bool> Execute(IProcessExecutionContext ctx)
        {
            if (ctx?.Result == null || ctx.ObjectiveTestResult == null)
                return Task.FromResult(false);

            string outputKey = Config.GetOutputKey();
            try
            {
                if (ctx.Batch == null)
                    throw new InvalidDataException("亮色度缺少测量批次。");

                var testResult = new LuminanceChromaticityViewTestResult();
                bool hasCenter = false;
                bool hasLuminanceUniformity = false;
                bool hasColorUniformity = false;
                bool calculateUniformityFromCorrectedPoi = Config.CalculateUniformityFromCorrectedPoi;
                string luminanceUniformityResultName = Config.GetLuminanceUniformityResultName();
                string colorUniformityResultName = Config.GetColorUniformityResultName();
                var images = ctx.GetMeasureResults();
                if (images.Count > 0)
                    ctx.Result.FileName = images[0].FileUrl;

                foreach (var master in BatchResults.ReadMasters?.Invoke(ctx.Batch.Id) ?? ctx.ReadMasterResults())
                {
                    if (master.ImgFileType == ViewResultAlgType.POI_XYZ)
                    {
                        hasCenter = ReadPoiResults(ctx, master, testResult);
                    }
                    else if (master.ImgFileType == ViewResultAlgType.PoiAnalysis && !calculateUniformityFromCorrectedPoi &&
                        BatchResults.ReadUniformityRecord(ctx, master, luminanceUniformityResultName, colorUniformityResultName) is { } measurement)
                    {
                        if (measurement.IsLuminance)
                        {
                            SetLuminanceUniformity(ctx, testResult, measurement.Value);
                            hasLuminanceUniformity = true;
                        }
                        else
                        {
                            SetColorUniformity(ctx, testResult, measurement.Value);
                            hasColorUniformity = true;
                        }
                    }
                }

                LuminanceChromaticityBatchResults.RequireMeasuredCenter(hasCenter, Config.CenterKey);
                SetLuminanceSummary(ctx, testResult);
                if (!TryPopulateColorCenterRmsToD65(testResult, Config.RecipeConfig, testResult.ViewPoixyuvDatas))
                    ctx.Log?.Warn($"亮色度色彩中心指标计算失败: key={Config.GetOutputKey()}, 没有有效的u'v' POI数据。");
                else
                    ctx.Result.Result &= testResult.ColorCenterRmsToD65.TestResult;

                if (!TryPopulateUniformity(ctx, testResult, hasLuminanceUniformity, hasColorUniformity))
                    throw new InvalidDataException("未能计算有效的亮度和色度均匀性。");

                string snapshot = JsonConvert.SerializeObject(testResult);
                var objectiveResult = JsonConvert.DeserializeObject<LuminanceChromaticityTestResult>(snapshot)
                    ?? throw new JsonSerializationException("无法生成亮色度测量结果。");
                KeyedTestResultWriter.Write(ctx.ObjectiveTestResult, outputKey, objectiveResult);
                ctx.Result.ViewResultJson = snapshot;
                return Task.FromResult(true);
            }
            catch (Exception error)
            {
                string message = $"亮色度解析失败 [{outputKey}]：{error.Message}";
                ctx.Log.Error(message, error);
                Reject(ctx, outputKey, message);
                return Task.FromResult(false);
            }
        }

        public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
        {
            if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
                Reject(ctx, Config.GetOutputKey(), string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "亮色度流程未成功完成。" : ctx.Result.Msg);
            return Task.FromResult(false);
        }

        private static void Reject(IProcessExecutionContext ctx, string outputKey, string message)
        {
            LuminanceChromaticityBatchResults.Reject(ctx, message);
            var objective = ctx.ObjectiveTestResult;
            var results = objective.LuminanceChromaticityTestResults;
            if (results == null) return;

            foreach (string key in results.Keys.Where(key => KeyedTestResultDictionary.IsKey(key, outputKey)).ToArray())
            {
                if (KeyedTestResultDictionary.IsKey(outputKey, "White") && LuminanceChromaticityCompatibility.IsProjectionOf(objective.W255TestResult, results[key]))
                    objective.W255TestResult = null!;
                results.Remove(key);
            }
        }

        private bool ReadPoiResults(IProcessExecutionContext ctx, AlgResultMasterModel master, LuminanceChromaticityViewTestResult testResult)
        {
            var points = BatchResults.ReadPoiRecord(ctx, master);
            if (!string.IsNullOrWhiteSpace(master.ImgFile))
                ctx.Result.FileName = master.ImgFile;
            testResult.ViewPoixyuvDatas.Clear();
            testResult.PoixyuvDatas.Clear();

            int id = 0;
            bool hasCenter = false;
            foreach (var item in points)
            {
                bool isCenter = !string.IsNullOrWhiteSpace(Config.CenterKey) && string.Equals(item.PoiName, Config.CenterKey, StringComparison.OrdinalIgnoreCase);
                if (isCenter)
                    LuminanceChromaticityBatchResults.RequireCenterValue(item);

                var poi = new PoiResultCIExyuvData(item) { Id = id++ };
                ApplyRecipe(poi, Config.RecipeConfig);
                testResult.ViewPoixyuvDatas.Add(poi);
                testResult.PoixyuvDatas.Add(new PoixyuvData
                {
                    Id = poi.Id,
                    Name = poi.Name,
                    X = poi.X,
                    Y = poi.Y,
                    Z = poi.Z,
                    x = poi.x,
                    y = poi.y,
                    u = poi.u,
                    v = poi.v,
                    CCT = poi.CCT,
                    Wave = poi.Wave
                });

                if (isCenter)
                {
                    LuminanceChromaticityBatchResults.RequireFiniteCenter(poi);
                    SetCenterResults(ctx, testResult, poi);
                    hasCenter = true;
                }
            }
            return hasCenter;
        }

        private static void ApplyRecipe(PoiResultCIExyuvData poi, LuminanceChromaticityRecipeConfig recipe)
        {
            poi.CCT = recipe.CenterCorrelatedColorTemperature.Apply(poi.CCT);
            poi.Y = recipe.CenterLuminance.Apply(poi.Y);
            poi.x = recipe.CenterCIE1931ChromaticCoordinatesx.Apply(poi.x);
            poi.y = recipe.CenterCIE1931ChromaticCoordinatesy.Apply(poi.y);
            poi.u = recipe.CenterCIE1976ChromaticCoordinatesu.Apply(poi.u);
            poi.v = recipe.CenterCIE1976ChromaticCoordinatesv.Apply(poi.v);
        }

        private void SetCenterResults(IProcessExecutionContext ctx, LuminanceChromaticityTestResult testResult, PoiResultCIExyuvData poi)
        {
            var recipe = Config.RecipeConfig;
            testResult.CenterCorrelatedColorTemperature = CreateItem("CenterCorrelatedColorTemperature", poi.CCT, recipe.CenterCorrelatedColorTemperature, "F4", "K");
            testResult.CenterLuminance = CreateItem("CenterLuminance", poi.Y, recipe.CenterLuminance, "F4", "nit");
            testResult.CenterCIE1931ChromaticCoordinatesx = CreateItem("CenterCIE1931ChromaticCoordinatesx", poi.x, recipe.CenterCIE1931ChromaticCoordinatesx, "F4");
            testResult.CenterCIE1931ChromaticCoordinatesy = CreateItem("CenterCIE1931ChromaticCoordinatesy", poi.y, recipe.CenterCIE1931ChromaticCoordinatesy, "F4");
            testResult.CenterCIE1976ChromaticCoordinatesu = CreateItem("CenterCIE1976ChromaticCoordinatesu", poi.u, recipe.CenterCIE1976ChromaticCoordinatesu, "F4");
            testResult.CenterCIE1976ChromaticCoordinatesv = CreateItem("CenterCIE1976ChromaticCoordinatesv", poi.v, recipe.CenterCIE1976ChromaticCoordinatesv, "F4");

            ctx.Result.Result &= testResult.CenterCorrelatedColorTemperature.TestResult;
            ctx.Result.Result &= testResult.CenterLuminance.TestResult;
            ctx.Result.Result &= testResult.CenterCIE1931ChromaticCoordinatesx.TestResult;
            ctx.Result.Result &= testResult.CenterCIE1931ChromaticCoordinatesy.TestResult;
            ctx.Result.Result &= testResult.CenterCIE1976ChromaticCoordinatesu.TestResult;
            ctx.Result.Result &= testResult.CenterCIE1976ChromaticCoordinatesv.TestResult;
        }

        private void SetLuminanceSummary(IProcessExecutionContext ctx, LuminanceChromaticityViewTestResult testResult)
        {
            var values = testResult.ViewPoixyuvDatas.Select(LuminanceChromaticityBatchResults.ReadMeasuredLuminance).ToArray();
            var recipe = Config.RecipeConfig;
            testResult.AverageLuminance = CreateLuminanceItem(nameof(testResult.AverageLuminance), values.Average(), recipe.AverageLuminance);
            testResult.MaximumLuminance = CreateLuminanceItem(nameof(testResult.MaximumLuminance), values.Max(), recipe.MaximumLuminance);
            testResult.MinimumLuminance = CreateLuminanceItem(nameof(testResult.MinimumLuminance), values.Min(), recipe.MinimumLuminance);
            ctx.Result.Result &= testResult.AverageLuminance.TestResult && testResult.MaximumLuminance.TestResult && testResult.MinimumLuminance.TestResult;
        }

        private static ObjectiveTestItem CreateLuminanceItem(string name, double value, RecipeBase recipe)
        {
            double corrected = recipe.Apply(value);
            if (!double.IsFinite(corrected))
                throw new InvalidDataException($"亮度统计项 [{name}] 的配方修正值无效。");

            return CreateItem(name, corrected, recipe, "F4", "nit");
        }

        internal bool TryPopulateUniformity(IProcessExecutionContext ctx, LuminanceChromaticityViewTestResult testResult, bool hasLuminanceUniformity, bool hasColorUniformity)
        {
            bool useCorrectedPoi = Config.CalculateUniformityFromCorrectedPoi;
            if (!useCorrectedPoi && hasLuminanceUniformity && hasColorUniformity)
                return true;

            var points = useCorrectedPoi ? testResult.ViewPoixyuvDatas
                : testResult.ViewPoixyuvDatas.Select(point => new PoiResultCIExyuvData(point.POIPointResultModel)).ToList();
            var calculation = LuminanceChromaticityUniformityCalculator.Calculate(points);
            if (!calculation.Success)
            {
                ctx.Log?.Error($"亮色度本地均匀性计算失败: key={Config.GetOutputKey()}, message={calculation.ErrorMessage}");
                return false;
            }

            if (useCorrectedPoi || !hasLuminanceUniformity)
                SetLuminanceUniformity(ctx, testResult, calculation.LuminanceUniformity);
            if (useCorrectedPoi || !hasColorUniformity)
                SetColorUniformity(ctx, testResult, calculation.ColorUniformity);
            ctx.Log?.Info($"亮色度均匀性来源: {(useCorrectedPoi ? "corrected-poi" : "raw-poi-fallback")}, key={Config.GetOutputKey()}, pointCount={calculation.PointCount}, luminance={testResult.LuminanceUniformity.Value:R}, color={testResult.ColorUniformity.Value:R}");
            return true;
        }

        private void SetLuminanceUniformity(IProcessExecutionContext ctx, LuminanceChromaticityTestResult testResult, double value)
        {
            value = Config.RecipeConfig.LuminanceUniformity.Apply(value);
            bool percentage = Config.LuminanceUniformityDisplayFormat == UniformityDisplayFormat.Percentage;
            testResult.LuminanceUniformity = CreateItem(percentage ? "Luminance_uniformity(%)" : "Luminance_uniformity", value, Config.RecipeConfig.LuminanceUniformity, "F4", percentage ? "%" : "", percentage ? 100 : 1);
            ctx.Result.Result &= testResult.LuminanceUniformity.TestResult;
        }

        private void SetColorUniformity(IProcessExecutionContext ctx, LuminanceChromaticityTestResult testResult, double value)
        {
            value = Config.RecipeConfig.ColorUniformity.Apply(value);
            bool percentage = Config.ColorUniformityDisplayFormat == UniformityDisplayFormat.Percentage;
            testResult.ColorUniformity = CreateItem(percentage ? "Color_uniformity(%)" : "Color_uniformity", value, Config.RecipeConfig.ColorUniformity, "F5", percentage ? "%" : "", percentage ? 100 : 1);
            ctx.Result.Result &= testResult.ColorUniformity.TestResult;
        }

        internal static bool TryPopulateColorCenterRmsToD65(LuminanceChromaticityTestResult testResult, LuminanceChromaticityRecipeConfig recipeConfig, IEnumerable<PoiResultCIExyuvData> points)
        {
            ChromaticityCenterMetrics calculation = ChromaticityCenterCalculator.Calculate(points.Select(point => (point.u, point.v)));
            if (!calculation.IsValid)
                return false;

            var recipe = recipeConfig.ColorCenterRmsToD65;
            testResult.ColorCenterRmsToD65 = CreateItem("Color_Center_RMS_To_D65(Δu'v')", recipe.Apply(calculation.RmsToReference), recipe, "F5");
            return true;
        }

        private static ObjectiveTestItem CreateItem(string name, double value, RecipeBase recipe, string format, string unit = "", double displayScale = 1)
        {
            return new ObjectiveTestItem
            {
                Name = name,
                Value = value,
                TestValue = (value * displayScale).ToString(format),
                Unit = unit,
                LowLimit = recipe.Min,
                UpLimit = recipe.Max
            };
        }

        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
            GetObjectiveCsvRows<LuminanceChromaticityTestResult>(result, Config.GetOutputKey());

        public override void Render(IProcessExecutionContext ctx)
        {
            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson))
                return;

            var testResult = JsonConvert.DeserializeObject<LuminanceChromaticityViewTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null)
                return;

            foreach (var poi in testResult.ViewPoixyuvDatas)
            {
                PoiOverlayRenderer.Add(ctx.ImageView, poi.Point, CVRawOpen.FormatMessage(Config.DisplayTemplate, poi));
            }
        }

        public override void GenText(IProcessExecutionContext ctx, Paragraph paragraph, Brush foreground, double fontSize)
        {
            var output = new StringBuilder().AppendLine($"亮色度测试 ({Config.GetOutputKey()})");
            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson))
            {
                AppendPlainText(paragraph, output.ToString(), foreground, fontSize);
                return;
            }

            var testResult = JsonConvert.DeserializeObject<LuminanceChromaticityViewTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null)
            {
                AppendPlainText(paragraph, output.ToString(), foreground, fontSize);
                return;
            }

            foreach (var item in testResult.ViewPoixyuvDatas)
                output.AppendLine($"X:{item.X:F2} Y:{item.Y:F2} Z:{item.Z:F2} x:{item.x:F2} y:{item.y:F2} u:{item.u:F2} v:{item.v:F2} cct:{item.CCT:F2} wave:{item.Wave:F2}");

            AppendResult(output, testResult.LuminanceUniformity);
            AppendResult(output, testResult.ColorUniformity);
            AppendResult(output, testResult.ColorCenterRmsToD65);
            AppendResult(output, testResult.AverageLuminance);
            AppendResult(output, testResult.MaximumLuminance);
            AppendResult(output, testResult.MinimumLuminance);
            AppendPlainText(paragraph, output.ToString(), foreground, fontSize);
        }

        private static void AppendResult(StringBuilder output, ObjectiveTestItem? item)
        {
            if (string.IsNullOrWhiteSpace(item?.Name))
                return;

            output.AppendLine($"{item.Name}:{item.TestValue}{item.Unit} LowLimit:{item.LowLimit} UpLimit:{item.UpLimit},Result:{(item.TestResult ? "PASS" : "Fail")}");
        }
    }
}
