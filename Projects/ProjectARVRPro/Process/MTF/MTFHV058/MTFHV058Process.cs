#pragma warning disable CS8601,CS8602
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.ImageEditor.Draw;
using Newtonsoft.Json;
using ProjectARVRPro.Recipe;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Media;

namespace ProjectARVRPro.Process.MTF.MTFHV058
{
    public class MTFHV058Process : ProcessWithRecipeBase<MTFHV058ProcessConfig, MTFHV058RecipeConfig>
    {
        // Legacy lists have no output keys. Keep the entries this process added to each aggregate.
        private readonly ConditionalWeakTable<ObjectiveTestResult, List<MTFHV058TestResult>> legacyOutputs = new();

        public override Task<bool> Execute(IProcessExecutionContext ctx)
        {
            if (ctx?.Result == null || ctx.ObjectiveTestResult == null) return Task.FromResult(false);

            string outputName = GetOutputName();
            try
            {
                if (ctx.Batch == null) throw new InvalidDataException("MTF 058 缺少测量批次。");

                var images = ctx.GetMeasureResults();
                if (images.Count > 0) ctx.Result.FileName = images[0].FileUrl;

                var recipe = Config.RecipeConfig;
                var testResult = new MTFHV058ViewTestResult();
                var groups = new Dictionary<string, (
                    (ObjectiveTestItem Item, RecipeBase Recipe) Horizontal,
                    (ObjectiveTestItem Item, RecipeBase Recipe) Combined,
                    (ObjectiveTestItem Item, RecipeBase Recipe) Vertical)>(StringComparer.Ordinal)
                {
                    { Config.Key_Center_0F, (
                        (testResult.MTF_HV_H_Center_0F, recipe.MTF058_H_Center_0F),
                        (testResult.MTF_HV_Center_0F, recipe.MTF_HV_Center_0F),
                        (testResult.MTF_HV_V_Center_0F, recipe.MTF058_V_Center_0F)) },
                    { Config.Key_LeftUp_0_5F, (
                        (testResult.MTF_HV_H_LeftUp_0_5F, recipe.MTF_HV_H_LeftUp_0_5F),
                        (testResult.MTF_HV_LeftUp_0_5F, recipe.MTF_HV_LeftUp_0_5F),
                        (testResult.MTF_HV_V_LeftUp_0_5F, recipe.MTF_HV_V_LeftUp_0_5F)) },
                    { Config.Key_LeftDown_0_5F, (
                        (testResult.MTF_HV_H_LeftDown_0_5F, recipe.MTF_HV_H_LeftDown_0_5F),
                        (testResult.MTF_HV_LeftDown_0_5F, recipe.MTF_HV_LeftDown_0_5F),
                        (testResult.MTF_HV_V_LeftDown_0_5F, recipe.MTF_HV_V_LeftDown_0_5F)) },
                    { Config.Key_RightDown_0_5F, (
                        (testResult.MTF_HV_H_RightDown_0_5F, recipe.MTF_HV_H_RightDown_0_5F),
                        (testResult.MTF_HV_RightDown_0_5F, recipe.MTF_HV_RightDown_0_5F),
                        (testResult.MTF_HV_V_RightDown_0_5F, recipe.MTF_HV_V_RightDown_0_5F)) },
                    { Config.Key_RightUp_0_5F, (
                        (testResult.MTF_HV_H_RightUp_0_5F, recipe.MTF_HV_H_RightUp_0_5F),
                        (testResult.MTF_HV_RightUp_0_5F, recipe.MTF_HV_RightUp_0_5F),
                        (testResult.MTF_HV_V_RightUp_0_5F, recipe.MTF_HV_V_RightUp_0_5F)) },
                    { Config.Key_LeftUp_0_8F, (
                        (testResult.MTF_HV_H_LeftUp_0_8F, recipe.MTF058_H_LeftUp_0_8F),
                        (testResult.MTF_HV_LeftUp_0_8F, recipe.MTF_HV_LeftUp_0_8F),
                        (testResult.MTF_HV_V_LeftUp_0_8F, recipe.MTF058_V_LeftUp_0_8F)) },
                    { Config.Key_LeftDown_0_8F, (
                        (testResult.MTF_HV_H_LeftDown_0_8F, recipe.MTF058_H_LeftDown_0_8F),
                        (testResult.MTF_HV_LeftDown_0_8F, recipe.MTF_HV_LeftDown_0_8F),
                        (testResult.MTF_HV_V_LeftDown_0_8F, recipe.MTF058_V_LeftDown_0_8F)) },
                    { Config.Key_RightDown_0_8F, (
                        (testResult.MTF_HV_H_RightDown_0_8F, recipe.MTF058_H_RightDown_0_8F),
                        (testResult.MTF_HV_RightDown_0_8F, recipe.MTF_HV_RightDown_0_8F),
                        (testResult.MTF_HV_V_RightDown_0_8F, recipe.MTF058_V_RightDown_0_8F)) },
                    { Config.Key_RightUp_0_8F, (
                        (testResult.MTF_HV_H_RightUp_0_8F, recipe.MTF058_H_RightUp_0_8F),
                        (testResult.MTF_HV_RightUp_0_8F, recipe.MTF_HV_RightUp_0_8F),
                        (testResult.MTF_HV_V_RightUp_0_8F, recipe.MTF058_V_RightUp_0_8F)) },
                };

                HashSet<string> measured = new(StringComparer.Ordinal);
                bool allPassed = true;
                testResult.MTFDetailViewReslut = FixedMtfMeasurements.Read(ctx, nameof(MTFResult.resultChild), groups.ContainsKey, (name, row, correction) =>
                {
                    var group = groups[name];
                    double horizontal = FixedMtfMeasurements.ReadValue(row, nameof(ResultChildItem.horizontalAverage), name);
                    double combined = FixedMtfMeasurements.ReadValue(row, nameof(ResultChildItem.Average), name);
                    double vertical = FixedMtfMeasurements.ReadValue(row, nameof(ResultChildItem.verticalAverage), name);
                    allPassed &= FixedMtfMeasurements.Populate(group.Horizontal.Item, group.Horizontal.Recipe, horizontal, correction);
                    allPassed &= FixedMtfMeasurements.Populate(group.Combined.Item, group.Combined.Recipe, combined, correction);
                    allPassed &= FixedMtfMeasurements.Populate(group.Vertical.Item, group.Vertical.Recipe, vertical, correction);
                    measured.Add(name);
                });
                FixedMtfMeasurements.RequireComplete(groups.Keys, measured);

                string snapshot = JsonConvert.SerializeObject(testResult);
                var result = JsonConvert.DeserializeObject<MTFHV058TestResult>(snapshot)
                    ?? throw new JsonSerializationException("无法创建 MTF-HV 058 测量结果。");
                var objective = ctx.ObjectiveTestResult;
                if (outputName.Length == 0)
                {
                    (objective.MTFHV058TestResults ??= new()).Add(result);
                    legacyOutputs.GetOrCreateValue(objective).Add(result);
                }
                else
                {
                    (objective.DynamicMTFHV058TestResults ??= new())[outputName] = result;
                }

                ctx.Result.ViewResultJson = snapshot;
                ctx.Result.Result &= allPassed;
                return Task.FromResult(true);
            }
            catch (Exception error)
            {
                string message = $"MTF-HV 058 解析失败 [{outputName}]：{error.Message}";
                ctx.Log.Error(message, error);
                Reject(ctx, outputName, message);
                return Task.FromResult(false);
            }
        }

        public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
        {
            if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
                Reject(ctx, GetOutputName(), string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "MTF-HV 058 流程未成功完成。" : ctx.Result.Msg);
            return Task.FromResult(false);
        }

        private void Reject(IProcessExecutionContext ctx, string outputName, string message)
        {
            FixedMtfMeasurements.MarkFailed(ctx, message);
            var objective = ctx.ObjectiveTestResult;
            if (outputName.Length != 0)
            {
                objective.DynamicMTFHV058TestResults?.Remove(outputName);
            }
            else if (legacyOutputs.TryGetValue(objective, out var previous))
            {
                foreach (var result in previous)
                    objective.MTFHV058TestResults?.Remove(result);
                legacyOutputs.Remove(objective);
            }
        }


        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
            GetObjectiveCsvRows<MTFHV058TestResult>(result, string.IsNullOrWhiteSpace(Config.Name) ? "MTF058" : Config.Name.Trim());

        public override void Render(IProcessExecutionContext ctx)
        {
            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) return;
            MTFHV058ViewTestResult testResult = JsonConvert.DeserializeObject<MTFHV058ViewTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) return;

            int id = 0;
            if (testResult.MTFDetailViewReslut?.MTFResult?.result is { Count: > 0 } points)
            {
                var foreground = new SolidColorBrush(Config.OverlayTextColor);
                foreground.Freeze();
                foreach (var item in points)
                {
                    id++;
                    if (!ProcessExtensions.TryCreateMtfOverlay(item, id, Config.ShowConfig, out DVRectangleText rectangle, foreground))
                        continue;

                    ctx.ImageView.AddVisual(rectangle);
                }
            }
        }

        public override void GenText(IProcessExecutionContext ctx, System.Windows.Documents.Paragraph paragraph, System.Windows.Media.Brush foreground, double fontSize)
        {
            var result = ctx.Result;
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("MTFHV058 画面结果");

            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) { AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return; }

            // 反序列化为 MTFHV058TestResult，这是包含所有 ObjectiveTestItem 属性的基类
            MTFHV058TestResult testResult = JsonConvert.DeserializeObject<MTFHV058TestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) { AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return; }

            sb.AppendLine("Name,Value,Unit,LowLimit,UpLimit,Result");

            // 使用反射获取所有类型为 ObjectiveTestItem 的公共属性
            var properties = typeof(MTFHV058TestResult).GetProperties(BindingFlags.Public | BindingFlags.Instance)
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


        internal string GetOutputName()
        {
            return Config.Name?.Trim() ?? string.Empty;
        }
    }
}
