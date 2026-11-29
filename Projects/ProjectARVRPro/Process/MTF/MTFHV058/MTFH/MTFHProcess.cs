#pragma warning disable CS8601,CS8602
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.ImageEditor.Draw;
using Newtonsoft.Json;
using ProjectARVRPro.Recipe;
using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Text;

namespace ProjectARVRPro.Process.MTF.MTFH
{
    /// <summary>
    /// 058测试点位方案的横条纹MTFH解析 - 使用 MTFResult.result + mtfValue。
    /// H表示横条纹，与HV特殊图案流程相互独立。
    /// </summary>
    public class MTFHProcess : ProcessWithRecipeBase<MTFHProcessConfig, MTFHRecipeConfig>
    {
        public override Task<bool> Execute(IProcessExecutionContext ctx)
        {
            if (ctx?.Result == null || ctx.ObjectiveTestResult == null) return Task.FromResult(false);

            string outputName = Config.GetOutputName();
            try
            {
                if (ctx.Batch == null) throw new InvalidDataException("MTF 058 缺少测量批次。");

                var images = ctx.GetMeasureResults();
                if (images.Count > 0) ctx.Result.FileName = images[0].FileUrl;

                var recipe = Config.RecipeConfig;
                var testResult = new MTFHViewTestResult();
                var points = new (string SourceName, ObjectiveTestItem Item, RecipeBase Recipe)[]
                {
                    (Config.Key_Center_0F, testResult.MTF_H_Center_0F, recipe.MTF_H_Center_0F),
                    (Config.Key_LeftUp_0_5F, testResult.MTF_H_LeftUp_0_5F, recipe.MTF_H_LeftUp_0_5F),
                    (Config.Key_RightUp_0_5F, testResult.MTF_H_RightUp_0_5F, recipe.MTF_H_RightUp_0_5F),
                    (Config.Key_LeftDown_0_5F, testResult.MTF_H_LeftDown_0_5F, recipe.MTF_H_LeftDown_0_5F),
                    (Config.Key_RightDown_0_5F, testResult.MTF_H_RightDown_0_5F, recipe.MTF_H_RightDown_0_5F),
                    (Config.Key_LeftUp_0_8F, testResult.MTF_H_LeftUp_0_8F, recipe.MTF_H_LeftUp_0_8F),
                    (Config.Key_RightUp_0_8F, testResult.MTF_H_RightUp_0_8F, recipe.MTF_H_RightUp_0_8F),
                    (Config.Key_LeftDown_0_8F, testResult.MTF_H_LeftDown_0_8F, recipe.MTF_H_LeftDown_0_8F),
                    (Config.Key_RightDown_0_8F, testResult.MTF_H_RightDown_0_8F, recipe.MTF_H_RightDown_0_8F),
                };
                var pointsByName = points.ToDictionary(point => point.SourceName, StringComparer.Ordinal);

                HashSet<string> measured = new(StringComparer.Ordinal);
                bool allPassed = true;
                testResult.MTFDetailViewReslut = FixedMtfMeasurements.Read(ctx, nameof(MTFResult.result), pointsByName.ContainsKey, (name, row, correction) =>
                {
                    var point = pointsByName[name];
                    double value = FixedMtfMeasurements.ReadValue(row, nameof(MTFItem.mtfValue), name);
                    allPassed &= FixedMtfMeasurements.Populate(point.Item, point.Recipe, value, correction);
                    measured.Add(name);
                });
                FixedMtfMeasurements.RequireComplete(pointsByName.Keys, measured);

                string snapshot = JsonConvert.SerializeObject(testResult);
                var items = new ObservableCollection<ObjectiveTestItem>(points.Select(point => point.Item));
                (ctx.ObjectiveTestResult.DynamicTestResults ??= new())[outputName] = items;
                ctx.Result.ViewResultJson = snapshot;
                ctx.Result.Result &= allPassed;
                return Task.FromResult(true);
            }
            catch (Exception error)
            {
                string message = $"MTF 058-H 解析失败 [{outputName}]：{error.Message}";
                ctx.Log.Error(message, error);
                Reject(ctx, outputName, message);
                return Task.FromResult(false);
            }
        }

        public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
        {
            if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
                Reject(ctx, Config.GetOutputName(), string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "MTF 058-H 流程未成功完成。" : ctx.Result.Msg);
            return Task.FromResult(false);
        }

        private static void Reject(IProcessExecutionContext ctx, string outputName, string message)
        {
            FixedMtfMeasurements.MarkFailed(ctx, message);
            ctx.ObjectiveTestResult.DynamicTestResults?.Remove(outputName);
        }

        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
            GetObjectiveCsvRows<MTFHTestResult>(result, Config.GetOutputName());

        public override void Render(IProcessExecutionContext ctx)
        {
            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) return;
            MTFHViewTestResult testResult = JsonConvert.DeserializeObject<MTFHViewTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) return;

            int id = 0;
            if (testResult.MTFDetailViewReslut?.MTFResult?.result != null && testResult.MTFDetailViewReslut.MTFResult.result.Count != 0)
            {
                foreach (var item in testResult.MTFDetailViewReslut.MTFResult.result)
                {
                    id++;
                    if (!ProcessExtensions.TryCreateMtfOverlay(item, id, Config.ShowConfig, out DVRectangleText Rectangle))
                        continue;

                    ctx.ImageView.AddVisual(Rectangle);
                }
            }
        }

        public override void GenText(IProcessExecutionContext ctx, System.Windows.Documents.Paragraph paragraph, System.Windows.Media.Brush foreground, double fontSize)
        {
            var result = ctx.Result;
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"{Config.GetOutputName()} 画面结果");

            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) { AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return; }

            MTFHTestResult testResult = JsonConvert.DeserializeObject<MTFHTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) { AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return; }

            sb.AppendLine("Name,Value,Unit,LowLimit,UpLimit,Result");

            var properties = typeof(MTFHTestResult).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.PropertyType == typeof(ObjectiveTestItem));
            foreach (var prop in properties)
            {
                if (prop.GetValue(testResult) is ObjectiveTestItem item)
                {
                    sb.AppendLine($"{item.Name},{item.Value},{item.Unit},{item.LowLimit},{item.UpLimit},{item.TestResult}");
                }
            }

            AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return;
        }

    }
}
