using ColorVision.ImageEditor.Output;
using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.EditorTools.ThreeD
{
    /// <summary>Streams the immutable detail mesh; neither camera transforms nor reduced interaction geometry are exported.</summary>
    internal static class HeightMapModelExporter
    {
        private const int MinimumCachedVertexCount = 4096;
        private const int MaximumCachedColumns = 4096;
        private static readonly Lazy<string[]> PaletteTextureLines = new(() =>
        {
            var lines = new string[256];
            for (int i = 0; i < lines.Length; i++)
                lines[i] = FormattableString.Invariant($"vt {(i + 0.5) / 256:R} 0.5");
            return lines;
        });

        public static Task ExportAsync(HeightMapDxGeometry geometry, byte[]? bgrLut, double heightScale,
            string filePath, bool hideTexture, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(geometry);
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
            if (!double.IsFinite(heightScale) || heightScale < 0)
                throw new ArgumentOutOfRangeException(nameof(heightScale));
            if (geometry.Positions.Length != geometry.Normals.Length
                || geometry.Positions.Length != geometry.TextureCoordinates.Length || geometry.Indices.Length % 3 != 0)
                throw new ArgumentException("The mesh must contain matching positions, normals, UVs and complete triangles.", nameof(geometry));
            if (bgrLut != null && bgrLut.Length != 256 * 3)
                throw new ArgumentException("Expected a 256-entry BGR lookup table.", nameof(bgrLut));
            string path = Path.GetFullPath(filePath);
            string extension = Path.GetExtension(path);
            bool isStl = extension.Equals(".stl", StringComparison.OrdinalIgnoreCase);
            if (!isStl && !extension.Equals(".obj", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Height maps can be exported as OBJ or STL.", nameof(filePath));
            cancellationToken.ThrowIfCancellationRequested();
            byte[]? lutSnapshot = bgrLut == null ? null : (byte[])bgrLut.Clone();
            return Task.Run(() => Export(geometry, lutSnapshot, heightScale, path, isStl, hideTexture, cancellationToken), cancellationToken);
        }

        private static void Export(HeightMapDxGeometry geometry, byte[]? lut, double heightScale,
            string filePath, bool isStl, bool hideTexture, CancellationToken token)
        {
            string directory = Path.GetDirectoryName(filePath)!;
            Directory.CreateDirectory(directory);
            string temporarySuffix = $".{Guid.NewGuid():N}.tmp";
            string modelTemporary = filePath + temporarySuffix;
            string materialPath = Path.Combine(directory, AssetStem(filePath) + ".mtl");
            string texturePath = Path.Combine(directory, AssetStem(filePath) + ".png");
            string materialTemporary = materialPath + temporarySuffix;
            string textureTemporary = texturePath + temporarySuffix;
            try
            {
                if (isStl)
                {
                    WriteStl(geometry, heightScale, modelTemporary, token);
                }
                else
                {
                    WriteObj(geometry, heightScale, modelTemporary, Path.GetFileName(materialPath), token);
                    WriteMaterial(materialTemporary, lut == null ? null : Path.GetFileName(texturePath));
                    if (lut != null)
                    {
                        WriteTexture(lut, textureTemporary);
                        if (hideTexture) TryHideTexture(textureTemporary);
                    }
                }
                token.ThrowIfCancellationRequested();
                if (isStl)
                {
                    File.Move(modelTemporary, filePath, overwrite: true);
                    return;
                }

                StagedFilePublication.Entry material = new(materialTemporary, materialPath);
                StagedFilePublication.Entry model = new(modelTemporary, filePath);
                StagedFilePublication.Commit(lut == null ? [material, model] : [new(textureTemporary, texturePath), material, model],
                    overwrite: true, token);
            }
            finally
            {
                DeleteTemporary(modelTemporary);
                DeleteTemporary(materialTemporary);
                DeleteTemporary(textureTemporary);
            }
        }

        private static string AssetStem(string filePath)
        {
            string originalStem = Path.GetFileNameWithoutExtension(filePath);
            char[] stem = originalStem[..Math.Min(originalStem.Length, 100)].ToCharArray();
            // Wavefront references are whitespace-delimited. Keep companion names usable in
            // viewers which do not support quoted filenames, including source names with spaces.
            for (int i = 0; i < stem.Length; i++)
                if (char.IsWhiteSpace(stem[i]) || stem[i] == '#') stem[i] = '_';
            string suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(originalStem)))[..12];
            return new string(stem) + "_" + suffix + "_heightmap";
        }

        private static StreamWriter CreateTextWriter(string path) => new(
            new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 64 * 1024) { NewLine = "\n" };

        private static void WriteObj(HeightMapDxGeometry geometry, double heightScale,
            string path, string materialName, CancellationToken token)
        {
            using StreamWriter writer = CreateTextWriter(path);
            writer.WriteLine("# ColorVision display-luminance height map");
            writer.Write("mtllib "); writer.WriteLine(materialName);
            writer.WriteLine("o HeightMap");
            writer.WriteLine("usemtl HeightMap");
            ReadOnlySpan<Vector3> positions = geometry.Positions;
            ReadOnlySpan<Vector2> textureCoordinates = geometry.TextureCoordinates;
            ReadOnlySpan<Vector3> normals = geometry.Normals;
            ReadOnlySpan<int> indices = geometry.Indices;
            WriteObjPositions(writer, positions, geometry.Sample.Width, heightScale, token);
            string[]? paletteTextureLines = textureCoordinates.Length >= MinimumCachedVertexCount ? PaletteTextureLines.Value : null;
            for (int i = 0; i < textureCoordinates.Length; i++)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                Vector2 uv = textureCoordinates[i];
                if (paletteTextureLines != null && uv.Y == 0.5f)
                {
                    // Generated meshes sample the middle of one of the 256 texture entries.
                    int entry = (int)(uv.X * 256 - 0.5f);
                    if ((uint)entry < paletteTextureLines.Length && uv.X == (entry + 0.5f) / 256)
                    {
                        writer.WriteLine(paletteTextureLines[entry]);
                        continue;
                    }
                }
                writer.Write("vt "); WriteNumber(writer, uv.X); writer.Write(' ');
                WriteNumber(writer, 1 - uv.Y); writer.WriteLine();
            }
            for (int i = 0; i < normals.Length; i++)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                Vector3 normal = normals[i];
                // Equivalent to inverse-transpose (nx, ny, nz / height), with stable flat-height behavior.
                double x = normal.X * heightScale, y = normal.Y * heightScale, z = normal.Z;
                double largest = Math.Max(Math.Abs(x), Math.Max(Math.Abs(y), Math.Abs(z)));
                if (largest == 0) { z = 1; largest = 1; }
                x /= largest; y /= largest; z /= largest;
                double length = Math.Sqrt(x * x + y * y + z * z);
                WriteVector(writer, "vn ", x / length, y / length, z / length);
            }
            // Three corners, each with the same positive Int32 index in all three slots.
            Span<char> face = stackalloc char[100];
            face[0] = 'f';
            face[1] = ' ';
            for (int i = 0; i < indices.Length; i += 3)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                int length = 2;
                for (int corner = 0; corner < 3; corner++)
                {
                    int index = indices[i + corner];
                    ValidateIndex(index, positions.Length);
                    if (corner != 0) face[length++] = ' ';
                    (index + 1).TryFormat(face[length..], out int written, provider: CultureInfo.InvariantCulture);
                    ReadOnlySpan<char> formatted = face.Slice(length, written);
                    length += written;
                    face[length++] = '/';
                    formatted.CopyTo(face[length..]);
                    length += written;
                    face[length++] = '/';
                    formatted.CopyTo(face[length..]);
                    length += written;
                }
                writer.WriteLine(face[..length]);
            }
        }

        private static void WriteObjPositions(TextWriter writer, ReadOnlySpan<Vector3> positions, int columns,
            double heightScale, CancellationToken token)
        {
            if (positions.Length < MinimumCachedVertexCount || columns < 2 || columns > MaximumCachedColumns
                || positions.Length % columns != 0)
            {
                for (int index = 0; index < positions.Length; index++)
                {
                    if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
                    Vector3 point = positions[index];
                    WriteVector(writer, "v ", point.X, point.Y, point.Z * heightScale);
                }
                return;
            }

            token.ThrowIfCancellationRequested();
            string[] xPrefixes = new string[columns];
            for (int x = 0; x < columns; x++)
                xPrefixes[x] = $"v {FormatCoordinate(positions[x].X)} ";

            Span<float> grayHeights = stackalloc float[256];
            string[] zValues = new string[grayHeights.Length];
            for (int gray = 0; gray < grayHeights.Length; gray++)
            {
                grayHeights[gray] = gray / 255f;
                zValues[gray] = FormatCoordinate(grayHeights[gray] * heightScale);
            }

            // A regular mesh repeats each column's X, row's Y and one of 256 heights.
            // Compare the stored coordinates so custom vertices retain their exact text too.
            for (int row = 0; row < positions.Length; row += columns)
            {
                float rowY = positions[row].Y;
                string yText = FormatCoordinate(rowY) + " ";
                for (int x = 0; x < columns; x++)
                {
                    int index = row + x;
                    if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
                    Vector3 point = positions[index];
                    if (SameCoordinate(point.X, positions[x].X)) writer.Write(xPrefixes[x]);
                    else { writer.Write("v "); WriteNumber(writer, point.X); writer.Write(' '); }
                    if (SameCoordinate(point.Y, rowY)) writer.Write(yText);
                    else { WriteNumber(writer, point.Y); writer.Write(' '); }

                    int gray = (int)(point.Z * 255f + 0.5f);
                    if ((uint)gray < zValues.Length && SameCoordinate(point.Z, grayHeights[gray])) writer.WriteLine(zValues[gray]);
                    else { WriteNumber(writer, point.Z * heightScale); writer.WriteLine(); }
                }
            }
        }

        private static bool SameCoordinate(float left, float right)
            => BitConverter.SingleToInt32Bits(left) == BitConverter.SingleToInt32Bits(right);

        private static string FormatCoordinate(double value)
        {
            ValidateObjNumber(value);
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        private static void WriteMaterial(string path, string? textureName)
        {
            using StreamWriter writer = CreateTextWriter(path);
            writer.WriteLine("newmtl HeightMap\nKa 0 0 0\nKd 1 1 1\nKs 0 0 0\nd 1\nillum 1");
            if (textureName != null) { writer.Write("map_Kd "); writer.WriteLine(textureName); }
        }

        private static void WriteTexture(byte[] lut, string path)
        {
            var source = BitmapSource.Create(256, 1, 96, 96, PixelFormats.Bgr24, null, lut, 256 * 3);
            source.Freeze();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            encoder.Save(stream);
        }

        private static void WriteStl(HeightMapDxGeometry geometry, double heightScale, string path, CancellationToken token)
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
            ReadOnlySpan<Vector3> positions = geometry.Positions;
            ReadOnlySpan<int> indices = geometry.Indices;
            Span<byte> header = stackalloc byte[84];
            header.Clear();
            "ColorVision display-luminance height map"u8.CopyTo(header);
            BinaryPrimitives.WriteUInt32LittleEndian(header[80..], (uint)(indices.Length / 3));
            stream.Write(header);
            const int triangleBytes = 50;
            Span<byte> buffer = stackalloc byte[triangleBytes * 128];
            int buffered = 0;
            for (int i = 0; i < indices.Length; i += 3)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                Vector3 a = ScaledPosition(positions, indices[i], heightScale);
                Vector3 b = ScaledPosition(positions, indices[i + 1], heightScale);
                Vector3 c = ScaledPosition(positions, indices[i + 2], heightScale);
                // Compute the normal from the actual single-precision vertices written to STL,
                // but use double intermediates so large, valid coordinates cannot overflow a cross product.
                double abX = (double)b.X - a.X, abY = (double)b.Y - a.Y, abZ = (double)b.Z - a.Z;
                double acX = (double)c.X - a.X, acY = (double)c.Y - a.Y, acZ = (double)c.Z - a.Z;
                double nx = abY * acZ - abZ * acY, ny = abZ * acX - abX * acZ, nz = abX * acY - abY * acX;
                double length = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                Vector3 normal = length > 0 ? new Vector3((float)(nx / length), (float)(ny / length), (float)(nz / length)) : Vector3.Zero;
                Span<byte> triangle = buffer.Slice(buffered, triangleBytes);
                WriteStlVector(triangle, normal);
                WriteStlVector(triangle[12..], a);
                WriteStlVector(triangle[24..], b);
                WriteStlVector(triangle[36..], c);
                BinaryPrimitives.WriteUInt16LittleEndian(triangle[48..], 0);
                buffered += triangleBytes;
                if (buffered == buffer.Length)
                {
                    stream.Write(buffer);
                    buffered = 0;
                }
            }
            if (buffered > 0) stream.Write(buffer[..buffered]);
        }

        private static Vector3 ScaledPosition(ReadOnlySpan<Vector3> positions, int index, double heightScale)
        {
            ValidateIndex(index, positions.Length);
            Vector3 p = positions[index];
            var result = new Vector3(p.X, p.Y, (float)(p.Z * heightScale));
            if (!float.IsFinite(result.X) || !float.IsFinite(result.Y) || !float.IsFinite(result.Z))
                throw new InvalidOperationException("STL coordinates must be finite single-precision values.");
            return result;
        }

        private static void ValidateIndex(int index, int count)
        {
            if ((uint)index >= (uint)count) throw new ArgumentException("A triangle references a vertex outside the mesh.");
        }

        private static void WriteStlVector(Span<byte> buffer, Vector3 value)
        {
            BinaryPrimitives.WriteSingleLittleEndian(buffer, value.X);
            BinaryPrimitives.WriteSingleLittleEndian(buffer[4..], value.Y);
            BinaryPrimitives.WriteSingleLittleEndian(buffer[8..], value.Z);
        }

        private static void WriteVector(TextWriter writer, string prefix, double x, double y, double z)
        {
            writer.Write(prefix); WriteNumber(writer, x); writer.Write(' ');
            WriteNumber(writer, y); writer.Write(' '); WriteNumber(writer, z); writer.WriteLine();
        }

        private static void WriteNumber(TextWriter writer, double value)
        {
            ValidateObjNumber(value);
            Span<char> buffer = stackalloc char[32];
            value.TryFormat(buffer, out int written, "R", CultureInfo.InvariantCulture);
            writer.Write(buffer[..written]);
        }

        private static void ValidateObjNumber(double value)
        {
            if (!double.IsFinite(value)) throw new InvalidOperationException("OBJ coordinates and normals must be finite.");
        }

        private static void TryHideTexture(string path)
        {
            try { File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void DeleteTemporary(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
