using Conoscope.Core;
using Conoscope.Presentation.Formatters;
using System;
using System.IO;

namespace Conoscope.Presentation;

// The plot and captures share this frame. It holds values, never live channel matrices.
internal sealed record ConoscopeReferenceSeries(
    ConoscopeReferenceSection Section, ConoscopeSourceGeometry Geometry, ExportChannel Channel,
    double[] Positions, double[] Values, double ScaleMaximum, string SourcePath, string Metadata)
{
    internal static string DisplayName(ConoscopeCoordinateSystem system) => system switch
    {
        ConoscopeCoordinateSystem.Polar => "Polar",
        ConoscopeCoordinateSystem.HorizontalVertical => "H/V",
        ConoscopeCoordinateSystem.NorthPolar => "North Polar",
        ConoscopeCoordinateSystem.EastPolar => "East Polar",
        _ => throw new ArgumentOutOfRangeException(nameof(system))
    };

    internal static string GetModeLabel(ConoscopeCoordinateReferenceMode mode) => mode switch
    {
        ConoscopeCoordinateReferenceMode.FixedHorizontal => Properties.Resources.Con_Axis_FixedH,
        ConoscopeCoordinateReferenceMode.FixedVertical => Properties.Resources.Con_Axis_FixedV,
        ConoscopeCoordinateReferenceMode.AzimuthLine => Properties.Resources.RefAzimuthLine,
        _ => Properties.Resources.RefPolarCircle
    };

    internal static string ValueText(ConoscopeReferenceSection section) => section.Mode switch
    {
        ConoscopeCoordinateReferenceMode.FixedHorizontal => $"H={section.Angle:F2}°",
        ConoscopeCoordinateReferenceMode.FixedVertical => $"V={section.Angle:F2}°",
        ConoscopeCoordinateReferenceMode.AzimuthLine => $"{section.Angle:F2}°",
        _ => $"θ={section.Angle:F2}°"
    };

    private string VariableAxis => Section.FixedAxis == ConoscopeFixedAxis.Horizontal ? "V" : "H";
    internal string AxisLabel => Section.IsFixed ? $"{VariableAxis} (°)"
        : Section.IsCircle ? Properties.Resources.Conoscope_CircleAngleDegrees : Properties.Resources.Conoscope_AngleDegrees;
    internal string Title => Section.IsFixed ? $"{DisplayName(Section.CoordinateSystem)} · {ValueText(Section)}"
        : CompositeFormatCache.Format(Section.IsCircle ? Properties.Resources.Conoscope_CircleDistributionTitle : Properties.Resources.Conoscope_PolarDistributionTitle,
            Section.Angle.ToString("F2"), ConoscopeChannelDisplayFormatter.GetLabel(Channel));

    internal ConoscopeCurveSnapshot Capture(int number)
    {
        string reference = $"{GetModeLabel(Section.Mode)} {ValueText(Section)}";
        string axisKey = Section.IsFixed ? $"{Section.CoordinateSystem}:{VariableAxis}-degrees"
            : Section.IsCircle ? "polar-circumference-angle" : "polar-diameter-angle";
        string sampling = Section.IsFixed
            ? FormattableString.Invariant($"SourceXYZ=Bilinear; ReferenceImages=Bilinear; DerivedChannels=AfterInterpolation; StepDegrees={ConoscopeReferenceSection.CrossSectionStep}; Invalid=NaN")
            : "SourceXYZ=LegacyNearestPixel; Samples=CapturedLiveCurve; ReferenceCoordinates=SourcePolar";
        return new ConoscopeCurveSnapshot($"{reference} · {number}", Path.GetFileName(SourcePath),
            Geometry.ModelName, DisplayName(Section.CoordinateSystem), reference, AxisLabel,
            ConoscopeChannelDisplayFormatter.GetLabel(Channel), ConoscopeColorimetry.GetCurveUnit(Channel),
            Positions, Values, DateTimeOffset.UtcNow, SourcePath, $"{sampling}; {Metadata}", axisKey);
    }
}
