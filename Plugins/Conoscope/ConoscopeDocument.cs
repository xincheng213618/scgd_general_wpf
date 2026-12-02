using ColorVision.FileIO;
using ColorVision.Engine.Services.Devices.Camera.Local;
using Conoscope.ApplicationServices.Preprocess;
using Conoscope.Processing.Preprocess;
using log4net;
using OpenCvSharp;
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Conoscope
{
    internal enum ConoscopeDocumentChangeKind
    {
        InitialDisplayReady,
        DeferredChannelsReady
    }

    internal sealed class ConoscopeDocumentChangedEventArgs : EventArgs
    {
        public ConoscopeDocumentChangedEventArgs(ConoscopeDocumentChangeKind kind)
        {
            Kind = kind;
        }

        public ConoscopeDocumentChangeKind Kind { get; }
    }

    internal sealed class ConoscopeDocumentLoadFailedEventArgs : EventArgs
    {
        public ConoscopeDocumentLoadFailedEventArgs(Exception exception, bool initialDisplayCompleted)
        {
            Exception = exception;
            InitialDisplayCompleted = initialDisplayCompleted;
        }

        public Exception Exception { get; }
        public bool InitialDisplayCompleted { get; }
    }

    /// <summary>
    /// Owns one CIE measurement document and its Mat lifetime. Loading remains latest-wins and
    /// publishes Y before X/Z whenever preprocessing allows it. Published buffers are
    /// read-only: preprocessing must replace them, since background exports can retain
    /// OpenCV headers after this document releases its own references.
    /// </summary>
    internal sealed class ConoscopeDocument : IDisposable
    {
        // Optional reader capabilities keep older supported hosts on their existing paths.
        private static readonly Func<string, int>? readReplayableRawChannelCount = typeof(CalibratedRawFileReader)
            .GetMethod("ReadReplayableChannelCount", [typeof(string)])?.CreateDelegate<Func<string, int>>();
        private static readonly Func<CalibratedRawFileReader, int, CancellationToken, (Mat Pixels, float[] Exposure)>? readRawChannelMat =
            typeof(CalibratedRawFileReader).GetMethod(nameof(CalibratedRawFileReader.ReadChannelMat), [typeof(int), typeof(CancellationToken)])
                ?.CreateDelegate<Func<CalibratedRawFileReader, int, CancellationToken, (Mat Pixels, float[] Exposure)>>();
        private static readonly Func<CalibratedRawFileReader, CancellationToken, (Mat X, Mat Z)?>? tryReadRawXzMats =
            typeof(CalibratedRawFileReader).GetMethod(nameof(CalibratedRawFileReader.TryReadXzMats), [typeof(CancellationToken)])
                ?.CreateDelegate<Func<CalibratedRawFileReader, CancellationToken, (Mat X, Mat Z)?>>();

        private readonly ILog log;
        private readonly object loadSync = new();
        private readonly SemaphoreSlim loadGate = new(1, 1);
        private CancellationTokenSource? loadCancellation;
        private int loadVersion;
        private int dataVersion;
        private OpenRequest? lastOpen;

        public ConoscopeDocument(ILog log)
        {
            this.log = log ?? throw new ArgumentNullException(nameof(log));
        }

        public Mat? X { get; private set; }
        public Mat? Y { get; private set; }
        public Mat? Z { get; private set; }
        public string FileName { get; private set; } = string.Empty;
        public string? ExposureSummary { get; private set; }
        public bool HasDisplayData => Y != null;
        public bool HasXyzData => X != null && Y != null && Z != null;
        public int DataVersion => Volatile.Read(ref dataVersion);
        public string ProcessingDescription { get; private set; } = string.Empty;
        public bool IsLoading { get; private set; }
        public Exception? LoadError { get; private set; }
        public bool CanRetryLoad => !IsLoading && LoadError != null && lastOpen != null;

        internal static bool CanOpenFile(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName) || !(CVFileReadCache.GetCachedLength(fileName).HasValue || File.Exists(fileName))) return false;
            try
            {
                string extension = Path.GetExtension(fileName);
                if (string.Equals(extension, ".cvraw", StringComparison.OrdinalIgnoreCase))
                {
                    if (readReplayableRawChannelCount != null) return readReplayableRawChannelCount(fileName) == 3;
                    using CalibratedRawFileReader? raw = OpenRawSource(fileName);
                    return raw != null;
                }
                if (!string.Equals(extension, ".cvcie", StringComparison.OrdinalIgnoreCase)) return false;
                int headerEnd = CVFileUtil.ReadCIEFileHeader(fileName, out CVCIEFile header);
                using (header)
                    return headerEnd > 0 && header.Bpp == 32
                        && header.Channels >= 3 && header.Rows > 0 && header.Cols > 0;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or OverflowException or Newtonsoft.Json.JsonException)
            {
                return false;
            }
        }

        private static CalibratedRawFileReader? OpenRawSource(string fileName)
        {
            if (!string.Equals(Path.GetExtension(fileName), ".cvraw", StringComparison.OrdinalIgnoreCase)) return null;
            var raw = new CalibratedRawFileReader(fileName);
            if (raw.Channels == 3) return raw;
            raw.Dispose();
            throw new InvalidDataException(Properties.Resources.SourceRequiresXyzChannels);
        }

        public event EventHandler<ConoscopeDocumentChangedEventArgs>? Changed;
        public event EventHandler<ConoscopeDocumentLoadFailedEventArgs>? LoadFailed;
        public event EventHandler? LoadStateChanged;

        public Task OpenAsync(
            string fileName,
            string? exposureSummary,
            ConoscopePreprocessOptions options,
            bool applyPreprocess)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

            string? requestedExposureSummary = string.IsNullOrWhiteSpace(exposureSummary) ? null : exposureSummary;
            LoadRequest request = BeginLoad();
            ClearData(cancelPendingLoad: false);
            FileName = string.Empty;
            ExposureSummary = null;
            ProcessingDescription = $"InitialPreprocess={applyPreprocess}; Options={Newtonsoft.Json.JsonConvert.SerializeObject(options)}";
            lastOpen = new(fileName, requestedExposureSummary, options, applyPreprocess);
            SetLoadState(true, null);
            return LoadAsync(fileName, requestedExposureSummary, options, applyPreprocess, request);
        }

        public Task RetryLoadAsync()
        {
            if (!CanRetryLoad || lastOpen is not { } request) return Task.CompletedTask;
            // Reload all channels with the original options; never combine retained Y
            // with X/Z from a file that may have been repaired or replaced on disk.
            return OpenAsync(request.FileName, request.ExposureSummary, request.Options, request.ApplyPreprocess);
        }

        public void Reload(ConoscopePreprocessOptions options)
        {
            string fileName = FileName;
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return;
            }

            CancelPendingLoad();
            ClearData(cancelPendingLoad: false);

            Mat? x = null;
            Mat? y = null;
            Mat? z = null;
            try
            {
                using CalibratedRawFileReader? rawSource = OpenRawSource(fileName);
                x = ReadChannelMat(fileName, 0, rawSource, out _);
                y = ReadChannelMat(fileName, 1, rawSource, out string? exposureSummary);
                ExposureSummary ??= exposureSummary;
                int cols = y.Cols;
                int rows = y.Rows;
                z = ReadChannelMat(fileName, 2, rawSource, out _);

                int clampedX = ClampIfEnabled(x, options);
                int clampedY = ClampIfEnabled(y, options);
                int clampedZ = ClampIfEnabled(z, options);
                if (clampedX + clampedY + clampedZ > 0)
                {
                    log.Warn($"加载时已将 XYZ<=0 修正为 {options.PositiveFloor}: X={clampedX}, Y={clampedY}, Z={clampedZ}");
                }

                X = x;
                Y = y;
                Z = z;
                ProcessingDescription = $"ReloadedSource; ClampNonPositive={options.ClampNonPositiveXyz}; Options={Newtonsoft.Json.JsonConvert.SerializeObject(options)}";
                x = null;
                y = null;
                z = null;
                MarkDataChanged();
                log.Info($"已加载 CIE XYZ 数据: {cols}x{rows}, Bpp=32");
            }
            finally
            {
                x?.Dispose();
                y?.Dispose();
                z?.Dispose();
            }
        }

        public void ApplyPreprocess(ConoscopePreprocessOptions options)
        {
            Mat? x = X;
            Mat? y = Y;
            Mat? z = Z;
            try
            {
                ConoscopePreprocessPipeline.Apply(ref x, ref y, ref z, options, log);
                ProcessingDescription = $"AppliedPreprocess; Options={Newtonsoft.Json.JsonConvert.SerializeObject(options)}";
            }
            finally
            {
                // The pipeline publishes each successfully replaced channel through
                // its ref argument. Keep the document on valid Mats even if a later
                // channel fails instead of retaining a disposed reference.
                X = x;
                Y = y;
                Z = z;
                MarkDataChanged();
            }
        }

        public void Dispose()
        {
            CancelPendingLoad();
            lastOpen = null;
            ClearData(cancelPendingLoad: false);
        }

        private async Task LoadAsync(
            string fileName,
            string? requestedExposureSummary,
            ConoscopePreprocessOptions options,
            bool applyPreprocess,
            LoadRequest request)
        {
            bool gateAcquired = false;
            bool initialDisplayCompleted = false;
            Stopwatch totalStopwatch = new();
            CalibratedRawFileReader? rawSource = null;

            try
            {
                await loadGate.WaitAsync(request.Cancellation.Token);
                gateAcquired = true;
                request.Cancellation.Token.ThrowIfCancellationRequested();
                totalStopwatch.Start();

                rawSource = await Task.Run(() => OpenRawSource(fileName), request.Cancellation.Token);

                InitialLoadResult initial = await Task.Run(
                    () => LoadInitialChannel(fileName, rawSource, options, applyPreprocess, request.Cancellation.Token),
                    request.Cancellation.Token);

                if (!initial.RequiresJointPreprocess)
                {
                    if (!TryCommitInitial(request, fileName, requestedExposureSummary ?? initial.ExposureSummary, initial.Y))
                    {
                        initial.Y.Dispose();
                        return;
                    }

                    initialDisplayCompleted = true;
                    PublishChanged(ConoscopeDocumentChangeKind.InitialDisplayReady);
                    log.Info(
                        $"打开Conoscope图像完成: 文件={fileName}, 尺寸={initial.Cols}x{initial.Rows}, 加载={initial.LoadMilliseconds:F0}ms, 预处理={initial.PreprocessMilliseconds:F0}ms, 总耗时={totalStopwatch.Elapsed.TotalMilliseconds:F0}ms, 自动预处理={initial.AutoPreprocessApplied}, 后台XZ=True");
                }
                else if (!IsCurrent(request))
                {
                    initial.Y.Dispose();
                    return;
                }

                Mat? jointY = initial.RequiresJointPreprocess ? initial.Y : null;
                // Do not pass the token to Task.Run here: jointY ownership has moved
                // into the delegate and its finally block must run even if cancellation
                // happens before the work is scheduled.
                DeferredLoadResult deferred = await Task.Run(
                    () => LoadDeferredChannels(fileName, rawSource, options, applyPreprocess, jointY, request.Cancellation.Token));

                if (deferred.Y != null)
                {
                    if (!TryCommitFull(request, fileName, requestedExposureSummary ?? initial.ExposureSummary, deferred))
                    {
                        deferred.Dispose();
                        return;
                    }

                    initialDisplayCompleted = true;
                    PublishChanged(ConoscopeDocumentChangeKind.InitialDisplayReady);
                    log.Info(
                        $"打开Conoscope图像完成: 文件={fileName}, 尺寸={initial.Cols}x{initial.Rows}, 加载={initial.LoadMilliseconds:F0}ms, 预处理={initial.PreprocessMilliseconds + deferred.ElapsedMilliseconds:F0}ms, 总耗时={totalStopwatch.Elapsed.TotalMilliseconds:F0}ms, 自动预处理={initial.AutoPreprocessApplied}, 后台XZ=False");
                }
                else
                {
                    if (!TryCommitDeferred(request, deferred))
                    {
                        deferred.Dispose();
                        return;
                    }

                    PublishChanged(ConoscopeDocumentChangeKind.DeferredChannelsReady);
                    log.Info($"后台 XZ 初始化完成: 文件={fileName}, 耗时={deferred.ElapsedMilliseconds:F0}ms, 自动预处理={applyPreprocess}");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!IsCurrent(request))
                {
                    return;
                }

                if (initialDisplayCompleted)
                {
                    log.Warn($"后台加载 Conoscope XZ 数据失败: 文件={fileName}, 错误={ex.Message}", ex);
                }
                else
                {
                    log.Error($"打开Conoscope图像失败: {ex.Message}", ex);
                }

                SetLoadState(true, ex);
                PublishLoadFailed(ex, initialDisplayCompleted);
            }
            finally
            {
                rawSource?.Dispose();
                if (gateAcquired)
                {
                    loadGate.Release();
                }

                if (IsCurrent(request)) SetLoadState(false, LoadError);
                Release(request);
            }
        }

        private static InitialLoadResult LoadInitialChannel(
            string fileName,
            CalibratedRawFileReader? rawSource,
            ConoscopePreprocessOptions options,
            bool applyPreprocess,
            CancellationToken cancellationToken)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            Mat? y = null;
            try
            {
                y = ReadChannelMat(fileName, 1, rawSource, out string? exposureSummary, cancellationToken);
                int cols = y.Cols;
                int rows = y.Rows;
                cancellationToken.ThrowIfCancellationRequested();
                ClampIfEnabled(y, options);
                double loadMilliseconds = stopwatch.Elapsed.TotalMilliseconds;

                bool requiresJointPreprocess = applyPreprocess && options.DustRemovalEnabled;
                double preprocessMilliseconds = 0;
                if (applyPreprocess && !requiresJointPreprocess)
                {
                    stopwatch.Restart();
                    ConoscopePreprocessPipeline.ApplyToSingleChannel(ref y, options);
                    preprocessMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
                }

                cancellationToken.ThrowIfCancellationRequested();
                InitialLoadResult result = new(
                    y!,
                    exposureSummary,
                    cols,
                    rows,
                    loadMilliseconds,
                    preprocessMilliseconds,
                    applyPreprocess,
                    requiresJointPreprocess);
                y = null;
                return result;
            }
            finally
            {
                y?.Dispose();
            }
        }

        private static DeferredLoadResult LoadDeferredChannels(
            string fileName,
            CalibratedRawFileReader? rawSource,
            ConoscopePreprocessOptions options,
            bool applyPreprocess,
            Mat? jointY,
            CancellationToken cancellationToken)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            Mat? x = null;
            Mat? y = jointY;
            Mat? z = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (rawSource != null && tryReadRawXzMats?.Invoke(rawSource, cancellationToken) is { } pair)
                    (x, z) = pair;
                x ??= ReadChannelMat(fileName, 0, rawSource, out _, cancellationToken);
                ClampIfEnabled(x, options);
                cancellationToken.ThrowIfCancellationRequested();

                z ??= ReadChannelMat(fileName, 2, rawSource, out _, cancellationToken);
                ClampIfEnabled(z, options);
                cancellationToken.ThrowIfCancellationRequested();

                if (applyPreprocess && y != null)
                {
                    ConoscopePreprocessPipeline.Apply(ref x, ref y, ref z, options);
                }
                else if (applyPreprocess)
                {
                    ConoscopePreprocessPipeline.ApplyToSingleChannel(ref x, options);
                    cancellationToken.ThrowIfCancellationRequested();
                    ConoscopePreprocessPipeline.ApplyToSingleChannel(ref z, options);
                }

                cancellationToken.ThrowIfCancellationRequested();
                DeferredLoadResult result = new(x!, y, z!, stopwatch.Elapsed.TotalMilliseconds);
                x = null;
                y = null;
                z = null;
                return result;
            }
            finally
            {
                x?.Dispose();
                y?.Dispose();
                z?.Dispose();
            }
        }

        private static Mat ReadChannelMat(string fileName, int channelIndex, CalibratedRawFileReader? rawSource,
            out string? exposureSummary, CancellationToken cancellationToken = default)
        {
            if (rawSource != null && readRawChannelMat != null)
            {
                var (pixels, exposure) = readRawChannelMat(rawSource, channelIndex, cancellationToken);
                try
                {
                    exposureSummary = channelIndex == 1 ? FormatExposureSummary(exposure) : null;
                    return pixels;
                }
                catch { pixels.Dispose(); throw; }
            }

            if (rawSource == null && string.Equals(Path.GetExtension(fileName), ".cvcie", StringComparison.OrdinalIgnoreCase)
                && TryReadCvcieMat(fileName, channelIndex, out exposureSummary, cancellationToken) is { } direct)
                return direct;

            using CVCIEFile file = ReadChannel(fileName, channelIndex, rawSource, cancellationToken);
            exposureSummary = channelIndex == 1 ? FormatExposureSummary(file.Exp) : null;
            return CreateMat(file);
        }

        private static unsafe Mat? TryReadCvcieMat(string fileName, int channelIndex, out string? exposureSummary,
            CancellationToken cancellationToken)
        {
            exposureSummary = null;
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // CVCIE is read from disk with FileShare.Read by the standard channel reader.
                using FileStream stream = File.OpenRead(fileName);
                int headerEnd = CVFileUtil.ReadCIEFileHeader(stream, out CVCIEFile file, maximumChannels: 3);
                using (file)
                {
                    if (headerEnd <= 0 || file.Version is < 1 or > 3 || file.Bpp != 32 || file.Channels != 3
                        || file.Cols <= 0 || file.Rows <= 0)
                        return null;

                    long planeBytes = checked((long)file.Cols * file.Rows * sizeof(float));
                    if (planeBytes > Array.MaxLength)
                        return null;

                    stream.Position = headerEnd;
                    int prefixSize = file.Version == 2 ? sizeof(long) : sizeof(int);
                    Span<byte> length = stackalloc byte[sizeof(long)];
                    stream.ReadExactly(length[..prefixSize]);
                    long declaredBytes = file.Version == 2 ? BinaryPrimitives.ReadInt64LittleEndian(length) : BinaryPrimitives.ReadInt32LittleEndian(length);
                    if (declaredBytes < planeBytes * file.Channels || declaredBytes > stream.Length - stream.Position)
                        return null;

                    stream.Position += planeBytes * channelIndex;
                    cancellationToken.ThrowIfCancellationRequested();
                    Mat? plane = new(file.Rows, file.Cols, MatType.CV_32FC1);
                    try
                    {
                        nint data = plane.Data;
                        if (data == 0 || plane.Step() != (long)file.Cols * sizeof(float))
                            return null;

                        Span<byte> pixels = new(data.ToPointer(), (int)planeBytes);
                        int blockBytes = cancellationToken.CanBeCanceled ? 81920 : 1024 * 1024;
                        while (!pixels.IsEmpty)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            int count = Math.Min(blockBytes, pixels.Length);
                            stream.ReadExactly(pixels[..count]);
                            pixels = pixels[count..];
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        exposureSummary = channelIndex == 1 ? FormatExposureSummary(file.Exp) : null;
                        Mat result = plane;
                        plane = null;
                        return result;
                    }
                    finally { plane?.Dispose(); }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OverflowException or NotSupportedException)
            {
                // Retry unusual or unreadable files through the established validation/error path.
                return null;
            }
        }

        private static CVCIEFile ReadChannel(
            string fileName,
            int channelIndex,
            CalibratedRawFileReader? rawSource,
            CancellationToken cancellationToken = default)
        {
            if (rawSource != null) return rawSource.ReadChannel(channelIndex, cancellationToken);
            if (!string.Equals(Path.GetExtension(fileName), ".cvcie", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(Properties.Resources.SourceRequiresCvcieOrCalibratedCvraw);
            bool channelRead = CVFileUtil.ReadCIEFileChannel(fileName, channelIndex, out CVCIEFile file, cancellationToken);
            try
            {
                if (file.Bpp != 32)
                {
                    throw new InvalidDataException(string.Format(Properties.Resources.CvcieRequiresFloat32, file.Bpp));
                }

                if (file.Channels < 3)
                {
                    throw new InvalidDataException(string.Format(Properties.Resources.CvcieRequiresColorChannels, file.Channels));
                }

                long channelSize = checked((long)file.Rows * file.Cols * sizeof(float));
                if (channelSize > int.MaxValue)
                {
                    throw new InvalidDataException(Properties.Resources.CvcieChannelDataTooLarge);
                }

                if (!channelRead || file.Data == null || file.Data.Length != (int)channelSize)
                {
                    throw new InvalidDataException(Properties.Resources.CvcieIncompleteXyzData);
                }

                return file;
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }

        private static unsafe Mat CreateMat(CVCIEFile file)
        {
            fixed (byte* data = file.Data)
            {
                using Mat raw = Mat.FromPixelData(file.Rows, file.Cols, MatType.CV_32FC1, (nint)data);
                return raw.Clone();
            }
        }

        private static int ClampIfEnabled(Mat? channel, ConoscopePreprocessOptions options)
        {
            return channel == null || !options.ClampNonPositiveXyz
                ? 0
                : XyzClampProcessor.ClampNonPositive(channel, options.PositiveFloor);
        }

        private static string? FormatExposureSummary(float[]? exposure)
        {
            if (exposure == null || exposure.Length == 0)
            {
                return null;
            }

            string[] values = new string[exposure.Length];
            for (int index = 0; index < exposure.Length; index++)
            {
                values[index] = exposure[index].ToString("F0");
            }

            return string.Join(",", values);
        }

        private LoadRequest BeginLoad()
        {
            lock (loadSync)
            {
                loadVersion++;
                loadCancellation?.Cancel();
                CancellationTokenSource cancellation = new();
                loadCancellation = cancellation;
                return new LoadRequest(loadVersion, cancellation);
            }
        }

        private bool IsCurrent(LoadRequest request)
        {
            lock (loadSync)
            {
                return IsCurrentCore(request);
            }
        }

        private bool TryCommitInitial(LoadRequest request, string fileName, string? exposureSummary, Mat y)
        {
            lock (loadSync)
            {
                if (!IsCurrentCore(request))
                {
                    return false;
                }

                FileName = fileName;
                ExposureSummary = exposureSummary;
                Y = y;
                MarkDataChanged();
                return true;
            }
        }

        private bool TryCommitFull(LoadRequest request, string fileName, string? exposureSummary, DeferredLoadResult data)
        {
            lock (loadSync)
            {
                if (!IsCurrentCore(request))
                {
                    return false;
                }

                X?.Dispose();
                Y?.Dispose();
                Z?.Dispose();
                FileName = fileName;
                ExposureSummary = exposureSummary;
                X = data.X;
                Y = data.Y;
                Z = data.Z;
                MarkDataChanged();
                return true;
            }
        }

        private bool TryCommitDeferred(LoadRequest request, DeferredLoadResult data)
        {
            lock (loadSync)
            {
                if (!IsCurrentCore(request))
                {
                    return false;
                }

                X?.Dispose();
                Z?.Dispose();
                X = data.X;
                Z = data.Z;
                MarkDataChanged();
                return true;
            }
        }

        private bool IsCurrentCore(LoadRequest request)
        {
            return !request.Cancellation.IsCancellationRequested
                && request.Version == loadVersion
                && ReferenceEquals(request.Cancellation, loadCancellation);
        }

        private void PublishChanged(ConoscopeDocumentChangeKind kind)
        {
            EventHandler<ConoscopeDocumentChangedEventArgs>? handlers = Changed;
            if (handlers == null)
            {
                return;
            }

            ConoscopeDocumentChangedEventArgs args = new(kind);
            foreach (Delegate subscriber in handlers.GetInvocationList())
            {
                try
                {
                    ((EventHandler<ConoscopeDocumentChangedEventArgs>)subscriber)(this, args);
                }
                catch (Exception ex)
                {
                    log.Error($"Conoscope 文档变更观察者执行失败: kind={kind}, error={ex.Message}", ex);
                }
            }
        }

        private void PublishLoadFailed(Exception exception, bool initialDisplayCompleted)
        {
            EventHandler<ConoscopeDocumentLoadFailedEventArgs>? handlers = LoadFailed;
            if (handlers == null)
            {
                return;
            }

            ConoscopeDocumentLoadFailedEventArgs args = new(exception, initialDisplayCompleted);
            foreach (Delegate subscriber in handlers.GetInvocationList())
            {
                try
                {
                    ((EventHandler<ConoscopeDocumentLoadFailedEventArgs>)subscriber)(this, args);
                }
                catch (Exception ex)
                {
                    log.Error($"Conoscope 文档加载失败观察者执行失败: {ex.Message}", ex);
                }
            }
        }

        private void MarkDataChanged()
        {
            Interlocked.Increment(ref dataVersion);
        }

        private void CancelPendingLoad()
        {
            lock (loadSync)
            {
                loadVersion++;
                loadCancellation?.Cancel();
                loadCancellation = null;
            }
            SetLoadState(false, null);
        }

        private void SetLoadState(bool loading, Exception? error)
        {
            IsLoading = loading;
            LoadError = error;
            if (LoadStateChanged == null) return;
            foreach (EventHandler observer in LoadStateChanged.GetInvocationList())
            {
                try { observer(this, EventArgs.Empty); }
                catch (Exception ex) { log.Error("Conoscope load-state observer failed", ex); }
            }
        }

        private void Release(LoadRequest request)
        {
            lock (loadSync)
            {
                if (ReferenceEquals(loadCancellation, request.Cancellation))
                {
                    loadCancellation = null;
                }
            }

            request.Cancellation.Dispose();
        }

        private void ClearData(bool cancelPendingLoad = true)
        {
            if (cancelPendingLoad)
            {
                CancelPendingLoad();
            }

            X?.Dispose();
            X = null;
            Y?.Dispose();
            Y = null;
            Z?.Dispose();
            Z = null;
            MarkDataChanged();
        }

        private sealed record LoadRequest(int Version, CancellationTokenSource Cancellation);
        private sealed record OpenRequest(string FileName, string? ExposureSummary, ConoscopePreprocessOptions Options, bool ApplyPreprocess);

        private sealed record InitialLoadResult(
            Mat Y,
            string? ExposureSummary,
            int Cols,
            int Rows,
            double LoadMilliseconds,
            double PreprocessMilliseconds,
            bool AutoPreprocessApplied,
            bool RequiresJointPreprocess);

        private sealed record DeferredLoadResult(Mat X, Mat? Y, Mat Z, double ElapsedMilliseconds) : IDisposable
        {
            public void Dispose()
            {
                X.Dispose();
                Y?.Dispose();
                Z.Dispose();
            }
        }
    }
}
