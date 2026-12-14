using Conoscope.Properties;
using OpenCvSharp;
using System;
using System.Diagnostics.CodeAnalysis;

namespace Conoscope.Core
{
    /// <summary>
    /// Borrowed inputs for one synchronous read. Never cache across document or reference
    /// changes. Background exports acquire independent headers in ConoscopeExportSource.
    /// </summary>
    internal readonly record struct ConoscopeChannels(Mat? X, Mat? Y, Mat? Z)
    {
        public ColorDifferenceReferenceMode DifferenceMode { get; init; }
        public ConoscopeUvReference? PointReference { get; init; }
        public Mat? ReferenceU { get; init; }
        public Mat? ReferenceV { get; init; }
        public ContrastReferenceKind ContrastKind { get; init; }
        public Mat? ReferenceY { get; init; }

        public static ConoscopeUvReference? ResolveFixedPoint(ColorDifferenceReferenceMode mode, double u, double v) => mode switch
        {
            ColorDifferenceReferenceMode.D65 => new(0.1978, 0.4684),
            ColorDifferenceReferenceMode.D50 => new(0.2009, 0.4707),
            ColorDifferenceReferenceMode.A => new(0.2560, 0.5242),
            ColorDifferenceReferenceMode.D75 => new(0.1952, 0.4670),
            ColorDifferenceReferenceMode.Custom when double.IsFinite(u) && double.IsFinite(v) => new(u, v),
            _ => null
        };

        public static bool RequiresXyz(ExportChannel channel) => channel is not (ExportChannel.Y or ExportChannel.Contrast);

        public bool MatchesSize([NotNullWhen(true)] Mat? plane) => plane != null && Y != null && plane.Width == Y.Width && plane.Height == Y.Height;

        public bool HasColorDifferenceReference => DifferenceMode == ColorDifferenceReferenceMode.ReferenceImage
            ? MatchesSize(ReferenceU) && MatchesSize(ReferenceV) : PointReference.HasValue;

        public string? GetUnavailableReason(ExportChannel channel)
        {
            if (RequiresXyz(channel) && (X == null || Y == null || Z == null)) return Resources.XYZDataNotLoaded;
            if (Y == null) return Resources.MsgLoadImageFirst;
            if (channel == ExportChannel.Contrast && !MatchesSize(ReferenceY))
            {
                string kind = ContrastKind == ContrastReferenceKind.Black ? Resources.ContrastReferenceBlackField : Resources.ContrastReferenceWhiteField;
                return CompositeFormatCache.Format(ReferenceY == null ? Resources.MsgSaveContrastReferenceRequired : Resources.MsgContrastReferenceImageSizeMismatch, kind);
            }

            if (channel != ExportChannel.ColorDifference) return null;
            return DifferenceMode switch
            {
                ColorDifferenceReferenceMode.ReferenceImage when ReferenceU == null || ReferenceV == null => Resources.MsgGlobalColorDifferenceReferenceRequired,
                ColorDifferenceReferenceMode.ReferenceImage when !HasColorDifferenceReference => Resources.MsgImageSizeMismatch,
                ColorDifferenceReferenceMode.Custom when PointReference == null => Resources.MsgInvalidCustomUvReference,
                ColorDifferenceReferenceMode.ImageCenter when PointReference == null => Resources.MsgNoPixelsInCenter,
                not ColorDifferenceReferenceMode.ReferenceImage when PointReference == null => Resources.MsgColorDifferenceReferenceRequired,
                _ => null
            };
        }

        // Renderers own the derived plane. Source and reference planes remain borrowed.
        public Mat CreateColorDifferenceMat()
        {
            if (GetUnavailableReason(ExportChannel.ColorDifference) is string error) throw new InvalidOperationException(error);
            if (DifferenceMode == ColorDifferenceReferenceMode.ReferenceImage)
                return ConoscopeColorimetry.CreateColorDifferenceMat(X!, Y!, Z!, ReferenceU!, ReferenceV!);
            var uv = PointReference!.Value;
            return ConoscopeColorimetry.CreateColorDifferenceMat(X!, Y!, Z!, uv.U, uv.V);
        }

        public Mat CreateContrastMat()
        {
            if (GetUnavailableReason(ExportChannel.Contrast) is string error) throw new InvalidOperationException(error);
            return ConoscopeColorimetry.CreateContrastMat(Y!, ReferenceY!, ContrastKind);
        }

        // Polar curves and probes already have XYZ. Only the reference needs a pixel lookup.
        public double GetPixelValue(int x, int y, ConoscopeXyzValue xyz, ExportChannel channel)
        {
            if (channel == ExportChannel.Contrast)
            {
                if (!MatchesSize(ReferenceY) || (uint)x >= (uint)ReferenceY.Width || (uint)y >= (uint)ReferenceY.Height)
                    return double.NaN;
                return ConoscopeColorimetry.CalculateContrast(xyz.Y, ReferenceY.At<float>(y, x), ContrastKind);
            }

            if (channel != ExportChannel.ColorDifference)
                return ConoscopeColorimetry.GetChannelValue(xyz.X, xyz.Y, xyz.Z, channel);

            if (DifferenceMode == ColorDifferenceReferenceMode.ReferenceImage)
            {
                if (!MatchesSize(ReferenceU) || !MatchesSize(ReferenceV)) return double.NaN;
                int sx = Math.Clamp(x, 0, ReferenceU.Width - 1);
                int sy = Math.Clamp(y, 0, ReferenceU.Height - 1);
                return ConoscopeColorimetry.CalculateColorDifference(xyz.X, xyz.Y, xyz.Z, ReferenceU.At<float>(sy, sx), ReferenceV.At<float>(sy, sx));
            }

            return PointReference is { } uv ? ConoscopeColorimetry.CalculateColorDifference(xyz.X, xyz.Y, xyz.Z, uv.U, uv.V) : double.NaN;
        }
    }
}
