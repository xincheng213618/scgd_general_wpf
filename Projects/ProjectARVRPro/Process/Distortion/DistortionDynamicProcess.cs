using Newtonsoft.Json;
using System.IO;
using System.Collections.ObjectModel;
using System.Text;

namespace ProjectARVRPro.Process.Distortion
{
    public class DistortionDynamicProcess : ProcessWithRecipeBase<DistortionDynamicProcessConfig, DistortionRecipeConfig>
    {
        public override Task<bool> Execute(IProcessExecutionContext ctx)
        {
            if (ctx?.Result == null || ctx.ObjectiveTestResult == null)
                return Task.FromResult(false);

            string outputName = DistortionProcessConfig.NormalizeKey(Config.Name);
            try
            {
                if (ctx.Batch == null)
                    throw new InvalidDataException("畸变缺少测量批次。");

                var images = ctx.GetMeasureResults();
                string? fileUrl = images.FirstOrDefault()?.FileUrl;
                if (!string.IsNullOrWhiteSpace(fileUrl))
                    ctx.Result.FileName = fileUrl;

                var testResult = new DistortionDynamicViewTestResult();
                var view = testResult.DistortionViewTestResult;
                bool passed = DistortionBatchResults.Apply(ctx, view, Config.RecipeConfig, Config.ShowConfig, Config.Unit, string.Empty);
                testResult.Items = CollectItems(view);
                string snapshot = JsonConvert.SerializeObject(testResult);
                DistortionProcess.Publish(ctx.ObjectiveTestResult, outputName, view.ToObjectiveResult());
                ctx.Result.ViewResultJson = snapshot;
                ctx.Result.Result &= passed;
                return Task.FromResult(true);
            }
            catch (Exception error)
            {
                string message = $"畸变解析失败 [{outputName}]：{error.Message}";
                ctx.Log.Error(message, error);
                Reject(ctx, outputName, message);
                return Task.FromResult(false);
            }
        }

        public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
        {
            if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
                Reject(ctx, DistortionProcessConfig.NormalizeKey(Config.Name), string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "畸变流程未成功完成。" : ctx.Result.Msg);
            return Task.FromResult(false);
        }

        private static void Reject(IProcessExecutionContext ctx, string outputName, string message)
        {
            DistortionBatchResults.Reject(ctx, message);
            DistortionProcess.ClearOutput(ctx.ObjectiveTestResult, outputName);
        }

        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
            GetObjectiveCsvRows<DistortionDynamicTestResult>(result, string.IsNullOrWhiteSpace(Config.Name) ? "Distortion" : Config.Name.Trim());

        public override void Render(IProcessExecutionContext ctx)
        {
            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) return;
            DistortionDynamicViewTestResult? testResult = JsonConvert.DeserializeObject<DistortionDynamicViewTestResult>(ctx.Result.ViewResultJson);
            DistortionResultOverlay.Render(ctx.ImageView, testResult?.DistortionViewTestResult, Config.DrawGridOverlay);
        }

        public override void GenText(IProcessExecutionContext ctx, System.Windows.Documents.Paragraph paragraph, System.Windows.Media.Brush foreground, double fontSize)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"{GetOutputName()} 画面结果");

            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) { AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return; }

            DistortionDynamicViewTestResult? testResult = JsonConvert.DeserializeObject<DistortionDynamicViewTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) { AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return; }

            sb.AppendLine("Name,Value,Unit,LowLimit,UpLimit,Result");
            foreach (var item in testResult.Items)
            {
                sb.AppendLine($"{item.Name},{item.Value},{item.Unit},{item.LowLimit},{item.UpLimit},{item.TestResult}");
            }
            if (testResult.DistortionViewTestResult is { } view)
                foreach (string edge in view.FormatEdges(Config.ShowConfig))
                    sb.AppendLine(edge);

            AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return;
        }


        internal static ObservableCollection<ObjectiveTestItem> CollectItems(DistortionTestResult result)
            => new(DistortionBatchResults.GetItems(result));

        private string GetOutputName()
        {
            return string.IsNullOrWhiteSpace(Config.Name) ? "Distortion" : Config.Name.Trim();
        }
    }
}
