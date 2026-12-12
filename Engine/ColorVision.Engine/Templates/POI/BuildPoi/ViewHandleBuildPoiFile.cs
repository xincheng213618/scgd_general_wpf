#pragma warning disable CA1725,CS8603,CS8604
using ImageUtils = ColorVision.Common.Utilities.ImageUtils;
using ColorVision.Engine.Services;
using ColorVision.Database;
using ColorVision.ImageEditor.Draw;
using CsvHelper;
using CVCommCore.CVAlgorithm;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace ColorVision.Engine.Templates.POI.BuildPoi
{
    public class ViewHandleBuildPoiFile : IResultHandleBase
    {
        public override List<ViewResultAlgType> CanHandle { get; } = new List<ViewResultAlgType>() { ViewResultAlgType.BuildPOI_File};

        public static void CovertPoiParam(PoiParam poiParam, string fileName)
        {
            var poiInfo = ReadPOIPointFromCSV(fileName) ?? throw new InvalidDataException("POI 文件缺少点位。");
            PoiShape shape = ValidateLayout(poiInfo);
            var header = poiInfo.HeaderInfo;
            // Finish reading and validating every row before changing the current template.
            poiParam.PoiPoints.Clear();
            foreach (var item in poiInfo.Positions)
            {
                poiParam.PoiPoints.Add(new PoiPoint
                {
                    PixX = item.PixelX, PixY = item.PixelY, PointType = shape,
                    PixWidth = header.Width, PixHeight = header.Height,
                });
            }
            if (poiParam.PoiConfig.IsAreaMask)
            {
                poiParam.PoiConfig.AreaPolygonRow = header.Rows;
                poiParam.PoiConfig.AreaPolygonCol = header.Cols;
            }
            else
            {
                poiParam.PoiConfig.AreaRectRow = header.Rows;
                poiParam.PoiConfig.AreaRectCol = header.Cols;
            }
        }

        public static void CoverFile(PoiParam poiParam, string fileName) =>
            POIPointToCSV(fileName, CreateFileLayout(poiParam));

        internal sealed class FileGrid
        {
            private ObservableCollection<PoiPoint>? _points;
            public int Rows { get; }
            public int Cols { get; }

            public FileGrid(ObservableCollection<PoiPoint> points, int rows, int cols)
            {
                _points = points;
                Rows = rows;
                Cols = cols;
                // Import and editor save both clear and refill the same collection.
                // A 2x3 grid and a 3x2 grid have the same count.
                points.CollectionChanged += Invalidate;
            }

            private void Invalidate(object? sender, NotifyCollectionChangedEventArgs e)
            {
                if (_points == null) return;
                _points.CollectionChanged -= Invalidate;
                _points = null;
            }

            public bool Matches(ObservableCollection<PoiPoint> points) =>
                ReferenceEquals(_points, points) && (long)Rows * Cols == points.Count;
        }

        internal static POIPointInfo CreateFileLayout(PoiParam poiParam, FileGrid? generatedGrid = null)
        {
            if (poiParam.PoiPoints.Count == 0)
                throw new InvalidDataException("没有可保存的 POI 点位。");

            // The CSV has a single shape and size for the entire set.
            var first = poiParam.PoiPoints[0];
            var header = new POIHeaderInfo
            {
                PointType = first.PointType.ToAlgorithmPoiShape(),
                Width = (float)first.PixWidth,
                Height = (float)first.PixHeight,
            };
            // Editing the next grid's settings does not rearrange existing points.
            // Only reuse dimensions for the exact collection this editor generated.
            if (generatedGrid is { } grid && grid.Matches(poiParam.PoiPoints))
            {
                header.Rows = grid.Rows;
                header.Cols = grid.Cols;
            }
            else if (poiParam.PoiConfig.IsAreaMask)
            {
                header.Rows = poiParam.PoiConfig.AreaPolygonRow;
                header.Cols = poiParam.PoiConfig.AreaPolygonCol;
            }
            else if (poiParam.PoiConfig.IsAreaRect)
            {
                header.Rows = poiParam.PoiConfig.AreaRectRow;
                header.Cols = poiParam.PoiConfig.AreaRectCol;
            }

            var positions = new List<POIPointPosition>(poiParam.PoiPoints.Count);
            foreach (var item in poiParam.PoiPoints)
            {
                if (item.PointType.ToAlgorithmPoiShape() != header.PointType
                    || (float)item.PixWidth != header.Width || (float)item.PixHeight != header.Height)
                    throw new InvalidDataException("同一个 POI 文件中的点位必须具有相同的形状和尺寸。");
                positions.Add(new POIPointPosition(item.PixX, item.PixY));
            }
            var layout = new POIPointInfo { HeaderInfo = header, Positions = positions };
            ValidateLayout(layout);
            return layout;
        }

        private static PoiShape ValidateLayout(POIPointInfo layout)
        {
            var header = layout.HeaderInfo;
            PoiShape shape = header.PointType.ToPoiShape();
            if (shape is not (PoiShape.Rect or PoiShape.LeftTopRect or PoiShape.Circle or PoiShape.Point))
                throw new InvalidDataException("POI 文件中的点位形状不受支持。");
            if (!FitsInt32(header.Width) || !FitsInt32(header.Height) || header.Width < 0 || header.Height < 0
                || (shape != PoiShape.Point && (header.Width == 0 || header.Height == 0))
                || (shape == PoiShape.Circle && header.Width != header.Height))
                throw new InvalidDataException("POI 文件中的点位尺寸无效。");

            // CsvHelper also writes PixelXAsInt/PixelYAsInt. Check the stored
            // float after conversion: (float)int.MaxValue is already too large.
            foreach (var point in layout.Positions)
                if (!FitsInt32(point.PixelX) || !FitsInt32(point.PixelY))
                    throw new InvalidDataException("POI 文件中的点位坐标无效。");
            return shape;

            static bool FitsInt32(float value) => (double)value is >= int.MinValue and <= int.MaxValue;
        }

        public static void POIPointToCSV(string fileName, POIPointInfo poiInfo)
        {
            string destination = Path.GetFullPath(fileName);
            string temporaryPath = Path.Combine(Path.GetDirectoryName(destination)!, $".poi-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var writer = new StreamWriter(temporaryPath))
                using (var csvWriter = new CsvWriter(writer, CultureInfo.InvariantCulture))
                {
                    csvWriter.WriteHeader<POIHeaderInfo>();
                    csvWriter.NextRecord();
                    csvWriter.WriteRecord(poiInfo.HeaderInfo);
                    csvWriter.NextRecord();
                    csvWriter.WriteHeader<POIPointPosition>();
                    csvWriter.NextRecord();
                    csvWriter.WriteRecords(poiInfo.Positions);
                }
                File.Move(temporaryPath, destination, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
        }

        public static POIPointInfo ReadPOIPointFromCSV(string fileName)
        {
            POIPointInfo poiInfo = null;
            using (var reader = new StreamReader(fileName))
            {
                using (var csvReader = new CsvReader(reader, CultureInfo.InvariantCulture))
                {
                    POIHeaderInfo info = null;
                    if (csvReader.Read())
                    {
                        info = csvReader.GetRecord<POIHeaderInfo>();
                        if (csvReader.Read() && csvReader.ReadHeader())
                        {
                            var pois = csvReader.GetRecords<POIPointPosition>().ToList();
                            if (pois != null && pois.Count > 0)
                            {
                                poiInfo = new POIPointInfo() { HeaderInfo = info, Positions = pois };
                            }
                        }
                    }
                }
            }
            return poiInfo;
        }

        public override void Load(ViewResultContext ctx, ViewResultAlg result)
        {
            if (result.ViewResults == null)
            {
                List<PoiCieFileModel> models = result.ReadPersistedDetails(PoiCieFileDao.Instance);
                result.ViewResults = new ObservableCollection<IViewResult>();
                foreach (var item in models)
                {
                    result.ViewResults.Add(item);
                }

            }
        }


        public override void Handle(ViewResultContext ctx, ViewResultAlg result)
        {
            OpenSourceImage(ctx, result);

            if (result.ViewResults.Count > 0 && result.ViewResults[0] is PoiCieFileModel model)
            {
                POIPointInfo pointinfo = ReadPOIPointFromCSV(model.FileUrl);
                if (pointinfo?.HeaderInfo != null && pointinfo.Positions != null)
                {
                    VectorizedSelectVisual? visual = CreatePoiVisual(pointinfo.Positions, pointinfo.HeaderInfo, ctx.ImageView.ImageShow.Source);
                    if (visual != null)
                        ctx.ImageView.ImageShow.AddVisualCommand(visual);
                }

            }

            var header = new List<string> { "id", "file_name", "file_url", "fileType" };
            var bdHeader = new List<string> { "Id", "FileName", "FileUrl", "file_type" };
            if (ctx.ListView.View is GridView gridView)
            {
                ctx.LeftGridViewColumnVisibilitys.Clear();
                gridView.Columns.Clear();
                for (int i = 0; i < header.Count; i++)
                    gridView.Columns.Add(new GridViewColumn() { Header = header[i], DisplayMemberBinding = new Binding(bdHeader[i]) });
                ctx.ListView.ItemsSource = result.ViewResults;
            }

        }

        internal static VectorizedSelectVisual? CreatePoiVisual(
            IReadOnlyList<POIPointPosition> positions,
            POIHeaderInfo headerInfo,
            ImageSource? imageSource)
        {
            ArgumentNullException.ThrowIfNull(positions);
            ArgumentNullException.ThrowIfNull(headerInfo);
            if (positions.Count == 0)
                return null;

            double markerWidth = headerInfo.Width;
            double markerHeight = headerInfo.Height;
            bool centeredRect = headerInfo.PointType == POIPointTypes.Rect;
            double radius = headerInfo.PointType == POIPointTypes.Circle ? markerWidth / 2 : 0;
            StreamGeometry geometry = new();
            using (StreamGeometryContext geometryContext = geometry.Open())
            {
                foreach (POIPointPosition point in positions)
                {
                    if (radius > 0)
                    {
                        Point start = new(point.PixelX - radius, point.PixelY);
                        Size size = new(radius, radius);
                        geometryContext.BeginFigure(start, isFilled: true, isClosed: true);
                        geometryContext.ArcTo(new Point(point.PixelX + radius, point.PixelY), size, 0, false, SweepDirection.Clockwise, true, true);
                        geometryContext.ArcTo(start, size, 0, false, SweepDirection.Clockwise, true, true);
                        continue;
                    }

                    // Rect is anchored at the center. LTRect already stores the top-left corner.
                    double x = centeredRect ? point.PixelX - markerWidth / 2 : point.PixelX;
                    double y = centeredRect ? point.PixelY - markerHeight / 2 : point.PixelY;
                    geometryContext.BeginFigure(new Point(x, y), isFilled: true, isClosed: true);
                    geometryContext.LineTo(new Point(x + markerWidth, y), isStroked: true, isSmoothJoin: false);
                    geometryContext.LineTo(new Point(x + markerWidth, y + markerHeight), isStroked: true, isSmoothJoin: false);
                    geometryContext.LineTo(new Point(x, y + markerHeight), isStroked: true, isSmoothJoin: false);
                }
            }
            geometry.Freeze();

            GeometryDrawing drawing = new(Brushes.Transparent, new Pen(Brushes.Red, 1), geometry);
            drawing.Freeze();

            Rect bounds = ImageUtils.TryGetImageSize(imageSource, out int width, out int height)
                ? new Rect(0, 0, width, height) : geometry.Bounds;
            if (bounds.IsEmpty) return null;
            VectorizedSelectVisual visual = new(drawing, bounds);
            visual.Attribute.Tag = positions;
            return visual;
        }
    }
}
