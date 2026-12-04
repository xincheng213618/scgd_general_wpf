using ColorVision.Common.Algorithms;
using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services;
using ColorVision.Engine.Services.Results.LightArea;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using log4net;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace ColorVision.Engine.Services.Results.LocalFindLuminousArea
{
    public sealed class ViewHandleLocalFindLuminousArea : IResultHandleBase
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(ViewHandleLocalFindLuminousArea));
        private static readonly string[] CornerNames = ["LT", "RT", "RB", "LB"];

        private sealed record CoordinateRow(string Name, double PosX, double PosY);

        public override List<ViewResultAlgType> CanHandle { get; } = [ViewResultAlgType.FindLightArea];

        public override bool CanHandle1(ViewResultAlg result) =>
            base.CanHandle1(result) &&
            (string.Equals(result.Version, LocalLuminousAreaResultPersistence.ResultVersion, StringComparison.Ordinal) ||
             IsContour(result) ||
             (string.IsNullOrEmpty(result.Version) && string.Equals(result.POITemplateName, "RobustV2", StringComparison.Ordinal)));

        private static bool IsContour(ViewResultAlg result) => result.Version == LocalLuminousAreaResultPersistence.ContourResultVersion;

        public override void Load(ViewResultContext context, ViewResultAlg result)
        {
            if (result.ViewResults != null) return;
            if (IsContour(result))
            {
                LocalLuminousAreaContourResult? contour = LocalLuminousAreaResultPersistence.ReadContour(result.AlgResultMasterModel);
                result.ViewResults = contour == null ? [] : [contour];
            }
            else result.ViewResults = new ObservableCollection<IViewResult>(result.ReadPersistedDetails(AlgResultLightAreaDao.Instance));
        }

        public override void Handle(ViewResultContext context, ViewResultAlg result)
        {
            OpenSourceImage(context, result);
            AlgorithmResultOverlay.ClearTagged(context.ImageView.EditorContext.DrawEditorContext, AlgorithmResultOverlay.FindLuminousAreaTag);
            if (IsContour(result))
            {
                HandleContour(context, result);
                return;
            }
            var corners = result.ViewResults.ToSpecificViewResults<AlgResultLightAreaModel>();
            if (corners.Count > 0)
            {
                DVPolygon polygon = new() { IsComple = true };
                List<Point> points = corners.Select(item => new Point((int)item.PosX, (int)item.PosY)).ToList();
                foreach (Point point in GrahamScan.ComputeConvexHull(points))
                    polygon.Attribute.Points.Add(point);
                polygon.Attribute.Brush = Brushes.Transparent;
                polygon.Attribute.Pen = new Pen(Brushes.Blue, 1);
                polygon.Attribute.Id = -1;
                polygon.Render();
                context.ImageView.AddVisual(polygon);
            }

            if (context.ListView.View is GridView gridView)
            {
                context.ListView.ItemsSource = null;
                context.LeftGridViewColumnVisibilitys.Clear();
                gridView.Columns.Clear();
                gridView.Columns.Add(new GridViewColumn { Header = "PosX", DisplayMemberBinding = new Binding(nameof(AlgResultLightAreaModel.PosX)) });
                gridView.Columns.Add(new GridViewColumn { Header = "PosY", DisplayMemberBinding = new Binding(nameof(AlgResultLightAreaModel.PosY)) });
                context.ListView.ItemsSource = corners;
            }
        }

        private static void HandleContour(ViewResultContext context, ViewResultAlg result)
        {
            LocalLuminousAreaContourResult? contour = result.ViewResults?.OfType<LocalLuminousAreaContourResult>().SingleOrDefault();
            CoordinateRow[] rows = contour == null ? [] : contour.EnclosingQuadrilateral
                .Select((point, index) => new CoordinateRow(CornerNames[index], point.X, point.Y)).ToArray();
            if (context.ListView.View is GridView gridView)
            {
                context.ListView.ItemsSource = null;
                context.LeftGridViewColumnVisibilitys.Clear();
                gridView.Columns.Clear();
                gridView.Columns.Add(new GridViewColumn { Header = "外接四边形", DisplayMemberBinding = new Binding(nameof(CoordinateRow.Name)) });
                gridView.Columns.Add(new GridViewColumn { Header = "PosX", DisplayMemberBinding = new Binding(nameof(CoordinateRow.PosX)) { StringFormat = "F3" } });
                gridView.Columns.Add(new GridViewColumn { Header = "PosY", DisplayMemberBinding = new Binding(nameof(CoordinateRow.PosY)) { StringFormat = "F3" } });
            }
            context.ListView.ItemsSource = rows;
            if (contour == null) return;
            context.SideTextBox.Visibility = Visibility.Visible;
            context.SideTextBox.Text = $"轮廓点数 {contour.Boundary.Contour.Count}，最弱弧边缘对比度 {contour.Confidence:F3}。";
            if (File.Exists(result.FilePath)) _ = RenderContourWhenReadyAsync(context, result.FilePath, contour, rows);
        }

        private static async Task RenderContourWhenReadyAsync(ViewResultContext context, string filePath,
            LocalLuminousAreaContourResult contour, CoordinateRow[] rows)
        {
            ImageView image = context.ImageView;
            Task imageOpen = image.ImageOpenCompletion;
            try
            {
                await imageOpen;
                if (!ReferenceEquals(context.ListView.ItemsSource, rows) || !ReferenceEquals(image.ImageOpenCompletion, imageOpen) ||
                    image.ViewBitmapSource == null || !string.Equals(image.Config.GetProperties<string>(ImageViewPropertyKeys.FilePath), filePath, StringComparison.OrdinalIgnoreCase)) return;
                LuminousAreaOverlayRenderer.RenderContour(image.EditorContext.ProcessingContext, image.EditorContext.DrawEditorContext,
                    contour.Boundary.Contour, contour.EnclosingQuadrilateral);
            }
            catch (Exception error)
            {
                Log.Warn("发光区轮廓叠图失败。", error);
            }
        }
    }
}
