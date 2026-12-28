#pragma warning disable CS8601
using Newtonsoft.Json;
using System.IO;

namespace ProjectARVRPro.Process.Distortion
{
    public class DistortionProcess : ProcessWithRecipeBase<DistortionProcessConfig, DistortionRecipeConfig>
    {
        public override Task<bool> Execute(IProcessExecutionContext ctx)
        {
            if (ctx?.Result == null || ctx.ObjectiveTestResult == null)
                return Task.FromResult(false);

            try
            {
                if (ctx.Batch == null)
                    throw new InvalidDataException("畸变缺少测量批次。");

                var values = ctx.GetMeasureResults();
                if (values.Count > 0 && !string.IsNullOrWhiteSpace(values[0].FileUrl))
                    ctx.Result.FileName = values[0].FileUrl;

                var testResult = new DistortionViewTestResult();
                string outputKey = Config.GetOutputKey();
                // The original single-screen result put % in TestValue instead of Unit.
                bool percentSuffix = outputKey == DistortionProcessConfig.DefaultKey && Config.Unit == "%";
                bool passed = DistortionBatchResults.Apply(ctx, testResult, Config.RecipeConfig,
                    Config.ShowConfig, percentSuffix ? null : Config.Unit, percentSuffix ? "%" : string.Empty);
                string snapshot = JsonConvert.SerializeObject(testResult);
                Publish(ctx.ObjectiveTestResult, outputKey, testResult.ToObjectiveResult());
                ctx.Result.ViewResultJson = snapshot;
                ctx.Result.Result &= passed;
                return Task.FromResult(true);
            }
            catch (Exception error)
            {
                string message = $"畸变解析失败：{error.Message}";
                ctx.Log.Error(message, error);
                Reject(ctx, message);
                return Task.FromResult(false);
            }
        }

        internal static void Publish(ObjectiveTestResult objective, string outputKey, DistortionTestResult measured)
        {
            (objective.DistortionTestResults ??= new())[outputKey] = measured;
            if (outputKey == DistortionProcessConfig.DefaultKey)
                objective.DistortionTestResult = measured;
        }

        public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
        {
            if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
                Reject(ctx, string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "畸变流程未成功完成。" : ctx.Result.Msg);
            return Task.FromResult(false);
        }

        private void Reject(IProcessExecutionContext ctx, string message)
        {
            DistortionBatchResults.Reject(ctx, message);
            ClearOutput(ctx.ObjectiveTestResult, Config.GetOutputKey());
        }

        internal static void ClearOutput(ObjectiveTestResult objective, string outputKey)
        {
            objective.DistortionTestResults?.Remove(outputKey);
            if (outputKey == DistortionProcessConfig.DefaultKey)
                objective.DistortionTestResult = null!;
        }

        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
            GetObjectiveCsvRows<DistortionTestResult>(result, Config.GetOutputKey());

        public override void Render(IProcessExecutionContext ctx)
        {
            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) return;
            DistortionViewTestResult? testResult = JsonConvert.DeserializeObject<DistortionViewTestResult>(ctx.Result.ViewResultJson);
            DistortionResultOverlay.Render(ctx.ImageView, testResult, Config.DrawGridOverlay);
        }

        public override void GenText(IProcessExecutionContext ctx, System.Windows.Documents.Paragraph paragraph, System.Windows.Media.Brush foreground, double fontSize)
        {
            string outtext = Config.GetOutputKey() + Environment.NewLine;

            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) { AppendPlainText(paragraph, outtext, foreground, fontSize); return; }
            DistortionViewTestResult? testResult = JsonConvert.DeserializeObject<DistortionViewTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) { AppendPlainText(paragraph, outtext, foreground, fontSize); return; }

            foreach (var item in DistortionBatchResults.GetItems(testResult))
                outtext += $"{item.Name}:{item.TestValue} LowLimit:{item.LowLimit}  UpLimit:{item.UpLimit},Result{(item.TestResult ? "PASS" : "Fail")}{Environment.NewLine}";
            foreach (string edge in testResult.FormatEdges(Config.ShowConfig))
                outtext += edge + Environment.NewLine;
            AppendPlainText(paragraph, outtext, foreground, fontSize);
        }
    }
}
