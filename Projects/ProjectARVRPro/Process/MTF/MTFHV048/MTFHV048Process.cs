#pragma warning disable CS8601,CS8602
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.ImageEditor.Draw;
using Newtonsoft.Json;
using ProjectARVRPro.Recipe;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace ProjectARVRPro.Process.MTF.MTFHV048
{
    public class MTFHV048Process : ProcessWithRecipeBase<MTFHV048ProcessConfig, MTFHV048RecipeConfig>
    {
        // The legacy list carries no keys. Keep track of entries this process published.
        private readonly ConditionalWeakTable<ObjectiveTestResult, List<MTFHV048TestResult>> legacyOutputs = new();

        public override Task<bool> Execute(IProcessExecutionContext ctx)
        {
            if (ctx?.Result == null || ctx.ObjectiveTestResult == null) return Task.FromResult(false);

            try
            {
                if (ctx.Batch == null) throw new InvalidDataException("MTF-HV 048 缺少测量批次。");

                var images = ctx.GetMeasureResults();
                if (images.Count > 0) ctx.Result.FileName = images[0].FileUrl;

                var recipe = Config.RecipeConfig;
                var testResult = new MTFHV048ViewTestResult();
                var groups = new Dictionary<string, (
                    (ObjectiveTestItem Item, RecipeBase Recipe) Horizontal,
                    (ObjectiveTestItem Item, RecipeBase Recipe) Vertical)>(StringComparer.Ordinal)
                {
                    { Config.Key_Center_0F, (
                        (testResult.MTF_HV_H_Center_0F, recipe.MTF048_H_Center_0F),
                        (testResult.MTF_HV_V_Center_0F, recipe.MTF048_V_Center_0F)) },
                    { Config.Key_LeftUp_0_4F, (
                        (testResult.MTF_HV_H_LeftUp_0_4F, recipe.MTF_HV_H_LeftUp_0_4F),
                        (testResult.MTF_HV_V_LeftUp_0_4F, recipe.MTF_HV_V_LeftUp_0_4F)) },
                    { Config.Key_LeftDown_0_4F, (
                        (testResult.MTF_HV_H_LeftDown_0_4F, recipe.MTF_HV_H_LeftDown_0_4F),
                        (testResult.MTF_HV_V_LeftDown_0_4F, recipe.MTF_HV_V_LeftDown_0_4F)) },
                    { Config.Key_RightDown_0_4F, (
                        (testResult.MTF_HV_H_RightDown_0_4F, recipe.MTF_HV_H_RightDown_0_4F),
                        (testResult.MTF_HV_V_RightDown_0_4F, recipe.MTF_HV_V_RightDown_0_4F)) },
                    { Config.Key_RightUp_0_4F, (
                        (testResult.MTF_HV_H_RightUp_0_4F, recipe.MTF_HV_H_RightUp_0_4F),
                        (testResult.MTF_HV_V_RightUp_0_4F, recipe.MTF_HV_V_RightUp_0_4F)) },
                    { Config.Key_LeftUp_0_8F, (
                        (testResult.MTF_HV_H_LeftUp_0_8F, recipe.MTF048_H_LeftUp_0_8F),
                        (testResult.MTF_HV_V_LeftUp_0_8F, recipe.MTF048_V_LeftUp_0_8F)) },
                    { Config.Key_LeftDown_0_8F, (
                        (testResult.MTF_HV_H_LeftDown_0_8F, recipe.MTF048_H_LeftDown_0_8F),
                        (testResult.MTF_HV_V_LeftDown_0_8F, recipe.MTF048_V_LeftDown_0_8F)) },
                    { Config.Key_RightDown_0_8F, (
                        (testResult.MTF_HV_H_RightDown_0_8F, recipe.MTF048_H_RightDown_0_8F),
                        (testResult.MTF_HV_V_RightDown_0_8F, recipe.MTF048_V_RightDown_0_8F)) },
                    { Config.Key_RightUp_0_8F, (
                        (testResult.MTF_HV_H_RightUp_0_8F, recipe.MTF048_H_RightUp_0_8F),
                        (testResult.MTF_HV_V_RightUp_0_8F, recipe.MTF048_V_RightUp_0_8F)) },
                };

                HashSet<string> measured = new(StringComparer.Ordinal);
                bool allPassed = true;
                testResult.MTFDetailViewReslut = FixedMtfMeasurements.Read(ctx, nameof(MTFResult.resultChild), groups.ContainsKey, (name, row, correction) =>
                {
                    var group = groups[name];
                    double horizontal = FixedMtfMeasurements.ReadValue(row, nameof(ResultChildItem.horizontalAverage), name);
                    double vertical = FixedMtfMeasurements.ReadValue(row, nameof(ResultChildItem.verticalAverage), name);
                    allPassed &= FixedMtfMeasurements.Populate(group.Horizontal.Item, group.Horizontal.Recipe, horizontal, correction);
                    allPassed &= FixedMtfMeasurements.Populate(group.Vertical.Item, group.Vertical.Recipe, vertical, correction);
                    measured.Add(name);
                });
                FixedMtfMeasurements.RequireComplete(groups.Keys, measured);

                string snapshot = JsonConvert.SerializeObject(testResult);
                var result = JsonConvert.DeserializeObject<MTFHV048TestResult>(snapshot)
                    ?? throw new JsonSerializationException("无法创建 MTF-HV 048 测量结果。");
                var objective = ctx.ObjectiveTestResult;
                (objective.MTFHV048TestResults ??= new()).Add(result);
                legacyOutputs.GetOrCreateValue(objective).Add(result);
                ctx.Result.ViewResultJson = snapshot;
                ctx.Result.Result &= allPassed;
                return Task.FromResult(true);
            }
            catch (Exception error)
            {
                string message = $"MTF-HV 048 解析失败：{error.Message}";
                ctx.Log.Error(message, error);
                Reject(ctx, message);
                return Task.FromResult(false);
            }
        }

        public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
        {
            if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
                Reject(ctx, string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "MTF-HV 048 流程未成功完成。" : ctx.Result.Msg);
            return Task.FromResult(false);
        }

        private void Reject(IProcessExecutionContext ctx, string message)
        {
            FixedMtfMeasurements.MarkFailed(ctx, message);
            var objective = ctx.ObjectiveTestResult;
            if (legacyOutputs.TryGetValue(objective, out var previous))
            {
                foreach (var result in previous)
                    objective.MTFHV048TestResults?.Remove(result);
                legacyOutputs.Remove(objective);
            }
        }


        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
            GetObjectiveCsvRows<MTFHV048TestResult>(result, "MTF048");

        public override void Render(IProcessExecutionContext ctx)
        {
            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) return;
            MTFHV048ViewTestResult testResult = JsonConvert.DeserializeObject<MTFHV048ViewTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) return;

            int id = 0;
            if (testResult.MTFDetailViewReslut?.MTFResult?.result is { Count: > 0 } points)
            {
                foreach (var item in points)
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
            sb.AppendLine("MTFHV048 画面结果");

            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) { AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return; }

            // 反序列化为 MTFHV048TestResult，这是包含所有 ObjectiveTestItem 属性的基类
            MTFHV048TestResult testResult = JsonConvert.DeserializeObject<MTFHV048TestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) { AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return; }

            sb.AppendLine("Name,Value,Unit,LowLimit,UpLimit,Result");

            // 使用反射获取所有类型为 ObjectiveTestItem 的公共属性
            var properties = typeof(MTFHV048TestResult).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.PropertyType == typeof(ObjectiveTestItem));
            foreach (var prop in properties)
            {
                // 获取属性值，它是一个 ObjectiveTestItem 对象
                if (prop.GetValue(testResult) is ObjectiveTestItem item)
                {
                    // 格式化输出每个测试项的详细信息
                    sb.AppendLine($"{item.Name},{item.Value},{item.Unit},{item.LowLimit},{item.UpLimit},{item.TestResult}");
                }
            }

            AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return;
        }

    }
}
