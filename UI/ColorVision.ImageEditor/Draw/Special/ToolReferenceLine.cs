using ColorVision.ImageEditor.Properties;
using ColorVision.ImageEditor.Settings;
using ColorVision.UI;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ColorVision.ImageEditor.Draw.Special
{
    /// <summary>
    /// 参考线模式
    /// </summary>
    public enum ReferenceLineMode
    {
        /// <summary>
        /// 同心圆模式 - 显示十字参考线和同心圆
        /// </summary>
        ConcentricCircles = 0,
        
        /// <summary>
        /// 简单十字模式 - 仅显示十字参考线
        /// </summary>
        SimpleCross = 1,
        
        /// <summary>
        /// 双十字模式 - 显示双层偏移的十字参考线
        /// </summary>
        DoubleCross = 2,

        /// <summary>
        /// 斜十字模式 - 显示相对当前角度偏移45°的对角线十字（X形）
        /// </summary>
        DiagonalCross = 3,

        // 旧配置中 4 是已移除的遮罩，网格线保留原编号。
        GridLines = 5
    }

    public class DVLineDVContextMenu : IDVContextMenu
    {
        public Type ContextType => typeof(ReferenceLine);

        public IEnumerable<MenuItem> GetContextMenuItems(object obj)
        {
            List<MenuItem> MenuItems = new List<MenuItem>();
            if (obj is ReferenceLine referenceLine)
            {
                if (referenceLine.EditProfile is { } edit)
                {
                    MenuItem editItem = new() { Header = Resources.Draw_Edit };
                    editItem.Click += (_, _) => edit();
                    MenuItems.Add(editItem);
                }

                MenuItem menuItem = new() { Header = Resources.Draw_Lock, IsChecked = referenceLine.IsLocked };
                menuItem.Click += (s, e) =>
                {
                    referenceLine.IsLocked = !referenceLine.IsLocked;
                    referenceLine.Render();
                };
                MenuItems.Add(menuItem);
                
                MenuItem resetMenuItem = new() { Header = ColorVision.ImageEditor.Properties.Resources.Draw_ResetToImageCenter };
                resetMenuItem.Click += (s, e) =>
                {
                    // Reset to image center and rotation angle to 0
                    referenceLine.RMouseDownP = new Point(referenceLine.ActualWidth / 2, referenceLine.ActualHeight / 2);
                    referenceLine.Attribute.Angle = 0;
                    referenceLine.PointLen = new Vector();
                    referenceLine.Render();
                };
                MenuItems.Add(resetMenuItem);

            }
            return MenuItems;
        }
    }
    
    
    public class ReferenceLine: DrawingVisualBase<ReferenceLineParam>
    {
        private bool _applyingOptions;

        internal Action? EditProfile { get; set; }
        public Pen Pen { get => Attribute.Pen; set => Attribute.Pen = value; }

        public ReferenceLine() : this(new ReferenceLineParam()) { }

        public ReferenceLine(ReferenceLineParam referenceLineParam)
        {
            Attribute = referenceLineParam;
            Attribute.Pen = new Pen(Attribute.Brush, 1);
            ObserveAttributeChanges((_, _) =>
            {
                if (!_applyingOptions) Render();
            });
        }

        internal void ApplyOptions(ReferenceLineParam options)
        {
            _applyingOptions = true;
            try { Attribute.CopyOptionsFrom(options); }
            finally { _applyingOptions = false; }
        }
        public double Ratio { get; set; } = 1;
        public double ActualWidth { get; set; }
        public double ActualHeight { get; set; }
        internal Rect? VisibleRect { get; set; }
        internal DefalutTextAttribute? Calibration { get; set; }

        public bool IsRMouseDown { get; set; }
        public bool IsLMouseDown { get; set; }

        public Point RMouseDownP
        {
            get => Attribute.PointX == 0 && Attribute.PointY == 0
                ? new Point(ActualWidth / 2, ActualHeight / 2)
                : new Point(Attribute.PointX, Attribute.PointY);
            set
            {
                Attribute.PointX = value.X;
                Attribute.PointY = value.Y;
            }
        }
        public Point LMouseDownP { get; set; }
        public Vector PointLen { get; set; }

        public bool IsLocked { get; set; } = true;
        public ReferenceLineMode Mode { get => Attribute.Mode; set { Attribute.Mode = value; } }

        public override void Render()
        {
            using DrawingContext dc = RenderOpen();
            Pen pen = Attribute.Pen;

            double angle = Attribute.Angle;
            Point CenterPoint = RMouseDownP;

            if (Mode == ReferenceLineMode.ConcentricCircles)
            {
                // 旋转变换
                List<Point> intersectionPoints = ReferenceLine.CalculateIntersectionPoints(ActualHeight, ActualWidth, CenterPoint, angle);

                if (intersectionPoints.Count == 4)
                {
                    dc.DrawLine(pen, intersectionPoints[0], intersectionPoints[1]); // 水平线
                    dc.DrawLine(pen, intersectionPoints[2], intersectionPoints[3]); // 垂直线
                }

                TextAttribute textAttribute = new();
                textAttribute.FontSize = 15 / Ratio;

                double a = 20 / Ratio;
                if (IsRMouseDown || IsLMouseDown)
                {
                    FormattedText formattedRText = new($"({(int)RMouseDownP.X},{(int)RMouseDownP.Y})", CultureInfo.CurrentCulture, textAttribute.FlowDirection, new Typeface(textAttribute.FontFamily, textAttribute.FontStyle, textAttribute.FontWeight, textAttribute.FontStretch), textAttribute.FontSize, textAttribute.Brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                    dc.DrawText(formattedRText, RMouseDownP + new Vector(a, 2 * a));
                }

                FormattedText formattedText = new(angle.ToString("F3") + "°", CultureInfo.CurrentCulture, textAttribute.FlowDirection, new Typeface(textAttribute.FontFamily, textAttribute.FontStyle, textAttribute.FontWeight, textAttribute.FontStretch), textAttribute.FontSize, textAttribute.Brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(formattedText, RMouseDownP + new Vector(a, a));



                int lenc = (int)Math.Sqrt(PointLen.X * PointLen.X + PointLen.Y * PointLen.Y);

                dc.DrawEllipse(Brushes.Transparent, pen, RMouseDownP, lenc, lenc);
                dc.DrawEllipse(Brushes.Transparent, pen, RMouseDownP, lenc + 10, lenc + 10);
                dc.DrawEllipse(Brushes.Transparent, pen, RMouseDownP, lenc + 30, lenc + 30);
                dc.DrawEllipse(Brushes.Transparent, pen, RMouseDownP, lenc + 50, lenc + 50);
                dc.DrawEllipse(Brushes.Transparent, pen, RMouseDownP, lenc + 100, lenc + 100);
                dc.DrawEllipse(Brushes.Transparent, pen, RMouseDownP, lenc + 200, lenc + 200);


                //dc.PushTransform(new RotateTransform(angle, RMouseDownP.X, RMouseDownP.Y));
                FormattedText formattedText1 = new(lenc.ToString("F0"), CultureInfo.CurrentCulture, textAttribute.FlowDirection, new Typeface(textAttribute.FontFamily, textAttribute.FontStyle, textAttribute.FontWeight, textAttribute.FontStretch), textAttribute.FontSize, textAttribute.Brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(formattedText1, RMouseDownP + PointLen);

                FormattedText formattedText2 = new((lenc + 10).ToString("F0"), CultureInfo.CurrentCulture, textAttribute.FlowDirection, new Typeface(textAttribute.FontFamily, textAttribute.FontStyle, textAttribute.FontWeight, textAttribute.FontStretch), textAttribute.FontSize, textAttribute.Brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(formattedText2, RMouseDownP + PointLen);

                FormattedText formattedText3 = new((lenc + 1).ToString("F0"), CultureInfo.CurrentCulture, textAttribute.FlowDirection, new Typeface(textAttribute.FontFamily, textAttribute.FontStyle, textAttribute.FontWeight, textAttribute.FontStretch), textAttribute.FontSize, textAttribute.Brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(formattedText3, RMouseDownP - PointLen);
            }
            else if (Mode == ReferenceLineMode.SimpleCross)
            {

                // 旋转变换
                List<Point> intersectionPoints = ReferenceLine.CalculateIntersectionPoints(ActualHeight, ActualWidth, CenterPoint, angle);

                if (intersectionPoints.Count == 4)
                {
                    dc.DrawLine(pen, intersectionPoints[0], intersectionPoints[1]); // 水平线
                    dc.DrawLine(pen, intersectionPoints[2], intersectionPoints[3]); // 垂直线
                }


                TextAttribute textAttribute = new();
                textAttribute.FontSize = 15 / Ratio;
                double a = 15 / Ratio;
                if (IsRMouseDown || IsLMouseDown)
                {
                    FormattedText formattedRText = new($"({(int)RMouseDownP.X},{(int)RMouseDownP.Y})", CultureInfo.CurrentCulture, textAttribute.FlowDirection, new Typeface(textAttribute.FontFamily, textAttribute.FontStyle, textAttribute.FontWeight, textAttribute.FontStretch), textAttribute.FontSize, textAttribute.Brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                    dc.DrawText(formattedRText, RMouseDownP + new Vector(a, 2 * a));
                }

                FormattedText formattedText = new(angle.ToString("F3") + "°", CultureInfo.CurrentCulture, textAttribute.FlowDirection, new Typeface(textAttribute.FontFamily, textAttribute.FontStyle, textAttribute.FontWeight, textAttribute.FontStretch), textAttribute.FontSize, textAttribute.Brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(formattedText, RMouseDownP + new Vector(a, a));
            }
            else if (Mode == ReferenceLineMode.DoubleCross)
            {
                double angle1 = (angle + 45) * Math.PI / 180.0;
                // 旋转变换
                List<Point> intersectionPoints = ReferenceLine.CalculateIntersectionPoints(ActualHeight, ActualWidth, CenterPoint + new Vector(5 / Ratio * Math.Cos(angle1), 5 / Ratio * Math.Sin(angle1)), angle);

                if (intersectionPoints.Count == 4)
                {
                    dc.DrawLine(pen, intersectionPoints[0], intersectionPoints[1]); // 水平线,
                    dc.DrawLine(pen, intersectionPoints[2], intersectionPoints[3]); // 垂直线
                }
                intersectionPoints = ReferenceLine.CalculateIntersectionPoints(ActualHeight, ActualWidth, CenterPoint - new Vector(5 / Ratio * Math.Cos(angle1), 5/ Ratio * Math.Sin(angle1)), angle);
                if (intersectionPoints.Count == 4)
                {
                    dc.DrawLine(pen, intersectionPoints[0], intersectionPoints[1]); // 水平线,
                    dc.DrawLine(pen, intersectionPoints[2], intersectionPoints[3]); // 垂直线
                }


                TextAttribute textAttribute = new();
                textAttribute.FontSize = 15 / Ratio;
                double a = 15 / Ratio;
                if (IsRMouseDown || IsLMouseDown)
                {
                    FormattedText formattedRText = new($"({(int)RMouseDownP.X},{(int)RMouseDownP.Y})", CultureInfo.CurrentCulture, textAttribute.FlowDirection, new Typeface(textAttribute.FontFamily, textAttribute.FontStyle, textAttribute.FontWeight, textAttribute.FontStretch), textAttribute.FontSize, textAttribute.Brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                    dc.DrawText(formattedRText, RMouseDownP + new Vector(a, 2 * a));
                }


                FormattedText formattedText = new(angle.ToString("F3") + "°", CultureInfo.CurrentCulture, textAttribute.FlowDirection, new Typeface(textAttribute.FontFamily, textAttribute.FontStyle, textAttribute.FontWeight, textAttribute.FontStretch), textAttribute.FontSize, textAttribute.Brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(formattedText, RMouseDownP + new Vector(a, a));
            }
            else if (Mode == ReferenceLineMode.DiagonalCross)
            {
                // 斜十字：在当前角度基础上偏移45°，绘制X形两条对角线
                List<Point> intersectionPoints = ReferenceLine.CalculateIntersectionPoints(ActualHeight, ActualWidth, CenterPoint, angle + 45);
                if (intersectionPoints.Count == 4)
                {
                    dc.DrawLine(pen, intersectionPoints[0], intersectionPoints[1]);
                    dc.DrawLine(pen, intersectionPoints[2], intersectionPoints[3]);
                }

                TextAttribute textAttribute = new();
                textAttribute.FontSize = 15 / Ratio;
                double a = 15 / Ratio;
                if (IsRMouseDown || IsLMouseDown)
                {
                    FormattedText formattedRText = new($"({(int)RMouseDownP.X},{(int)RMouseDownP.Y})", CultureInfo.CurrentCulture, textAttribute.FlowDirection, new Typeface(textAttribute.FontFamily, textAttribute.FontStyle, textAttribute.FontWeight, textAttribute.FontStretch), textAttribute.FontSize, textAttribute.Brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                    dc.DrawText(formattedRText, RMouseDownP + new Vector(a, 2 * a));
                }

                // 仍显示基础角度，便于和其他模式一致
                FormattedText formattedText = new(angle.ToString("F3") + "°", CultureInfo.CurrentCulture, textAttribute.FlowDirection, new Typeface(textAttribute.FontFamily, textAttribute.FontStyle, textAttribute.FontWeight, textAttribute.FontStretch), textAttribute.FontSize, textAttribute.Brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(formattedText, RMouseDownP + new Vector(a, a));
            }
            else if (Mode == ReferenceLineMode.GridLines)
            {
                DrawGridLines(dc, pen);
            }

            if (Attribute.IsMapping)
            {
                Pen mappingPen = new Pen(Brushes.Blue, 1 / Ratio);
                // 1. 计算实际显示的宽和高 (对应 MATLAB: res * mapping)
                double mapWidth = Attribute.MappingW * Attribute.Mapping;
                double mapHeight = Attribute.MappingH * Attribute.Mapping;

                // 只有尺寸有效才绘制
                if (mapWidth > 0 && mapHeight > 0)
                {
                    // 2. 定义矩形
                    // 在 WPF 中，Rect 定义为 (Left, Top, Width, Height)
                    // 对应 MATLAB: [cx - w/2, cy - h/2, w, h]
                    Rect mapRect = new Rect(
                        CenterPoint.X - mapWidth / 2.0,
                        CenterPoint.Y - mapHeight / 2.0,
                        mapWidth,
                        mapHeight);

                    // 3. 应用旋转
                    // 使用 WPF 的变换堆栈。以 CenterPoint 为旋转中心，旋转 Angle 度。
                    // 这样矩形会跟随参考线一起旋转。
                    dc.PushTransform(new RotateTransform(angle, CenterPoint.X, CenterPoint.Y));

                    // 4. 绘制矩形
                    // Fill 为 null (透明)，Pen 使用当前属性定义的画笔
                    // 如果想要像 MATLAB 那样使用虚线，可以创建一个新的 DashStyle Pen，
                    // 但这里为了保持与 ReferenceLine 样式一致，使用了传入的 pen。
                    dc.DrawRectangle(null, mappingPen, mapRect);

                    // (可选) 如果需要绘制矩形尺寸文字，可以在这里添加 DrawText
                    // TextAttribute mapTextAttr = new TextAttribute() { FontSize = 12 / Ratio, Brush = pen.Brush };
                    // FormattedText sizeText = new FormattedText($"{Attribute.MappingW}x{Attribute.MappingH}", ...);
                    // dc.DrawText(sizeText, new Point(mapRect.Left, mapRect.Top - 20 / Ratio));

                    // 5. 恢复变换状态 (非常重要，否则后续绘制会被错误旋转)
                    dc.Pop();
                }
            }



            if (IsLocked && Attribute.IsShowLockedText)
            {
                FormattedText lockText = new(
                    "\uE72E",
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface(new FontFamily("Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                    20 / Ratio,
                    Brushes.Red,
                    VisualTreeHelper.GetDpi(this).PixelsPerDip
                );
                double padding = 8 / Ratio;
                dc.DrawText(lockText, new Point(Math.Max(padding, ActualWidth - lockText.Width - padding), padding));
            }
        }

        private void DrawGridLines(DrawingContext dc, Pen pen)
        {
            Rect visible = VisibleRect ?? new Rect(0, 0, ActualWidth, ActualHeight);
            if (visible.IsEmpty || visible.Width <= 0 || visible.Height <= 0) return;

            // 按原图整数像素取步长，平移只改变可见范围，刻度始终从图像左上角起算。
            double step = Math.Max(1, Math.Floor(40 / Ratio));
            double offset = 4 / Ratio;
            double unitLength = Calibration is { IsUsePhysicalUnit: true } calibration ? calibration.ActualLength : 1;
            TextAttribute style = new();
            Typeface typeface = new(style.FontFamily, style.FontStyle, style.FontWeight, style.FontStretch);
            double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            FormattedText Label(double coordinate) => new((coordinate * unitLength).ToString("F0", CultureInfo.CurrentCulture),
                CultureInfo.CurrentCulture, style.FlowDirection, typeface, 15 / Ratio, style.Brush, pixelsPerDip);

            double nextLabelX = visible.Left;
            for (double y = Math.Ceiling(visible.Top / step) * step; y <= visible.Bottom; y += step)
            {
                dc.DrawLine(pen, new Point(0, y), new Point(ActualWidth, y));
                FormattedText label = Label(y);
                dc.DrawText(label, new Point(visible.Left + offset, y + offset));
                if (y < visible.Top + label.Height)
                    nextLabelX = visible.Left + label.Width + offset;
            }

            for (double x = Math.Ceiling(visible.Left / step) * step; x <= visible.Right; x += step)
            {
                dc.DrawLine(pen, new Point(x, 0), new Point(x, ActualHeight));
                if (x < nextLabelX) continue;
                FormattedText label = Label(x);
                dc.DrawText(label, new Point(x + offset, visible.Top + offset));
                nextLabelX = x + label.Width + offset;
            }
        }

        public static double CalculateAngle(Point point1, Point point2)
        {
            // 计算向量差
            double deltaX = point2.X - point1.X;
            double deltaY = point2.Y - point1.Y;

            // 使用Atan2计算弧度
            double angleInRadians = Math.Atan2(deltaY, deltaX);

            // 将弧度转换为度
            double angleInDegrees = angleInRadians * (180.0 / Math.PI);

            // 标准化角度到[0, 360)范围，如果需要的话
            //if (angleInDegrees < 0) angleInDegrees += 360;

            return angleInDegrees;
        }

        public static Point? GetIntersection(Point p, double angle, Point p1, Point p2)
        {
            // Convert angle to radians
            double angleRad = angle * Math.PI / 180.0;

            // Define the second point for the line from the given point and angle
            Point pAngle = new Point(p.X + Math.Cos(angleRad), p.Y + Math.Sin(angleRad));

            // Calculate the direction vectors
            double dx1 = pAngle.X - p.X;
            double dy1 = pAngle.Y - p.Y;
            double dx2 = p2.X - p1.X;
            double dy2 = p2.Y - p1.Y;

            // Calculate the determinant
            double denom = dx1 * dy2 - dy1 * dx2;

            // Check if lines are parallel
            const double epsilon = 1e-10;
            if (Math.Abs(denom) < epsilon)
            {
                return null;
            }

            // Calculate the intersection point using parameter t
            double t = ((p1.X - p.X) * dy2 - (p1.Y - p.Y) * dx2) / denom;
            double x = p.X + t * dx1;
            double y = p.Y + t * dy1;

            Point intersection = new Point(x, y);

            // Check if the intersection point lies on the segment p1-p2
            if (!IsBetween(p1, p2, intersection))
            {
                return null;
            }

            return intersection;
        }

        private static bool IsBetween(Point p1, Point p2, Point p)
        {
            const double epsilon = 1e-10;
            return (Math.Min(p1.X, p2.X) - epsilon <= p.X && p.X <= Math.Max(p1.X, p2.X) + epsilon) &&
                   (Math.Min(p1.Y, p2.Y) - epsilon <= p.Y && p.Y <= Math.Max(p1.Y, p2.Y) + epsilon);
        }

        public static List<Point> CalculateIntersectionPoints(double width, double height, Point point, double angle)
        {
            List<Point> points = new();
            if (GetIntersection(point, angle, new Point(0, 0), new Point(0, width)) is Point point1)
                points.Add(point1);
            if (GetIntersection(point, angle, new Point(0, width), new Point(height, width)) is Point point2)
                points.Add(point2);
            if (GetIntersection(point, angle, new Point(height, width), new Point(height, 0)) is Point point3)
                points.Add(point3);
            if (GetIntersection(point, angle, new Point(height, 0), new Point(0, 0)) is Point point4)
                points.Add(point4);


            if (GetIntersection(point, angle + 90, new Point(0, 0), new Point(0, width)) is Point point5)
                points.Add(point5);
            if (GetIntersection(point, angle + 90, new Point(0, width), new Point(height, width)) is Point point6)
                points.Add(point6);
            if (GetIntersection(point, angle + 90, new Point(height, width), new Point(height, 0)) is Point point7)
                points.Add(point7);
            if (GetIntersection(point, angle + 90, new Point(height, 0), new Point(0, 0)) is Point point8)
                points.Add(point8);

            points = points.Distinct().ToList();
            return points;
        }

    }

    public class ReferenceLineParam:BaseProperties
    {
        public bool IsShowLockedText { get => _IsShowLockedText; set { _IsShowLockedText = value; OnPropertyChanged(); } }
        private bool _IsShowLockedText = true;


        [Browsable(false),JsonIgnore]
        public Pen Pen { get => _Pen; set { _Pen = value; OnPropertyChanged(); } }
        private Pen _Pen;

        [DisplayName("模式")]
        public ReferenceLineMode Mode
        {
            get => _Mode;
            set
            {
                _Mode = Enum.IsDefined(value) ? value : ReferenceLineMode.SimpleCross;
                OnPropertyChanged();
            }
        }
        private ReferenceLineMode _Mode = ReferenceLineMode.SimpleCross;

        [DisplayName("颜色"), JsonIgnore]
        public Brush Brush { get => _Brush; set { _Brush = value; OnPropertyChanged();  if (Pen!=null) Pen.Brush = value; } }
        private Brush _Brush = Brushes.Red;

        [Browsable(false), JsonProperty("Color", NullValueHandling = NullValueHandling.Ignore)]
        private string? SerializedColor
        {
            get => (Brush as SolidColorBrush)?.Color.ToString(CultureInfo.InvariantCulture);
            set
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                try
                {
                    if (ColorConverter.ConvertFromString(value) is Color color)
                        Brush = new SolidColorBrush(color);
                }
                catch (FormatException) { }
            }
        }

        [DisplayName("线宽")]
        public double LineWidth { get => _LineWidth; set { _LineWidth = value; OnPropertyChanged(); } }
        private double _LineWidth = 1.0;

        [DisplayName("角度")]
        public double Angle { get => _Angle; set { _Angle = value; OnPropertyChanged(); } }
        private double _Angle;

        [DisplayName("中心点X")]
        public double PointX { get => _PointX; set { _PointX = value; OnPropertyChanged(); } }
        private double _PointX;

        [DisplayName("中心点Y")]
        public double PointY { get => _PointY; set { _PointY = value; OnPropertyChanged(); } }
        private double _PointY;


        [Category("Mapping"), DisplayName("IsMapping")]
        public bool IsMapping { get => _IsMapping; set { _IsMapping = value; OnPropertyChanged(); } }
        private bool _IsMapping;

        [Category("Mapping"),DisplayName("Mapping"), PropertyVisibility(nameof(IsMapping))]
        public double Mapping { get => _Mapping; set { _Mapping = value; OnPropertyChanged(); } }
        private double _Mapping = 4;
        [Category("Mapping"), DisplayName("MappingW"), PropertyVisibility(nameof(IsMapping))]
        public double MappingW { get => _MappingW; set { _MappingW = value; OnPropertyChanged(); } }
        private double _MappingW = 2436.0;
        [Category("Mapping"), DisplayName("MappingH"), PropertyVisibility(nameof(IsMapping))]
        public double MappingH { get => _MappingH; set { _MappingH = value; OnPropertyChanged(); } }
        private double _MappingH = 1080.0;

        internal void CopyOptionsFrom(ReferenceLineParam source)
        {
            Id = source.Id;
            Name = source.Name;
            IsShowLockedText = source.IsShowLockedText;
            Mode = source.Mode;
            Brush = source.Brush.IsFrozen ? source.Brush : source.Brush.CloneCurrentValue();
            LineWidth = source.LineWidth;
            Angle = source.Angle;
            PointX = source.PointX;
            PointY = source.PointY;
            IsMapping = source.IsMapping;
            Mapping = source.Mapping;
            MappingW = source.MappingW;
            MappingH = source.MappingH;
        }

        internal bool HasValidGeometry() => double.IsFinite(LineWidth) && LineWidth >= 0
            && double.IsFinite(Angle) && double.IsFinite(PointX) && double.IsFinite(PointY)
            && double.IsFinite(Mapping) && double.IsFinite(MappingW) && double.IsFinite(MappingH)
            && (!IsMapping || double.IsFinite(Mapping * MappingW) && double.IsFinite(Mapping * MappingH));
    }


    // The visual is a local draft. Publish the whole group only on confirmation.
    [ConfigSection("referenceLine")]
    internal sealed class ReferenceLinePreferences : ColorVision.Common.MVVM.ViewModelBase
    {
        private ReferenceLineParam _options = new();
        public ReferenceLineParam Options
        {
            get => _options;
            set => SetProperty(ref _options, value?.HasValidGeometry() == true ? value : new());
        }
    }

    public class ToolReferenceLine : IEditorToggleToolBase, IDisposable
    {
        public const string ProfileToolId = "reference-line";

        private static readonly string[] OptionProperties =
        [
            nameof(ReferenceLineParam.Mode), nameof(ReferenceLineParam.Brush), nameof(ReferenceLineParam.LineWidth),
            nameof(ReferenceLineParam.Angle), nameof(ReferenceLineParam.PointX), nameof(ReferenceLineParam.PointY),
            nameof(ReferenceLineParam.IsShowLockedText), nameof(ReferenceLineParam.IsMapping),
            nameof(ReferenceLineParam.Mapping), nameof(ReferenceLineParam.MappingW), nameof(ReferenceLineParam.MappingH)
        ];

        private Zoombox ZoomboxSub => EditorContext.Zoombox;
        private DrawCanvas Image => EditorContext.DrawCanvas;
        private Matrix _overlayMatrix;
        private Size _overlayViewport;
        private readonly ImageView? _profileView;
        private readonly IDisposable? _settingsRegistration;
        private ReferenceLine? _referenceLine;
        private ReferenceLinePreferences? _preferences;
        private int _configurationRevision;
        private bool _disposed;

        public DrawEditorContext EditorContext { get; set; }


        public ToolReferenceLine(DrawEditorContext editorContext)
        {
            EditorContext = editorContext;
            ToolBarLocal = ToolBarLocal.Top;
            Order = 550;
            Icon = IEditorToolFactory.TryFindResource("ConcentricCirclesDrawImg");
        }

        public ToolReferenceLine(DrawEditorContext drawContext, EditorContext editorContext) : this(drawContext)
        {
            _profileView = editorContext.ImageView;
            _profileView.ConfigurationCodeChanged += ConfigurationCodeChanged;
            _settingsRegistration = _profileView.RegisterSettingsProvider(GetSettingsEntries);
        }

        public ReferenceLine ReferenceLine
        {
            get => _referenceLine ??= CreateReferenceLine();
            set
            {
                ArgumentNullException.ThrowIfNull(value);
                if (ReferenceEquals(value, _referenceLine)) return;
                if (_referenceLine != null && _profileView != null) _referenceLine.EditProfile = null;
                _referenceLine = value;
                if (_profileView != null && !_disposed) value.EditProfile = OpenOptionsEditor;
            }
        }

        private ReferenceLine CreateReferenceLine()
        {
            var line = new ReferenceLine();
            if (_profileView != null && !_disposed)
            {
                line.ApplyOptions(ReadProfileOptions());
                line.EditProfile = OpenOptionsEditor;
            }
            return line;
        }

        private IEnumerable<ImageViewSettingsEntry> GetSettingsEntries()
        {
            string? code = _profileView!.ConfigurationCode;
            int revision = _configurationRevision;
            List<ImageSettingsAction> actions =
            [new(Resources.Draw_Edit, () =>
            {
                EnsureCurrentConfiguration(revision);
                OpenOptionsEditor();
            })];
            actions.Add(new(SettingsText.RestoreDefaults, () =>
            {
                EnsureCurrentConfiguration(revision);
                _profileView.Preferences.ResetProfile<ReferenceLinePreferences>();
                if (code != null) ImageViewPreferences.Flush();
            }));
            actions.Add(new(SettingsText.SetAsDefault, () =>
            {
                EnsureCurrentConfiguration(revision);
                var options = new ReferenceLineParam();
                options.CopyOptionsFrom(ReferenceLine.Attribute);
                if (!options.HasValidGeometry()) throw new InvalidOperationException(SettingsText.ReferenceLineInvalidGeometry);
                _profileView.Preferences.Global<ReferenceLinePreferences>().Options = options;
                ImageViewPreferences.Flush();
            }));

            return [new ImageViewSettingsEntry(SettingsText.ReferenceLine, SettingsText.ReferenceLine, ReferenceLine.Attribute)
            {
                Id = ProfileToolId,
                OwnerId = "ImageEditor",
                CategoryId = "view.reference-line",
                Scope = ImageSettingsScope.CurrentView,
                Order = 12,
                IsReadOnly = true,
                Description = GetDestination(code),
                PropertyNames = OptionProperties,
                Actions = actions,
            }];
        }

        private static string GetDestination(string? code) => code == null
            ? SettingsText.ViewOnly
            : string.Format(CultureInfo.CurrentCulture, SettingsText.ReferenceLineSaveProfile, code);

        private void OpenOptionsEditor()
        {
            Window? owner = Application.Current?.GetActiveWindow();
            var window = CreateOptionsEditor();
            if (owner?.IsVisible == true)
            {
                window.Owner = owner;
                window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            window.ShowDialog();
        }

        internal PropertyEditorWindow CreateOptionsEditor()
        {
            ImageView view = _profileView ?? throw new InvalidOperationException(SettingsText.Unavailable);
            string? code = view.ConfigurationCode;
            int revision = _configurationRevision;
            IConfigService? config = ConfigService.Instance;
            var options = new ReferenceLineParam();
            options.CopyOptionsFrom(ReferenceLine.Attribute);
            var window = new PropertyEditorWindow(options, PropertyEditorEditMode.Transactional)
            {
                Title = $"{SettingsText.ReferenceLine} · {GetDestination(code)}",
            };
            window.ConfigureResetToDefaults(SettingsText.RestoreDefaults, () => view.Preferences.Global<ReferenceLinePreferences>().Options);

            window.Submitting += (_, args) =>
            {
                if (_disposed || revision != _configurationRevision || !ReferenceEquals(config, ConfigService.Instance))
                {
                    args.Cancel = true;
                    args.ErrorMessage = SettingsText.ConfigChanged;
                    return;
                }

                var draft = (ReferenceLineParam)window.EditConfig;
                if (!draft.HasValidGeometry())
                {
                    args.Cancel = true;
                    args.ErrorMessage = SettingsText.ReferenceLineInvalidGeometry;
                    return;
                }

                try
                {
                    var selected = new ReferenceLineParam();
                    selected.CopyOptionsFrom(draft);
                    view.Preferences.Profile<ReferenceLinePreferences>().Options = selected;
                    if (code != null) ImageViewPreferences.Flush();
                }
                catch (Exception error)
                {
                    args.Cancel = true;
                    args.ErrorMessage = error.Message;
                }
            };
            return window;
        }

        private void EnsureCurrentConfiguration(int revision)
        {
            if (_disposed || revision != _configurationRevision)
                throw new InvalidOperationException(SettingsText.ConfigChanged);
        }

        private void ConfigurationCodeChanged(object? sender, EventArgs e)
        {
            _configurationRevision++;
            // The host normally assigns the camera profile immediately after creating the view.
            // An unused reference line can read that profile directly on first access.
            if (_referenceLine != null) ApplyProfileOptions(ReadProfileOptions());
        }

        private ReferenceLineParam ReadProfileOptions()
        {
            if (_preferences != null) _preferences.PropertyChanged -= ProfileChanged;
            _preferences = _profileView!.Preferences.Profile<ReferenceLinePreferences>();
            _preferences.PropertyChanged += ProfileChanged;
            return _preferences.Options;
        }

        private void ProfileChanged(object? sender, PropertyChangedEventArgs args)
            => ApplyProfileOptions(_preferences!.Options);

        private void ApplyProfileOptions(ReferenceLineParam options)
        {
            ReferenceLine.ApplyOptions(options);
            // Stop applying a drag begun under the previous effective settings.
            ReferenceLine.IsLMouseDown = false;
            ReferenceLine.IsRMouseDown = false;
            ReferenceLine.PointLen = new Vector();
            RefreshOverlay();
        }

        public override bool IsChecked
        {
            get => _IsChecked; set
            {
                if (_IsChecked == value) return;
                _IsChecked = value;

                if (value)
                {
                    ReferenceLine.PointLen = new Vector();
                    RefreshOverlay();
                    Image.MouseMove += MouseMove;
                    Image.PreviewMouseLeftButtonDown += PreviewMouseLeftButtonDown;
                    Image.PreviewMouseUp += PreviewMouseUp;
                    ZoomboxSub.LayoutUpdated += OnViewportChanged;
                    ZoomboxSub.ContentMatrixChanged += OnViewportChanged;
                    EditorContext.Calibration.PropertyChanged += OnCalibrationChanged;
                }
                else
                {
                    DrawVisualImageControl(false);
                    Image.MouseMove -= MouseMove;
                    Image.PreviewMouseLeftButtonDown -= PreviewMouseLeftButtonDown;
                    Image.PreviewMouseUp -= PreviewMouseUp;
                    ZoomboxSub.LayoutUpdated -= OnViewportChanged;
                    ZoomboxSub.ContentMatrixChanged -= OnViewportChanged;
                    EditorContext.Calibration.PropertyChanged -= OnCalibrationChanged;
                    ReferenceLine.IsRMouseDown = false;
                    ReferenceLine.IsLMouseDown = false;
                }
                OnPropertyChanged();
            }
        }

        private void OnViewportChanged(object? sender, EventArgs e) => RefreshOverlay(force: false);

        private void OnCalibrationChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (ReferenceLine.Mode == ReferenceLineMode.GridLines) RefreshOverlay();
        }

        private void RefreshOverlay(bool force = true)
        {
            if (!IsChecked || !Image.HasImage) return;

            Matrix matrix = ZoomboxSub.ContentMatrix;
            if (!force && _overlayMatrix == matrix && _overlayViewport == ZoomboxSub.RenderSize
                && ReferenceLine.ActualWidth == Image.ActualWidth
                && ReferenceLine.ActualHeight == Image.ActualHeight && Image.ContainsVisual(ReferenceLine))
                return;

            _overlayMatrix = matrix;
            _overlayViewport = ZoomboxSub.RenderSize;
            UpdateReferenceLineView(matrix);
            DrawVisualImageControl(true);
        }

        private void UpdateReferenceLineView(Matrix matrix)
        {
            double ratio = Math.Max(matrix.M11, 0.0001);
            ReferenceLine.Ratio = ratio;
            ReferenceLine.ActualWidth = Image.ActualWidth;
            ReferenceLine.ActualHeight = Image.ActualHeight;
            ReferenceLine.Calibration = EditorContext.Calibration;
            ReferenceLine.VisibleRect = Rect.Empty;
            if (matrix.HasInverse)
            {
                matrix.Invert();
                Rect viewport = Rect.Transform(new Rect(_overlayViewport), matrix);
                ReferenceLine.VisibleRect = Rect.Intersect(viewport, new Rect(Image.RenderSize));
            }
            // Assign the pen last. Its property change renders the updated view once.
            ReferenceLine.Attribute.Pen = new Pen(ReferenceLine.Attribute.Brush, ReferenceLine.Attribute.LineWidth / ratio);
        }

        /// <summary>
        /// Handles mouse left button down event.
        /// - Left-click: Sets the center point of the reference line
        /// - Ctrl+Left-click: Sets rotation angle (drag to rotate)
        /// </summary>
        private void PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (ReferenceLine.IsLocked) return;

            // Check if Ctrl key is pressed for rotation mode
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
            {
                // Ctrl+Left-click for rotation
                ReferenceLine.LMouseDownP = Mouse.GetPosition(Image);
                ReferenceLine.IsLMouseDown = true;
                ReferenceLine.PointLen = ReferenceLine.LMouseDownP - ReferenceLine.RMouseDownP;
                ReferenceLine.Attribute.Angle = ReferenceLine.CalculateAngle(ReferenceLine.RMouseDownP, ReferenceLine.RMouseDownP + ReferenceLine.PointLen);
                ReferenceLine.Render();
            }
            else
            {
                // Normal left-click for setting center point
                ReferenceLine.RMouseDownP = Mouse.GetPosition(Image);
                ReferenceLine.IsRMouseDown = true;
                ReferenceLine.Render();
            }
        }




        private void PreviewMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (ReferenceLine.IsLocked) return;

            ReferenceLine.IsRMouseDown = false;
            ReferenceLine.IsLMouseDown = false;
            ReferenceLine.Render();
        }





        /// <summary>
        /// Handles mouse move event to update reference line position/rotation while dragging
        /// - During normal left-click drag: Updates center point
        /// - During Ctrl+Left-click drag: Updates rotation angle
        /// </summary>
        private void MouseMove(object sender, MouseEventArgs e)
        {
            if (IsChecked && !ReferenceLine.IsLocked && (ReferenceLine.IsRMouseDown || ReferenceLine.IsLMouseDown))
            {
                if (ReferenceLine.IsRMouseDown)
                {
                    ReferenceLine.RMouseDownP = e.GetPosition(Image);
                }
                if (ReferenceLine.IsLMouseDown)
                {
                    ReferenceLine.LMouseDownP = e.GetPosition(Image);
                    ReferenceLine.PointLen = ReferenceLine.LMouseDownP - ReferenceLine.RMouseDownP;
                    ReferenceLine.Attribute.Angle = ReferenceLine.CalculateAngle(ReferenceLine.RMouseDownP, ReferenceLine.RMouseDownP + ReferenceLine.PointLen);
                }
                ReferenceLine.Render();
            }
        }


        private bool _IsChecked;

        public void DrawVisualImageControl(bool Control)
        {
            if (Control)
            {
                if (!Image.ContainsVisual(ReferenceLine))
                    Image.AddOverlayVisual(ReferenceLine);
            }
            else
            {
                if (Image.ContainsVisual(ReferenceLine))
                    Image.RemoveOverlayVisual(ReferenceLine);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_profileView != null)
            {
                _profileView.ConfigurationCodeChanged -= ConfigurationCodeChanged;
                if (_preferences != null) _preferences.PropertyChanged -= ProfileChanged;
                if (_referenceLine != null) _referenceLine.EditProfile = null;
            }
            _settingsRegistration?.Dispose();
            IsChecked = false;
            GC.SuppressFinalize(this);
        }

    }
}
