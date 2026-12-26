using ColorVision.FileIO;
using LocalizedText = global::ColorVision.Engine.EngineLocalization;
#pragma warning disable CA1805,CS0414,CS8601,CS8602,CS8604,CS8625
using ColorVision.Common.MVVM;
using ColorVision.Common.Utilities;
using ColorVision.Core;
using ColorVision.Database;
using ColorVision.Engine.Media;
using ColorVision.Engine.Templates.POI.BuildPoi;
using ColorVision.Engine.Templates.POI.POIGenCali;
using ColorVision.Engine.Services;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.Draw.Rasterized;
using ColorVision.Themes;
using ColorVision.UI;
using ColorVision.UI.Extension;
using ColorVision.UI.Sorts;
using log4net;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.Engine.Templates.POI
{
    public class EditPoiParamConfig : Common.MVVM.ViewModelBase, IConfig
    {
        public static EditPoiParamConfig Instance => ConfigService.Instance.GetRequiredService<EditPoiParamConfig>();
        [Browsable(false)]
        public ObservableCollection<GridViewColumnVisibility> GridViewColumnVisibilitys { get; set; } = new ObservableCollection<GridViewColumnVisibility>();
    }


    public partial class EditPoiParam : Window
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(EditPoiParam));
        private readonly PoiBackgroundCapture _backgroundCapture = new();
        private bool _isClosing;
        private bool _isLoadingPoi;
        private bool _poiLoadFailed;
        private bool _isSavingPoi;
        private bool _isBuildingGrid;
        private ViewHandleBuildPoiFile.FileGrid? _generatedFileGrid;
        internal Task PoiLoadTask { get; private set; } = Task.CompletedTask;
        private string TagName { get; set; } = "P_";
        public PoiParam PoiParam { get; set; }
        public PoiConfig PoiConfig => PoiParam.PoiConfig;

        public EditPoiParam(PoiParam poiParam) 
        {
            PoiParam = poiParam;
            InitializeComponent();
            PoiImageViewComponent.SetIsTemplateSelectorEnabled(ImageView, false);
            this.ApplyCaption();

            Closed += (_, _) =>
            {
                _isClosing = true;
                _backgroundCapture.Cancel();
                var config = EditPoiParamConfig.Instance;
                // Persist preferences without retaining columns or menu handlers from this window.
                if (ReferenceEquals(config.GridViewColumnVisibilitys, GridViewColumnVisibilitys))
                    config.GridViewColumnVisibilitys = new ObservableCollection<GridViewColumnVisibility>(GridViewColumnVisibilitys.Select(column =>
                        new GridViewColumnVisibility { ColumnName = column.ColumnName, IsVisible = column.IsVisible, IsSortD = column.IsSortD }));
                ImageView?.Dispose();
            };
            this.Title = poiParam.Name + "-" + this.Title;
        }

        public ObservableCollection<IDrawingVisual> DrawingVisualLists => ImageView.EditorContext.DrawingVisualLists;

        public List<DrawingVisual> DefaultPoint { get; set; } = new List<DrawingVisual>();

        public Zoombox Zoombox1 => ImageView.Zoombox1;

        public DrawCanvas ImageShow => ImageView.ImageShow;

        private async void Window_Initialized(object sender, EventArgs e)
        {
            DataContext = PoiParam;
            ListView1.ItemsSource = DrawingVisualLists;
            ListView1.ContextMenu = new ContextMenu();
            ImageView.ImageEditMode = true;
            ImageView.EditorContext.SelectionVisual.SelectVisualChanged += (s, e) =>
            {
                ListView1.SelectedItem = e;
                ListView1.ScrollIntoView(e);
            };
            if (ImageView.IEditorToolFactory.GetToolBySlot(EditorToolSlots.Circle) is IContinuousDrawingTool circle)
                circle.IsContinuous = true;
            if (ImageView.IEditorToolFactory.GetToolBySlot(EditorToolSlots.Rectangle) is IContinuousDrawingTool rectangle)
                rectangle.IsContinuous = true;


            MoveUpCommand = new RelayCommand(a => MoveUp(), a => ListView1?.SelectedIndex > 0); // 假设ListView1是ViewModel中的属性或可以通过绑定访问
            MoveDownCommand = new RelayCommand(a => MoveDown(), a => ListView1?.SelectedIndex < DrawingVisualLists.Count - 1);
            MoveToTopCommand = new RelayCommand(a => MoveToTop(), a => ListView1?.SelectedIndex > 0);
            MoveToBottomCommand = new RelayCommand(a => MoveToBottom(), a => ListView1?.SelectedIndex < DrawingVisualLists.Count - 1);

            ComboBoxBorderType1.ItemsSource = from e1 in Enum.GetValues<GraphicBorderType>().Cast<GraphicBorderType>()  select new KeyValuePair<GraphicBorderType, string>(e1, e1.ToDescription());
            ComboBoxBorderType1.SelectedIndex = 1;

            ComboBoxBorderType2.ItemsSource = from e1 in Enum.GetValues<DrawingGraphicPosition>().Cast<DrawingGraphicPosition>() select new KeyValuePair<DrawingGraphicPosition, string>(e1, e1.ToDescription());

            ImageView.ImageShow.ImageInitialized += (s, e) =>
            {
                // Measurement rectangles and the save bounds are both in pixels.
                if (!ImageUtils.TryGetImageSize(ImageShow.Source, out int width, out int height)) return;
                PoiParam.Width = width;
                PoiParam.Height = height;
            };

            bool loadExistingPoi = PoiParam.Height != 0 && PoiParam.Width != 0;
            if (loadExistingPoi)
            {
                if ((CVFileReadCache.GetCachedLength(PoiConfig.BackgroundFilePath).HasValue || File.Exists(PoiConfig.BackgroundFilePath)))
                {
                    ImageView.OpenImage(PoiConfig.BackgroundFilePath);
                }
                else
                    CreateImage(PoiParam.Width, PoiParam.Height, Colors.White, false);

                RenderPoiConfig();
            }
            else
            {
                PoiParam.Width = 400;
                PoiParam.Height = 300;
                CreateImage(PoiParam.Width, PoiParam.Height, Colors.White, false);
            }
            PreviewKeyDown += (s, e) =>
            {
                if (e.KeyboardDevice.Modifiers == ModifierKeys.Control && e.Key ==Key.S)
                {
                    SavePoiParam();
                }
            };

            if (ListView1.View is GridView gridView)
            {
                GridViewColumnVisibility.AddGridViewColumn(gridView.Columns, GridViewColumnVisibilitys);
                EditPoiParamConfig.Instance.GridViewColumnVisibilitys.CopyToGridView(GridViewColumnVisibilitys);
                EditPoiParamConfig.Instance.GridViewColumnVisibilitys = GridViewColumnVisibilitys;
                GridViewColumnVisibility.AdjustGridViewColumnAuto(gridView.Columns, GridViewColumnVisibilitys);
            }

            ImageView.ImageShow.VisualsAdd += (s, e) =>
            {
                if (PoiConfig.IsUserDraw && e.Visual is not PoiGridVisual)
                {
                    PoiConfig.IsUserDraw = false;
                    if (e.Visual is DVCircleText dVCircleText)
                    {
                        PoiConfig.CenterX = (int)dVCircleText.Attribute.Center.X;
                        PoiConfig.CenterY = (int)dVCircleText.Attribute.Center.Y;
                        PoiConfig.AreaCircleRadius = (int)dVCircleText.Attribute.Radius;
                        RenderPoiConfig();
                        dVCircleText.Attribute.PropertyChanged += (s, e) =>
                        {
                            PoiConfig.CenterX = (int)dVCircleText.Attribute.Center.X;
                            PoiConfig.CenterY = (int)dVCircleText.Attribute.Center.Y;
                            PoiConfig.AreaCircleRadius = (int)dVCircleText.Attribute.Radius;
                            RenderPoiConfig();
                        };
                    }
                    if (e.Visual is DVRectangleText dVRectangleText)
                    {
                        UpdateAreaFromRect(dVRectangleText.Attribute.Rect);
                        dVRectangleText.Attribute.PropertyChanged += (s, e) =>
                        {
                            UpdateAreaFromRect(dVRectangleText.Attribute.Rect);
                        };
                    }
                    ImageShow.RemoveVisualCommand((System.Windows.Media.Visual)e.Visual);
                }
            };

            if (PoiParam.Id == -1 || PoiParam.Id == 0)
            {
                return;
            }

            PoiLoadTask = LoadPointsAsync();
            await PoiLoadTask;
        }

        private async Task LoadPointsAsync()
        {
            _isLoadingPoi = true;
            SavePoiButton.IsEnabled = false;
            try
            {
                var storage = PoiParam.Storage ?? PoiTemplateStorage.Default;
                List<PoiPoint> points = await Task.Run(() => storage.ReadPoints(PoiParam.Id));
                if (_isClosing) return;
                PoiParam.PoiPoints.Clear();
                foreach (PoiPoint point in points) PoiParam.PoiPoints.Add(point);
                PoiParam.DetailsLoaded = true;
                if (points.Count > 500) PoiConfig.IsLayoutUpdated = false;
                int width = PoiParam.Width, height = PoiParam.Height;
                Dictionary<int, PoiGridVisual.Layout> grids = PoiConfig.IsPoiCIEFile || points.Count < PoiGridVisual.MinimumCount
                    ? [] : await Task.Run(() => PoiGridVisual.PrepareStored(points, width, height));
                if (!_isClosing) LoadDrawings(points, grids);
            }
            catch (Exception ex)
            {
                _poiLoadFailed = true;
                log.Error("POI template load failed", ex);
                if (!_isClosing) MessageBox.Show(this, LocalizedText.Format($"模板读取失败，已禁止保存以保护原数据。{ex.Message}"), LocalizedText.Get("POI 模板"));
            }
            finally
            {
                _isLoadingPoi = false;
                if (!_isClosing) SavePoiButton.IsEnabled = !_poiLoadFailed;
            }
        }

        private bool UpdateAreaFromRect(Rect rect)
        {
            if (!ApplyQuadrilateralCorners(
            [
                rect.TopLeft,
                rect.TopRight,
                rect.BottomRight,
                rect.BottomLeft,
            ]))
            {
                return false;
            }
            RenderPoiConfig();
            return true;
        }

        private async void DrawAreaOnImage_Click(object sender, RoutedEventArgs e)
        {
            SelectShapeType shapeType;
            switch (PoiConfig.PointType)
            {
                case GraphicTypes.Circle:
                    shapeType = SelectShapeType.Circle;
                    break;
                case GraphicTypes.Quadrilateral:
                    shapeType = SelectShapeType.Quadrilateral;
                    break;
                case GraphicTypes.Polygon:
                    shapeType = SelectShapeType.Polygon;
                    break;
                default:
                    MessageBox.Show(LocalizedText.Get("请选择点布局区域"), "ColorVision");
                    return;
            }

            var result = await ImageView.BeginSelectAsync(shapeType);
            if (result == null) return;

            if (result.ShapeType == SelectShapeType.Circle)
            {
                PoiConfig.CenterX = (int)result.Center.X;
                PoiConfig.CenterY = (int)result.Center.Y;
                PoiConfig.AreaCircleRadius = (int)result.Radius;
            }
            else if ((result.ShapeType == SelectShapeType.Quadrilateral || result.ShapeType == SelectShapeType.Polygon) && result.Points != null)
            {
                if (PoiConfig.PointType == GraphicTypes.Quadrilateral && result.Points.Count >= 4)
                {
                    if (!ApplyQuadrilateralCorners(result.Points))
                    {
                        MessageBox.Show(LocalizedText.Get("四边形角点无效，请重新框选"), "ColorVision");
                        return;
                    }
                }
                else
                {
                    PoiConfig.Polygons.Clear();
                    foreach (var pt in result.Points)
                        PoiConfig.Polygons.Add(new PolygonPoint(pt.X, pt.Y));
                }
            }
            PoiConfig.IsShowPoiConfig = true;
            RenderPoiConfig();
        }

        private async void DrawRectangleAreaOnImage_Click(object sender, RoutedEventArgs e)
        {
            var result = await ImageView.BeginSelectAsync(SelectShapeType.Rectangle);
            if (result == null) return;

            PoiConfig.IsShowPoiConfig = true;
            if (!UpdateAreaFromRect(result.Rect))
            {
                MessageBox.Show(LocalizedText.Get("矩形区域无效，请重新框选"), "ColorVision");
            }
        }

        private ObservableCollection<GridViewColumnVisibility> GridViewColumnVisibilitys { get; set; } = new ObservableCollection<GridViewColumnVisibility>();


        private void ContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (sender is ContextMenu contextMenu && contextMenu.Items.Count == 0 && ListView1.View is GridView gridView)
                GridViewColumnVisibility.GenContentMenuGridViewColumn(contextMenu, gridView.Columns, GridViewColumnVisibilitys);
        }
        private void GridViewColumnSort(object sender, RoutedEventArgs e)
        {
            if (sender is GridViewColumnHeader gridViewColumnHeader && gridViewColumnHeader.Content != null)
            {
                foreach (var item in GridViewColumnVisibilitys)
                {
                    if (item.ColumnName.ToString() == gridViewColumnHeader.Content.ToString())
                    {
                        string Name = item.ColumnName.ToString();
                        if (Name == Properties.Resources.SerialNumber1)
                        {
                            item.IsSortD = !item.IsSortD;
                            DrawingVisualLists.Sort((x, y) => item.IsSortD ? y.BaseAttribute.Id.CompareTo(x.BaseAttribute.Id) : x.BaseAttribute.Id.CompareTo(y.BaseAttribute.Id));
                        }
                    }
                }
            }
        }



        private void Button1_Click(object sender, RoutedEventArgs e)
        {
            using var openFileDialog = new System.Windows.Forms.OpenFileDialog();
            openFileDialog.Filter = ServicesHelper.ImageFileDialogFilter;
            openFileDialog.RestoreDirectory = true;
            if (openFileDialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                string filePath = openFileDialog.FileName;
                ImageView.OpenImage(filePath);
                PoiConfig.BackgroundFilePath = filePath;

            }
        }

        private void CreateImage_Click(object sender, RoutedEventArgs e)
        {
            CreateImage(PoiParam.Width, PoiParam.Height, Colors.White,false);

        }

        private bool Init;
        private void CreateImage(int width, int height, Color color,bool IsClear = true)
        {
            _backgroundCapture.Cancel();
            ImageView.SetLayerController(null);
            ImageView.SetImageSource(ImageUtils.CreateSolidColorDrawing(width, height, color), false, false);
            ImageView.UpdateZoomAndScale();
            InitPoiConfigValue(width, height);
            if (IsClear)
            {
                ImageShow.Clear();
                DrawingVisualLists.Clear();
            }
            PoiConfig.BackgroundFilePath = null;
        }


        private void InitPoiConfigValue(int width,int height)
        {
            Application.Current.Dispatcher.Invoke(() => PoiConfig.IsShowPoiConfig = true);
            RenderPoiConfig();
        }

        private readonly record struct TemplateRow(IDrawingVisual? Drawing, PoiPoint Point);
        private List<TemplateRow> _savedRows = [];
        private bool _savedWithCorners;

        // Undo can restore the same visual after a save omitted it. Keep its anchor
        // and edge geometry without keeping deleted visuals alive after history clears.
        private readonly ConditionalWeakTable<IDrawingVisual, PoiPoint> _drawingSources = new();

        private TemplateRow TrackStoredRow(IDrawingVisual? drawing, PoiPoint point)
        {
            if (drawing != null && drawing is not PoiGridVisual) _drawingSources.AddOrUpdate(drawing, point);
            return new(drawing, point);
        }

        private static int CornerIndex(PoiPoint point) => point.PointType is PoiShape.Point or PoiShape.LegacySolidPoint
            ? point.Name switch { "PointInt1" => 0, "PointInt2" => 1, "PointInt3" => 2, "PointInt4" => 3, _ => -1 }
            : -1;

        private PointInt[] CornerFields() => [PoiConfig.PointInt1, PoiConfig.PointInt2, PoiConfig.PointInt3, PoiConfig.PointInt4];

        private int No;

        private void LoadDrawings(List<PoiPoint> points, Dictionary<int, PoiGridVisual.Layout> grids)
        {
            try
            {
                _savedWithCorners = PoiConfig.IsPointInt;
                _savedRows.Clear();
                var corners = CornerFields();
                List<Visual> visuals = [];
                for (int index = 0; index < points.Count; index++)
                {
                    PoiPoint item = points[index];
                    if (grids.TryGetValue(index, out var layout))
                    {
                        var grid = new PoiGridVisual(layout, No + 1);
                        visuals.Add(grid);
                        for (int i = 0; i < grid.Points.Length; i++) _savedRows.Add(new(grid, points[index + i]));
                        No += grid.Points.Length;
                        index += grid.Points.Length - 1;
                        continue;
                    }
                    No++;
                    if (PoiConfig.IsPoiCIEFile || item.PointType is not (PoiShape.Circle or PoiShape.Rect or PoiShape.LeftTopRect))
                    {
                        _savedRows.Add(new(null, item));
                        int corner = CornerIndex(item);
                        if (corner >= 0)
                        {
                            corners[corner].X = (int)item.PixX;
                            corners[corner].Y = (int)item.PixY;
                        }
                        continue;
                    }
                    switch (item.PointType)
                    {
                        case PoiShape.Circle:
                            DVCircleText Circle = new();
                            Circle.Attribute.Center = new Point(item.PixX, item.PixY);
                            Circle.Attribute.Radius = item.PixWidth/2;
                            Circle.Attribute.Brush = Brushes.Transparent;
                            Circle.Attribute.Pen = new Pen(Brushes.Red, item.PixWidth / 30);
                            Circle.Attribute.Id = No;
                            Circle.Attribute.Text = item.Name;

                            Circle.Attribute.Name = item.Id.ToString();

                            Circle.Render();
                            visuals.Add(Circle);
                            _savedRows.Add(TrackStoredRow(Circle, item));
                            break;
                        case PoiShape.Rect:
                        case PoiShape.LeftTopRect:
                            DVRectangleText Rectangle = new();
                            bool leftTop = item.PointType == PoiShape.LeftTopRect;
                            Rectangle.Attribute.Rect = new Rect(item.PixX - (leftTop ? 0 : item.PixWidth / 2),
                                item.PixY - (leftTop ? 0 : item.PixHeight / 2), item.PixWidth, item.PixHeight);
                            Rectangle.Attribute.Brush = Brushes.Transparent;
                            Rectangle.Attribute.Pen = new Pen(Brushes.Red, item.PixWidth / 30);
                            Rectangle.Attribute.Id = No;
                            Rectangle.Attribute.Text = item.Name;
                            Rectangle.Attribute.Name = item.Id.ToString();

                            Rectangle.Render();
                            visuals.Add(Rectangle);
                            _savedRows.Add(TrackStoredRow(Rectangle, item));
                            break;
                    }
                }
                if (visuals.Count != 0) ImageShow.AddVisuals(visuals);
                Init = true;
            }
            catch
            {
                // A failed batch has no reliable drawing list to save back.
                _poiLoadFailed = true;
                SavePoiButton.IsEnabled = false;
                throw;
            }
        }



        private void AutoFitPointSize_Click(object sender, RoutedEventArgs e)
        {
            if (PoiConfig.PointType != GraphicTypes.Quadrilateral)
                return;

            if (!PoiLayoutGeometry.TryGetAutoFitSize(
                [PoiConfig.Polygon1, PoiConfig.Polygon2, PoiConfig.Polygon3, PoiConfig.Polygon4],
                PoiConfig.AreaPolygonRow, PoiConfig.AreaPolygonCol, PoiConfig.DefaultPointType, out Size size))
            {
                MessageBox.Show(this, Properties.Resources.PoiAutoFitSizeFailed, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ApplyPointSize(size);
            PoiConfig.PointPosition = DrawingGraphicPosition.Internal;
        }

        private void PointSizePercentage_Click(object sender, RoutedEventArgs e)
        {
            PointSizePercentagePopup.IsOpen = true;
            UpdatePointSizePercentagePreview();
        }

        private void PointSizePercentage_Changed(object sender, RoutedEventArgs e)
        {
            if (ApplyPointSizePercentageButton != null)
                UpdatePointSizePercentagePreview();
        }

        private void UpdatePointSizePercentagePreview()
        {
            bool valid = TryResolvePointSizePercentage(out Size size);
            ApplyPointSizePercentageButton.IsEnabled = valid;
            if (!valid)
            {
                PointSizePercentagePreview.Text = LocalizedText.Get("请输入大于 0 且不超过 100 的百分比，并确认参考区域有效、换算后至少为 1 像素。");
                return;
            }

            PointSizePercentagePreview.Text = PoiConfig.IsPointCircle ? $"{size.Width / 2} px" : $"{size.Width} × {size.Height} px";
        }

        private bool TryResolvePointSizePercentage(out Size size)
        {
            size = default;
            if (!PoiConfig.IsAreaMask || PoiConfig.IsPoiCIEFile)
                return false;

            Size reference;
            if (PointSizePercentageCanvas.IsSelected)
            {
                if (!ImageUtils.TryGetImageSize(ImageShow.Source, out int width, out int height))
                    return false;

                reference = new Size(width, height);
            }
            else if (!PoiLayoutGeometry.TryGetQuadrilateralSize(
                [PoiConfig.Polygon1, PoiConfig.Polygon2, PoiConfig.Polygon3, PoiConfig.Polygon4], out reference))
            {
                return false;
            }

            double widthPercent = ParseDoubleOrDefault(PoiConfig.IsPointCircle ? PointSizeRadiusPercent.Text : PointSizeWidthPercent.Text);
            double heightPercent = ParseDoubleOrDefault(PointSizeHeightPercent.Text);
            return PoiLayoutGeometry.TryGetPercentagePointSize(reference, PoiConfig.DefaultPointType, widthPercent, heightPercent, out size,
                radiusByHeight: PointSizeRadiusByHeight.IsSelected);
        }

        private void ApplyPointSizePercentage_Click(object sender, RoutedEventArgs e)
        {
            if (!TryResolvePointSizePercentage(out Size size))
            {
                UpdatePointSizePercentagePreview();
                return;
            }

            ApplyPointSize(size);
            PointSizePercentagePopup.IsOpen = false;
        }

        private void ApplyPointSize(Size size)
        {
            if (PoiConfig.IsPointCircle)
                PoiConfig.DefaultCircleRadius = (int)(size.Width / 2);
            else
            {
                PoiConfig.DefaultRectWidth = (int)size.Width;
                PoiConfig.DefaultRectHeight = (int)size.Height;
            }
        }

        private int DrawingPointCount => DrawingVisualLists.Sum(v => v is PoiGridVisual grid ? grid.Points.Length : 1);

        private async Task DrawGridAsync(List<Point> corners, int rows, int columns, int start, int width, int height)
        {
            _isBuildingGrid = true;
            var content = (UIElement)Content;
            content.IsEnabled = false;
            try
            {
                long version = ImageView.ContentVersion;
                bool rectangle = PoiConfig.DefaultPointType == GraphicTypes.Rect;
                string prefix = TagName;
                double diameter = 2d * PoiConfig.DefaultCircleRadius;
                Size size = rectangle ? new(PoiConfig.DefaultRectWidth, PoiConfig.DefaultRectHeight) : new(diameter, diameter);
                int count = checked(rows * columns);
                var prepared = await Task.Run(() =>
                {
                    var layout = PoiLayoutGeometry.CreateQuadrilateralGrid(corners, rows, columns);
                    var points = new RasterizedPoiPoint[count];
                    for (int i = 0; i < count; i++)
                        points[i] = new(layout[i].X, layout[i].Y, $"{prefix}{start + i + 1}");
                    return PoiGridVisual.Prepare(width, height, size, rectangle, points);
                });
                if (!_isClosing && version == ImageView.ContentVersion) ImageShow.AddVisualCommand(new PoiGridVisual(prepared, start + 1));
            }
            catch (Exception ex)
            {
                log.Error("POI grid generation failed", ex);
                if (!_isClosing) MessageBox.Show(this, ex.Message, "ColorVision");
            }
            finally
            {
                content.IsEnabled = true;
                _isBuildingGrid = false;
            }
        }

        private async void Button2_Click(object sender, RoutedEventArgs e)
        {
            if (_isBuildingGrid || _isLoadingPoi || _isSavingPoi) return;
            if (!ImageUtils.TryGetImageSize(ImageShow.Source, out int imageWidth, out int imageHeight)) return;

            int Num = 0;
            int start = DrawingPointCount;
            // Keep the half pixel on odd windows so an edge-aligned rectangle stays inside the image.
            double halfRectWidth = PoiConfig.DefaultRectWidth / 2d;
            double halfRectHeight = PoiConfig.DefaultRectHeight / 2d;

            switch (PoiConfig.PointType)
            {
                case GraphicTypes.Circle:
                    if (PoiConfig.AreaCircleNum < 1)
                    {
                        MessageBox.Show(LocalizedText.Get("绘制的个数不能小于1"), "ColorVision");
                        return;
                    }




                    for (int i = 0; i < PoiConfig.AreaCircleNum; i++)
                    {
                        Num++;

                        double x1 = PoiConfig.CenterX + PoiConfig.AreaCircleRadius * Math.Cos(i * 2 * Math.PI / PoiConfig.AreaCircleNum + Math.PI / 180 * PoiConfig.AreaCircleAngle);
                        double y1 = PoiConfig.CenterY + PoiConfig.AreaCircleRadius * Math.Sin(i * 2 * Math.PI / PoiConfig.AreaCircleNum + Math.PI / 180 * PoiConfig.AreaCircleAngle);

                        switch (PoiConfig.DefaultPointType)
                        {
                            case GraphicTypes.Circle:

                                switch (PoiConfig.PointPosition)
                                {
                                    case DrawingGraphicPosition.LineOn:
                                        x1 = PoiConfig.CenterX + PoiConfig.AreaCircleRadius * Math.Cos(i * 2 * Math.PI / PoiConfig.AreaCircleNum + Math.PI / 180 * PoiConfig.AreaCircleAngle);
                                        y1 = PoiConfig.CenterY + PoiConfig.AreaCircleRadius * Math.Sin(i * 2 * Math.PI / PoiConfig.AreaCircleNum + Math.PI / 180 * PoiConfig.AreaCircleAngle);
                                        break;
                                    case DrawingGraphicPosition.Internal:
                                        x1 = PoiConfig.CenterX + (PoiConfig.AreaCircleRadius - PoiConfig.DefaultCircleRadius) * Math.Cos(i * 2 * Math.PI / PoiConfig.AreaCircleNum + Math.PI / 180 * PoiConfig.AreaCircleAngle);
                                        y1 = PoiConfig.CenterY + (PoiConfig.AreaCircleRadius - PoiConfig.DefaultCircleRadius) * Math.Sin(i * 2 * Math.PI / PoiConfig.AreaCircleNum + Math.PI / 180 * PoiConfig.AreaCircleAngle);
                                        break;
                                    case DrawingGraphicPosition.External:
                                        x1 = PoiConfig.CenterX + (PoiConfig.AreaCircleRadius + PoiConfig.DefaultCircleRadius) * Math.Cos(i * 2 * Math.PI / PoiConfig.AreaCircleNum + Math.PI / 180 * PoiConfig.AreaCircleAngle);
                                        y1 = PoiConfig.CenterY + (PoiConfig.AreaCircleRadius + PoiConfig.DefaultCircleRadius) * Math.Sin(i * 2 * Math.PI / PoiConfig.AreaCircleNum + Math.PI / 180 * PoiConfig.AreaCircleAngle);
                                        break;
                                    default:
                                        break;
                                }


                                DVCircleText Circle = new();
                                Circle.Attribute.Center = new Point(x1, y1);
                                Circle.Attribute.Radius = PoiConfig.DefaultCircleRadius;
                                Circle.Attribute.Brush = Brushes.Transparent;
                                Circle.Attribute.Pen = new Pen(Brushes.Red, (double)PoiConfig.DefaultCircleRadius / 30);
                                Circle.Attribute.Id = start + i + 1;
                                Circle.Attribute.Name = Circle.Attribute.Id.ToString();
                                Circle.Attribute.Text = string.Format("{0}{1}", TagName, Circle.Attribute.Name);
                                Circle.Render();
                                ImageShow.AddVisualCommand(Circle);
                                break;
                            case GraphicTypes.Rect:

                                switch (PoiConfig.PointPosition)
                                {
                                    case DrawingGraphicPosition.LineOn:
                                        x1 = PoiConfig.CenterX + PoiConfig.AreaCircleRadius * Math.Cos(i * 2 * Math.PI / PoiConfig.AreaCircleNum + Math.PI / 180 * PoiConfig.AreaCircleAngle);
                                        y1 = PoiConfig.CenterY + PoiConfig.AreaCircleRadius * Math.Sin(i * 2 * Math.PI / PoiConfig.AreaCircleNum + Math.PI / 180 * PoiConfig.AreaCircleAngle);
                                        break;
                                    case DrawingGraphicPosition.Internal:
                                        x1 = PoiConfig.CenterX + (PoiConfig.AreaCircleRadius - halfRectWidth) * Math.Cos(i * 2 * Math.PI / PoiConfig.AreaCircleNum + Math.PI / 180 * PoiConfig.AreaCircleAngle);
                                        y1 = PoiConfig.CenterY + (PoiConfig.AreaCircleRadius - halfRectHeight) * Math.Sin(i * 2 * Math.PI / PoiConfig.AreaCircleNum + Math.PI / 180 * PoiConfig.AreaCircleAngle);
                                        break;
                                    case DrawingGraphicPosition.External:
                                        x1 = PoiConfig.CenterX + (PoiConfig.AreaCircleRadius + halfRectWidth) * Math.Cos(i * 2 * Math.PI / PoiConfig.AreaCircleNum + Math.PI / 180 * PoiConfig.AreaCircleAngle);
                                        y1 = PoiConfig.CenterY + (PoiConfig.AreaCircleRadius + halfRectHeight) * Math.Sin(i * 2 * Math.PI / PoiConfig.AreaCircleNum + Math.PI / 180 * PoiConfig.AreaCircleAngle);
                                        break;
                                    default:
                                        break;
                                }

                                DVRectangleText Rectangle = new();
                                Rectangle.Attribute.Rect = new System.Windows.Rect(x1 - halfRectWidth, y1 - halfRectHeight, PoiConfig.DefaultRectWidth, PoiConfig.DefaultRectHeight);
                                Rectangle.Attribute.Brush = Brushes.Transparent;
                                Rectangle.Attribute.Pen = new Pen(Brushes.Red, (double)PoiConfig.DefaultRectWidth / 30);
                                Rectangle.Attribute.Id = start + i + 1;
                                Rectangle.Attribute.Name = Rectangle.Attribute.Id.ToString();
                                Rectangle.Attribute.Text = string.Format("{0}{1}", TagName, Rectangle.Attribute.Name);
                                Rectangle.Render();
                                ImageShow.AddVisualCommand(Rectangle);
                                break;
                            case GraphicTypes.Quadrilateral:
                                break;
                            default:
                                break;
                        }
                    }
                    break;
                case GraphicTypes.Quadrilateral:
                    List<Point> pts_src =
                    [
                        PoiConfig.Polygon1,
                        PoiConfig.Polygon2,
                        PoiConfig.Polygon3,
                        PoiConfig.Polygon4,
                    ];

                    int cols = PoiConfig.AreaPolygonCol;
                    int rows = PoiConfig.AreaPolygonRow;

                    if (rows < 1 || cols < 1)
                    {
                        MessageBox.Show(LocalizedText.Get("点阵数的行列不能小于1"), "ColorVision");
                        return;
                    }

                    List<Point> layoutPoints;
                    if (PoiLayoutGeometry.TryGetCollapsedPoint(pts_src, out Point collapsedPoint))
                    {
                        if (rows != 1 || cols != 1)
                        {
                            MessageBox.Show(LocalizedText.Get("缩进后的布点区域只能生成1×1点阵"), "ColorVision");
                            return;
                        }
                        layoutPoints = [collapsedPoint];
                    }
                    else
                    {
                        if (!PoiLayoutGeometry.TryNormalizeQuadrilateral(pts_src, out List<Point> points))
                        {
                            MessageBox.Show(LocalizedText.Get("布点四边形无效，请重新定位或框选"), "ColorVision");
                            return;
                        }

                        bool offsetSucceeded = PoiConfig.DefaultPointType switch
                        {
                            GraphicTypes.Circle => PoiLayoutGeometry.TryOffsetForCircle(points, PoiConfig.DefaultCircleRadius, PoiConfig.PointPosition, out points),
                            GraphicTypes.Rect => PoiLayoutGeometry.TryOffsetForRectangle(points, PoiConfig.DefaultRectWidth, PoiConfig.DefaultRectHeight, PoiConfig.PointPosition, out points),
                            _ => true,
                        };
                        if (!offsetSucceeded)
                        {
                            MessageBox.Show(LocalizedText.Get("布点四边形无效，或区域无法容纳当前采样窗尺寸"), "ColorVision");
                            return;
                        }

                        if (!PoiConfig.IsPoiCIEFile && (long)rows * cols >= PoiGridVisual.MinimumCount
                            && PoiConfig.DefaultPointType is GraphicTypes.Circle or GraphicTypes.Rect)
                        {
                            await DrawGridAsync(points, rows, cols, start, imageWidth, imageHeight);
                            return;
                        }
                        layoutPoints = PoiLayoutGeometry.CreateQuadrilateralGrid(points, rows, cols);
                    }

                    if (PoiConfig.IsPoiCIEFile)
                    {
                        await SaveGridFileAsync(layoutPoints);
                        break;
                    }

                    for (int i = 0; i < rows; i++)
                    {
                        for (int j = 0; j < cols; j++)
                        {
                            Point point = layoutPoints[i * cols + j];

                            switch (PoiConfig.DefaultPointType)
                            {
                                case GraphicTypes.Circle:
                                    DVCircleText Circle = new();
                                    Circle.Attribute.Center = new Point(point.X, point.Y);
                                    Circle.Attribute.Radius = PoiConfig.DefaultCircleRadius;
                                    Circle.Attribute.Brush = Brushes.Transparent;
                                    Circle.Attribute.Pen = new Pen(Brushes.Red, (double)PoiConfig.DefaultCircleRadius / 30);
                                    Circle.Attribute.Id = start + i * cols + j + 1;
                                    Circle.Attribute.Name = Circle.Attribute.Id.ToString();
                                    Circle.Attribute.Text = string.Format("{0}{1}", TagName, Circle.Attribute.Name);
                                    Circle.Render();
                                    ImageShow.AddVisualCommand(Circle);
                                    break;
                                case GraphicTypes.Rect:
                                    DVRectangleText Rectangle = new();
                                    Rectangle.Attribute.Rect = new System.Windows.Rect(point.X - halfRectWidth, point.Y - halfRectHeight, PoiConfig.DefaultRectWidth, PoiConfig.DefaultRectHeight);
                                    Rectangle.Attribute.Brush = Brushes.Transparent;
                                    Rectangle.Attribute.Pen = new Pen(Brushes.Red, (double)PoiConfig.DefaultRectWidth / 30);
                                    Rectangle.Attribute.Id = start + i * cols + j + 1;
                                    Rectangle.Attribute.Name = Rectangle.Attribute.Id.ToString();
                                    Rectangle.Attribute.Text = string.Format("{0}{1}", TagName, Rectangle.Attribute.Name);
                                    Rectangle.Render();
                                    ImageShow.AddVisualCommand(Rectangle);

                                    break;
                                case GraphicTypes.Quadrilateral:
                                    break;
                                default:
                                    break;
                            }
                        }
                    }
                    break;

                case GraphicTypes.Polygon:

                    int No = 0;
                    for (int i = 0; i < PoiConfig.Polygons.Count - 1; i++)
                    {
                        double dx = (PoiConfig.Polygons[i + 1].X - PoiConfig.Polygons[i].X) / (PoiConfig.Polygons[i].SplitNumber + 1);
                        double dy = (PoiConfig.Polygons[i + 1].Y - PoiConfig.Polygons[i].Y) / (PoiConfig.Polygons[i].SplitNumber + 1);

                        for (int j = 1; j < PoiConfig.Polygons[i].SplitNumber + 1; j++)
                        {
                            No++;
                            switch (PoiConfig.DefaultPointType)
                            {
                                case GraphicTypes.Circle:

                                    DVCircleText Circle = new();
                                    Circle.Attribute.Center = new Point(PoiConfig.Polygons[i].X + dx * j, PoiConfig.Polygons[i].Y + dy * j);
                                    Circle.Attribute.Radius = PoiConfig.DefaultCircleRadius;
                                    Circle.Attribute.Brush = Brushes.Transparent;
                                    Circle.Attribute.Pen = new Pen(Brushes.Red, (double)PoiConfig.DefaultCircleRadius / 30);
                                    Circle.Attribute.Id = start + No;
                                    Circle.Attribute.Name = Circle.Attribute.Id.ToString();
                                    Circle.Attribute.Text = string.Format("{0}{1}", TagName, Circle.Attribute.Id);
                                    Circle.Render();
                                    ImageShow.AddVisualCommand(Circle);
                                    break;
                                case GraphicTypes.Rect:
                                    DVRectangleText Rectangle = new();
                                    Rectangle.Attribute.Rect = new System.Windows.Rect(PoiConfig.Polygons[i].X + dx * j - halfRectWidth, PoiConfig.Polygons[i].Y + dy * j - halfRectHeight, PoiConfig.DefaultRectWidth, PoiConfig.DefaultRectHeight);
                                    Rectangle.Attribute.Brush = Brushes.Transparent;
                                    Rectangle.Attribute.Pen = new Pen(Brushes.Red, (double)PoiConfig.DefaultRectWidth / 30);
                                    Rectangle.Attribute.Id = start + No;
                                    Rectangle.Attribute.Name = Rectangle.Attribute.Id.ToString();
                                    Rectangle.Attribute.Text = string.Format("{0}{1}", TagName, Rectangle.Attribute.Name);
                                    Rectangle.Render();
                                    ImageShow.AddVisualCommand(Rectangle);
                                    break;
                                default:
                                    break;
                            }
                        }


                    }

                    for (int i = 0; i < PoiConfig.Polygons.Count; i++)
                    {
                        if (PoiConfig.AreaPolygonUsNode)
                        {
                            switch (PoiConfig.DefaultPointType)
                            {
                                case GraphicTypes.Circle:

                                    DVCircleText Circle = new();
                                    Circle.Attribute.Center = new Point(PoiConfig.Polygons[i].X, PoiConfig.Polygons[i].Y);
                                    Circle.Attribute.Radius = PoiConfig.DefaultCircleRadius;
                                    Circle.Attribute.Brush = Brushes.Transparent;
                                    Circle.Attribute.Pen = new Pen(Brushes.Red, (double)PoiConfig.DefaultCircleRadius / 30);
                                    Circle.Attribute.Id = start + i + 1;
                                    Circle.Attribute.Name = Circle.Attribute.Id.ToString();
                                    Circle.Attribute.Text = string.Format("{0}{1}", TagName, Circle.Attribute.Id);

                                    Circle.Render();
                                    ImageShow.AddVisualCommand(Circle);
                                    break;
                                case GraphicTypes.Rect:
                                    DVRectangleText Rectangle = new();
                                    Rectangle.Attribute.Rect = new System.Windows.Rect(PoiConfig.Polygons[i].X - halfRectWidth, PoiConfig.Polygons[i].Y - halfRectHeight, PoiConfig.DefaultRectWidth, PoiConfig.DefaultRectHeight);
                                    Rectangle.Attribute.Brush = Brushes.Transparent;
                                    Rectangle.Attribute.Pen = new Pen(Brushes.Red, (double)PoiConfig.DefaultRectWidth / 30);
                                    Rectangle.Attribute.Id = start + i + 1;
                                    Rectangle.Attribute.Name = Rectangle.Attribute.Id.ToString();
                                    Rectangle.Attribute.Text = string.Format("{0}{1}", TagName, Rectangle.Attribute.Name);
                                    Rectangle.Render();
                                    ImageShow.AddVisualCommand(Rectangle);
                                    break;
                                default:
                                    break;
                            }
                        }
                    }

                    break;
                default:
                    break;
            }
        }


        private void Button3_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(LocalizedText.Get("清空关注点"), "ColorVision", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;
            ClearRender();
            //清空关注点的时候重置计数
            No = 0;
        }

        public void ClearRender()
        {
            foreach (var item in DrawingVisualLists.ToList())
                if (item is Visual visual)
                    ImageShow.RemoveVisualCommand(visual);
        }

        private void SCManipulationBoundaryFeedback(object sender, ManipulationBoundaryFeedbackEventArgs e)
        {
            e.Handled = true;
        }

        private void ListView1_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (sender is ListView listView && listView.SelectedIndex > -1 && DrawingVisualLists[listView.SelectedIndex] is ISelectVisual drawingVisua)
            {
                ImageView.EditorContext.SelectionVisual.SetRender(drawingVisua);
            }
        }

        private void MenuItem_DrawingVisual_Delete(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem menuItem && menuItem.Tag is Visual visual &&visual is IDrawingVisual drawing)
            {
                ImageShow.RemoveVisualCommand(visual);
                DrawingVisualLists.Remove(drawing);
            }
        }

        private void ListView1_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Delete)
            {
                // Check if the focused element is a TextBox
                if (Keyboard.FocusedElement is TextBox)
                {
                    // Let the TextBox handle the Delete key for editing
                    return;
                }

                if (sender is ListView listView)
                {
                    foreach (var visual in listView.SelectedItems.OfType<Visual>().ToArray())
                        ImageShow.RemoveVisualCommand(visual);
                }
            }
            else if (e.KeyboardDevice.Modifiers == ModifierKeys.Alt && e.SystemKey == Key.Up)
            {
                MoveUp();
                e.Handled = true;
            }
            else if (e.KeyboardDevice.Modifiers == ModifierKeys.Alt && e.SystemKey == Key.Down)
            {
                MoveDown();
                e.Handled = true;
            }
            else if (e.KeyboardDevice.Modifiers == ModifierKeys.Control && e.Key == Key.D)
            {
                BatchFillDown();
                e.Handled = true;
            }
        }

        DrawingVisual drawingVisualDatum;
        private void ShowPoiConfig_Click(object sender, RoutedEventArgs e)
        {
            RenderPoiConfig();
        }

        private void RadioButtonArea_Checked(object sender, RoutedEventArgs e)
        {
            RenderPoiConfig();
        }

        private void RenderPoiConfig()
        {
            if (drawingVisualDatum != null)
            {
                ImageShow.RemoveOverlayVisual(drawingVisualDatum);
            }
            if (PoiConfig.IsShowPoiConfig)
            {
                switch (PoiConfig.PointType)
                {
                    case GraphicTypes.Circle:
                        DVDatumCircle Circle = new();
                        Circle.Attribute.Center = PoiConfig.Center;
                        Circle.Attribute.Radius = PoiConfig.AreaCircleRadius;
                        Circle.Attribute.Brush = Brushes.Transparent;
                        Circle.Attribute.Pen = new Pen(Brushes.Blue, 1 / Zoombox1.ContentMatrix.M11);
                        Circle.Render();
                        drawingVisualDatum = Circle;
                        ImageShow.AddOverlayVisual(drawingVisualDatum);
                        break;
                    case GraphicTypes.Quadrilateral:

                        List<Point> pts_src = new();
                        pts_src.Add(PoiConfig.Polygon1);
                        pts_src.Add(PoiConfig.Polygon2);
                        pts_src.Add(PoiConfig.Polygon3);  
                        pts_src.Add(PoiConfig.Polygon4);

                        if (!PoiLayoutGeometry.TryNormalizeQuadrilateral(pts_src, out List<Point> result))
                            break;
                        DVDatumPolygon Polygon = new() { IsComple = true };
                        Polygon.Attribute.Pen = new Pen(Brushes.Blue, 1 / Zoombox1.ContentMatrix.M11);
                        Polygon.Attribute.Points.Add(result[0]);
                        Polygon.Attribute.Points.Add(result[1]);
                        Polygon.Attribute.Points.Add(result[2]);
                        Polygon.Attribute.Points.Add(result[3]);
                        Polygon.Render();
                        drawingVisualDatum = Polygon;
                        ImageShow.AddOverlayVisual(drawingVisualDatum);
                        break;
                    case GraphicTypes.Polygon:
                        DVDatumPolygon Polygon1 = new() { IsComple = false };
                        Polygon1.Attribute.Pen = new Pen(Brushes.Blue, 1 / Zoombox1.ContentMatrix.M11);
                        foreach (var item in PoiConfig.Polygons)
                        {
                            Polygon1.Attribute.Points.Add(new Point(item.X, item.Y));
                        }
                        Polygon1.Render();
                        drawingVisualDatum = Polygon1;
                        ImageShow.AddOverlayVisual(drawingVisualDatum);

                        break;
                    default:
                        break;
                }

            }
        }

        private async void SavePoiParam()
        {
            if (_isBuildingGrid || _isSavingPoi || _isLoadingPoi || _poiLoadFailed) return;
            try
            {
                int removed = await SaveTemplateAsync();
                if (_isClosing) return;
                string message = PoiTemplateStorage.IsLocalId(PoiParam.Id) ? LocalizedText.Get("已保存到本地模板库") : LocalizedText.Get("保存成功");
                if (removed != 0) message += Environment.NewLine + LocalizedText.Format($"已移除 {removed} 个越界或尺寸无效的测量区域。");
                MessageBox.Show(this, message, "ColorVision");
            }
            catch (Exception ex)
            {
                log.Error("POI template save failed", ex);
                if (!_isClosing) MessageBox.Show(this, LocalizedText.Format($"保存失败：{ex.Message}"), "ColorVision");
            }
        }

        // The integer detail format truncates a half-pixel centre at the origin.
        // Preserve that exact record, never extend the bounds for a new or moved box.
        private static bool IsStoredEdgeRectangle(PoiPoint? source, Rect box, Rect image)
        {
            if (source is not { PointType: PoiShape.Rect } || box.Right > image.Right || box.Bottom > image.Bottom)
                return false;
            return box.Width == source.PixWidth && box.Height == source.PixHeight
                && Fits(box.X, box.Width, source.PixX) && Fits(box.Y, box.Height, source.PixY);

            static bool Fits(double start, double size, double center) =>
                start == center - size / 2 && (start >= 0 || start == -0.5 && size % 2 == 1 && center == Math.Truncate(center));
        }

        private static bool InvalidMeasurement(IDrawingVisual item, PoiPoint? source, Rect image)
        {
            // Points and search corners may legitimately have zero width and height.
            if (item.BaseAttribute is CircleTextProperties circle)
            {
                double r = circle.Radius;
                return !(r > 0) || !image.Contains(new Rect(circle.Center.X - r, circle.Center.Y - r, 2 * r, 2 * r));
            }
            if (item.BaseAttribute is RectangleTextProperties rectangle)
            {
                Rect box = rectangle.Rect;
                return !(box.Width > 0 && box.Height > 0)
                    || (!image.Contains(box) && !IsStoredEdgeRectangle(source, box, image));
            }
            return false;
        }

        private Queue<TemplateRow> CaptureDrawings(List<IDrawingVisual> rejected)
        {
            var points = new Queue<TemplateRow>(DrawingVisualLists.Count);
            Rect image = new(0, 0, PoiParam.Width, PoiParam.Height);
            foreach (var item in DrawingVisualLists)
            {
                if (item is PoiGridVisual grid)
                {
                    Size size = grid.SampleSize;
                    foreach (var point in grid.GetDetails())
                    {
                        var box = new Rect(point.PixX - size.Width / 2, point.PixY - size.Height / 2, size.Width, size.Height);
                        if (!image.Contains(box) && !(point.Id > 0 && IsStoredEdgeRectangle(point, box, image)))
                            throw new InvalidOperationException(LocalizedText.Format($"点阵中的 {point.Name} 超出图像范围，请调整布点区域后重新生成。"));
                        points.Enqueue(new(item, point));
                    }
                    continue;
                }
                _drawingSources.TryGetValue(item, out var source);
                if (InvalidMeasurement(item, source, image))
                {
                    rejected.Add(item);
                    continue;
                }
                if (item.BaseAttribute is CircleTextProperties circle)
                {
                    double diameter = circle.Radius * 2;
                    points.Enqueue(new(item, new PoiPoint
                    {
                        Id = source?.Id ?? 0, Name = circle.Text, PointType = PoiShape.Circle,
                        PixX = circle.Center.X, PixY = circle.Center.Y, PixWidth = diameter, PixHeight = diameter
                    }));
                }
                else if (item.BaseAttribute is RectangleTextProperties rectangle)
                {
                    Rect box = rectangle.Rect;
                    bool leftTop = source?.PointType == PoiShape.LeftTopRect;
                    points.Enqueue(new(item, new PoiPoint
                    {
                        Id = source?.Id ?? 0, Name = rectangle.Text,
                        PointType = leftTop ? PoiShape.LeftTopRect : PoiShape.Rect,
                        PixX = box.X + (leftTop ? 0 : box.Width / 2),
                        PixY = box.Y + (leftTop ? 0 : box.Height / 2),
                        PixWidth = box.Width, PixHeight = box.Height
                    }));
                }
            }
            return points;
        }

        private PoiParam CaptureTemplate(out List<TemplateRow> rows, List<IDrawingVisual> rejected)
        {
            // Only drawings follow the visible list's order and explicit deletions.
            // Preserve the slots of non-drawable details, including ordered search corners.
            var drawings = CaptureDrawings(rejected);
            var visible = drawings.Select(row => row.Drawing).ToHashSet();
            rows = new(Math.Max(_savedRows.Count, drawings.Count));
            int[] slots = [-1, -1, -1, -1];
            foreach (var row in _savedRows)
            {
                if (row.Drawing != null)
                {
                    if (visible.Contains(row.Drawing)) rows.Add(drawings.Dequeue());
                    continue;
                }
                int corner = CornerIndex(row.Point);
                if (corner >= 0 && _savedWithCorners && !PoiConfig.IsPointInt) continue;
                if (corner >= 0) slots[corner] = rows.Count;
                rows.Add(row);
            }
            rows.AddRange(drawings);

            // Drawable rows are already detached. Only hidden details are shared with the live template.
            var snapshot = PoiParam.CreateEditorSnapshot();
            snapshot.PoiPoints = new(rows.Select(row => row.Drawing != null ? row.Point : row.Point.Copy()));
            snapshot.DetailsLoaded = true;
            if (!PoiConfig.IsPointInt) return snapshot;

            var fields = CornerFields();
            for (int i = 0; i < slots.Length; i++)
            {
                if (slots[i] < 0)
                {
                    PoiPoint additional = new()
                    {
                        Id = -i - 1, Name = $"PointInt{i + 1}", PointType = PoiShape.Point,
                        PixX = fields[i].X, PixY = fields[i].Y, PixWidth = 1, PixHeight = 1
                    };
                    rows.Add(new(null, additional));
                    snapshot.PoiPoints.Add(additional);
                    continue;
                }

                // The corner text boxes expose integers. Retain the stored precision
                // independently on each axis until that coordinate is actually changed.
                var point = snapshot.PoiPoints[slots[i]];
                if ((int)point.PixX != fields[i].X) point.PixX = fields[i].X;
                if ((int)point.PixY != fields[i].Y) point.PixY = fields[i].Y;
            }
            return snapshot;
        }

        internal async Task<int> SaveTemplateAsync()
        {
            if (_isBuildingGrid || _isLoadingPoi || _poiLoadFailed || _isSavingPoi) throw new InvalidOperationException("模板正在读取、保存或读取失败，不能保存。");
            var target = PoiParam;
            var current = target.PoiPoints;
            List<IDrawingVisual> rejected = [];
            var snapshot = CaptureTemplate(out var rows, rejected);
            var storage = target.Storage ?? PoiTemplateStorage.Default;
            _isSavingPoi = true;
            SavePoiButton.IsEnabled = false;
            try
            {
                await Task.Run(() => storage.Save(snapshot));
                target.Id = snapshot.Id;
                target.Storage = snapshot.Storage;
                target.DetailsLoaded = true;
                _savedWithCorners = snapshot.PoiConfig.IsPointInt;
                for (int i = 0; i < rows.Count; i++) rows[i] = TrackStoredRow(rows[i].Drawing, snapshot.PoiPoints[i]);
                _savedRows = rows;

                // Preserve a generated grid only while saving in file mode.
                // A template redraw replaces the points and invalidates the old grid dimensions.
                bool keepPreview = snapshot.PoiConfig.IsPoiCIEFile && _generatedFileGrid?.Matches(current) == true;
                if (ReferenceEquals(current, target.PoiPoints) && !keepPreview)
                {
                    current.Clear();
                    foreach (var point in snapshot.PoiPoints) current.Add(point);
                }

                // A failed write must not alter the canvas. Do not remove a region fixed during the write.
                if (_isClosing) return 0;
                int removed = 0;
                Rect image = new(0, 0, target.Width, target.Height);
                foreach (var item in rejected)
                {
                    _drawingSources.TryGetValue(item, out var source);
                    if (!InvalidMeasurement(item, source, image)) continue;
                    if (item is Visual visual && ImageShow.ContainsVisual(visual))
                        ImageShow.RemoveVisualCommand(visual); // The canvas removal event also updates the list.
                    else if (!DrawingVisualLists.Remove(item))
                        continue;
                    removed++;
                }
                return removed;
            }
            finally
            {
                _isSavingPoi = false;
                if (!_isClosing) SavePoiButton.IsEnabled = true;
            }
        }

        private void Button_Save_Click(object sender, RoutedEventArgs e)
        {
            SavePoiParam();
        }
        private void Service_Click(object sender, RoutedEventArgs e)
        {
            if (!MySqlSetting.IsConnect)
            {
                MessageBox.Show(this, LocalizedText.Get("本地模式请使用图像导入；服务图像需要连接 MySQL。"), LocalizedText.Get("POI 模板"));
                return;
            }
            using var Db = new SqlSugarClient(new ConnectionConfig { ConnectionString = MySqlControl.GetConnectionString(), DbType = SqlSugar.DbType.MySql, IsAutoCloseConnection = true });

            var recentItems = Db.Queryable<MeasureResultImgModel>()
                   .OrderBy(it => it.CreateDate, OrderByType.Desc)
                   .Take(20)
                   .ToList();

            if (recentItems.Count == 0)
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), LocalizedText.Get("找不到刚拍摄的图像"));
                return;
            }
            try
            {
                foreach (var item in recentItems)
                {
                    if (TryOpenMeasureImage(item, allowCieFile: true))
                        return;
                }
                        MessageBox.Show(Properties.Resources.OpenLatestServiceImageFailedNoPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show(Properties.Resources.OpenLatestServiceImageFailed, ex.Message);
            }
        }

        private bool TryOpenMeasureImage(MeasureResultImgModel model, bool allowCieFile)
        {
            if (!TryResolveMeasureImagePath(model, allowCieFile, out string filePath))
                return false;

            ImageView.OpenImage(filePath);
            PoiConfig.BackgroundFilePath = filePath;
            return true;
        }

        private static bool TryResolveMeasureImagePath(MeasureResultImgModel model, bool allowCieFile, out string filePath)
        {
            filePath = string.Empty;
            foreach (string? path in new[] { model.FileUrl, model.RawFile })
            {
                if (string.IsNullOrWhiteSpace(path))
                    continue;

                if (!allowCieFile && IsCieFile(path))
                    continue;

                if ((CVFileReadCache.GetCachedLength(path).HasValue || File.Exists(path)))
                {
                    filePath = path;
                    return true;
                }
            }

            return false;
        }

        private static bool IsCieFile(string path)
        {
            return string.Equals(Path.GetExtension(path), ".cvcie", StringComparison.OrdinalIgnoreCase);
        }


        private ObservableCollection<MeasureResultImgModel> MeasureImgResultModels = new();
        private void Button_RefreshImg_Click(object sender, RoutedEventArgs e)
        {
            MeasureImgResultModels.Clear();
            var imgs = MeasureImgResultDao.Instance.GetAll(100);
            imgs.Reverse();
            foreach (var item in imgs)
            {
                if (TryResolveMeasureImagePath(item, allowCieFile: false, out _))
                    MeasureImgResultModels.Add(item);
            }
            ComboBoxImg.ItemsSource = MeasureImgResultModels;
            ComboBoxImg.DisplayMemberPath = "RawFile";
            ComboBoxImg.SelectedIndex = MeasureImgResultModels.Count > 0 ? 0 : -1;
        }

        private void Button_Service_Click(object sender, RoutedEventArgs e)
        {
            if (ComboBoxImg.SelectedIndex > -1)
            {
                try
                {
                    if (MeasureImgResultModels[ComboBoxImg.SelectedIndex] is MeasureResultImgModel model && TryOpenMeasureImage(model, allowCieFile: false))
                    {
                        return;
                    }
                        MessageBox.Show(Properties.Resources.OpenLatestServiceImageFailedNoPath);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(Properties.Resources.OpenLatestServiceImageFailed, ex.Message);
                }
            }
            else
            {
                MessageBox.Show(Application.Current.GetActiveWindow(), Properties.Resources.SelectDataFirst, "ColorVision");
            }
        }

        private void ButtonImportMarin_Click(object sender, RoutedEventArgs e)
        {
            ImportMarinPopup.IsOpen = true;
        }

        private void ButtonImportMarinSetting(object sender, RoutedEventArgs e)
        {
            if (ImageShow.Source != null)
            {
                double topMargin = ParseDoubleOrDefault(TextBoxUp1.Text);
                double bottomMargin = ParseDoubleOrDefault(TextBoxDown1.Text);
                double leftMargin = ParseDoubleOrDefault(TextBoxLeft1.Text);
                double rightMargin = ParseDoubleOrDefault(TextBoxRight1.Text);

                // 将当前多边形顶点存入一个列表中以便处理
                var polygonPoints = new List<Point>
        {
            new Point(PoiConfig.Polygon1X, PoiConfig.Polygon1Y),
            new Point(PoiConfig.Polygon2X, PoiConfig.Polygon2Y),
            new Point(PoiConfig.Polygon3X, PoiConfig.Polygon3Y),
            new Point(PoiConfig.Polygon4X, PoiConfig.Polygon4Y)
        };


                if (ComboBoxBorderType1.SelectedItem is KeyValuePair<GraphicBorderType, string> KeyValue && KeyValue.Key == GraphicBorderType.Relative)
                {
                    polygonPoints = ImageEditorHelper.SortRectanglePoints(polygonPoints);

                    double originalWidth = Math.Max(polygonPoints[1].X, polygonPoints[2].X) - Math.Min(polygonPoints[0].X, polygonPoints[3].X);
                    double originalHeight = Math.Max(polygonPoints[2].Y, polygonPoints[3].Y) - Math.Min(polygonPoints[0].Y, polygonPoints[1].Y);


                    // 将百分比边距转换为像素值
                    topMargin = originalHeight * topMargin / 100;
                    bottomMargin = originalHeight * bottomMargin / 100;
                    leftMargin = originalWidth * leftMargin / 100;
                    rightMargin = originalWidth * rightMargin / 100;
                }


                // 调用新的缩放方法
                var scaledPolygon = ImageEditorHelper.ScalePolygon(polygonPoints, topMargin, bottomMargin, leftMargin, rightMargin);

                // 更新 PoiConfig 中的顶点坐标
                PoiConfig.Polygon1X = (int)scaledPolygon[0].X;
                PoiConfig.Polygon1Y = (int)scaledPolygon[0].Y;
                PoiConfig.Polygon2X = (int)scaledPolygon[1].X;
                PoiConfig.Polygon2Y = (int)scaledPolygon[1].Y;
                PoiConfig.Polygon3X = (int)scaledPolygon[2].X;
                PoiConfig.Polygon3Y = (int)scaledPolygon[2].Y;
                PoiConfig.Polygon4X = (int)scaledPolygon[3].X;
                PoiConfig.Polygon4Y = (int)scaledPolygon[3].Y;

            }
            ImportMarinPopup.IsOpen =  false;
            RenderPoiConfig();
        }

        private static double ParseDoubleOrDefault(string input, double defaultValue = 0)
        {
            string value = input.Trim().TrimEnd('%', '％');
            return double.TryParse(value, out double result) ? result : defaultValue;
        }

        private void Button_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is PolygonPoint polygonPoint)
            {
                PoiConfig.Polygons.Remove(polygonPoint);
                RenderPoiConfig();
            }
        }

        private string? GetPoiFilePath()
        {
            if (File.Exists(PoiConfig.PoiCIEFileName)) return PoiConfig.PoiCIEFileName;
            using var dialog = new System.Windows.Forms.SaveFileDialog
            {
                Filter = "csv Files (*.csv)|*.csv",
                Title = "Save File",
                FileName = "PoiCIE.csv",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            };
            return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dialog.FileName : null;
        }

        public void SaveAsFile()
        {
            try
            {
                if (GetPoiFilePath() is not { } path) return;
                var layout = ViewHandleBuildPoiFile.CreateFileLayout(PoiParam, _generatedFileGrid);
                ViewHandleBuildPoiFile.POIPointToCSV(path, layout);
                PoiConfig.PoiCIEFileName = path;
            }
            catch (Exception ex)
            {
                ReportFileSaveError(ex);
            }
        }

        private void ReportFileSaveError(Exception ex)
        {
            log.Warn("POI 文件保存失败", ex);
            if (!_isClosing) MessageBox.Show(this, LocalizedText.Format($"保存失败：{ex.Message}"), "ColorVision");
        }

        internal static ObservableCollection<PoiPoint> CreateGridFilePoints(PoiConfig config, IReadOnlyList<Point> centers)
        {
            PoiShape shape = config.DefaultPointType.ToPoiShape();
            double width = shape == PoiShape.Circle ? 2d * config.DefaultCircleRadius : config.DefaultRectWidth;
            double height = shape == PoiShape.Circle ? width : config.DefaultRectHeight;
            return new ObservableCollection<PoiPoint>(centers.Select(p => new PoiPoint
            {
                PointType = shape, PixX = p.X, PixY = p.Y, PixWidth = width, PixHeight = height,
            }));
        }

        internal void SetGeneratedFileGrid(ObservableCollection<PoiPoint> points, int rows, int cols)
        {
            PoiParam.PoiPoints = points;
            _generatedFileGrid = new(points, rows, cols);
        }

        private async Task SaveGridFileAsync(IReadOnlyList<Point> centers)
        {
            var target = PoiParam;
            var config = target.PoiConfig;
            var originalPath = config.PoiCIEFileName;
            var source = ImageView.Presentation.DisplaySource;
            int radius = config.DefaultCircleRadius, thickness = config.Thickness;
            button2.IsEnabled = button6.IsEnabled = false;
            try
            {
                // Snapshot the layout on the UI thread. The worker must not read
                // the live point collection or show a file dialog.
                var pending = new PoiParam { PoiConfig = config, PoiPoints = CreateGridFilePoints(config, centers) };
                var layout = ViewHandleBuildPoiFile.CreateFileLayout(pending);
                if (GetPoiFilePath() is not { } path) return;
                await Task.Run(() => ViewHandleBuildPoiFile.POIPointToCSV(path, layout));
                // A file picker or a template switch can supersede this request during I/O.
                if (_isClosing || !ReferenceEquals(target, PoiParam) || !ReferenceEquals(config, PoiConfig)
                    || !config.IsPoiCIEFile || originalPath != config.PoiCIEFileName) return;
                SetGeneratedFileGrid(pending.PoiPoints, layout.HeaderInfo.Rows, layout.HeaderInfo.Cols);
                config.PoiCIEFileName = path;
            }
            catch (Exception ex)
            {
                ReportFileSaveError(ex);
                return;
            }
            finally
            {
                button2.IsEnabled = button6.IsEnabled = true;
            }

            if (!ReferenceEquals(source, ImageView.Presentation.DisplaySource)) return;
            try
            {
                DrawGridPreview(centers, radius, thickness);
            }
            catch (Exception ex)
            {
                log.Warn("POI 文件已保存，预览绘制失败", ex);
                if (!_isClosing) MessageBox.Show(this, LocalizedText.Format($"POI 文件已保存，预览绘制失败：{ex.Message}"), "ColorVision");
            }
        }

        private void DrawGridPreview(IReadOnlyList<Point> centers, int radius, int thickness)
        {
            var source = ImageView.Presentation.DisplaySource;
            if (source is not BitmapImage && source is not WriteableBitmap) return;
            int[] ints = new int[centers.Count * 2];
            for (int i = 0; i < centers.Count; i++)
            {
                ints[2 * i] = (int)centers[i].X;
                ints[2 * i + 1] = (int)centers[i].Y;
            }
            using HImage hImage = source is BitmapImage bitmapSource
                ? bitmapSource.ToHImage() : ((WriteableBitmap)source).ToHImage();
            HImage hImageProcessed = default;
            try
            {
                int ret = OpenCVMediaHelper.M_DrawPoiImage(hImage, out hImageProcessed, radius, ints, ints.Length, thickness);
                if (ret != 0) return;

                WriteableBitmap? image = null;
                bool replacesSource = false;
                if (source is WriteableBitmap writeable)
                {
                    // Retain the former compatible-buffer source-edit contract without mutating a published frame.
                    image = writeable.Clone();
                    HImage borrowedOutput = hImageProcessed;
                    borrowedOutput.isDispose = true;
                    if (HImageExtension.UpdateWriteableBitmap(image, borrowedOutput))
                    {
                        replacesSource = ReferenceEquals(ImageView.ViewBitmapSource, source);
                    }
                    else image = null;
                }

                image ??= hImageProcessed.ToWriteableBitmap();
                image.Freeze();
                if (replacesSource) ImageView.CommitSourcePixels(image);
                else ImageView.Presentation.Publish(image, image);
            }
            finally
            {
                hImageProcessed.Dispose();
            }
        }

        private void SaveFile_Click(object sender, RoutedEventArgs e)
        {
            SaveAsFile();
        }

        private void PoiFix_Create_Click(object sender, RoutedEventArgs e)
        {

            if (!File.Exists(PoiConfig.PoiFixFilePath))
            {
                using System.Windows.Forms.SaveFileDialog saveFileDialog = new System.Windows.Forms.SaveFileDialog();
                saveFileDialog.Filter = "csv Files (*.csv)|*.csv";
                saveFileDialog.Title = "Save File";
                saveFileDialog.FileName = "PoiFix.csv";
                saveFileDialog.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                if (saveFileDialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    PoiConfig.PoiFixFilePath = saveFileDialog.FileName;
                }
                else
                {
                    return;
                }
            }

            using (StreamWriter writer = new StreamWriter(PoiConfig.PoiFixFilePath, false, Encoding.UTF8))
            {
                writer.WriteLine("Id,Name,PixX,PixY,PixWidth,PixHeight,GenCalibrationType,M,N,P");
                foreach (var item in PoiParam.PoiPoints)
                {
                    writer.WriteLine($"{item.Id},{item.Name},{item.PixX},{item.PixY},{item.PixWidth},{item.PixHeight},{GenCalibrationType.BrightnessAndChroma},1,1,1");
                }
            };
        }


        private void GridSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        {
            FocusPointGrid.Height = FocusPointRowDefinition.ActualHeight;
        }



        private void Button_Click_1(object sender, RoutedEventArgs e)
        {

        }

        private void DetectKeyRegions_Click(object sender, RoutedEventArgs e)
        {
            string configJson = PoiConfig.DetectKeyRegionsConfig.ToJsonN();
            ImageFrameLease? acquiredLease = ImageView.AcquireImageFrame();
            if (acquiredLease == null)
            {
                MessageBox.Show(LocalizedText.Get("请先加载图像"), "ColorVision");
                return;
            }

            ImageFrameLease lease = acquiredLease;
            long revision = lease.Revision;
            _ = Task.Run(() =>
            {
                int length;
                IntPtr resultPtr;
                using (lease)
                {
                    length = OpenCVMediaHelper.M_DetectKeyRegions(lease.Image, new RoiRect(), configJson, out resultPtr);
                }
                if (length > 0)
                {
                    string result = OpenCVMediaHelper.PtrToStringAnsiAndFree(resultPtr);
                    log.Info("DetectKeyRegions result: " + result);

                    Application.Current.Dispatcher.BeginInvoke(() =>
                    {
                        if (!ImageView.IsCurrentImageRevision(revision))
                            return;

                        try
                        {
                            var jObj = Newtonsoft.Json.Linq.JObject.Parse(result);
                            var keyRegions = jObj["KeyRegions"].ToObject<List<MRect>>();
                            int count = jObj["Count"].ToObject<int>();

                            if (keyRegions == null || keyRegions.Count == 0)
                            {
                                MessageBox.Show(LocalizedText.Get("未检测到按键区域，请调整参数后重试"), "ColorVision");
                                return;
                            }

                            int start = DrawingPointCount;
                            int idx = 0;
                            foreach (var region in keyRegions)
                            {
                                idx++;
                                DVRectangleText rectangle = new DVRectangleText();
                                rectangle.Attribute.Rect = new System.Windows.Rect(region.X, region.Y, region.Width, region.Height);
                                rectangle.Attribute.Brush = Brushes.Transparent;
                                rectangle.Attribute.Pen = new Pen(Brushes.Red, (double)Math.Max(region.Width, region.Height) / 30);
                                rectangle.Attribute.Id = start + idx;
                                rectangle.Attribute.Name = (start + idx).ToString();
                                rectangle.Attribute.Text = string.Format("{0}{1}", TagName, rectangle.Attribute.Name);
                                rectangle.Render();
                                ImageShow.AddVisualCommand(rectangle);
                            }

                            MessageBox.Show(LocalizedText.Format($"成功检测到 {count} 个按键区域"), "ColorVision");
                        }
                        catch (Exception ex)
                        {
                            log.Error("DetectKeyRegions parse error", ex);
                            MessageBox.Show(LocalizedText.Format($"解析检测结果失败: {ex.Message}"), "ColorVision");
                        }
                    });
                }
                else
                {
                    Application.Current.Dispatcher.BeginInvoke(() =>
                    {
                        if (!ImageView.IsCurrentImageRevision(revision))
                            return;

                        MessageBox.Show(LocalizedText.Format($"按键区域检测失败(错误码: {length})，请调整参数后重试"), "ColorVision");
                    });
                }
            });
        }

        private async void TakePhoto_Click(object sender, RoutedEventArgs e)
            => await _backgroundCapture.CaptureAsync(ImageView, () => PoiConfig);

        private void Button_Click_3(object sender, RoutedEventArgs e)
        {
            PoiParam.LeftBottomX = PoiEditRectCache.Instance.LeftBottomX;
            PoiParam.LeftBottomY = PoiEditRectCache.Instance.LeftBottomY;
            PoiParam.LeftTopX = PoiEditRectCache.Instance.LeftTopX;
            PoiParam.LeftTopY = PoiEditRectCache.Instance.LeftTopY;
            PoiParam.RightBottomX = PoiEditRectCache.Instance.RightBottomX;
            PoiParam.RightBottomY = PoiEditRectCache.Instance.RightBottomY;
            PoiParam.RightTopX = PoiEditRectCache.Instance.RightTopX;
            PoiParam.RightTopY = PoiEditRectCache.Instance.RightTopY;
        }

        private void Button_Click_4(object sender, RoutedEventArgs e)
        {
            PoiEditRectCache.Instance.LeftBottomX = PoiParam.LeftBottomX;
            PoiEditRectCache.Instance.LeftBottomY = PoiParam.LeftBottomY;
            PoiEditRectCache.Instance.LeftTopX = PoiParam.LeftTopX;
            PoiEditRectCache.Instance.LeftTopY = PoiParam.LeftTopY;
            PoiEditRectCache.Instance.RightBottomX = PoiParam.RightBottomX;
            PoiEditRectCache.Instance.RightBottomY = PoiParam.RightBottomY;
            PoiEditRectCache.Instance.RightTopX = PoiParam.RightTopX;
            PoiEditRectCache.Instance.RightTopY = PoiParam.RightTopY;
        }

        private void Button_Click_5(object sender, RoutedEventArgs e)
        {
            PoiEditRectCache.Instance.LeftTopX = PoiConfig.PointInt1.X;
            PoiEditRectCache.Instance.LeftTopY = PoiConfig.PointInt1.Y;
            PoiEditRectCache.Instance.RightTopX = PoiConfig.PointInt2.X;
            PoiEditRectCache.Instance.RightTopY = PoiConfig.PointInt2.Y;
            PoiEditRectCache.Instance.RightBottomX = PoiConfig.PointInt3.X;
            PoiEditRectCache.Instance.RightBottomY = PoiConfig.PointInt3.Y;
            PoiEditRectCache.Instance.LeftBottomX = PoiConfig.PointInt4.X;
            PoiEditRectCache.Instance.LeftBottomY = PoiConfig.PointInt4.Y;

        }

        private void FindLuminousAreaCorner_Click(object sender, RoutedEventArgs e)
        {
            Application.Current.Dispatcher.BeginInvoke((Action)(() =>
            {
                ImageFrameLease? acquiredLease = ImageView.AcquireImageFrame();
                if (acquiredLease != null)
                {
                    ImageFrameLease lease = acquiredLease;
                    long revision = lease.Revision;
                    _ = Task.Run(() =>
                    {
                        LuminousAreaDetectionResult detectionResult;
                        using (lease)
                        {
                            detectionResult = LuminousAreaDetector.Detect(lease.Image, new RoiRect(), PoiConfig.FindLuminousAreaCorner);
                        }

                        if (!string.IsNullOrWhiteSpace(detectionResult.RawJson))
                        {
                            log.Info(detectionResult.RawJson);
                        }

                        Application.Current.Dispatcher.BeginInvoke(() =>
                        {
                            if (!ImageView.IsCurrentImageRevision(revision))
                                return;

                            if (!detectionResult.HasValidCorners)
                            {
                                MessageBox.Show(this, LuminousAreaDetector.GetFailureMessage(detectionResult), LocalizedText.Get("发光区定位"), MessageBoxButton.OK, MessageBoxImage.Warning);
                                return;
                            }

                            double dpiX = ImageView.Config.GetProperties<double>(ImageViewPropertyKeys.DpiX);
                            double dpiY = ImageView.Config.GetProperties<double>(ImageViewPropertyKeys.DpiY);
                            if (!ApplyQuadrilateralCorners(detectionResult.Corners
                                .Select(corner => LuminousAreaDetector.ConvertPixelToDip(corner, dpiX, dpiY))
                                .Select(corner => new Point(corner.X, corner.Y))
                                .ToList()))
                            {
                                MessageBox.Show(this, LocalizedText.Get("定位结果的四角点无效，请复核图像或重新框选"), LocalizedText.Get("发光区定位"), MessageBoxButton.OK, MessageBoxImage.Warning);
                                return;
                            }
                            RenderPoiConfig();
                            ShowLuminousAreaWarnings(detectionResult);
                        });
                    });
                }
                else
                {
                    MessageBox.Show(LocalizedText.Get("请先加载实际图像"), "ColorVision");
                }
            }));
        }

        private void ShowLuminousAreaWarnings(LuminousAreaDetectionResult detectionResult)
        {
            string warningMessage = LuminousAreaDetector.GetWarningMessage(detectionResult);
            if (!string.IsNullOrEmpty(warningMessage))
            {
                MessageBox.Show(this, warningMessage, LocalizedText.Get("发光区定位（需复核）"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private bool ApplyQuadrilateralCorners(IReadOnlyList<Point> corners)
        {
            if (!PoiLayoutGeometry.TryNormalizeQuadrilateral(corners, out List<Point> normalized))
                return false;

            PoiConfig.IsAreaMask = true;
            PoiConfig.Polygon1X = (int)normalized[0].X;
            PoiConfig.Polygon1Y = (int)normalized[0].Y;
            PoiConfig.Polygon2X = (int)normalized[1].X;
            PoiConfig.Polygon2Y = (int)normalized[1].Y;
            PoiConfig.Polygon3X = (int)normalized[2].X;
            PoiConfig.Polygon3Y = (int)normalized[2].Y;
            PoiConfig.Polygon4X = (int)normalized[3].X;
            PoiConfig.Polygon4Y = (int)normalized[3].Y;
            return true;
        }
        private void TextBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                Common.NativeMethods.Keyboard.PressKey(0x09);
                e.Handled = true;
            }
        }

        private void TextBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
        }

        private void Button_Click_41(object sender, RoutedEventArgs e)
        {
            PoiEditRectCache.Instance.LeftTopX = PoiConfig.Polygon1X;
            PoiEditRectCache.Instance.LeftTopY = PoiConfig.Polygon1Y;
            PoiEditRectCache.Instance.RightTopX = PoiConfig.Polygon2X;
            PoiEditRectCache.Instance.RightTopY = PoiConfig.Polygon2Y;
            PoiEditRectCache.Instance.RightBottomX = PoiConfig.Polygon3X;
            PoiEditRectCache.Instance.RightBottomY = PoiConfig.Polygon3Y;
            PoiEditRectCache.Instance.LeftBottomX = PoiConfig.Polygon4X;
            PoiEditRectCache.Instance.LeftBottomY = PoiConfig.Polygon4Y;
        }

        private void ListView1_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            ListView1.ContextMenu.Items.Clear();

            Type type = DrawingVisualLists[ListView1.SelectedIndex].GetType();
            foreach (var provider in ImageView.IEditorToolFactory.ContextMenuProviders)
            {
                if (provider.ContextType.IsAssignableFrom(type))
                {
                    var items = provider.GetContextMenuItems(DrawingVisualLists[ListView1.SelectedIndex]);
                    foreach (var item in items)
                        ListView1.ContextMenu.Items.Add(item);
                }
            }


            if(type == typeof(DVPolygon) || type == typeof(DVLine))
            {
                var itemss= new MenuItem { Header = LocalizedText.Get("设置到折线布点") };
                itemss.Click += (s, e) =>
                {
                    PoiConfig.Polygons.Clear();
                    if (DrawingVisualLists[ListView1.SelectedIndex] is DVPolygon dVPolygon)
                    {
                        foreach (var item in dVPolygon.Attribute.Points)
                        {
                            PoiConfig.Polygons.Add(new PolygonPoint(item.X, item.Y));
                        }
                    }
                    else if (DrawingVisualLists[ListView1.SelectedIndex] is DVLine dVLine)
                    {
                        foreach (var item in dVLine.Attribute.Points)
                        {
                            PoiConfig.Polygons.Add(new PolygonPoint(item.X, item.Y));
                        }
                    }
                };
                ListView1.ContextMenu.Items.Add(itemss);
            }




                var moveUpItem = new MenuItem { Header = LocalizedText.Get("上移 (Alt+↑)"), Command = MoveUpCommand };
            ListView1.ContextMenu.Items.Add(moveUpItem);

            var moveDownItem = new MenuItem { Header = LocalizedText.Get("下移 (Alt+↓)"), Command = MoveDownCommand };
            ListView1.ContextMenu.Items.Add(moveDownItem);

            var moveToTopItem = new MenuItem { Header = LocalizedText.Get("移动到首位"), Command = MoveToTopCommand };
            ListView1.ContextMenu.Items.Add(moveToTopItem);

            var moveToBottomItem = new MenuItem { Header = LocalizedText.Get("移动到末尾"), Command = MoveToBottomCommand };
            ListView1.ContextMenu.Items.Add(moveToBottomItem);

            ListView1.ContextMenu.Items.Add(new Separator());

            if (ListView1.SelectedItems.Count > 1 && !ListView1.SelectedItems.OfType<PoiGridVisual>().Any())
            {
                var batchHeader = new MenuItem { Header = LocalizedText.Format($"批量编辑 ({ListView1.SelectedItems.Count} 项)"), IsEnabled = false };
                batchHeader.FontWeight = FontWeights.Bold;
                ListView1.ContextMenu.Items.Add(batchHeader);

                var batchTextItem = new MenuItem { Header = LocalizedText.Get("批量设置名称...") };
                batchTextItem.Click += (s, ev) => BatchSetText();
                ListView1.ContextMenu.Items.Add(batchTextItem);

                bool hasCircles = ListView1.SelectedItems.Cast<IDrawingVisual>().Any(v => v is DVCircleText || v is DVCircle);
                if (hasCircles)
                {
                    var batchRadiusItem = new MenuItem { Header = LocalizedText.Get("批量设置半径...") };
                    batchRadiusItem.Click += (s, ev) => BatchSetRadius();
                    ListView1.ContextMenu.Items.Add(batchRadiusItem);
                }

                bool hasRects = ListView1.SelectedItems.Cast<IDrawingVisual>().Any(v => v is DVRectangleText || v is DVRectangle);
                if (hasRects)
                {
                    var batchSizeItem = new MenuItem { Header = LocalizedText.Get("批量设置尺寸...") };
                    batchSizeItem.Click += (s, ev) => BatchSetRectSize();
                    ListView1.ContextMenu.Items.Add(batchSizeItem);
                }

                var fillDownItem = new MenuItem { Header = LocalizedText.Get("向下填充 (Ctrl+D)") };
                fillDownItem.Click += (s, ev) => BatchFillDown();
                ListView1.ContextMenu.Items.Add(fillDownItem);
            }


        }
        RelayCommand MoveUpCommand { get; set; }
        RelayCommand MoveDownCommand { get; set; }
        RelayCommand MoveToTopCommand { get; set; }
        RelayCommand MoveToBottomCommand { get; set; }

        // 添加移动方法
        private void MoveUp()
        {
            int index = ListView1.SelectedIndex; // 假设ListView1是ViewModel中的属性
            if (index > 0)
            {
                var item = DrawingVisualLists[index];
                DrawingVisualLists.RemoveAt(index);
                DrawingVisualLists.Insert(index - 1, item);
                ListView1.SelectedIndex = index - 1;
            }
        }

        private void MoveDown()
        {
            int index = ListView1.SelectedIndex;
            if (index < DrawingVisualLists.Count - 1)
            {
                var item = DrawingVisualLists[index];
                DrawingVisualLists.RemoveAt(index);
                DrawingVisualLists.Insert(index + 1, item);
                ListView1.SelectedIndex = index + 1;
            }
        }

        private void MoveToTop()
        {
            int index = ListView1.SelectedIndex;
            if (index > 0)
            {
                var item = DrawingVisualLists[index];
                DrawingVisualLists.RemoveAt(index);
                DrawingVisualLists.Insert(0, item);
                ListView1.SelectedIndex = 0;
            }
        }

        private void MoveToBottom()
        {
            int index = ListView1.SelectedIndex;
            if (index < DrawingVisualLists.Count - 1)
            {
                var item = DrawingVisualLists[index];
                DrawingVisualLists.RemoveAt(index);
                DrawingVisualLists.Add(item);
                ListView1.SelectedIndex = DrawingVisualLists.Count - 1;
            }
        }

        #region Drag-and-Drop Reordering

        private Point _dragStartPoint;
        private IDrawingVisual _draggedItem;

        private void ListViewItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (Keyboard.FocusedElement is TextBox)
                return;

            _dragStartPoint = e.GetPosition(null);
            if (sender is ListViewItem listViewItem)
                _draggedItem = listViewItem.Content as IDrawingVisual;
        }

        private bool _isDragging = false;
        private void ListViewItem_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || _draggedItem == null)
                return;

            if (Keyboard.FocusedElement is TextBox)
                return;

            Point currentPosition = e.GetPosition(null);
            Vector diff = _dragStartPoint - currentPosition;

            if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
                Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
            {
                _isDragging = true;
                DataObject dragData = new DataObject("PoiDragItem", _draggedItem);
                DragDrop.DoDragDrop((DependencyObject)sender, dragData, DragDropEffects.Move);
                _draggedItem = null;
            }
        }

        private void ListView1_DragOver(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent("PoiDragItem"))
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }
            e.Effects = DragDropEffects.Move;
            e.Handled = true;
        }

        private void ListView1_Drop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent("PoiDragItem"))
                return;

            var droppedData = e.Data.GetData("PoiDragItem") as IDrawingVisual;
            if (droppedData == null)
                return;

            IDrawingVisual target = null;

            var element = e.OriginalSource as DependencyObject;
            while (element != null && element is not ListViewItem)
                element = VisualTreeHelper.GetParent(element);

            if (element is ListViewItem listViewItem)
                target = listViewItem.Content as IDrawingVisual;

            if (target == null || ReferenceEquals(droppedData, target))
                return;

            int oldIndex = DrawingVisualLists.IndexOf(droppedData);
            int newIndex = DrawingVisualLists.IndexOf(target);

            if (oldIndex < 0 || newIndex < 0)
                return;

            DrawingVisualLists.Move(oldIndex, newIndex);
            ListView1.SelectedItem = droppedData;
        }

        #endregion

        #region Batch Editing

        private void BatchFillDown()
        {
            if (ListView1.SelectedItems.Count < 2 || ListView1.SelectedItems.OfType<PoiGridVisual>().Any()) return;

            var selectedItems = ListView1.SelectedItems.Cast<IDrawingVisual>().ToList();
            var first = selectedItems[0];

            if (first is DVCircleText firstCircle)
            {
                for (int i = 1; i < selectedItems.Count; i++)
                {
                    if (selectedItems[i] is DVCircleText circle)
                    {
                        circle.Attribute.Radius = firstCircle.Attribute.Radius;
                        circle.Render();
                    }
                }
            }
            else if (first is DVRectangleText firstRect)
            {
                for (int i = 1; i < selectedItems.Count; i++)
                {
                    if (selectedItems[i] is DVRectangleText rect)
                    {
                        rect.Attribute.Rect = ResizeRectKeepingCenter(rect.Attribute.Rect, firstRect.Attribute.Rect.Width, firstRect.Attribute.Rect.Height);
                        rect.Render();
                    }
                }
            }
        }

        private void BatchSetText()
        {
            var selectedItems = ListView1.SelectedItems.Cast<IDrawingVisual>().ToList();
            if (selectedItems.Count == 0) return;

            string currentText = "";
            if (selectedItems[0] is DVCircleText ct)
                currentText = ct.Attribute.Text ?? "";
            else if (selectedItems[0] is DVRectangleText rt)
                currentText = rt.Attribute.Text ?? "";

            var dialog = new BatchEditDialog("批量设置名称", "请输入名称模板 (使用 {n} 表示序号):", currentText)
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            if (dialog.ShowDialog() == true)
            {
                string template = dialog.InputValue;
                int seq = 1;
                foreach (var item in selectedItems)
                {
                    string newText = template.Contains("{n}") ? template.Replace("{n}", seq.ToString()) : template;
                    if (item is DVCircleText circle)
                    {
                        circle.Attribute.Text = newText;
                        circle.Render();
                    }
                    else if (item is DVRectangleText rect)
                    {
                        rect.Attribute.Text = newText;
                        rect.Render();
                    }
                    seq++;
                }
            }
        }

        private void BatchSetRadius()
        {
            var selectedItems = ListView1.SelectedItems.Cast<IDrawingVisual>()
                .Where(v => v is DVCircleText || v is DVCircle).ToList();
            if (selectedItems.Count == 0) return;

            string currentValue = "";
            if (selectedItems[0] is DVCircleText ct)
                currentValue = ct.Attribute.Radius.ToString("F1");
            else if (selectedItems[0] is DVCircle c)
                currentValue = c.Attribute.Radius.ToString("F1");

            var dialog = new BatchEditDialog("批量设置半径", "请输入半径值:", currentValue)
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            if (dialog.ShowDialog() == true)
            {
                if (double.TryParse(dialog.InputValue, out double radius))
                {
                    foreach (var item in selectedItems)
                    {
                        if (item is DVCircleText circle)
                        {
                            circle.Attribute.Radius = radius;
                            circle.Render();
                        }
                        else if (item is DVCircle c)
                        {
                            c.Attribute.Radius = radius;
                            c.Render();
                        }
                    }
                }
            }
        }

        private void BatchSetRectSize()
        {
            var selectedItems = ListView1.SelectedItems.Cast<IDrawingVisual>()
                .Where(v => v is DVRectangleText || v is DVRectangle).ToList();
            if (selectedItems.Count == 0) return;

            string currentValue = "";
            if (selectedItems[0] is DVRectangleText rt)
                currentValue = $"{rt.Attribute.Rect.Width:F0},{rt.Attribute.Rect.Height:F0}";
            else if (selectedItems[0] is DVRectangle r)
                currentValue = $"{r.Attribute.Rect.Width:F0},{r.Attribute.Rect.Height:F0}";

            var dialog = new BatchEditDialog("批量设置尺寸", "请输入宽度,高度 (用逗号分隔):", currentValue)
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            if (dialog.ShowDialog() == true)
            {
                var parts = dialog.InputValue.Split(',');
                if (parts.Length != 2 || !double.TryParse(parts[0].Trim(), out double width) || !double.TryParse(parts[1].Trim(), out double height))
                {
                    MessageBox.Show(LocalizedText.Get("请输入正确的格式：宽度,高度 (例如: 100,50)"), LocalizedText.Get("格式错误"), MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                foreach (var item in selectedItems)
                {
                    if (item is DVRectangleText rect)
                    {
                        rect.Attribute.Rect = ResizeRectKeepingCenter(rect.Attribute.Rect, width, height);
                        rect.Render();
                    }
                    else if (item is DVRectangle r)
                    {
                        r.Attribute.Rect = ResizeRectKeepingCenter(r.Attribute.Rect, width, height);
                        r.Render();
                    }
                }
            }
        }

        private static Rect ResizeRectKeepingCenter(Rect rect, double width, double height)
        {
            double centerX = rect.X + rect.Width / 2;
            double centerY = rect.Y + rect.Height / 2;
            return new Rect(centerX - width / 2, centerY - height / 2, width, height);
        }

        #endregion

        private void SetDefault_Click(object sender, RoutedEventArgs e)
        {

        }

        private void ButtonTransform_Click(object sender, RoutedEventArgs e)
        {
            if (DrawingVisualLists.OfType<PoiGridVisual>().Any())
            {
                MessageBox.Show(this, LocalizedText.Get("点阵浮层不支持逐点变换，请调整布点参数后重新生成。"), "ColorVision");
                return;
            }
            PoiTransformParams transformParams = new PoiTransformParams();
            PropertyEditorWindow propertyEditorWindow = new PropertyEditorWindow(transformParams, PropertyEditorEditMode.Immediate)
            {
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };

            propertyEditorWindow.Submitted += (s, ev) =>
            {
                ApplyPoiTransform(transformParams);
            };

            propertyEditorWindow.ShowDialog();
        }

        private void ApplyPoiTransform(PoiTransformParams transformParams)
        {
            if (DrawingVisualLists.Count == 0)
            {
                MessageBox.Show(LocalizedText.Get("没有可变换的POI点"), "ColorVision");
                return;
            }

            // 应用变换到所有可见的POI点
            foreach (var visual in DrawingVisualLists)
            {
                if (visual is DVCircleText circleText)
                {
                    // 变换圆心位置
                    double newX = (circleText.Attribute.Center.X - transformParams.OffsetX) * transformParams.ScaleX;
                    double newY = (circleText.Attribute.Center.Y - transformParams.OffsetY) * transformParams.ScaleY;
                    circleText.Attribute.Center = new Point(newX, newY);

                    // 如果需要缩放尺寸
                    if (transformParams.ScaleSize)
                    {
                        circleText.Attribute.Radius = circleText.Attribute.Radius * Math.Max(transformParams.ScaleX, transformParams.ScaleY);
                    }

                    circleText.Render();
                }
                else if (visual is DVRectangleText rectangleText)
                {
                    // 变换矩形位置
                    double newX = (rectangleText.Attribute.Rect.X - transformParams.OffsetX) * transformParams.ScaleX;
                    double newY = (rectangleText.Attribute.Rect.Y - transformParams.OffsetY) * transformParams.ScaleY;
                    double newWidth = rectangleText.Attribute.Rect.Width;
                    double newHeight = rectangleText.Attribute.Rect.Height;

                    // 如果需要缩放尺寸
                    if (transformParams.ScaleSize)
                    {
                        newWidth = newWidth * transformParams.ScaleX;
                        newHeight = newHeight * transformParams.ScaleY;
                    }

                    rectangleText.Attribute.Rect = new System.Windows.Rect(newX, newY, newWidth, newHeight);
                    rectangleText.Render();
                }
            }

            MessageBox.Show(LocalizedText.Format($"已成功变换 {DrawingVisualLists.Count} 个POI点"), "ColorVision");
        }
    }

}
