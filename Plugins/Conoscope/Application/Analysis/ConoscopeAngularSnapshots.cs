using Conoscope.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Conoscope.ApplicationServices.Analysis
{
    // Capture the document on its owner thread. The worker uses only a retained Y header
    // and frozen geometry, even if the tab closes or receives another acquisition.
    internal static class ConoscopeAngularSnapshots
    {
        internal static async Task<IReadOnlyList<ConoscopeCurveSnapshot>> CreateAsync(
            ConoscopeDocument document, ConoscopeSourceGeometry geometry, ConoscopeAngularAnalysisOptions options,
            CancellationToken cancellationToken)
        {
            var y = document.Y ?? throw new InvalidOperationException(Properties.Resources.MsgLoadImageFirst);
            options.Validate(geometry.MaxAngle);
            cancellationToken.ThrowIfCancellationRequested();
            using var heldY = y.SubMat(0, y.Rows, 0, y.Cols);
            string sourcePath = document.FileName;
            string axisLabel = Properties.Resources.Conoscope_AngleDegrees;
            string meanName = Properties.Resources.AngularMeanName, directionFormat = Properties.Resources.AngularDirectionName;
            string mirrorLabel = Properties.Resources.AngularMirroredLabel, unfilledLabel = Properties.Resources.AngularUnfilledLabel;
            DateTimeOffset capturedAt = DateTimeOffset.UtcNow;
            ConoscopeExportContext context = new()
            {
                ModelName = geometry.ModelName, ImageWidth = heldY.Width, ImageHeight = heldY.Height,
                Center = geometry.Center, MaxAngle = geometry.MaxAngle, PixelsPerDegree = geometry.PixelsPerDegree,
                ReadXyz = ConoscopeAngularAnalysis.CreateLuminanceReader(heldY)
            };
            string metadata = FormattableString.Invariant($"Analysis=AngularLuminance/v2; SourceY=Bilinear; RadialStepDegrees={ConoscopeAngularAnalysis.RadialStepDegrees}; AzimuthSamples={ConoscopeAngularAnalysis.AzimuthSampleCount}; Invalid=NaN; Baseline=None; SourceImageUnchanged=True; {document.DescribeSource(geometry)}");
            bool hasMirror = options.MirrorDirection != ConoscopeMirrorDirection.None;
            var batches = await Task.Run(() =>
            {
                List<(ConoscopeAngularAnalysisOptions Options, IReadOnlyList<ConoscopeAngularCurve> Curves)> result = new();
                if (hasMirror)
                {
                    var original = options with { MirrorDirection = ConoscopeMirrorDirection.None, MirrorRegion = null };
                    result.Add((original, ConoscopeAngularAnalysis.Analyze(context, cancellationToken, original)));
                }
                result.Add((options, ConoscopeAngularAnalysis.Analyze(context, cancellationToken, options)));
                return result;
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return batches.SelectMany(batch => batch.Curves.Select(curve => ToSnapshot(batch.Options, curve))).ToArray();

            ConoscopeCurveSnapshot ToSnapshot(ConoscopeAngularAnalysisOptions settings, ConoscopeAngularCurve curve)
            {
                bool intensity = settings.Quantity == ConoscopeAngularQuantity.LuminousIntensity;
                string label = curve.AzimuthDegrees is { } angle ? string.Format(CultureInfo.CurrentCulture, directionFormat, angle) : meanName;
                if (intensity) label += " · Iv";
                if (hasMirror) label += $" · {(settings.MirrorDirection == ConoscopeMirrorDirection.None ? unfilledLabel : mirrorLabel)}";
                string kind = curve.AzimuthDegrees is { } phi ? FormattableString.Invariant($"CutAzimuthDegrees={phi}") : "Mean=Full360Required; Display=SignedRadialMean";
                string quantity = intensity
                    ? FormattableString.Invariant($"Quantity=EstimatedLuminousIntensity; Model=UniformPlanarEmitter; Formula=Iv=Lv*AreaM2*cos(theta); SizeMode={settings.SizeMode}; DiameterMm={settings.DiameterMillimeters:R}; AreaMm2={settings.AreaSquareMillimeters:R}; EffectiveAreaM2={settings.AreaSquareMeters:R}")
                    : "Quantity=Luminance";
                string mirror = $"SampleMirror={settings.MirrorDirection}";
                string description = label;
                if (intensity)
                {
                    string emitter = settings.SizeMode == ConoscopeEmitterSizeMode.CircularDiameter
                        ? CompositeFormatCache.Format(Properties.Resources.AngularDiameterValue, settings.DiameterMillimeters)
                        : CompositeFormatCache.Format(Properties.Resources.AngularAreaValue, settings.AreaSquareMillimeters);
                    description += $" · {Properties.Resources.AngularIntensityLabel} · {emitter}";
                }
                if (settings.MirrorDirection != ConoscopeMirrorDirection.None)
                {
                    var region = settings.GetMirrorRegion(context.MaxAngle);
                    mirror += FormattableString.Invariant($"; TargetRectangleDegrees=({region.MinX:R},{region.MaxX:R},{region.MinY:R},{region.MaxY:R}); MirrorAssumption=SourceSymmetry; MirroredRaySamples={curve.MirroredRaySamples}; UnavailableMirrorRaySamples={curve.UnavailableMirrorRaySamples}");
                    string direction = settings.MirrorDirection switch
                    {
                        ConoscopeMirrorDirection.TopToBottom => Properties.Resources.AngularTopToBottom,
                        ConoscopeMirrorDirection.BottomToTop => Properties.Resources.AngularBottomToTop,
                        ConoscopeMirrorDirection.LeftToRight => Properties.Resources.AngularLeftToRight,
                        _ => Properties.Resources.AngularRightToLeft
                    };
                    description += $" · {direction}" + Environment.NewLine
                        + CompositeFormatCache.Format(Properties.Resources.AngularRegionValue, region.MinX, region.MaxX, region.MinY, region.MaxY)
                        + " · " + CompositeFormatCache.Format(Properties.Resources.AngularRayCounts, curve.MirroredRaySamples, curve.UnavailableMirrorRaySamples);
                }
                return new ConoscopeCurveSnapshot(label, Path.GetFileName(sourcePath), geometry.ModelName, "Polar", description,
                    axisLabel, intensity ? "Iv" : "Y", intensity ? "cd" : "cd/m²", curve.Positions, curve.Values,
                    capturedAt, sourcePath, $"{metadata}; {kind}; {quantity}; {mirror}", "polar-diameter-angle");
            }
        }
    }
}
