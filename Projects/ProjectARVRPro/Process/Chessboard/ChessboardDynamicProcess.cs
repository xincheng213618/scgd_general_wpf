using ColorVision.Engine;
using ColorVision.Engine.Media;
using Newtonsoft.Json;
using ProjectARVRPro.Process.KeyedResults;
using System.Text;

namespace ProjectARVRPro.Process.Chessboard
{
    // Historical rows use a wrapped view and an ordered Items list for CSV replay.
    public class ChessboardDynamicProcess : ProcessWithRecipeBase<ChessboardDynamicProcessConfig, ChessboardRecipeConfig>
    {
        public override Task<bool> Execute(IProcessExecutionContext ctx) => ChessboardProcess.Execute(ctx, Config);

        public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx) => ChessboardProcess.ExecuteFailure(ctx, Config);

        internal static string SerializeSnapshot(ChessboardViewTestResult view)
        {
            var snapshot = new ChessboardDynamicViewTestResult { ChessboardViewTestResult = view };
            if (view.AverageBlackLuminance != null)
                snapshot.Items.Add(view.AverageBlackLuminance);
            if (view.ChessboardContrast != null)
                snapshot.Items.Add(view.ChessboardContrast);
            return JsonConvert.SerializeObject(snapshot);
        }

        // Legacy screen labels retained the original casing, even for the default key.
        private string ArchivedScreen => KeyedTestResultDictionary.NormalizeKey(Config.Key, ChessboardProcessConfig.DefaultKey);

        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
            GetObjectiveCsvRows<ChessboardDynamicTestResult>(result, ArchivedScreen);

        public override void Render(IProcessExecutionContext ctx)
        {
            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) return;
            ChessboardDynamicViewTestResult? testResult = JsonConvert.DeserializeObject<ChessboardDynamicViewTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) return;

            foreach (var poiResultCIExyuvData in testResult.ChessboardViewTestResult.PoixyuvDatas)
            {
                var item = poiResultCIExyuvData.Point;
                PoiOverlayRenderer.Add(ctx.ImageView, item, CVRawOpen.FormatMessage(Config.DisplayTemplate, poiResultCIExyuvData));
            }
        }

        public override void GenText(IProcessExecutionContext ctx, System.Windows.Documents.Paragraph paragraph, System.Windows.Media.Brush foreground, double fontSize)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"{ArchivedScreen} 画面结果");

            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) { AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return; }

            ChessboardDynamicTestResult? testResult = JsonConvert.DeserializeObject<ChessboardDynamicTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) { AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return; }

            sb.AppendLine("Name,Value,Unit,LowLimit,UpLimit,Result");
            foreach (var item in testResult.Items)
            {
                sb.AppendLine($"{item.Name},{item.Value},{item.Unit},{item.LowLimit},{item.UpLimit},{item.TestResult}");
            }

            AppendPlainText(paragraph, sb.ToString(), foreground, fontSize); return;
        }
    }
}
