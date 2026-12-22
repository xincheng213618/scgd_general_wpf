using Newtonsoft.Json;
using System.IO;
using System.Text;

namespace ProjectARVRPro.Process.OpticCenter
{
    public class OpticCenterDynamicProcess : ProcessWithRecipeBase<OpticCenterDynamicProcessConfig, OpticCenterRecipeConfig>
    {
        public override Task<bool> Execute(IProcessExecutionContext ctx)
        {
            if (ctx?.Result == null || ctx.ObjectiveTestResult == null)
                return Task.FromResult(false);

            string outputName = OpticCenterProcessConfig.NormalizeKey(Config.Name);

            try
            {
                if (ctx.Batch == null)
                    throw new InvalidDataException("光学中心缺少测量批次。");

                ctx.Log.Info("光轴校准(Dynamic)");

                var values = ctx.GetMeasureResults();
                if (values.Count > 0)
                {
                    string? fileUrl = values[0].FileUrl;
                    if (!string.IsNullOrWhiteSpace(fileUrl))
                        ctx.Result.FileName = fileUrl;
                }

                OpticCenterDynamicViewTestResult testResult = new();
                testResult.OpticCenterTestResult.Key = outputName;
                bool passed = OpticCenterBatchResults.Apply(ctx, ctx.ReadMasterResults(), testResult.OpticCenterTestResult, Config.RecipeConfig, Config.ShowConfig, Config.Unit, out _);
                testResult.Items = new(OpticCenterBatchResults.GetItems(testResult.OpticCenterTestResult));
                string snapshot = JsonConvert.SerializeObject(testResult);
                OpticCenterProcess.Publish(ctx.ObjectiveTestResult, testResult.OpticCenterTestResult);
                ctx.Result.ViewResultJson = snapshot;
                ctx.Result.Result &= passed;
                return Task.FromResult(true);
            }
            catch (Exception error)
            {
                string message = $"光学中心解析失败 [{outputName}]：{error.Message}";
                ctx.Log.Error(message, error);
                Reject(ctx, outputName, message);
                return Task.FromResult(false);
            }
        }

        public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
        {
            if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
                Reject(ctx, OpticCenterProcessConfig.NormalizeKey(Config.Name), string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "光学中心流程未成功完成。" : ctx.Result.Msg);
            return Task.FromResult(false);
        }

        private static void Reject(IProcessExecutionContext ctx, string outputName, string message)
        {
            OpticCenterBatchResults.Reject(ctx, message);
            OpticCenterProcess.ClearOutput(ctx.ObjectiveTestResult, outputName);
        }

        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
            GetObjectiveCsvRows<OpticCenterDynamicTestResult>(result, GetOutputName());

        public override void Render(IProcessExecutionContext ctx)
        {
        }

        public override void GenText(IProcessExecutionContext ctx, System.Windows.Documents.Paragraph paragraph, System.Windows.Media.Brush foreground, double fontSize)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"{GetOutputName()} 画面结果");

            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) { AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return; }

            OpticCenterDynamicTestResult? testResult = JsonConvert.DeserializeObject<OpticCenterDynamicTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) { AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return; }

            sb.AppendLine("Name,Value,Unit,LowLimit,UpLimit,Result");
            foreach (var item in testResult.Items)
            {
                sb.AppendLine($"{item.Name},{item.Value},{item.Unit},{item.LowLimit},{item.UpLimit},{item.TestResult}");
            }

            AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return;
        }


        private string GetOutputName()
        {
            return string.IsNullOrWhiteSpace(Config.Name) ? "Optical_Center" : Config.Name.Trim();
        }
    }
}
