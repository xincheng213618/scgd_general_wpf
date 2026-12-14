using ColorVision.FileIO;
using ColorVision.Engine.Services.Devices.Camera.Local;
using Conoscope.ApplicationServices.Preprocess;
using Conoscope.Core;
using Conoscope.Processing.Preprocess;
using log4net;
using OpenCvSharp;
using System;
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
        private int centerReferenceVersion = -1;
        private ConoscopeUvReference? centerReference;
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

        internal string DescribeSource(ConoscopeSourceGeometry geometry) => FormattableString.Invariant(
            $"DataVersion={DataVersion}; SourceSize={Y?.Width}x{Y?.Height}; Center=({geometry.Center.X:R},{geometry.Center.Y:R}); PixelsPerDegree={geometry.PixelsPerDegree:R}; MaxAngle={geometry.MaxAngle:R}; Exposure={ExposureSummary}; Processing={ProcessingDescription}");

        internal ConoscopeUvReference? GetCenterReference()
        {
            lock (loadSync)
            {
                if (X == null || Y == null || Z == null) return null;
                if (centerReferenceVersion != dataVersion)
                {
                    centerReference = ConoscopeColorimetry.CalculateCenterReference(X, Y, Z);
                    centerReferenceVersion = dataVersion;
                }
                return centerReference;
            }
        }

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

        private static ConoscopeCvcieSource OpenCvcieSource(string fileName)
        {
            if (!string.Equals(Path.GetExtension(fileName), ".cvcie", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(Properties.Resources.SourceRequiresCvcieOrCalibratedCvraw);
            return new ConoscopeCvcieSource(fileName);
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
            ClearData();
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

        public bool Reload(ConoscopePreprocessOptions options, bool applyPreprocess = false)
        {
            string fileName;
            LoadRequest request;
            lock (loadSync)
            {
                if (string.IsNullOrWhiteSpace(FileName) || IsLoading) return false;
                fileName = FileName;
                request = BeginLoad();
            }

            DeferredLoadResult? candidate = null;
            try
            {
                string? exposureSummary;
                using (CalibratedRawFileReader? rawSource = OpenRawSource(fileName))
                using (ConoscopeCvcieSource? cieSource = rawSource == null ? OpenCvcieSource(fileName) : null)
                {
                    Mat y = ReadChannelMat(1, rawSource, cieSource, out exposureSummary, request.Cancellation.Token);
                    try
                    {
                        ClampIfEnabled(y, options);
                    }
                    catch
                    {
                        y.Dispose();
                        throw;
                    }

                    // The deferred loader owns Y from here and frees all
                    // candidate channels if reading or preprocessing fails.
                    candidate = LoadDeferredChannels(rawSource, cieSource, options, applyPreprocess, y, request.Cancellation.Token, log);
                }

                string optionsJson = Newtonsoft.Json.JsonConvert.SerializeObject(options);
                string processingDescription = applyPreprocess
                    ? $"AppliedPreprocess; Options={optionsJson}"
                    : $"ReloadedSource; ClampNonPositive={options.ClampNonPositiveXyz}; Options={optionsJson}";
                if (!TryCommitFull(request, fileName, exposureSummary, candidate, processingDescription))
                    return false;

                candidate = null;
                if (LoadError != null && IsCurrent(request)) SetLoadState(false, null);
                return true;
            }
            catch (OperationCanceledException) when (request.Cancellation.IsCancellationRequested)
            {
                return false;
            }
            finally
            {
                candidate?.Dispose();
                Release(request);
            }
        }

        public void Dispose()
        {
            CancelPendingLoad();
            lastOpen = null;
            ClearData();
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
            ConoscopeCvcieSource? cieSource = null;

            try
            {
                await loadGate.WaitAsync(request.Cancellation.Token);
                gateAcquired = true;
                request.Cancellation.Token.ThrowIfCancellationRequested();
                totalStopwatch.Start();

                InitialLoadResult initial = await Task.Run(
                    () =>
                    {
                        rawSource = OpenRawSource(fileName);
                        if (rawSource == null) cieSource = OpenCvcieSource(fileName);
                        return LoadInitialChannel(rawSource, cieSource, options, applyPreprocess, request.Cancellation.Token);
                    },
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
                    () => LoadDeferredChannels(rawSource, cieSource, options, applyPreprocess, jointY, request.Cancellation.Token));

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
                cieSource?.Dispose();
                if (gateAcquired)
                {
                    loadGate.Release();
                }

                if (IsCurrent(request)) SetLoadState(false, LoadError);
                Release(request);
            }
        }

        private static InitialLoadResult LoadInitialChannel(
            CalibratedRawFileReader? rawSource,
            ConoscopeCvcieSource? cieSource,
            ConoscopePreprocessOptions options,
            bool applyPreprocess,
            CancellationToken cancellationToken)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            Mat? y = null;
            try
            {
                bool requiresJointPreprocess = applyPreprocess && options.DustRemovalEnabled;
                y = ReadChannelMat(1, rawSource, cieSource, out string? exposureSummary, cancellationToken);
                if (!requiresJointPreprocess) cieSource?.ReleaseForPreview();
                int cols = y.Cols;
                int rows = y.Rows;
                cancellationToken.ThrowIfCancellationRequested();
                ClampIfEnabled(y, options);
                double loadMilliseconds = stopwatch.Elapsed.TotalMilliseconds;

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
            CalibratedRawFileReader? rawSource,
            ConoscopeCvcieSource? cieSource,
            ConoscopePreprocessOptions options,
            bool applyPreprocess,
            Mat? jointY,
            CancellationToken cancellationToken,
            ILog? log = null)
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
                x ??= ReadChannelMat(0, rawSource, cieSource, out _, cancellationToken);
                ClampIfEnabled(x, options);
                cancellationToken.ThrowIfCancellationRequested();

                z ??= ReadChannelMat(2, rawSource, cieSource, out _, cancellationToken);
                ClampIfEnabled(z, options);
                cancellationToken.ThrowIfCancellationRequested();

                if (applyPreprocess && y != null)
                {
                    ConoscopePreprocessPipeline.Apply(ref x, ref y, ref z, options, log);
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

        private static Mat ReadChannelMat(int channelIndex, CalibratedRawFileReader? rawSource, ConoscopeCvcieSource? cieSource,
            out string? exposureSummary, CancellationToken cancellationToken = default)
        {
            if (cieSource != null)
            {
                exposureSummary = channelIndex == 1 ? FormatExposureSummary(cieSource.Exposure) : null;
                return cieSource.ReadChannel(channelIndex, cancellationToken);
            }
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

            using CVCIEFile file = rawSource!.ReadChannel(channelIndex, cancellationToken);
            exposureSummary = channelIndex == 1 ? FormatExposureSummary(file.Exp) : null;
            return CreateMat(file);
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

        private bool TryCommitFull(LoadRequest request, string fileName, string? exposureSummary, DeferredLoadResult data, string? processingDescription = null)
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
                if (processingDescription != null) ProcessingDescription = processingDescription;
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

        private void ClearData()
        {
            lock (loadSync)
            {
                X?.Dispose();
                X = null;
                Y?.Dispose();
                Y = null;
                Z?.Dispose();
                Z = null;
                MarkDataChanged();
            }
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
