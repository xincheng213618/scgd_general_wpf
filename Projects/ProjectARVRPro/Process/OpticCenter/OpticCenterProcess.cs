#pragma warning disable CS8601,CS8602
using Newtonsoft.Json;
using ProjectARVRPro.Process.KeyedResults;
using System.IO;

namespace ProjectARVRPro.Process.OpticCenter
{
    public class OpticCenterProcess : ProcessWithRecipeBase<OpticCenterProcessConfig, OpticCenterRecipeConfig>
    {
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
                Publish(ctx.ObjectiveTestResult, testResult);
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

        internal static void Publish(ObjectiveTestResult objective, OpticCenterTestResult testResult)
        {
            (objective.OpticCenterTestResults ??= new())[testResult.Key] = testResult;
            if (testResult.Key == OpticCenterProcessConfig.DefaultKey)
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
            ClearOutput(ctx.ObjectiveTestResult, outputKey);
        }

        internal static void ClearOutput(ObjectiveTestResult objective, string outputKey)
        {
            objective.OpticCenterTestResults?.Remove(outputKey);
            if (outputKey == OpticCenterProcessConfig.DefaultKey &&
                KeyedTestResultDictionary.IsKey(objective.OpticCenterTestResult?.GetOutputKey(), outputKey))
                objective.OpticCenterTestResult = null!;
        }

        public override void GenText(IProcessExecutionContext ctx, System.Windows.Documents.Paragraph paragraph, System.Windows.Media.Brush foreground, double fontSize)
        {
            string key = Config.GetOutputKey();
            string outtext = (key == OpticCenterProcessConfig.DefaultKey ? "光轴校准" : key) + Environment.NewLine;

            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) { AppendPlainText(paragraph, outtext, foreground, fontSize); return; }
            OpticCenterTestResult testResult = JsonConvert.DeserializeObject<OpticCenterTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) { AppendPlainText(paragraph, outtext, foreground, fontSize); return; }

            foreach (var item in OpticCenterBatchResults.GetItems(testResult))
                outtext += $"{item.Name}: {item.TestValue} {item.Unit}  [{item.LowLimit}, {item.UpLimit}]  {(item.TestResult ? "PASS" : "FAIL")}{Environment.NewLine}";
            AppendPlainText(paragraph, outtext, foreground, fontSize); return;
        }

        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result)
        {
            string key = Config.GetOutputKey();
            if (key == OpticCenterProcessConfig.DefaultKey)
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
