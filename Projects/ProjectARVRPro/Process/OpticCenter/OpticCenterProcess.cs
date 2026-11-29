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
                if (values.Count > 0)
                    ctx.Result.FileName = values[0].FileUrl;

                OpticCenterTestResult testResult = new() { Key = outputKey };
                bool passed = OpticCenterBatchResults.Apply(ctx, testResult, Config.RecipeConfig, "F4", null);
                ctx.Result.ViewResultJson = JsonConvert.SerializeObject(testResult);
                ctx.ObjectiveTestResult.OpticCenterTestResult = testResult;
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

        public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
        {
            if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
                Reject(ctx, Config.GetOutputKey(), string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "光学中心流程未成功完成。" : ctx.Result.Msg);
            return Task.FromResult(false);
        }

        private static void Reject(IProcessExecutionContext ctx, string outputKey, string message)
        {
            OpticCenterBatchResults.Reject(ctx, message);
            if (ctx.ObjectiveTestResult.OpticCenterTestResult is { } current && KeyedTestResultDictionary.IsKey(current.GetOutputKey(), outputKey))
                ctx.ObjectiveTestResult.OpticCenterTestResult = null!;
        }

        public override void GenText(IProcessExecutionContext ctx, System.Windows.Documents.Paragraph paragraph, System.Windows.Media.Brush foreground, double fontSize)
        {
            var result = ctx.Result;
            string outtext = string.Empty;
            outtext += $"光轴校准" + Environment.NewLine;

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

        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
            GetObjectiveCsvRows<OpticCenterTestResult>(result, Config.GetOutputKey());

        public override void Render(IProcessExecutionContext ctx)
        {
            
        }

    }
}
