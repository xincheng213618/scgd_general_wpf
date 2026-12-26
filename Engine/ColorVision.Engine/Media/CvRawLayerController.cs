using LocalizedText = global::ColorVision.Engine.EngineLocalization;
#pragma warning disable CA1859,CS8604
using ColorVision.FileIO;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Services.POI;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Layers;
using ColorVision.ImageEditor.Presentation;
using log4net;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.Engine.Media
{
    internal sealed record CvcieAssociatedSource(string Path, CvcieFileRevision Revision, int Rows, int Cols, bool SupportsRawProfile)
    {
        public FileStream OpenRead()
        {
            try { return Revision.OpenRead(Path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new CvcieAssociatedSourceChangedException(Path, error);
            }
        }
    }

    internal sealed class CvcieAssociatedSourceChangedException(string path, Exception error)
        : IOException($"CVCIE 关联原图已改变或不可读取，请重新打开图像：{path}", error);

    internal sealed class CvcieDisplaySource(CVCIEFile file, OpenCvSharp.Mat? decoded = null,
        (CvcieDiskPixels Pixels, PixelFormat Format)? streamedRaw = null) : IDisposable
    {
        public CVCIEFile File { get; } = file;
        public OpenCvSharp.Mat? Decoded { get; } = decoded;
        public (CvcieDiskPixels Pixels, PixelFormat Format)? StreamedRaw { get; } = streamedRaw;
        private Stream? _ownedPixelStream;

        internal void TakePixelStream(Stream stream) => _ownedPixelStream = stream;

        internal void ReleaseCachedPixelStream()
        {
            if (_ownedPixelStream is not { } stream || stream is FileStream) return;
            _ownedPixelStream = null;
            stream.Dispose();
        }

        public void Dispose()
        {
            try { Decoded?.Dispose(); }
            finally
            {
                try { File.Dispose(); }
                finally { _ownedPixelStream?.Dispose(); }
            }
        }
    }

    internal sealed class CvRawLayerController : IImageLayerController, IDisposable
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(CvRawLayerController));
        private readonly ImageView _imageView;
        private readonly string _filePath;
        private readonly bool _isCie;
        private readonly CvcieFileRevision? _fileRevision;
        private readonly CvcieAssociatedSource? _associatedSource;
        private readonly CVCIEFile? _liveXyz;
        private readonly RawColorMeasurementSource? _rawColor;
        private BitmapSource? _liveSource;
        private ImageLayerDescriptor _lastSuccessfulLayer;
        private CancellationTokenSource? _selection;
        private readonly SemaphoreSlim _loadGate = new(1, 1);
        private bool _disposed;
        private DisplayCache? _srgbCache;
        private DisplayCache? _channelCache;
        internal const long DisplayCacheBudgetBytes = 128L * 1024 * 1024;
        private const long MappedTiffMinimumBytes = 64L * 1024 * 1024;
        private sealed record DisplayCache(string LayerId, CvcieBrightnessMode Mode, double White, WriteableBitmap Bitmap, long Bytes);

        private CvRawLayerController(ImageView imageView, string filePath, bool isCie, IReadOnlyList<ImageLayerDescriptor> layers, string displayedLayerId,
            CVCIEFile? liveXyz = null, BitmapSource? liveSource = null, RawColorMeasurementSource? rawColor = null,
            CvcieFileRevision? fileRevision = null, CvcieAssociatedSource? associatedSource = null)
        {
            _imageView = imageView;
            _filePath = filePath;
            _isCie = isCie;
            _fileRevision = fileRevision;
            _associatedSource = associatedSource;
            Layers = layers;
            DefaultLayer = layers.FirstOrDefault(layer => layer.Id == displayedLayerId) ?? layers[0];
            _lastSuccessfulLayer = DefaultLayer;
            _liveXyz = liveXyz;
            _rawColor = rawColor;
            if (liveSource != null)
            {
                _liveSource = liveSource.IsFrozen ? liveSource : liveSource.Clone();
                _liveSource.Freeze();
            }
        }

        public IReadOnlyList<ImageLayerDescriptor> Layers { get; }

        public ImageLayerDescriptor? DefaultLayer { get; private set; }

        internal static bool PrefersTrueColor(ImageView view) =>
            (view.ViewBitmapSource == null ? null : view.UserSelectedLayerId) switch
            {
                "cie-srgb" => true,
                "composite" => false,
                _ => CvcieDisplayConfig.Current.EnableTrueColor,
            };

        internal ImageLayerDescriptor? PreferredTrueColorLayer =>
            PrefersTrueColor(_imageView) ? Layers.FirstOrDefault(layer => layer.Id == "cie-srgb") : null;

        public static CvRawLayerController Create(ImageView imageView, string filePath, bool isCie, int channelCount, int bpp,
            bool hasRgbLayers, string displayedLayerId, CvcieFileRevision? fileRevision = null, CvcieAssociatedSource? associatedSource = null)
        {
            return new CvRawLayerController(imageView, filePath, isCie,
                BuildLayers(isCie ? "CVCIE" : "CVRAW", isCie ? channelCount : 0, bpp, hasRgbLayers, bgrSource: !isCie && bpp == 8), displayedLayerId,
                fileRevision: fileRevision, associatedSource: associatedSource);
        }

        public static CvRawLayerController CreateLive(ImageView imageView, CVCIEFile xyz, WriteableBitmap source, string displayedLayerId)
        {
            string format = ImageLayerDescriptor.GetFileFormatLabel(imageView.ImageContent?.FilePath) ?? "CVCIE";
            return new CvRawLayerController(imageView, string.Empty, true, BuildLayers(format, xyz.Channels, xyz.Bpp, false), displayedLayerId, xyz, source);
        }

        internal static CvRawLayerController CreateCalibratedRaw(ImageView imageView, string path, RawColorMeasurementSource source,
            string displayedLayerId, BitmapSource? sourcePixels, bool includeSrgb)
        {
            string format = ImageLayerDescriptor.GetFileFormatLabel(path) ?? "CVRAW";
            var layers = BuildLayers(format, source.Channels, 32, source.Channels >= 3, includeSrgb,
                bgrSource: sourcePixels == null ? source.Bpp == 8 : IsBgrFormat(sourcePixels.Format));
            return new CvRawLayerController(imageView, path, false, layers, displayedLayerId, liveSource: sourcePixels, rawColor: source);
        }

        internal static CvRawLayerController CreateCapturedRaw(ImageView imageView, LocalCameraPreview capture, CVCIEFile? xyz,
            RawColorMeasurementSource? rawColor)
        {
            int cieChannels = xyz?.Channels ?? rawColor?.Channels ?? 0;
            var layers = BuildLayers("CVRAW", cieChannels, xyz?.Bpp ?? 32, capture.Metadata.Channels >= 3,
                bgrSource: IsBgrFormat(capture.Bitmap.Format));
            return new CvRawLayerController(imageView, capture.RawFilePath, false, layers, "composite", xyz, capture.Bitmap, rawColor);
        }

        // Keep the frozen RAW as the default until the requested true-color display is ready.
        internal async Task<WriteableBitmap?> PrepareCaptureTrueColorAsync(CancellationToken token)
        {
            if (PreferredTrueColorLayer is not { } layer) return null;
            var config = CvcieDisplayConfig.Current;
            var mode = config.BrightnessMode;
            double white = config.ReferenceWhiteLuminance;
            try
            {
                var (source, display, _) = await PrepareLayerAsync(() => LoadLayerAsync(layer, mode, white, token), token);
                token.ThrowIfCancellationRequested();
                if (!PrefersTrueColor(_imageView)) return null;
                CacheSrgb(source, mode, white);
                DefaultLayer = _lastSuccessfulLayer = layer;
                return display;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Warn($"采集图层 {layer.Id} 显示失败，回退原图：{_filePath}", ex);
                return null;
            }
        }

        internal static long GetDisplayBitmapBytes(int width, int height, int bitsPerPixel)
            => (((long)width * bitsPerPixel + 31) / 32) * 4 * height;

        internal static bool TryGetStreamedRawFormat(CVCIEFile image, out PixelFormat format)
            => TryGetPackedRawFormat(image, out format)
                && image.Cols <= MediaHelper.RawDisplayStagingBytes / (format.BitsPerPixel / 8)
                && EditableBitmapCopy.ShouldCopyInBackground(image.Cols, image.Rows, format.BitsPerPixel);

        internal static bool TryGetPackedRawFormat(CVCIEFile image, out PixelFormat format)
        {
            format = (image.Channels, image.Bpp) switch
            {
                (1, 8) => PixelFormats.Gray8,
                (1, 16) => PixelFormats.Gray16,
                (3, 8) => PixelFormats.Bgr24,
                (3, 16) => PixelFormats.Rgb48,
                _ => default,
            };
            if (format == default || image.Rows <= 0 || image.Cols <= 0) return false;
            int bytesPerPixel = format.BitsPerPixel / 8;
            return (long)image.Rows * image.Cols <= Array.MaxLength / bytesPerPixel
                && GetDisplayBitmapBytes(image.Cols, image.Rows, format.BitsPerPixel) <= int.MaxValue;
        }

        internal static CvcieDisplaySource LoadSourceForDisplay(string filePath, out bool usesLuminance, out WriteableBitmap? bitmap,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            usesLuminance = false;
            bitmap = null;
            if (!string.Equals(Path.GetExtension(filePath), ".cvcie", StringComparison.OrdinalIgnoreCase))
                return new(CVFileUtil.OpenLocalCVFile(filePath, CVType.Raw));

            int headerOffset = CVFileUtil.ReadCIEFileHeader(filePath, out CVCIEFile header);
            using (header)
            {
                PrepareAssociatedSource(filePath, header, loadPixels: true, out CvcieDisplaySource? source, cancellationToken,
                    matchCieGeometry: headerOffset > 0);
                if (source != null) return source;
                if (headerOffset <= 0) throw new InvalidDataException($"CVCIE 文件头无效且没有可用 CVRAW：{filePath}");
                usesLuminance = true;
                return new(LoadFileChannel(filePath, 1, out bitmap, cancellationToken));
            }
        }

        internal static CvcieAssociatedSource? PrepareAssociatedSource(string filePath, CVCIEFile? cieHeader, bool loadPixels,
            out CvcieDisplaySource? source, CancellationToken token, bool matchCieGeometry = true)
        {
            foreach (var (snapshot, prepared) in ReadAssociatedSources(filePath, cieHeader, loadPixels, token, matchCieGeometry))
            {
                source = loadPixels ? prepared : null;
                if (source == null) prepared.Dispose();
                return snapshot;
            }
            source = null;
            return null;
        }

        // Each yielded source belongs to the caller. Streaming sources retain their verified read handle.
        internal static IEnumerable<(CvcieAssociatedSource Snapshot, CvcieDisplaySource Source)> ReadAssociatedSources(
            string filePath, CVCIEFile? cieHeader, bool loadPixels, CancellationToken token,
            bool matchCieGeometry = true, bool streamLargeRaw = false,
            (int Width, int Height, PixelFormat Format) reusableRawLayout = default)
        {
            string ciePath = Path.GetFullPath(filePath);
            List<string> candidates = new();
            if (!string.IsNullOrWhiteSpace(cieHeader?.SrcFileName))
            {
                try { candidates.Add(Path.Combine(Path.GetDirectoryName(ciePath) ?? string.Empty, cieHeader.SrcFileName)); }
                catch (ArgumentException ex) { Log.Warn($"CVCIE 关联原图路径无效：{filePath}", ex); }
                candidates.Add(cieHeader.SrcFileName);
            }
            candidates.Add(Path.ChangeExtension(ciePath, ".cvraw"));
            foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                if (!File.Exists(candidate)) continue;
                FileStream? stream = null;
                CvcieDisplaySource? prepared = null;
                CvcieAssociatedSource? snapshot = null;
                try
                {
                    string path = Path.GetFullPath(candidate);
                    string extension = Path.GetExtension(path);
                    if (string.Equals(path, ciePath, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(extension, ".cvcie", StringComparison.OrdinalIgnoreCase)) continue;
                    bool isRaw = string.Equals(extension, ".cvraw", StringComparison.OrdinalIgnoreCase);
                    stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var revision = new CvcieFileRevision(stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle),
                        File.GetCreationTimeUtc(stream.SafeFileHandle));
                    prepared = ReadAssociatedImage(stream, filePath, matchCieGeometry ? cieHeader?.Rows : null,
                        matchCieGeometry ? cieHeader?.Cols : null, loadPixels, token, streamLargeRaw && isRaw, reusableRawLayout);
                    CVCIEFile image = prepared.File;
                    bool supportsProfile = isRaw && image.FileExtType == CVType.Raw && image.Channels is 1 or 3 && image.Bpp is 8 or 16;
                    snapshot = new CvcieAssociatedSource(path, revision, image.Rows, image.Cols, supportsProfile);
                    if (prepared.StreamedRaw.HasValue)
                    {
                        prepared.TakePixelStream(stream);
                        stream = null;
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { Log.Warn($"关联原图不可用：{candidate}", ex); }
                finally
                {
                    try { stream?.Dispose(); }
                    finally { if (snapshot == null) prepared?.Dispose(); }
                }
                if (snapshot != null) yield return (snapshot, prepared!);
            }
        }

        private static CvcieDisplaySource ReadAssociatedImage(FileStream stream, string filePath, int? expectedRows, int? expectedCols,
            bool loadPixels, CancellationToken token, bool streamLargeRaw = false,
            (int Width, int Height, PixelFormat Format) reusableRawLayout = default)
        {
            token.ThrowIfCancellationRequested();
            Span<byte> magic = stackalloc byte[5];
            if (stream.Length >= magic.Length) stream.ReadExactly(magic);
            bool isCvImage = stream.Length >= magic.Length && magic.SequenceEqual("CVCIE"u8);
            stream.Position = 0;
            CVCIEFile? image = null;
            OpenCvSharp.Mat? decoded = null;
            (CvcieDiskPixels Pixels, PixelFormat Format)? streamedRaw = null;
            try
            {
                if (isCvImage)
                {
                    int offset = CVFileUtil.ReadCIEFileHeader(stream, out image, maximumChannels: 4);
                    if (offset <= 0 || image.Rows <= 0 || image.Cols <= 0 || image.Channels is not (1 or 3 or 4)
                        || image.Bpp is not (8 or 16 or 32 or 64)) throw new InvalidDataException("关联原图文件头无效。");
                    ValidateGeometry(image.Rows, image.Cols);
                    PixelFormat format = default;
                    // Matching editable displays are reused only after the payload has been read successfully.
                    bool streamPixels = loadPixels && streamLargeRaw && TryGetStreamedRawFormat(image, out format)
                        && (image.Cols, image.Rows, format) != reusableRawLayout;
                    if (!loadPixels || streamPixels)
                    {
                        long required = checked((long)image.Rows * image.Cols * image.Channels * (image.Bpp / 8));
                        CvcieDiskPixels pixels = CvcieDiskPixels.Locate(stream, image, offset, required, requireExactLength: true);
                        if (streamPixels) streamedRaw = (pixels, format);
                    }
                    else if (!CVFileUtil.ReadCIEFilePixels(stream, image, offset, requireExactPayload: true, token))
                    {
                        throw new InvalidDataException("关联原图像素长度无效。");
                    }
                    image.FileExtType = CVType.Raw;
                }
                else if (loadPixels)
                {
                    long encodedBytes = stream.Length;
                    if (encodedBytes > Array.MaxLength) throw new InvalidDataException("关联原图文件过大。");
                    image = new CVCIEFile { FileExtType = CVType.Tif };
                    if (encodedBytes >= MappedTiffMinimumBytes
                        && (magic[..4].SequenceEqual("II*\0"u8) || magic[..4].SequenceEqual("MM\0*"u8)))
                    {
                        decoded = TryDecodeMappedTiff(stream, (int)encodedBytes, token);
                    }
                    if (decoded == null)
                    {
                        image.Data = GC.AllocateUninitializedArray<byte>((int)encodedBytes);
                        stream.ReadExactly(image.Data);
                        token.ThrowIfCancellationRequested();
                        decoded = image.ToMat(showErrors: false);
                    }
                    if (decoded == null || decoded.Empty()) throw new InvalidDataException("关联原图无法解码。");
                    image.Rows = decoded.Rows;
                    image.Cols = decoded.Cols;
                    image.Channels = decoded.Channels();
                    image.Bpp = checked((int)decoded.ElemSize1() * 8);
                    ValidateGeometry(image.Rows, image.Cols);
                }
                else
                {
                    // True color already has pixels. Inspect optional source geometry without decoding it.
                    int rows, cols;
                    try
                    {
                        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                        BitmapFrame frame = decoder.Frames[0];
                        rows = frame.PixelHeight;
                        cols = frame.PixelWidth;
                    }
                    catch (Exception error) when (error is NotSupportedException or FileFormatException)
                    {
                        // Preserve sources that only the legacy OpenCV decoder recognizes.
                        stream.Position = 0;
                        return ReadAssociatedImage(stream, filePath, expectedRows, expectedCols, loadPixels: true, token);
                    }
                    ValidateGeometry(rows, cols);
                    image = new CVCIEFile { FileExtType = CVType.Tif, Rows = rows, Cols = cols };
                }

                token.ThrowIfCancellationRequested();
                image.SrcFileName = stream.Name;
                image.FilePath = filePath;
                return new(image, decoded, streamedRaw);
            }
            catch
            {
                try { decoded?.Dispose(); }
                finally { image?.Dispose(); }
                throw;
            }

            void ValidateGeometry(int rows, int cols)
            {
                if (rows <= 0 || cols <= 0 || (expectedRows.HasValue && (rows != expectedRows || cols != expectedCols)))
                    throw new InvalidDataException($"关联原图尺寸 {cols}×{rows} 与 CVCIE {expectedCols}×{expectedRows} 不一致。");
            }
        }

        private static OpenCvSharp.Mat? TryDecodeMappedTiff(FileStream stream, int encodedBytes, CancellationToken token)
        {
            using CvcieDiskPixels.MappedPlane? pixels = new CvcieDiskPixels(stream.SafeFileHandle, 0).TryMapFixedVolume(encodedBytes);
            if (pixels == null) return null;
            token.ThrowIfCancellationRequested();
            try { return OpenCvSharp.Cv2.ImDecode(pixels.GetSamples<byte>(0, encodedBytes), OpenCvSharp.ImreadModes.Unchanged); }
            catch (OpenCvSharp.OpenCVException error)
            {
                throw new InvalidDataException("关联原图无法解码。", error);
            }
        }

        internal static CVCIEFile LoadFileChannel(string filePath, int index, out WriteableBitmap? bitmap, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using FileStream stream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            CVCIEFile plane = ReadFileChannel(filePath, stream, index, token, out CvcieDiskPixels? pixels);
            try
            {
                bitmap = pixels is { } source ? MediaHelper.RenderFloatChannel(source, plane.Cols, plane.Rows, plane.Bpp, token) : null;
                return plane;
            }
            catch
            {
                plane.Dispose();
                throw;
            }
        }

        internal static CVCIEFile ReadFileChannel(string filePath, FileStream stream, int index, CancellationToken token,
            out CvcieDiskPixels? floatPixels)
        {
            token.ThrowIfCancellationRequested();
            int offset = CVFileUtil.ReadCIEFileHeader(stream, out CVCIEFile plane);
            try
            {
                if (plane.Channels == 1) index = 0;
                if (offset <= 0 || plane.Cols <= 0 || plane.Rows <= 0 || (uint)index >= (uint)plane.Channels)
                    throw new InvalidDataException($"CVCIE 通道或尺寸无效：{filePath}");
                floatPixels = null;
                if (plane.Bpp is 32 or 64)
                {
                    long pixelCount = (long)plane.Cols * plane.Rows;
                    if (pixelCount > int.MaxValue) throw new InvalidDataException($"CVCIE 通道尺寸过大：{filePath}");
                    long planeBytes = pixelCount * (plane.Bpp / 8);
                    if (planeBytes > stream.Length / plane.Channels) throw new InvalidDataException($"CVCIE 内嵌数据长度不足：{filePath}");
                    CvcieDiskPixels pixels = CvcieDiskPixels.Locate(stream, plane, offset, planeBytes * plane.Channels, requireExactLength: false);
                    floatPixels = pixels with { Offset = pixels.Offset + index * planeBytes };
                }
                else
                {
                    plane.Dispose();
                    if (!CVFileUtil.ReadCIEFileChannel(filePath, index, out plane, token))
                        throw new InvalidDataException($"无法读取 CVCIE 通道 {index}：{filePath}");
                }
                plane.FilePath = filePath;
                plane.Channels = 1;
                plane.FileExtType = CVType.Raw;
                return plane;
            }
            catch
            {
                plane.Dispose();
                throw;
            }
        }

        public async void SelectLayer(ImageLayerDescriptor layer) => await SelectLayerAsync(layer);

        internal async Task SelectLayerAsync(ImageLayerDescriptor layer, bool syncControllerSelection = false)
        {
            if (_disposed) return;
            _selection?.Cancel();
            using CancellationTokenSource selection = new();
            _selection = selection;
            CvcieDisplayConfig config = CvcieDisplayConfig.Current;
            CvcieBrightnessMode mode = config.BrightnessMode;
            double white = config.ReferenceWhiteLuminance;
            try
            {
                // A CVRAW RGB selection is a display choice, not a new document source.
                // Keep the already loaded composite in place so channel changes neither
                // reread the file nor publish a colored intermediate frame.
                if (!_isCie && _lastSuccessfulLayer.Kind != ImageLayerKind.Derived && layer.Kind != ImageLayerKind.Derived)
                {
                    _imageView.ExtractChannel(layer.SourceChannelIndex ?? -1);
                    _lastSuccessfulLayer = layer;
                    return;
                }

                DisplayCache? cache = layer.Id == "cie-srgb" ? _srgbCache : _channelCache;
                (WriteableBitmap Bitmap, ImageLayerDescriptor Layer)? cached = cache != null && cache.LayerId == layer.Id
                    && (layer.Id != "cie-srgb" || (cache.Mode == mode && cache.White == white)) ? (cache.Bitmap, layer) : null;
                var (source, display, displayedLayer) = await PrepareLayerAsync(
                    () => LoadLayerAsync(layer, mode, white, selection.Token), selection.Token, cached);

                if (!IsCurrent(selection)) return;
                StoreCache(displayedLayer.Id, source, mode, white);
                if (syncControllerSelection || !ReferenceEquals(layer, displayedLayer))
                {
                    DefaultLayer = displayedLayer;
                    _imageView.SetLayerController(this);
                    if (!IsCurrent(selection)) return;
                }
                _imageView.SetDisplayLayerSource(display);
                if (IsCurrent(selection))
                {
                    if (displayedLayer.SourceChannelIndex is int channel) _imageView.ExtractChannel(channel);
                    _lastSuccessfulLayer = displayedLayer;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is CvcieFileChangedException or CvcieAssociatedSourceChangedException)
            {
                if (!IsCurrent(selection)) return;
                Log.Warn(ex.Message);
                RestoreLayerSelection();
            }
            catch (Exception ex)
            {
                if (!IsCurrent(selection)) return;
                Log.Warn($"CVCIE 图层 {layer.Id} 显示失败，回退原图：{_filePath}", ex);
                if (syncControllerSelection && ReferenceEquals(_lastSuccessfulLayer, Layers[0]))
                {
                    RestoreLayerSelection();
                    return;
                }
                try
                {
                    var fallback = await PrepareLayerAsync(() => LoadSourceLayerAsync(Layers[0], selection.Token), selection.Token);
                    if (!IsCurrent(selection)) return;
                    DefaultLayer = fallback.Layer;
                    _imageView.SetLayerController(this);
                    if (!IsCurrent(selection)) return;
                    _imageView.SetDisplayLayerSource(fallback.Display);
                    if (IsCurrent(selection)) _lastSuccessfulLayer = DefaultLayer;
                }
                catch (OperationCanceledException) { }
                catch (Exception fallbackError)
                {
                    if (!IsCurrent(selection)) return;
                    Log.Warn($"CVRAW 和 Y 灰度回退均不可用，保留当前图像：{_filePath}", fallbackError);
                    RestoreLayerSelection();
                }
            }
            finally
            {
                if (ReferenceEquals(_selection, selection)) _selection = null;
            }
        }

        private void RestoreLayerSelection()
        {
            DefaultLayer = _lastSuccessfulLayer;
            _imageView.SetLayerController(this);
        }

        private bool IsCurrent(CancellationTokenSource selection) => !_disposed && !selection.IsCancellationRequested
            && ReferenceEquals(_selection, selection) && ReferenceEquals(_imageView.ComboBoxLayers.ItemsSource, Layers);

        private async Task<(WriteableBitmap Source, WriteableBitmap Display, ImageLayerDescriptor Layer)> PrepareLayerAsync(
            Func<Task<(WriteableBitmap Bitmap, ImageLayerDescriptor Layer)>> load, CancellationToken token,
            (WriteableBitmap Bitmap, ImageLayerDescriptor Layer)? cached = null)
        {
            // Hold the slot through large copies and decoding, while keeping a small cache hit immediate.
            bool useGate = cached is not { } hit || (hit.Bitmap.IsFrozen && EditableBitmapCopy.ShouldCopyInBackground(hit.Bitmap));
            if (useGate) await _loadGate.WaitAsync(token);
            try
            {
                // Cached pixels must belong to the revision that opened this view.
                using FileStream? verifiedCache = cached.HasValue && _fileRevision is { } revision
                    ? await Task.Run(() => revision.OpenRead(_filePath), token)
                    : null;
                var (bitmap, layer) = cached ?? await Task.Run(async () =>
                {
                    // Display loaders may open the path again. Hold this revision until they finish.
                    using FileStream? verified = _fileRevision?.OpenRead(_filePath);
                    return await load();
                }, token);
                token.ThrowIfCancellationRequested();
                WriteableBitmap display = bitmap;
                if (bitmap.IsFrozen)
                {
                    display = EditableBitmapCopy.ShouldCopyInBackground(bitmap)
                        ? await EditableBitmapCopy.CreateAsync(bitmap, token)
                        : bitmap.Clone();
                }
                return (bitmap, display, layer);
            }
            finally { if (useGate) _loadGate.Release(); }
        }

        private async Task<(WriteableBitmap Bitmap, ImageLayerDescriptor Layer)> LoadLayerAsync(ImageLayerDescriptor layer, CvcieBrightnessMode mode, double white, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (layer.Kind != ImageLayerKind.Derived) return await LoadSourceLayerAsync(layer, token);
            WriteableBitmap bitmap = layer.Id switch
            {
                "cie-srgb" when _rawColor != null => await CvcieSrgbRenderer.RenderRawForDisplayAsync(_rawColor, mode, white,
                    _imageView.Dispatcher, DisplayCacheBudgetBytes, token),
                "cie-srgb" => _liveXyz == null
                    ? await CvcieSrgbRenderer.RenderFileForDisplayAsync(_filePath, mode, white, _imageView.Dispatcher, DisplayCacheBudgetBytes, token)
                    : await CvcieSrgbRenderer.RenderForDisplayAsync(_liveXyz, mode, white, _imageView.Dispatcher, DisplayCacheBudgetBytes, token),
                "cie-x" => LoadCieChannel(0, token),
                "cie-y" => LoadCieChannel(1, token),
                "cie-z" => LoadCieChannel(2, token),
                _ => throw new InvalidOperationException($"未知的 CVCIE 图层：{layer.Id}"),
            };
            return (bitmap, layer);
        }

        public void CacheSrgb(WriteableBitmap bitmap, CvcieBrightnessMode mode, double white)
            => StoreCache("cie-srgb", bitmap, mode, white);

        private void StoreCache(string layerId, WriteableBitmap bitmap, CvcieBrightnessMode mode, double white)
        {
            if (layerId != "cie-srgb" && layerId is not ("cie-x" or "cie-y" or "cie-z")) return;
            // This is extra storage alongside the mutable display clone. Bound the sum, not each slot.
            long bytes = GetDisplayBitmapBytes(bitmap.PixelWidth, bitmap.PixelHeight, bitmap.Format.BitsPerPixel);
            bool srgb = layerId == "cie-srgb";
            if (srgb) _srgbCache = null;
            else _channelCache = null;
            // An uncached layer does not spend the budget of the other cached layer.
            if (bytes > DisplayCacheBudgetBytes) return;

            DisplayCache? other = srgb ? _channelCache : _srgbCache;
            if (bytes + (other?.Bytes ?? 0) > DisplayCacheBudgetBytes)
            {
                if (srgb) _channelCache = null;
                else _srgbCache = null;
            }
            var entry = new DisplayCache(layerId, mode, white, bitmap, bytes);
            if (srgb) _srgbCache = entry;
            else _channelCache = entry;
        }

        public void Dispose()
        {
            _disposed = true;
            _selection?.Cancel();
            _srgbCache = null;
            _channelCache = null;
            _liveSource = null;
        }

        private async Task<(WriteableBitmap Bitmap, ImageLayerDescriptor Layer)> LoadSourceLayerAsync(ImageLayerDescriptor layer, CancellationToken token)
        {
            BitmapSource? liveSource = _liveSource;
            if (liveSource != null)
            {
                if (liveSource is WriteableBitmap writable) return (writable, layer);
                if (liveSource.IsFrozen && liveSource.Format == PixelFormats.Rgb48 && EditableBitmapCopy.ShouldCopyInBackground(liveSource))
                {
                    WriteableBitmap editable = await _imageView.Dispatcher.InvokeAsync(
                        () => EditableBitmapCopy.CreateAsync(liveSource, token), DispatcherPriority.Normal, token).Task.Unwrap();
                    return (editable, layer);
                }
                // Decoded samples may be RGB while native calibration uses planar RGB or BGR.
                WriteableBitmap bitmap = new(liveSource);
                bitmap.Freeze();
                return (bitmap, layer);
            }
            if (_rawColor != null)
            {
                return (ConvertRawColorForDisplay(_rawColor, token), layer);
            }
            if (_associatedSource is { } associated)
            {
                using FileStream stream = associated.OpenRead();
                bool streamLargeRaw = string.Equals(Path.GetExtension(associated.Path), ".cvraw", StringComparison.OrdinalIgnoreCase);
                using CvcieDisplaySource source = ReadAssociatedImage(stream, _filePath, associated.Rows, associated.Cols,
                    loadPixels: true, token, streamLargeRaw);
                if (source.File.Channels < 3 && layer.SourceChannelIndex.HasValue) layer = Layers[0];
                return (await PrepareAssociatedDisplayAsync(source, token), layer);
            }
            if (!_isCie)
            {
                using CVCIEFile source = CVFileUtil.OpenLocalCVFile(_filePath, CVType.Raw);
                return (ConvertForDisplay(source, token), layer);
            }
            using CVCIEFile plane = LoadFileChannel(_filePath, 1, out WriteableBitmap? planeBitmap, token);
            layer = Layers.FirstOrDefault(item => item.Id == "cie-y") ?? Layers[0];
            return (planeBitmap ?? ConvertForDisplay(plane, token), layer);
        }

        private async Task<WriteableBitmap> PrepareAssociatedDisplayAsync(CvcieDisplaySource source, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            CVCIEFile file = source.File;
            if (source.StreamedRaw is { } raw)
            {
                return await _imageView.Dispatcher.InvokeAsync(() => MediaHelper.PrepareRawDisplayAsync(raw.Pixels.ReadExactly, file.Cols, file.Rows, raw.Format, token),
                    DispatcherPriority.Normal, token).Task.Unwrap();
            }
            if (file.Channels == 1 && file.Bpp is 32 or 64)
            {
                if (source.Decoded is { } decoded && EditableBitmapCopy.ShouldCopyInBackground(file.Cols, file.Rows, PixelFormats.Gray8.BitsPerPixel))
                {
                    Action<IntPtr, int> write = MediaHelper.PrepareDecodedFloatChannelWriter(decoded, token);
                    return await _imageView.Dispatcher.InvokeAsync(() =>
                        EditableBitmapCopy.CreateAsync(file.Cols, file.Rows, 96, 96, PixelFormats.Gray8, null, write, token),
                        DispatcherPriority.Normal, token).Task.Unwrap();
                }
                return MediaHelper.RenderFloatChannel(file, token, source.Decoded);
            }
            using OpenCvSharp.Mat? loaded = source.Decoded == null ? file.ToMat(showErrors: false) : null;
            OpenCvSharp.Mat mat = RequireDisplayMat(source.Decoded ?? loaded);
            if (MediaHelper.TryGetDisplayPixelFormat(mat.Type(), out PixelFormat format)
                && EditableBitmapCopy.ShouldCopyInBackground(mat.Cols, mat.Rows, format.BitsPerPixel))
            {
                // Associated layers are not cached. Fill the final bitmap while its source is still held.
                return await _imageView.Dispatcher.InvokeAsync(() => mat.PrepareDisplayBitmapAsync(format, token),
                    DispatcherPriority.Normal, token).Task.Unwrap();
            }
            return CreateFrozenDisplayBitmap(mat);
        }

        private static WriteableBitmap LoadRawCieChannel(RawColorMeasurementSource source, int index, CancellationToken token)
        {
            int channel = source.Channels == 1 ? 0 : index;
            if (!source.TryGetCachedChannel(channel, out var samples))
            {
                if (Rgb48MeasurementLayerRenderer.IsSupported && source.HasDeferredBitmap
                    && source.TryGetBitmapMatrixChannel(channel, out var bitmap, out var factors)
                    && Rgb48MeasurementLayerRenderer.TryRender(bitmap, factors, token) is { } preview)
                    return preview;
                samples = source.CreateChannel(channel, token);
            }
            return MediaHelper.RenderFloatChannel(samples, source.Width, source.Height, 32, token);
        }

        private static unsafe WriteableBitmap ConvertRawColorForDisplay(RawColorMeasurementSource source, CancellationToken token)
        {
            return source.BorrowRaw(raw =>
            {
                token.ThrowIfCancellationRequested();
                if (!source.IsPlanarRgb) return ConvertForDisplay(raw, token);

                int planeBytes = checked(raw.Cols * raw.Rows * (raw.Bpp / 8));
                OpenCvSharp.MatType planeType = OpenCvSharp.MatType.MakeType(raw.Depth, 1);
                fixed (byte* pointer = raw.Data)
                {
                    using OpenCvSharp.Mat red = OpenCvSharp.Mat.FromPixelData(raw.Rows, raw.Cols, planeType, (IntPtr)pointer);
                    using OpenCvSharp.Mat green = OpenCvSharp.Mat.FromPixelData(raw.Rows, raw.Cols, planeType, (IntPtr)(pointer + planeBytes));
                    using OpenCvSharp.Mat blue = OpenCvSharp.Mat.FromPixelData(raw.Rows, raw.Cols, planeType, (IntPtr)(pointer + 2 * planeBytes));
                    using OpenCvSharp.Mat bgr = new();
                    OpenCvSharp.Cv2.Merge(new[] { blue, green, red }, bgr);
                    return CreateFrozenDisplayBitmap(bgr);
                }
            });
        }

        private WriteableBitmap LoadCieChannel(int index, CancellationToken token)
        {
            if (_rawColor != null) return LoadRawCieChannel(_rawColor, index, token);
            if (_liveXyz == null)
            {
                using CVCIEFile planeFile = LoadFileChannel(_filePath, index, out WriteableBitmap? bitmap, token);
                return bitmap ?? ConvertForDisplay(planeFile, token);
            }

            if (_liveXyz.Channels == 1) index = 0;
            int length = checked(_liveXyz.Cols * _liveXyz.Rows * (_liveXyz.Bpp / 8));
            int offset = checked(index * length);
            if (_liveXyz.Bpp is 32 or 64)
            {
                // The capture already owns the measurement data. Retain only a read-only view of this plane.
                ReadOnlyMemory<byte> samples = _liveXyz.Data.AsMemory(offset, length);
                return MediaHelper.RenderFloatChannel(samples, _liveXyz.Cols, _liveXyz.Rows, _liveXyz.Bpp, token);
            }

            byte[] data = new byte[length];
            Buffer.BlockCopy(_liveXyz.Data, offset, data, 0, length);
            using CVCIEFile plane = new()
            {
                Cols = _liveXyz.Cols, Rows = _liveXyz.Rows, Bpp = _liveXyz.Bpp,
                Channels = 1, FileExtType = CVType.Raw, Data = data,
            };
            return ConvertForDisplay(plane, token);
        }

        internal static WriteableBitmap ConvertForDisplay(CVCIEFile file, CancellationToken token, OpenCvSharp.Mat? decoded = null)
        {
            token.ThrowIfCancellationRequested();
            if (file.Channels == 1 && file.Bpp is 32 or 64) return MediaHelper.RenderFloatChannel(file, token, decoded);
            using OpenCvSharp.Mat? loaded = decoded == null ? file.ToMat(showErrors: false) : null;
            return CreateFrozenDisplayBitmap(RequireDisplayMat(decoded ?? loaded));
        }

        private static OpenCvSharp.Mat RequireDisplayMat(OpenCvSharp.Mat? mat)
            => mat == null || mat.Empty() ? throw new InvalidDataException("原图或通道数据无法显示。") : mat;

        private static WriteableBitmap CreateFrozenDisplayBitmap(OpenCvSharp.Mat mat)
        {
            WriteableBitmap bitmap = mat.CreateDisplayBitmap();
            bitmap.Freeze();
            return bitmap;
        }

        private static IReadOnlyList<ImageLayerDescriptor> BuildLayers(string format, int cieChannels, int bpp, bool hasRgbLayers,
            bool includeSrgb = true, bool bgrSource = false)
        {
            string measurement = cieChannels switch
            {
                >= 3 => LocalizedText.Get("可测亮度和色度（CIE XYZ）"),
                1 => LocalizedText.Get("仅可测亮度（CIE Y）"),
                _ => LocalizedText.Get("无可用的 CIE 测量数据"),
            };
            string label = format switch { "CVRAW" => "RAW", "CVCIE" => "CIE", _ => format };
            if (cieChannels > 0 && format != "CVCIE") label += "+";
            List<ImageLayerDescriptor> layers = new()
            {
                new ImageLayerDescriptor
                {
                    Id = "composite",
                    DisplayName = label,
                    SourceDescription = $"{format} · {measurement}",
                    Kind = ImageLayerKind.Composite,
                    RememberOnImageChange = true,
                }
            };

            if (hasRgbLayers)
            {
                layers.AddRange(CreateRgbLayers(bgrSource));
            }

            if (cieChannels == 0)
            {
                return layers;
            }

            if (includeSrgb && CvcieSrgbRenderer.Supports(cieChannels, bpp))
            {
                layers.Add(new ImageLayerDescriptor
                {
                    Id = "cie-srgb",
                    DisplayName = LocalizedText.Get("真彩 sRGB（XYZ）"),
                    Kind = ImageLayerKind.Derived,
                    RememberOnImageChange = true,
                });
            }

            if (cieChannels >= 3)
            {
                layers.Add(new ImageLayerDescriptor
                {
                    Id = "cie-x",
                    DisplayName = "CIE X",
                    Kind = ImageLayerKind.Derived,
                });
                layers.Add(new ImageLayerDescriptor
                {
                    Id = "cie-y",
                    DisplayName = "CIE Y",
                    Kind = ImageLayerKind.Derived,
                });
                layers.Add(new ImageLayerDescriptor
                {
                    Id = "cie-z",
                    DisplayName = "CIE Z",
                    Kind = ImageLayerKind.Derived,
                });
            }
            else if (cieChannels == 1)
            {
                layers.Add(new ImageLayerDescriptor
                {
                    Id = "cie-y",
                    DisplayName = "Luminance",
                    Kind = ImageLayerKind.Derived,
                });
            }

            return layers;
        }

        private static bool IsBgrFormat(PixelFormat format)
            => format == PixelFormats.Bgr24 || format == PixelFormats.Bgr32 || format == PixelFormats.Bgra32 || format == PixelFormats.Pbgra32;

        private static IEnumerable<ImageLayerDescriptor> CreateRgbLayers(bool bgrSource)
        {
            yield return new ImageLayerDescriptor
            {
                Id = "red",
                DisplayName = "Red",
                Kind = ImageLayerKind.Channel,
                SourceChannelIndex = bgrSource ? 2 : 0,
            };
            yield return new ImageLayerDescriptor
            {
                Id = "green",
                DisplayName = "Green",
                Kind = ImageLayerKind.Channel,
                SourceChannelIndex = 1,
            };
            yield return new ImageLayerDescriptor
            {
                Id = "blue",
                DisplayName = "Blue",
                Kind = ImageLayerKind.Channel,
                SourceChannelIndex = bgrSource ? 0 : 2,
            };
        }
    }
}
