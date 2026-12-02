using OpenCvSharp;
using System;
using System.Collections.Generic;

namespace Conoscope.Core
{
    /// <summary>
    /// Retains reference-counted headers over published, read-only channel buffers.
    /// Preprocessing and reference-store updates replace buffers, so exports survive
    /// document disposal without cloning several hundred MiB of source pixels.
    /// Capture on the document's UI thread and dispose only after the worker ends.
    /// </summary>
    internal sealed class ConoscopeExportSource : IDisposable
    {
        private readonly List<Mat> retained = new();
        public ConoscopeExportContext Context { get; }

        public ConoscopeExportSource(string model, System.Windows.Point center, double maxAngle, double pixelsPerDegree,
            Mat? x, Mat y, Mat? z, ColorDifferenceReferenceMode differenceMode, ConoscopeUvReference? pointReference,
            Mat? referenceU, Mat? referenceV, ContrastReferenceKind contrastKind, Mat? referenceY)
        {
            try
            {
                Mat? heldX = Retain(x);
                Mat heldY = Retain(y)!;
                Mat? heldZ = Retain(z);
                Mat? heldU = differenceMode == ColorDifferenceReferenceMode.ReferenceImage ? Retain(referenceU) : null;
                Mat? heldV = differenceMode == ColorDifferenceReferenceMode.ReferenceImage ? Retain(referenceV) : null;
                Mat? heldReferenceY = Retain(referenceY);
                int width = heldY.Width;
                int height = heldY.Height;
                var readX = CreatePlaneReader(heldX);
                var readY = CreatePlaneReader(heldY);
                var readZ = CreatePlaneReader(heldZ);
                var readU = CreatePlaneReader(heldU);
                var readV = CreatePlaneReader(heldV);
                var readReferenceY = CreatePlaneReader(heldReferenceY);
                int referenceWidth = heldU?.Width ?? 0;
                int referenceHeight = heldU?.Height ?? 0;
                bool hasContrastReference = heldReferenceY != null
                    && heldReferenceY.Width == width && heldReferenceY.Height == height;
                Context = new()
                {
                    ModelName = model, Center = center, MaxAngle = maxAngle, PixelsPerDegree = pixelsPerDegree,
                    ImageWidth = width, ImageHeight = height,
                    ReadXyz = ReadXyz,
                    ReadX = readX, ReadY = readY, ReadZ = readZ,
                    ReadColorDifference = (ix, iy) =>
                    {
                        ConoscopeXyzValue xyz = ReadXyz(ix, iy);
                        if (differenceMode == ColorDifferenceReferenceMode.ReferenceImage)
                        {
                            if (heldU == null || heldV == null) return 0;
                            int sx = Math.Clamp(ix, 0, referenceWidth - 1);
                            int sy = Math.Clamp(iy, 0, referenceHeight - 1);
                            return ConoscopeColorimetry.CalculateColorDifference(xyz.X, xyz.Y, xyz.Z, readU(sx, sy), readV(sx, sy));
                        }
                        return pointReference is { } reference
                            ? ConoscopeColorimetry.CalculateColorDifference(xyz.X, xyz.Y, xyz.Z, reference.U, reference.V) : 0;
                    },
                    ReadContrast = (ix, iy) => !hasContrastReference
                        ? double.NaN : ConoscopeColorimetry.CalculateContrast(readY(ix, iy), readReferenceY(ix, iy), contrastKind)
                };

                ConoscopeXyzValue ReadXyz(int ix, int iy) => new(readX(ix, iy), readY(ix, iy), readZ(ix, iy));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static Func<int, int, double> CreatePlaneReader(Mat? mat)
        {
            if (mat == null) return static (_, _) => 0f;
            if (mat.Empty() || mat.Dims != 2 || mat.Type() != MatType.CV_32FC1)
                return (x, y) => mat.At<float>(y, x);

            int width = mat.Cols, height = mat.Rows;
            var indexer = mat.GetUnsafeGenericIndexer<float>();
            return (x, y) =>
            {
                if (mat.IsDisposed || (uint)x >= (uint)width || (uint)y >= (uint)height)
                    return mat.At<float>(y, x);

                float value = indexer[y, x];
                GC.KeepAlive(mat);
                return value;
            };
        }

        private Mat? Retain(Mat? source)
        {
            if (source == null) return null;
            Mat header = source.SubMat(0, source.Rows, 0, source.Cols);
            retained.Add(header);
            return header;
        }

        public void Dispose()
        {
            foreach (Mat mat in retained) mat.Dispose();
            retained.Clear();
        }
    }
}
