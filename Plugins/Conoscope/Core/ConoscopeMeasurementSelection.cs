namespace Conoscope.Core;

/// <summary>
/// Identifies what the user saw before a modal dialog pumped more UI work.
/// These are identity tokens only. Never read a Mat after the dialog, or hold
/// an extra native reference while the user is choosing a file.
/// </summary>
internal readonly struct ConoscopeMeasurementSelection
{
    private readonly object? luminance;
    private readonly object? uReference;
    private readonly object? vReference;
    private readonly object? yReference;
    private readonly ContrastReferenceKind contrastKind;
    private readonly ColorDifferenceReferenceMode differenceMode;
    private readonly ConoscopeUvReference? custom;
    internal ConoscopeSourceGeometry Geometry { get; }

    internal ConoscopeMeasurementSelection(ConoscopeSourceGeometry geometry, ConoscopeChannels channels)
    {
        Geometry = geometry;
        luminance = channels.Y;
        uReference = channels.ReferenceU;
        vReference = channels.ReferenceV;
        yReference = channels.ReferenceY;
        contrastKind = channels.ContrastKind;
        differenceMode = channels.DifferenceMode;
        custom = channels.PointReference;
    }

    internal bool Matches(ConoscopeMeasurementSelection current, ExportChannel channel)
    {
        // Opening, retrying, or preprocessing replaces Y. Deferred X/Z publication
        // changes DataVersion but deliberately leaves this same measurement intact.
        if (luminance == null || !ReferenceEquals(luminance, current.luminance) || Geometry != current.Geometry)
            return false;
        return channel switch
        {
            ExportChannel.Contrast => contrastKind == current.contrastKind && ReferenceEquals(yReference, current.yReference),
            ExportChannel.ColorDifference => differenceMode == current.differenceMode && differenceMode switch
            {
                ColorDifferenceReferenceMode.ReferenceImage =>
                    ReferenceEquals(uReference, current.uReference) && ReferenceEquals(vReference, current.vReference),
                ColorDifferenceReferenceMode.Custom => custom == current.custom,
                _ => true
            },
            _ => true
        };
    }
}
