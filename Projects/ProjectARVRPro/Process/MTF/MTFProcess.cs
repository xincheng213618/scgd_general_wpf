#pragma warning disable CS8601
using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.MTF2;
using ColorVision.ImageEditor.Draw;
using Newtonsoft.Json;
using System.IO;
using System.Text;

namespace ProjectARVRPro.Process.MTF
{
    public class MTFProcess : ProcessBase<MTFProcessConfig>
    {
        public override IRecipeConfig GetRecipeConfig() => Config.RecipeConfig;

        private string OutputKey => string.IsNullOrWhiteSpace(Config.Name) ? "MTF" : Config.Name.Trim();

        // Preserve the last writer at the original protocol key. Save earlier steps under
        // deterministic keys in their execution snapshots, without changing the shared recipe.
        internal MTFProcess ForStep(ProcessMeta step, IReadOnlyList<ProcessMeta> group)
        {
            int index = -1;
            int last = -1;
            var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < group.Count; i++)
            {
                if (!group[i].IsEnabled || group[i].Process is not MTFProcess other) continue;
                if (ReferenceEquals(group[i], step)) index = i;
                reserved.Add(other.OutputKey);
                if (other.OutputKey == OutputKey) last = i;
            }
            if (index < 0 || index == last) return this;

            var snapshot = new MTFProcess();
            snapshot.SetProcessConfig(JsonConvert.SerializeObject(Config));
            string key = $"{OutputKey}_Step{index + 1}";
            while (reserved.Contains(key)) key += "_";
            snapshot.Config.Name = key;
            return snapshot;
        }

        public override Task<bool> Execute(IProcessExecutionContext ctx)
        {
            if (ctx?.Result == null || ctx.ObjectiveTestResult == null)
                return Task.FromResult(false);

            string outputKey = OutputKey;
            try
            {
                if (ctx.Batch == null)
                    throw new InvalidDataException("MTF 缺少测量批次。");

                var values = ctx.GetMeasureResults();
                if (values.Count > 0)
                    ctx.Result.FileName = values[0].FileUrl;

                var testResult = new MTFViewTestResult();
                var recipe = Config.RecipeConfig.UnifiedRecipe;
                bool asPercent = Config.Unit?.Trim() == "%";
                // Standard P and custom percent formats already multiply ratios by 100.
                string format = Config.ShowConfig ?? string.Empty;
                bool percentFormat = format.Contains('%') || (format.Length > 0 && format[0] is 'P' or 'p' && format.Skip(1).All(char.IsAsciiDigit));
                double textScale = asPercent && !percentFormat ? 100 : 1;
                bool allPassed = true;
                foreach (var master in ctx.ReadMasterResults().Where(m => m.ImgFileType == ViewResultAlgType.MTF && m.version == "2.0"))
                {
                    var details = ctx.ReadDetails(DeatilCommonDao.Instance, master.Id);
                    if (MtfRecordStatus.SkipFailed(master, details, MtfResultRole.Flat, ctx.Log) || details.Count != 1)
                        continue;

                    var detail = new MTFDetailViewReslut(details[0]);
                    if (detail.MTFResult?.result is not { Count: > 0 } measurements)
                        continue;

                    var correction = new MtfRecipeCorrection(master, ctx.Log, Config);
                    foreach (var mtf in measurements)
                    {
                        if (mtf?.mtfValue is not double measured || !double.IsFinite(measured))
                            throw new InvalidDataException($"MTF 结果 ID {master.Id} 的测量点 [{mtf?.name}] 缺少有限的测量值。");

                        double corrected = correction.Apply(measured, recipe, mtf.name);
                        var item = new ObjectiveTestItem
                        {
                            Name = mtf.name,
                            Unit = Config.Unit,
                            Value = corrected,
                            DisplayAsPercentage = asPercent,
                            TestValue = (corrected * textScale).ToString(format),
                            LowLimit = correction.ToRatio(recipe.Min),
                            UpLimit = correction.ToRatio(recipe.Max),
                        };
                        allPassed &= item.TestResult;
                        testResult.Items.Add(item);
                    }
                    testResult.MTFDetailViewReslut = detail;
                }

                if (testResult.Items.Count == 0)
                    throw new InvalidDataException($"批次 {ctx.Batch.Id} 没有可判定的 MTF 2.0 测量点。");

                string snapshot = JsonConvert.SerializeObject(testResult);
                (ctx.ObjectiveTestResult.DynamicTestResults ??= new())[outputKey] = testResult.Items;
                ctx.Result.ViewResultJson = snapshot;
                ctx.Result.Result &= allPassed;
                return Task.FromResult(true);
            }
            catch (Exception error)
            {
                string message = $"MTF 解析失败 [{outputKey}]：{error.Message}";
                ctx.Log.Error(message, error);
                Reject(ctx, outputKey, message);
                return Task.FromResult(false);
            }
        }

        public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
        {
            if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
                Reject(ctx, OutputKey, string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "MTF 流程未成功完成。" : ctx.Result.Msg);
            return Task.FromResult(false);
        }

        private static void Reject(IProcessExecutionContext ctx, string? outputKey, string message)
        {
            ctx.Result.Result = false;
            ctx.Result.Msg = message;
            ctx.Result.ViewResultJson = string.Empty;
            ctx.ObjectiveTestResult.TotalResult = false;
            if (outputKey != null)
                ctx.ObjectiveTestResult.DynamicTestResults?.Remove(outputKey);
        }

        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
            GetObjectiveCsvRows<MTFTestResult>(result, OutputKey);

        public override void Render(IProcessExecutionContext ctx)
        {
            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) return;
            MTFViewTestResult testResult = JsonConvert.DeserializeObject<MTFViewTestResult>(ctx.Result.ViewResultJson);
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
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"{OutputKey} 画面结果");

            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) { AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return; }

            MTFTestResult testResult = JsonConvert.DeserializeObject<MTFTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) { AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return; }

            sb.AppendLine("Name,Value,Unit,LowLimit,UpLimit,Result");

            foreach (var item in testResult.Items)
            {
                double scale = item.DisplayAsPercentage ? 100 : 1;
                sb.AppendLine($"{item.Name},{item.Value * scale},{item.Unit},{item.LowLimit * scale},{item.UpLimit * scale},{item.TestResult}");
            }

            AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return;
        }
    }
}
