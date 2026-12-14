using OpenCvSharp;
using System;
using System.Collections.Generic;

namespace Conoscope.Core
{
    // Always describes the polar source pixels, independently of the current preview projection.
    internal readonly record struct ConoscopeSourceGeometry(string ModelName, System.Windows.Point Center, double MaxAngle, double PixelsPerDegree);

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

        public ConoscopeExportSource(ConoscopeSourceGeometry geometry, ConoscopeChannels channels)
        {
            try
            {
                var retainedChannels = channels with
                {
                    X = Retain(channels.X), Y = Retain(channels.Y), Z = Retain(channels.Z),
                    ReferenceU = Retain(channels.ReferenceU), ReferenceV = Retain(channels.ReferenceV),
                    ReferenceY = Retain(channels.ReferenceY)
                };
                Context = CreateBorrowedContext(geometry, retainedChannels);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal static ConoscopeExportContext CreateBorrowedContext(ConoscopeSourceGeometry geometry, ConoscopeChannels channels)
        {
            Mat y = channels.Y ?? throw new InvalidOperationException(Properties.Resources.XYZDataNotLoaded);
            var readX = CreatePlaneReader(channels.X);
            var readY = CreatePlaneReader(y);
            var readZ = CreatePlaneReader(channels.Z);
            var readU = CreatePlaneReader(channels.ReferenceU);
            var readV = CreatePlaneReader(channels.ReferenceV);
            var readReferenceY = CreatePlaneReader(channels.ReferenceY);
            ConoscopeXyzValue ReadXyz(int ix, int iy) => new(readX(ix, iy), readY(ix, iy), readZ(ix, iy));

            return new()
            {
                ModelName = geometry.ModelName, Center = geometry.Center,
                MaxAngle = geometry.MaxAngle, PixelsPerDegree = geometry.PixelsPerDegree,
                ImageWidth = y.Width, ImageHeight = y.Height, Channels = channels,
                ReadXyz = ReadXyz, ReadX = readX, ReadY = readY, ReadZ = readZ,
                // Scalar readers remain callable for legacy consumers. The UI checks readiness before export.
                ReadColorDifference = !channels.HasColorDifferenceReference ? static (_, _) => double.NaN : (ix, iy) =>
                {
                    ConoscopeXyzValue xyz = ReadXyz(ix, iy);
                    var reference = channels.DifferenceMode == ColorDifferenceReferenceMode.ReferenceImage
                        ? new ConoscopeUvReference(readU(ix, iy), readV(ix, iy)) : channels.PointReference!.Value;
                    return ConoscopeColorimetry.CalculateColorDifference(xyz.X, xyz.Y, xyz.Z, reference.U, reference.V);
                },
                ReadContrast = !channels.MatchesSize(channels.ReferenceY) ? static (_, _) => double.NaN :
                    (ix, iy) => ConoscopeColorimetry.CalculateContrast(readY(ix, iy), readReferenceY(ix, iy), channels.ContrastKind)
            };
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
