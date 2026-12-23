#pragma warning disable CS8601,CS8602
using ColorVision.Engine;
using ColorVision.Engine.Media;
using Newtonsoft.Json;
using ProjectARVRPro.Process.KeyedResults;
using System.Globalization;
using System.IO;

namespace ProjectARVRPro.Process.Chessboard
{
    public class ChessboardProcess : ProcessWithRecipeBase<ChessboardProcessConfig, ChessboardRecipeConfig>
    {
        public override Task<bool> Execute(IProcessExecutionContext ctx) => Execute(ctx, Config);

        internal static Task<bool> Execute(IProcessExecutionContext ctx, ChessboardProcessConfig config)
        {
            if (ctx?.Result == null || ctx.ObjectiveTestResult == null)
                return Task.FromResult(false);

            var log = ctx.Log;
            ChessboardRecipeConfig recipeConfig = config.RecipeConfig;
            var testResult = new ChessboardViewTestResult();
            string outputKey = config.GetOutputKey();
            string contrastResultName = string.IsNullOrWhiteSpace(config.ChessboardContrastResultName)
                ? "Chessboard_Contrast"
                : config.ChessboardContrastResultName.Trim();
            bool databaseContrastFound = false;
            string? invalidPoiData = null;
            ChessboardContrastCalculationResult? calculation = null;

            try
            {
                if (ctx.Batch == null)
                    throw new InvalidDataException("棋盘格缺少测量批次。");

                double? engineContrast = ctx.ObjectiveTestResult.OpticalCalibration?.ChessboardContrast;
                log?.Info($"开始棋盘格解析 [{outputKey}]");

                var values = ctx.GetMeasureResults();
                if (values.Count > 0 && !string.IsNullOrWhiteSpace(values[0].FileUrl))
                    ctx.Result.FileName = values[0].FileUrl;

                var masters = ctx.ReadMasterResults();
                foreach (var master in masters)
                {
                    if (master.ImgFileType == ViewResultAlgType.POI_XYZ)
                    {
                        string? pointError = ChessboardBatchResults.AppendMeasuredPoints(ctx, master, testResult.PoixyuvDatas);
                        invalidPoiData ??= pointError;
                    }

                    if (master.ImgFileType == ViewResultAlgType.PoiAnalysis && master.TName?.Contains(contrastResultName, StringComparison.Ordinal) == true)
                    {
                        databaseContrastFound = true;
                        double measured = ChessboardBatchResults.ReadTemplateContrast(ctx, master, contrastResultName);
                        if (engineContrast is double baseline && ChessboardContrastCalculator.CompensateContrast(
                            measured, baseline, config.AllowNegativeCorrectedDarkLuminance, out measured) is { } error)
                            throw new InvalidDataException(error);
                        double corrected = ChessboardBatchResults.ApplyRecipe(measured, recipeConfig.ChessboardContrast);
                        testResult.ChessboardContrast = BuildContrast(corrected);
                        ctx.Result.Result &= testResult.ChessboardContrast.TestResult;
                        log?.Info($"Chessboard对比度来源: database, resultName={contrastResultName}");
                    }
                }

                if (!databaseContrastFound || config.SaveCsv)
                {
                    calculation = invalidPoiData == null
                        ? ChessboardContrastCalculator.Calculate(
                            testResult.PoixyuvDatas, config.RowCount, config.ColumnCount, config.FirstPointColor,
                            config.StrayLightCoefficient, config.AllowNegativeCorrectedDarkLuminance, engineContrast)
                        : new ChessboardContrastCalculationResult { ErrorMessage = invalidPoiData };
                    if (!calculation.Success)
                    {
                        if (!databaseContrastFound)
                            throw new InvalidDataException(calculation.ErrorMessage);

                        log?.Warn($"Chessboard本地CSV分析失败，保留数据库对比度并导出基础POI数据: resultName={contrastResultName}, message={calculation.ErrorMessage}");
                    }
                }

                if (!databaseContrastFound && calculation?.Success == true)
                {
                    double correctedContrast = ChessboardBatchResults.ApplyRecipe(calculation.CorrectedContrast, recipeConfig.ChessboardContrast);
                    testResult.AverageBlackLuminance = new ObjectiveTestItem
                    {
                        Name = "Average_Black_Luminance",
                        Unit = "cd/m^2",
                        Value = calculation.CorrectedDarkLuminance,
                        TestValue = calculation.CorrectedDarkLuminance.ToString(config.ShowConfig)
                    };
                    testResult.ChessboardContrast = BuildContrast(correctedContrast);
                    ctx.Result.Result &= testResult.ChessboardContrast.TestResult;

                    log?.Info(string.Format(
                        CultureInfo.InvariantCulture,
                        "Chessboard对比度来源: local, resultName={0}, rows={1}, columns={2}, requestedFirstPointColor={3}, resolvedFirstPointColor={4}, a={5}, LB={6}, LD={7}, LD'={8}, CR'={9}",
                        contrastResultName,
                        calculation.RowCount,
                        calculation.ColumnCount,
                        calculation.RequestedFirstPointColor,
                        calculation.ResolvedFirstPointColor,
                        calculation.StrayLightCoefficient,
                        calculation.BrightLuminance,
                        calculation.RawDarkLuminance,
                        calculation.CorrectedDarkLuminance,
                        calculation.CorrectedContrast));
                }

                ctx.Result.ViewResultJson = config is ChessboardDynamicProcessConfig
                    ? ChessboardDynamicProcess.SerializeSnapshot(testResult)
                    : JsonConvert.SerializeObject(testResult);
                KeyedTestResultWriter.Write(ctx.ObjectiveTestResult, outputKey, new ChessboardTestResult
                {
                    AverageBlackLuminance = testResult.AverageBlackLuminance,
                    ChessboardContrast = testResult.ChessboardContrast
                });
                if (config.SaveCsv)
                {
                    ChessboardCsvExporter.SavePoixyuvDatas(
                        testResult.PoixyuvDatas,
                        ctx,
                        outputKey,
                        calculation,
                        testResult.ChessboardContrast?.Value,
                        contrastResultName,
                        databaseContrastFound ? "database" : "local");
                }
                return Task.FromResult(true);
            }
            catch (Exception ex)
            {
                string message = $"棋盘格解析失败 [{outputKey}/{contrastResultName}]：{ex.Message}";
                log?.Error(message, ex);
                Reject(ctx, config, message);
                return Task.FromResult(false);
            }

            ObjectiveTestItem BuildContrast(double corrected) => new()
            {
                Name = contrastResultName,
                LowLimit = recipeConfig.ChessboardContrast.Min,
                UpLimit = recipeConfig.ChessboardContrast.Max,
                Value = corrected,
                TestValue = corrected.ToString(config.ShowConfig),
                Unit = config.Unit
            };
        }

        public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx) => ExecuteFailure(ctx, Config);

        internal static Task<bool> ExecuteFailure(IProcessExecutionContext ctx, ChessboardProcessConfig config)
        {
            if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
                Reject(ctx, config, string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "棋盘格流程未成功完成。" : ctx.Result.Msg);
            return Task.FromResult(false);
        }

        private static void Reject(IProcessExecutionContext ctx, ChessboardProcessConfig config, string message)
        {
            ChessboardBatchResults.Reject(ctx, message);
            string outputKey = config.GetOutputKey();
            var objective = ctx.ObjectiveTestResult;
            var results = objective.ChessboardTestResults;
            string? storedKey = results?.Keys.FirstOrDefault(key => KeyedTestResultDictionary.IsKey(key, outputKey));
            ChessboardTestResult? previous = null;
            if (storedKey != null)
                results!.Remove(storedKey, out previous);

            // A legacy dynamic step could coexist with an independent, unkeyed measurement.
            if (outputKey == ChessboardProcessConfig.DefaultKey &&
                (config is not ChessboardDynamicProcessConfig || ReferenceEquals(objective.ChessboardTestResult, previous)))
                objective.ChessboardTestResult = null!;
        }

        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
            GetObjectiveCsvRows<ChessboardTestResult>(result, Config.GetCsvScreen());

        public override void Render(IProcessExecutionContext ctx)
        {
            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) return;
            ChessboardViewTestResult testResult = JsonConvert.DeserializeObject<ChessboardViewTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) return;

            foreach (var poiResultCIExyuvData in testResult.PoixyuvDatas)
            {
                var item = poiResultCIExyuvData.Point;
                PoiOverlayRenderer.Add(ctx.ImageView, item, CVRawOpen.FormatMessage(Config.DisplayTemplate, poiResultCIExyuvData));
            }
        }

        public override void GenText(IProcessExecutionContext ctx, System.Windows.Documents.Paragraph paragraph, System.Windows.Media.Brush foreground, double fontSize)
        {
            string outtext = $"{Config.GetOutputKey()}  棋盘格结果数据" + Environment.NewLine;

            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) { AppendPlainText(paragraph, outtext, foreground, fontSize); return; }
            ChessboardViewTestResult testResult = JsonConvert.DeserializeObject<ChessboardViewTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) { AppendPlainText(paragraph, outtext, foreground, fontSize); return; }

            foreach (var item in testResult.PoixyuvDatas)
            {
                outtext += $"{item.Name}  Y:{item.Y.ToString("F2")}{Environment.NewLine}";
            }

            if (testResult.AverageBlackLuminance != null)
                outtext += $"AverageBlackLuminance:{testResult.AverageBlackLuminance.TestValue}{testResult.AverageBlackLuminance.Unit}{Environment.NewLine}";

            if (testResult.ChessboardContrast != null)
                outtext += $"ChessboardContrast:{testResult.ChessboardContrast.TestValue}{testResult.ChessboardContrast.Unit} LowLimit:{testResult.ChessboardContrast.LowLimit}  UpLimit:{testResult.ChessboardContrast.UpLimit},Result{(testResult.ChessboardContrast.TestResult ? "PASS" : "Fail")}{Environment.NewLine}";
            AppendPlainText(paragraph, outtext, foreground, fontSize); return;
        }

    }
}
