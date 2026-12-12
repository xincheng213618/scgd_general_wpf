#pragma warning disable CA1725

using ColorVision.Common.MVVM;
using ColorVision.Core;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results;
using ColorVision.Database;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Engine.Templates.Jsons.FOV2
{


    public class ViewHandleDFOV : IResultHandleBase
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ViewHandleDFOV));
        private static readonly object DebugMenuTag = new();
        private static readonly string CsvHeader = string.Join(",", new[] { "WriteTime", nameof(ResDFov.result) }.Concat(DFovView.AngleColumns));

        public override List<ViewResultAlgType> CanHandle { get; } = new List<ViewResultAlgType>() { ViewResultAlgType.FOV};
        public override bool CanHandle1(ViewResultAlg result)
        {
            if (result.Version != "2.0") return false;
            return base.CanHandle1(result);
        }
        public override void SideSave(ViewResultAlg result, string selectedPath)
        {
            var views = result.ViewResults?.ToSpecificViewResults<DFovView>();
            if (views is not { Count: > 0 })
                throw new InvalidDataException($"视场角结果 {result.Id} 缺少可导出的测量明细。");

            DateTime now = DateTime.Now;
            string writeTime = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
            var rows = new StringBuilder();
            using (var writer = new StringWriter(rows, CultureInfo.InvariantCulture))
            using (var csv = new CsvHelper.CsvWriter(writer, CultureInfo.InvariantCulture))
            {
                foreach (var view in views)
                {
                    csv.WriteField(writeTime);
                    csv.WriteField(view.Result?.result?.ToString());
                    foreach (double? angle in view.RecordedAngles)
                        csv.WriteField(angle?.ToString(CultureInfo.CurrentCulture));
                    csv.NextRecord();
                }
            }
            string dateStamp = now.ToString("yyyyMMdd", CultureInfo.CurrentCulture);
            AlgorithmSideDataFiles.AppendCsvRecords(selectedPath, $"{result.ResultType}_{dateStamp}.csv", CsvHeader, rows.ToString());
        }


        public override void Load(ViewResultContext ctx, ViewResultAlg result)
        {
            if (result.ViewResults != null) return;
            if (!result.ContextMenu.Items.OfType<MenuItem>().Any(item => ReferenceEquals(item.Tag, DebugMenuTag)))
            {
                result.ContextMenu.Items.Add(new MenuItem
                {
                    Header = Properties.Resources.Debug,
                    Tag = DebugMenuTag,
                    Command = new RelayCommand(_ => DisplayAlgorithmManager.GetInstance().SetType(new DisplayAlgorithmParam { Type = typeof(AlgorithmFOV2), ImageFilePath = result.FilePath })),
                });
            }
            if (!result.TryReadPersistedDetails(DeatilCommonDao.Instance, out var details)) return;

            string? singlePath = null;
            try
            {
                if (details.Count == 0) return;
                var views = new ObservableCollection<IViewResult>();
                foreach (var detail in details)
                {
                    string? path = string.IsNullOrWhiteSpace(detail.ResultJson) ? null
                        : JsonConvert.DeserializeObject<ResultFile>(detail.ResultJson)?.ResultFileName;
                    if (details.Count == 1) singlePath = path;
                    if (string.IsNullOrWhiteSpace(path))
                        throw new InvalidDataException($"视场角明细 {detail.Id} 缺少结果文件路径。");
                    views.Add(DFovView.ReadHistory(path));
                }
                result.ViewResults = views;
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException
                or ArgumentException or OverflowException or InvalidCastException or NotSupportedException)
            {
                log.Warn($"视场角结果 {result.Id} 的明细不可用。", error);
            }
            finally
            {
                result.SetResultFileCommands(singlePath, string.Format(Properties.Resources.SelectResultSetFormat, "2.0"),
                    string.Format(Properties.Resources.OpenResultSetFormat, "2.0"));
            }
        }

        public override void Handle(ViewResultContext ctx, ViewResultAlg result)
        {
            OpenSourceImage(ctx, result);
            if (ctx.ImageView is { } image)
                AlgorithmResultOverlay.ClearTagged(image.EditorContext.DrawEditorContext, AlgorithmResultOverlay.FovTag);

            if (ctx.ListView.View is GridView gridView)
            {
                ctx.LeftGridViewColumnVisibilitys.Clear();
                gridView.Columns.Clear();
                for (int i = 0; i < DFovView.AngleColumns.Length; i++)
                    gridView.Columns.Add(new GridViewColumn { Header = DFovView.AngleColumns[i], DisplayMemberBinding = new Binding($"[{i.ToString(CultureInfo.InvariantCulture)}]") });
                DFovView[]? views = result.ViewResults?.OfType<DFovView>().ToArray();
                var rows = views?.Select(view => view.RecordedAngles).ToList();
                ctx.ListView.ItemsSource = rows;
                if (views is [var localView] && result.AlgResultMasterModel is { ResultCode: 0, Params: { Length: > 0 } parameters }
                    && ctx.ImageView != null && File.Exists(result.FilePath))
                    _ = RenderWhenImageReadyAsync(ctx, result, parameters, localView, rows!);
            }
        }

        private static async Task RenderWhenImageReadyAsync(ViewResultContext context, ViewResultAlg result, string parameters,
            DFovView view, object rows)
        {
            ImageView image = context.ImageView;
            string path = result.FilePath;
            Task imageOpen = image.ImageOpenCompletion;
            try
            {
                await imageOpen;
                if (!ReferenceEquals(context.ListView.ItemsSource, rows) || !ReferenceEquals(image.ImageOpenCompletion, imageOpen)
                    || image.ViewBitmapSource == null
                    || !string.Equals(image.Config.GetProperties<string>(ImageViewPropertyKeys.FilePath), path, StringComparison.OrdinalIgnoreCase))
                    return;

                if (ReadLocalMeasurement(parameters, view) is { } measurement)
                    FovOverlayRenderer.Render(image.EditorContext.ProcessingContext, image.EditorContext.DrawEditorContext, measurement);
            }
            catch (Exception error)
            {
                // The result presenter already handles source image open failures.
                if (imageOpen.IsCompletedSuccessfully)
                    log.Warn($"本地视场角叠图失败：resultId={result.Id}", error);
            }
        }

        private static FovMeasurement? ReadLocalMeasurement(string parameters, DFovView view)
        {
            JObject saved = JObject.Parse(parameters);
            if (saved.Value<string>("Algorithm") != "LocalFOV2"
                || view.RecordedAngles[0] is not double diagonal
                || view.RecordedAngles[3] is not double horizontal
                || view.RecordedAngles[4] is not double vertical)
                return null;

            double distance = saved.Value<double>("FovDist");
            double angle = saved.Value<double>("cameraDegrees");
            FovMeasurement? measurement = saved.Value<string>("MeasurementMode") switch
            {
                nameof(FovMeasurementMode.CurvedBoundary) when LocalLuminousAreaResultPersistence.ReadBoundary(saved["Boundary"]) is { } boundary =>
                    FovCalculator.CalculateFromBoundary(boundary, distance, angle, null, string.Empty).Measurement,
                null or nameof(FovMeasurementMode.FourCorners) when saved["Corners"]?.ToObject<LuminousAreaPoint[]>() is { Length: 4 } corners =>
                    FovCalculator.Calculate(corners, distance, angle),
                _ => null
            };
            return measurement == null ? null : measurement with
            {
                DirectionalHorizontalFovDegrees = horizontal,
                DirectionalVerticalFovDegrees = vertical,
                DiagonalFovDegrees = diagonal
            };
        }


    }
}
