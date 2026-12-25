using ProjectARVRPro.Process.MTF;
using System.Windows;
using System.Windows.Media;

namespace ProjectARVRPro.Process;

// Illustrations only. Neither the acquisition template nor a customer image is opened by the picker.
internal static class ProcessReferenceImage
{
    public static DrawingImage? Create(string type, bool marked, CustomMTFConfig? custom = null)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            var field = new Rect(0, 0, 320, 200);
            var dark = new SolidColorBrush(Color.FromRgb(12, 17, 26));
            var edge = new Pen(Brushes.DeepSkyBlue, 2.5);
            var amber = new Pen(Brushes.Orange, 3);
            var ink = new Pen(new SolidColorBrush(Color.FromRgb(0, 97, 178)), 3);
            dc.DrawRectangle(dark, null, field);
            void Line(Pen pen, double x, double y, double u, double v) => dc.DrawLine(pen, new(x, y), new(u, v));
            void Cross(Pen pen, double x, double y, double size)
            {
                Line(pen, x - size, y, x + size, y);
                Line(pen, x, y - size, x, y + size);
            }
            void Sample(double x, double y, double radius, Pen pen)
            {
                if (marked) dc.DrawEllipse(null, pen, new(x, y), radius, radius);
            }
            void Points(int columns, int rows, Rect area, Pen pen, double radius)
            {
                for (int row = 0; row < rows; row++)
                    for (int col = 0; col < columns; col++)
                        Sample(area.X + col * area.Width / (columns - 1), area.Y + row * area.Height / (rows - 1), radius, pen);
            }
            void Stripes(Rect box, bool horizontal)
            {
                dc.DrawRectangle(Brushes.WhiteSmoke, null, box);
                double step = (horizontal ? box.Height : box.Width) / 7;
                for (int i = 1; i < 7; i += 2)
                    dc.DrawRectangle(dark, null, horizontal ? new(box.X, box.Y + step * i, box.Width, step)
                        : new(box.X + step * i, box.Y, step, box.Height));
            }
            void FourPart(double x, double y)
            {
                for (int i = 0; i < 4; i++)
                    Stripes(new(x - 14 + i % 2 * 15, y - 14 + i / 2 * 15, 13, 13), i is 0 or 3);
                if (marked) dc.DrawRectangle(null, edge, new(x - 16, y - 16, 32, 32));
            }
            void Diagonals(double fraction)
            {
                foreach (int dx in new[] { -1, 1 })
                    foreach (int dy in new[] { -1, 1 })
                        FourPart(160 + dx * fraction * 160, 100 + dy * fraction * 96);
            }
            switch (type)
            {
                case "DistortionProcess":
                    for (int row = 0; row < 5; row++)
                        for (int col = 0; col < 7; col++)
                        {
                            var p = new Point(160 + (col - 3) * 43, 100 + (row - 2) * 38);
                            dc.DrawEllipse(Brushes.White, null, p, 4, 4);
                            if (col % 3 == 0 && row % 2 == 0) Sample(p.X, p.Y, 9, amber);
                        }
                    if (marked)
                    {
                        dc.DrawRectangle(null, edge, new(31, 24, 258, 152));
                        Line(edge, 160, 24, 160, 176);
                        Line(edge, 31, 100, 289, 100);
                    }
                    break;
                case "OpticCenterProcess":
                case "OpticCenterLuxProcess":
                    Cross(new Pen(Brushes.White, 5), 181, 86, 62);
                    if (marked)
                    {
                        Line(edge, 160, 14, 160, 186);
                        Line(edge, 24, 100, 296, 100);
                        Line(amber, 160, 100, 181, 86);
                        Sample(181, 86, 10, amber);
                    }
                    break;
                case "FieldOfViewCrossProcess":
                    var boundary = new Rect(24, 24, 272, 152);
                    dc.DrawRectangle(Brushes.WhiteSmoke, marked ? edge : null, boundary);
                    Cross(new Pen(dark, 9), 160, 100, 48);
                    Points(2, 2, boundary, ink, 7);
                    Sample(160, 100, 16, amber);
                    break;
                case "FieldOfViewProcess":
                case "White51Process":
                    dc.DrawRectangle(Brushes.WhiteSmoke, null, new(24, 24, 272, 152));
                    if (marked)
                    {
                        dc.DrawRectangle(null, edge, new(24, 24, 272, 152));
                        Line(ink, 24, 100, 296, 100);
                        Line(ink, 160, 24, 160, 176);
                        Line(amber, 24, 24, 296, 176);
                        Line(amber, 24, 176, 296, 24);
                    }
                    break;
                case "WhiteFrameChromaticAberrationProcess":
                    dc.DrawRectangle(null, new Pen(Brushes.White, 20), new(40, 32, 240, 136));
                    if (marked)
                        foreach (int x in new[] { 30, 290 })
                        {
                            Line(new Pen(Brushes.Red, 4), x - 3, 58, x - 3, 142);
                            Line(new Pen(Brushes.DodgerBlue, 4), x + 3, 58, x + 3, 142);
                        }
                    break;
                case "LineGhostProcess":
                    dc.DrawRectangle(Brushes.White, null, new(152, 46, 16, 16));
                    dc.DrawEllipse(Brushes.White, null, new(160, 146), 8, 8);
                    foreach (var (x, y) in new[] { (44, 54), (276, 54), (160, 100), (44, 146), (276, 146) })
                    {
                        Line(new Pen(Brushes.White, 3), x, y - 15, x, y + 15);
                        if (!marked) continue;
                        dc.DrawRectangle(null, edge, new(x - 15, y - 20, 30, 40));
                        Line(amber, x + 6, y - 14, x + 6, y + 14);
                    }
                    break;
                case "RgbCrossProcess":
                case "TrailingWidthProcess":
                    for (int y = 38; y <= 162; y += 62)
                        for (int x = 62; x <= 258; x += 98)
                        {
                            if (type == "RgbCrossProcess")
                            {
                                Cross(new Pen(Brushes.White, 7), x, y, 21);
                                if (marked)
                                {
                                    Cross(new Pen(Brushes.OrangeRed, 2), x - 4, y - 4, 19);
                                    Cross(edge, x + 4, y + 4, 19);
                                }
                            }
                            else
                            {
                                dc.DrawRectangle(Brushes.White, null, new(x - 16, y - 16, 32, 32));
                                if (marked)
                                    foreach (int s in new[] { -1, 1 })
                                    {
                                        Line(amber, x + s * 19, y - 10, x + s * 19, y + 10);
                                        Line(ink, x + s * 13, y - 10, x + s * 13, y + 10);
                                        Line(amber, x - 10, y + s * 19, x + 10, y + s * 19);
                                        Line(ink, x - 10, y + s * 13, x + 10, y + s * 13);
                                    }
                            }
                        }
                    break;
                case "RingGhostProcess":
                    foreach (var (radius, brush) in new[] { (79, Brushes.White), (56, Brushes.DimGray), (34, Brushes.DarkSlateGray) })
                    {
                        dc.DrawEllipse(null, new Pen(brush, 9), new(160, 100), radius, radius);
                        Sample(160, 100, radius + 6, radius == 79 ? edge : amber);
                    }
                    break;
                case "ChessboardProcess":
                case "ChessboardDynamicProcess":
                    for (int row = 0; row < 4; row++)
                        for (int col = 0; col < 4; col++)
                        {
                            bool bright = (col + row) % 2 == 0;
                            var cell = new Rect(72 + col * 44, 12 + row * 44, 44, 44);
                            dc.DrawRectangle(bright ? Brushes.WhiteSmoke : Brushes.Black, null, cell);
                            Sample(cell.X + 22, cell.Y + 22, 9, bright ? ink : amber);
                        }
                    break;
                case "MTFProcess":
                case "MTFHProcess":
                case "MTFVProcess":
                case "MTFH048Process":
                case "MTFV048Process":
                case "MTFH07Process":
                case "MTFV07Process":
                    // 048 names the measurement axis, perpendicular to the stripes.
                    Stripes(field, horizontal: type is "MTFV048Process" or "MTFHProcess" or "MTFH07Process" or "MTFProcess");
                    if (marked)
                    {
                        dc.DrawRectangle(null, amber, new(146, 86, 28, 28));
                        double[] fields = type switch
                        {
                            "MTFH07Process" or "MTFV07Process" => [.7],
                            "MTFH048Process" or "MTFV048Process" => [.4, .8],
                            _ => [.5, .8]
                        };
                        foreach (double f in fields)
                            foreach (int dx in new[] { -1, 1 })
                                foreach (int dy in new[] { -1, 1 })
                                    dc.DrawRectangle(null, amber, new(146 + dx * 160 * f, 86 + dy * 100 * f, 28, 28));
                    }
                    break;
                case "MTFHVProcess":
                case "MTFHV048Process":
                case "MTFHV058Process":
                    FourPart(160, 100);
                    if (type == "MTFHVProcess") { Diagonals(.3); Diagonals(.6); }
                    else Diagonals(type == "MTFHV048Process" ? .4 : .5);
                    Diagonals(.8);
                    break;
                case nameof(CustomMTFProcess):
                    custom ??= new CustomMTFConfig();
                    foreach (var point in custom.Points())
                    {
                        double radius = (double)point.Field.Radius;
                        double x = 160 + point.X * radius * 142, y = 100 + point.Y * radius * 82;
                        if (custom.Direction == "HV")
                            FourPart(x, y);
                        else
                            Stripes(new(x - 13, y - 13, 26, 26), horizontal: custom.Direction == "H");
                        if (marked && custom.Direction != "HV")
                            dc.DrawRectangle(null, amber, new(x - 15, y - 15, 30, 30));
                    }
                    break;
                case "MTFHV0478_5Process":
                    FourPart(160, 100);
                    foreach (int s in new[] { -1, 1 })
                    {
                        FourPart(160 + s * 64, 100);
                        FourPart(160, 100 + s * 40);
                        FourPart(160 + s * 112, 100);
                    }
                    Diagonals(.85);
                    break;
                case "VRMtfPartitionProcess":
                    Stripes(field, true);
                    Points(11, 11, new(75, 15, 170, 170), amber, 2);
                    foreach (int r in new[] { 23, 46, 69, 92 }) Sample(160, 100, r, edge);
                    break;
                case "StrayLightProcess":
                    dc.DrawRectangle(Brushes.White, null, new(125, 65, 70, 70));
                    Sample(160, 100, 14, ink);
                    Points(2, 2, new(46, 36, 228, 128), amber, 12);
                    break;
                case "BlackProcess":
                case "BlackLuminanceProcess":
                case "PoiDynamicProcess":
                case "LuminanceChromaticityProcess":
                case "White255Process":
                    bool black = type is "BlackProcess" or "BlackLuminanceProcess";
                    dc.DrawRectangle(black ? Brushes.Black : Brushes.WhiteSmoke, null, field);
                    Points(3, 3, new(48, 32, 224, 136), black ? edge : ink, 11);
                    Sample(160, 100, 16, amber);
                    break;
                case "LuminanceChromaticityYWProcess":
                    dc.DrawRectangle(Brushes.WhiteSmoke, null, field);
                    Points(12, 7, new(18, 28, 284, 144), ink, 4);
                    Points(8, 7, new(70, 28, 180, 144), amber, 8);
                    break;
                case "DetectScreenDefectsProcess":
                case "AOIProcess":
                case "DemuraAoiProcess":
                case "DemuraProcess":
                    dc.DrawRectangle(new LinearGradientBrush(Colors.DimGray, Colors.LightGray, 25), null, field);
                    if (type == "DemuraProcess")
                    {
                        if (marked) dc.DrawRectangle(Brushes.DarkGray, null, new(160, 0, 160, 200));
                        break;
                    }
                    foreach (var p in new Point[] { new(56, 75), new(220, 132), new(258, 48) })
                    {
                        dc.DrawEllipse(p.Y == 132 ? Brushes.Black : Brushes.White, null, p, 4, 4);
                        if (marked) dc.DrawRectangle(null, amber, new(p.X - 14, p.Y - 14, 28, 28));
                    }
                    break;
                default:
                    return null;
            }
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }
}
