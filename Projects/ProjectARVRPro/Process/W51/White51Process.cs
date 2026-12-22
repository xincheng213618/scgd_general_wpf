#pragma warning disable CS8601
using ColorVision.Common.Algorithms;
using ColorVision.Core;
using ColorVision.Engine;
using ColorVision.Engine.Services.Results.LightArea;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using Newtonsoft.Json;
using ProjectARVRPro.Process.KeyedResults;
using ProjectARVRPro.Process.KeyedResults.FieldOfView;
using System.IO;
using System.Windows;
using System.Windows.Media;

namespace ProjectARVRPro.Process.W51
{
    public class White51Process : ProcessWithRecipeBase<W51ProcessConfig, W51RecipeConfig>
    {
        public override Task<bool> Execute(IProcessExecutionContext ctx)
        {
            if (ctx?.Result == null || ctx.ObjectiveTestResult == null)
                return Task.FromResult(false);

            string outputKey = Config.GetOutputKey();
            try
            {
                if (ctx.Batch == null)
                    throw new InvalidDataException("W51 缺少测量批次。");
                var images = ctx.GetMeasureResults();
                if (images.Count > 0)
                    ctx.Result.FileName = images[0].FileUrl;

                var (testResult, allPassed) = Measure(ctx, ctx.ReadMasterResults(), Config.RecipeConfig);
                ctx.Result.ViewResultJson = JsonConvert.SerializeObject(testResult);
                Publish(ctx.ObjectiveTestResult, outputKey, testResult);
                ctx.Result.Result &= allPassed;
                return Task.FromResult(true);
            }
            catch (Exception error)
            {
                string message = $"W51 视场角解析失败 [{outputKey}]：{error.Message}";
                ctx.Log.Error(message, error);
                FovBatchResults.Reject(ctx, outputKey, message, isWhite51: true);
                return Task.FromResult(false);
            }
        }

        internal static (W51ViewTestResult View, bool Passed) Measure(IProcessExecutionContext ctx,
            IEnumerable<AlgResultMasterModel> masters, W51RecipeConfig recipe)
        {
            var (angles, corners) = FovBatchResults.Load(ctx, masters);
            var testResult = new W51ViewTestResult { AlgResultLightAreaModels = corners };
            bool allPassed = true;
            foreach (var measurement in angles)
            {
                allPassed &= FovBatchResults.ApplyRecipe(testResult.DiagonalFieldOfViewAngle, measurement.Diagonal, recipe.DiagonalFieldOfViewAngle);
                allPassed &= FovBatchResults.ApplyRecipe(testResult.HorizontalFieldOfViewAngle, measurement.Horizontal, recipe.HorizontalFieldOfViewAngle);
                allPassed &= FovBatchResults.ApplyRecipe(testResult.VerticalFieldOfViewAngle, measurement.Vertical, recipe.VerticalFieldOfViewAngle);
            }
            return (testResult, allPassed);
        }

        internal static void Publish(ObjectiveTestResult objective, string outputKey, W51ViewTestResult view)
        {
            var result = new FieldOfViewTestResult
            {
                HorizontalFieldOfViewAngle = view.HorizontalFieldOfViewAngle,
                VerticalFieldOfViewAngle = view.VerticalFieldOfViewAngle,
                DiagonalFieldOfViewAngle = view.DiagonalFieldOfViewAngle
            };
            KeyedTestResultWriter.Write(objective, outputKey, result);
            if (KeyedTestResultDictionary.IsKey(outputKey, W51ProcessConfig.DefaultKey))
                objective.W51TestResult = FieldOfViewCompatibility.ToW51TestResult(result);
        }

        public override Task<bool> ExecuteFailure(IProcessExecutionContext ctx)
        {
            if (ctx?.Result != null && ctx.ObjectiveTestResult != null)
                FovBatchResults.Reject(ctx, Config.GetOutputKey(), string.IsNullOrWhiteSpace(ctx.Result.Msg) ? "W51 流程未成功完成。" : ctx.Result.Msg, isWhite51: true);
            return Task.FromResult(false);
        }

        public override IReadOnlyList<ObjectiveTestCsvRow> GetObjectiveCsvRows(ProjectARVRReuslt result) =>
            GetObjectiveCsvRows<W51TestResult>(result, Config.GetOutputKey());

        public override void Render (IProcessExecutionContext ctx)
        {
            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) return;
            W51ViewTestResult testResult = JsonConvert.DeserializeObject<W51ViewTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) return;

            RenderFov(ctx, testResult, Config.DrawFovOverlay);
        }

        internal static void RenderFov(IProcessExecutionContext ctx, W51ViewTestResult testResult, bool drawFovOverlay)
        {
            if (drawFovOverlay && TryCreateFovMeasurement(testResult, out FovMeasurement measurement))
            {
                FovOverlayRenderer.Render(
                    ctx.ImageView.EditorContext.ProcessingContext,
                    ctx.ImageView.EditorContext.DrawEditorContext,
                    measurement);
                return;
            }

            AlgorithmResultOverlay.ClearTagged(
                ctx.ImageView.EditorContext.DrawEditorContext,
                AlgorithmResultOverlay.FovTag);
            RenderLuminousArea(ctx, testResult.AlgResultLightAreaModels);
        }

        internal static bool TryCreateFovMeasurement(W51ViewTestResult testResult, out FovMeasurement measurement)
        {
            measurement = null!;
            if (testResult.AlgResultLightAreaModels == null || testResult.AlgResultLightAreaModels.Count != 4
                || testResult.HorizontalFieldOfViewAngle == null
                || testResult.VerticalFieldOfViewAngle == null
                || testResult.DiagonalFieldOfViewAngle == null)
                return false;

            LuminousAreaPoint[] points = testResult.AlgResultLightAreaModels
                .Select(item => new LuminousAreaPoint(item.PosX, item.PosY))
                .ToArray();
            double centerX = points.Average(point => point.X);
            double centerY = points.Average(point => point.Y);
            LuminousAreaPoint[] aroundCenter = points
                .OrderBy(point => Math.Atan2(point.Y - centerY, point.X - centerX))
                .ToArray();
            int leftTopIndex = Enumerable.Range(0, aroundCenter.Length)
                .OrderBy(index => aroundCenter[index].X + aroundCenter[index].Y)
                .ThenBy(index => aroundCenter[index].Y)
                .First();
            LuminousAreaPoint[] corners = aroundCenter
                .Skip(leftTopIndex)
                .Concat(aroundCenter.Take(leftTopIndex))
                .ToArray();
            if (!LuminousAreaResultParser.TryValidateOrderedCorners(corners, out _))
                return false;

            double horizontal = testResult.HorizontalFieldOfViewAngle.Value;
            double vertical = testResult.VerticalFieldOfViewAngle.Value;
            double diagonal = testResult.DiagonalFieldOfViewAngle.Value;
            if (!double.IsFinite(horizontal) || !double.IsFinite(vertical) || !double.IsFinite(diagonal))
                return false;

            measurement = new FovMeasurement
            {
                Corners = corners,
                HorizontalFovDegrees = horizontal,
                VerticalFovDegrees = vertical,
                DiagonalFovDegrees = diagonal,
                DirectionalHorizontalFovDegrees = horizontal,
                DirectionalVerticalFovDegrees = vertical
            };
            return true;
        }

        private static void RenderLuminousArea(IProcessExecutionContext ctx, List<AlgResultLightAreaModel>? models)
        {
            if (models == null || models.Count == 0) return;

            var points = models.Select(item => new Point((int)item.PosX, (int)item.PosY)).ToList();
            AlgorithmResultOverlay.AddPolygon(ctx.ImageView.EditorContext.DrawEditorContext,
                GrahamScan.ComputeConvexHull(points).ToList(), new Pen(Brushes.Blue, 1), AlgorithmResultOverlay.FovTag);
        }

        public override void GenText(IProcessExecutionContext ctx, System.Windows.Documents.Paragraph paragraph, System.Windows.Media.Brush foreground, double fontSize)
        {
            string outtext = $"{Config.GetOutputKey()} 画面结果" + Environment.NewLine;

            if (string.IsNullOrWhiteSpace(ctx.Result.ViewResultJson)) { AppendPlainText(paragraph, outtext, foreground, fontSize); return; }
            W51ViewTestResult testResult = JsonConvert.DeserializeObject<W51ViewTestResult>(ctx.Result.ViewResultJson);
            if (testResult == null) { AppendPlainText(paragraph, outtext, foreground, fontSize); return; }




            outtext += $"HorizontalFieldOfViewAngle:{testResult.HorizontalFieldOfViewAngle.TestValue} LowLimit:{testResult.HorizontalFieldOfViewAngle.LowLimit} UpLimit:{testResult.HorizontalFieldOfViewAngle.UpLimit} ,Rsult{(testResult.HorizontalFieldOfViewAngle.TestResult ? "PASS" : "Fail")}{Environment.NewLine}";
            outtext += $"VerticalFieldOfViewAngle:{testResult.VerticalFieldOfViewAngle.TestValue} LowLimit:{testResult.VerticalFieldOfViewAngle.LowLimit} UpLimit:{testResult.VerticalFieldOfViewAngle.UpLimit},Rsult{(testResult.VerticalFieldOfViewAngle.TestResult ? "PASS" : "Fail")}{Environment.NewLine}";
            outtext += $"DiagonalFieldOfViewAngle:{testResult.DiagonalFieldOfViewAngle.TestValue}  LowLimit:{testResult.DiagonalFieldOfViewAngle.LowLimit} UpLimit:{testResult.DiagonalFieldOfViewAngle.UpLimit},Rsult{(testResult.DiagonalFieldOfViewAngle.TestResult ? "PASS" : "Fail")}{Environment.NewLine}";
            AppendPlainText(paragraph, outtext, foreground, fontSize); return;
        }

    }
}
