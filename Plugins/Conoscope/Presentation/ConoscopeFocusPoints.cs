using ColorVision.Engine.Media;
using ColorVision.Engine.Services.Devices.Spectrum.Views;
using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ColorVision.ImageEditor.Draw;
using ColorVision.UI;
using Conoscope.Analysis;
using Conoscope.ApplicationServices.Analysis;
using Conoscope.Core;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;

namespace Conoscope.Presentation;

// One per document. Borrow channels only for the duration of a read, never across a dialog.
internal sealed class ConoscopeFocusPoints(ConoscopeImageHost host, ConoscopeViewport viewport, Func<FocusPointSampler> createSampler)
{
    internal bool TryCapture(string slotName, out MeasurementCapture capture, out string? errorMessage)
        => createSampler().TryCapture(slotName, host.FocusCircles.Select(ToFocusRegion), out capture, out errorMessage);

    private static FocusPointRegion ToFocusRegion(DVCircleText circle) => new(
        ResolveFocusCircleName(circle), circle.Attribute.Center, Math.Max(circle.Attribute.Radius, ConoscopeImageHost.MinimumFocusCircleRadius));

    internal string Describe(DVCircleText circle)
    {
        var sampler = createSampler();
        var region = ToFocusRegion(circle);
        var angles = sampler.GetAngles(region);
        string info = string.Format(Properties.Resources.Conoscope_FocusPointInfo, region.Name, angles.Azimuth, angles.Polar, region.RadiusPixels, angles.Radius);
        if (sampler.TryAverage(region, out var average, out int sampleCount))
            info += $"  N {sampleCount}  Y {average.Y:F3}";

        return info;
    }

    internal void Edit(DVCircleText circle)
    {
        var geometry = viewport.Source;
        ConoscopeView.FocusPointPolarEditModel editModel = new(
            circle, viewport.Center, viewport.Radius, viewport.PixelsPerDegree, geometry.MaxAngle);

        PropertyEditorWindow editorWindow = new(editModel)
        {
            Owner = Window.GetWindow(host),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Title = Properties.Resources.TitleFocusPointPolarEditor
        };
        editorWindow.Submitted += (_, _) =>
        {
            if (!viewport.HasImage || geometry != viewport.Source || !host.FocusCircles.Contains(circle))
            {
                MessageBox.Show(Properties.Resources.MeasurementSelectionChanged, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            editModel.ApplyTo(circle);
            host.ConstrainFocusCircleToBoundary(circle);
            host.RefreshFocusCircleSelection();
        };
        editorWindow.ShowDialog();
    }

    internal void Calculate(IReadOnlyList<DVCircleText> circles)
    {
        var sampler = createSampler();
        if (!sampler.IsReady)
        {
            MessageBox.Show(Properties.Resources.MsgFocusPointNotReady, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (circles.Count == 0)
        {
            MessageBox.Show(Properties.Resources.MsgDrawFocusPointsFirst, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ObservableCollection<PoiResultCIExyuvData> results = new();
        List<string> failedCircles = new();

        foreach (DVCircleText circle in circles.Where(static item => item != null).Distinct())
        {
            if (!sampler.TryMeasure(ToFocusRegion(circle), out var point, out int sampleCount, out string? errorMessage))
            {
                if (!string.IsNullOrWhiteSpace(errorMessage)) failedCircles.Add(errorMessage);
                continue;
            }

            PoiResultCIExyuvData result = CreateFocusPointResult(circle, point);
            results.Add(result);
            string yuv = CompositeFormatCache.Format(Properties.Resources.FocusPointYUV, result.Y.ToString("F3"), result.u.ToString("F4"), result.v.ToString("F4"));
            circle.Attribute.Msg = $"{yuv}  R:{point.RadiusDegrees:F2}°  N:{sampleCount}";
        }

        if (results.Count == 0)
        {
            string message = failedCircles.Count > 0 ? string.Join(Environment.NewLine, failedCircles) : Properties.Resources.MsgNoFocusPointPixelsCalc;
            MessageBox.Show(message, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        WindowCVCIE cieResultWindow = new(results)
        {
            Owner = Window.GetWindow(host)
        };
        cieResultWindow.Show();
        cieResultWindow.Activate();

        if (failedCircles.Count > 0)
        {
            MessageBox.Show(string.Join(Environment.NewLine, failedCircles), Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private static PoiResultCIExyuvData CreateFocusPointResult(DVCircleText circle, MeasurementPoint point)
    {
        ImageMeasurement measurement = point.Measurement;
        ConoscopeChromaticity chromaticity = measurement.Chromaticity;
        double dominantWave = ColorimetryHelper.CalculateDominantWavelength(chromaticity.x, chromaticity.y);
        return new PoiResultCIExyuvData
        {
            Point = new PoiPoint
            {
                Name = point.Name,
                PixelX = (int)Math.Round(circle.Attribute.Center.X),
                PixelY = (int)Math.Round(circle.Attribute.Center.Y),
                PointType = PoiShape.Circle,
                Width = (int)Math.Round(circle.Attribute.Radius * 2),
                Height = (int)Math.Round(circle.Attribute.RadiusY * 2)
            },
            X = measurement.X,
            Y = measurement.Y,
            Z = measurement.Z,
            x = chromaticity.x,
            y = chromaticity.y,
            u = chromaticity.u,
            v = chromaticity.v,
            CCT = chromaticity.Cct,
            Wave = double.IsFinite(dominantWave) && dominantWave >= 0 ? dominantWave : 0
        };
    }

    internal static string ResolveFocusCircleName(DVCircleText circle)
    {
        return FocusPointMeasurementService.ResolveFocusCircleName(circle.Attribute.Text, circle.Attribute.Id);
    }
}
