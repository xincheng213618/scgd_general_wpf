using Newtonsoft.Json;
using System.Collections.ObjectModel;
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

            string outputName = GetOutputName();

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
                bool passed = OpticCenterBatchResults.Apply(ctx, testResult.OpticCenterTestResult, Config.RecipeConfig, Config.ShowConfig, Config.Unit);
                testResult.Items = CollectItems(testResult.OpticCenterTestResult);
                string snapshot = JsonConvert.SerializeObject(testResult);
                (ctx.ObjectiveTestResult.DynamicTestResults ??= new())[outputName] = testResult.Items;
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
                Reject(ctx, GetOutputName(), string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "光学中心流程未成功完成。" : ctx.Result.Msg);
            return Task.FromResult(false);
        }

        private static void Reject(IProcessExecutionContext ctx, string outputName, string message)
        {
            OpticCenterBatchResults.Reject(ctx, message);
            ctx.ObjectiveTestResult.DynamicTestResults?.Remove(outputName);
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


        private static ObservableCollection<ObjectiveTestItem> CollectItems(OpticCenterTestResult result)
        {
            ObservableCollection<ObjectiveTestItem> items = new ObservableCollection<ObjectiveTestItem>();
            AddIfNotNull(items, result.OptCenterXTilt);
            AddIfNotNull(items, result.OptCenterYTilt);
            AddIfNotNull(items, result.OptCenterRotation);
            AddIfNotNull(items, result.ImageCenterXTilt);
            AddIfNotNull(items, result.ImageCenterYTilt);
            AddIfNotNull(items, result.ImageCenterRotation);
            return items;
        }

        private static void AddIfNotNull(ObservableCollection<ObjectiveTestItem> items, ObjectiveTestItem? item)
        {
            if (item != null)
                items.Add(item);
        }

        private string GetOutputName()
        {
            return string.IsNullOrWhiteSpace(Config.Name) ? "Optical_Center" : Config.Name.Trim();
        }
    }
}
