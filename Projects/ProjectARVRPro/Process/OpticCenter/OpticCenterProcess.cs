#pragma warning disable CS8601,CS8602
using Newtonsoft.Json;
using ProjectARVRPro.Process.KeyedResults;
using System.IO;

namespace ProjectARVRPro.Process.OpticCenter
{
    public class OpticCenterProcess : ProcessWithRecipeBase<OpticCenterProcessConfig, OpticCenterRecipeConfig>
    {
        private protected virtual bool PreferFixedOutput => false;

        private static bool UsesDynamicOutput(string key, bool preferFixedOutput) => !preferFixedOutput && key != OpticCenterProcessConfig.DefaultKey;

        public override Task<bool> Execute(IProcessExecutionContext ctx)
        {
            if (ctx?.Result == null || ctx.ObjectiveTestResult == null)
                return Task.FromResult(false);

            string outputKey = Config.GetOutputKey();

            try
            {
                if (ctx.Batch == null)
                    throw new InvalidDataException("光学中心缺少测量批次。");

                ctx.Log.Info("光轴校准");

                var values = ctx.GetMeasureResults();
                if (values.Count > 0 && !string.IsNullOrWhiteSpace(values[0].FileUrl))
                    ctx.Result.FileName = values[0].FileUrl;

                OpticCenterTestResult testResult = new() { Key = outputKey };
                bool passed = OpticCenterBatchResults.Apply(ctx, ctx.ReadMasterResults(), testResult, Config.RecipeConfig, Config.ShowConfig, Config.Unit, out _);
                ctx.Result.ViewResultJson = JsonConvert.SerializeObject(testResult);
                Publish(ctx.ObjectiveTestResult, testResult, PreferFixedOutput);
                ctx.Result.Result &= passed;
                return Task.FromResult(true);
            }
            catch (Exception error)
            {
                string message = $"光学中心解析失败 [{outputKey}]：{error.Message}";
                ctx.Log.Error(message, error);
                Reject(ctx, outputKey, message);
                return Task.FromResult(false);
            }
        }

        internal static void Publish(ObjectiveTestResult objective, OpticCenterTestResult testResult, bool preferFixedOutput = false)
        {
            string outputKey = testResult.Key;
            (objective.OpticCenterTestResults ??= new())[outputKey] = testResult;
            if (UsesDynamicOutput(outputKey, preferFixedOutput))
                (objective.DynamicTestResults ??= new())[outputKey] = new(OpticCenterBatchResults.GetItems(testResult));
            // A custom LUX screen keeps its legacy single result unless the default screen owns it.
            else if (outputKey == OpticCenterProcessConfig.DefaultKey || !objective.OpticCenterTestResults.ContainsKey(OpticCenterProcessConfig.DefaultKey))
                objective.OpticCenterTestResult = testResult;
        }

        public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
        {
            if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
                Reject(ctx, Config.GetOutputKey(), string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "光学中心流程未成功完成。" : ctx.Result.Msg);
            return Task.FromResult(false);
        }

        private void Reject(IProcessExecutionContext ctx, string outputKey, string message)
        {
            OpticCenterBatchResults.Reject(ctx, message);
            ClearOutput(ctx.ObjectiveTestResult, outputKey, PreferFixedOutput);
        }

        internal static void ClearOutput(ObjectiveTestResult objective, string outputKey, bool preferFixedOutput = false)
        {
            objective.OpticCenterTestResults?.Remove(outputKey);
            if (UsesDynamicOutput(outputKey, preferFixedOutput))
            {
                objective.DynamicTestResults?.Remove(outputKey);
                if (objective.OpticCenterTestResult is { } lux && lux.GetOutputKey() == outputKey)
                    (objective.OpticCenterTestResults ??= new())[outputKey] = lux;
            }
            else if (objective.OpticCenterTestResult is { } current && KeyedTestResultDictionary.IsKey(current.GetOutputKey(), outputKey))
                objective.OpticCenterTestResult = null!;
        }

        public override void GenText(IProcessExecutionContext ctx, System.Windows.Documents.Paragraph paragraph, System.Windows.Media.Brush foreground, double fontSize)
        {
            string key = Config.GetOutputKey();
            string outtext = (UsesDynamicOutput(key, PreferFixedOutput) ? key : "光轴校准") + Environment.NewLine;

            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) { AppendPlainText(paragraph, outtext, foreground, fontSize); return; }
            OpticCenterTestResult testResult = JsonConvert.DeserializeObject<OpticCenterTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) { AppendPlainText(paragraph, outtext, foreground, fontSize); return; }

            if (testResult.OptCenterXTilt != null)
                outtext += $"OptCenterXTilt:{testResult.OptCenterXTilt.TestValue} LowLimit:{testResult.OptCenterXTilt.LowLimit}  UpLimit:{testResult.OptCenterXTilt.UpLimit},Rsult{(testResult.OptCenterXTilt.TestResult ? "PASS" : "Fail")}{Environment.NewLine}";
            if (testResult.OptCenterYTilt != null)
                outtext += $"OptCenterYTilt:{testResult.OptCenterYTilt.TestValue} LowLimit:{testResult.OptCenterYTilt.LowLimit}  UpLimit:{testResult.OptCenterYTilt.UpLimit},Rsult{(testResult.OptCenterYTilt.TestResult ? "PASS" : "Fail")}{Environment.NewLine}";
            if (testResult.OptCenterRotation != null)
                outtext += $"OptCenterRotation:{testResult.OptCenterRotation.TestValue} LowLimit:{testResult.OptCenterRotation.LowLimit}  UpLimit:{testResult.OptCenterRotation.UpLimit},Rsult{(testResult.OptCenterRotation.TestResult ? "PASS" : "Fail")}{Environment.NewLine}";
            if (testResult.ImageCenterXTilt != null)
                outtext += $"ImageCenterXTilt:{testResult.ImageCenterXTilt.TestValue} LowLimit:{testResult.ImageCenterXTilt.LowLimit}  UpLimit:{testResult.ImageCenterXTilt.UpLimit},Rsult{(testResult.ImageCenterXTilt.TestResult ? "PASS" : "Fail")}{Environment.NewLine}";
            if (testResult.ImageCenterYTilt != null)
                outtext += $"ImageCenterYTilt:{testResult.ImageCenterYTilt.TestValue} LowLimit:{testResult.ImageCenterYTilt.LowLimit}  UpLimit:{testResult.ImageCenterYTilt.UpLimit},Rsult{(testResult.ImageCenterYTilt.TestResult ? "PASS" : "Fail")}{Environment.NewLine}";
            if (testResult.ImageCenterRotation != null)
                outtext += $"ImageCenterRotation:{testResult.ImageCenterRotation.TestValue} LowLimit:{testResult.ImageCenterRotation.LowLimit}  UpLimit:{testResult.ImageCenterRotation.UpLimit},Rsult{(testResult.ImageCenterRotation.TestResult ? "PASS" : "Fail")}{Environment.NewLine}";
            AppendPlainText(paragraph, outtext, foreground, fontSize); return;
        }

        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result)
        {
            string key = Config.GetOutputKey();
            if (!UsesDynamicOutput(key, PreferFixedOutput))
                return GetObjectiveCsvRows<OpticCenterTestResult>(result, key);

            var center = result?.CsvJsonReader is { } reader
                ? ObjectiveTestCsvRowCollector.ReadResult<OpticCenterTestResult>(reader)
                : ObjectiveTestCsvRowCollector.ReadResult<OpticCenterTestResult>(result?.ViewResultJson);
            return center == null ? [] : ObjectiveTestCsvRowCollector.FromObject(OpticCenterBatchResults.GetItems(center), key);
        }

        public override void Render(IProcessExecutionContext ctx)
        {
            
        }

    }
}
