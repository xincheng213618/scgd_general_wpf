using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Tif;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WpfMessageBox = System.Windows.MessageBox;

namespace ColorVision.ImageEditor;

public partial class ImageView
{
    private readonly List<IImageContentProvider> _contentProviders = new();
    private CancellationTokenSource? _staticOpenCancellation;
    private CancellationToken _preserveViewportOpenToken;
    private IImageOpen? _retainedOpenerDuringProbe;
    private bool _publishingDecodedContent;
    private long _cameraRecordContentVersion = -1;
    public Task ImageOpenCompletion { get; private set; } = Task.CompletedTask;
    /// <summary>The file request has replaced the metadata, but the canvas still holds the preceding pixels.</summary>
    public bool IsDisplayingPreviousImage => _document.RetainedSnapshotMetadata.HasValue;
    public IImageContentCapability? ImageContentCapability => _document.Capability;
    public DecodedImageContent? ImageContent => _document.Content;
    public long ContentVersion => _document.ContentVersion;

    /// <summary>Recorded camera identity for the current image content.</summary>
    public ImageCameraInformation? SourceCamera => _cameraRecordContentVersion == ContentVersion
        ? _document.ParameterRecord?.Acquisition?.Camera : null;

    /// <summary>Publishes provenance without granting any capability to the current pixels.</summary>
    public void SetImageParameterRecord(ColorVisionTiffParameters parameters)
    {
        Dispatcher.VerifyAccess();
        ArgumentNullException.ThrowIfNull(parameters);
        ObjectDisposedException.ThrowIf(_document.IsDisposed, this);
        _document.ParameterRecord = parameters;
        _cameraRecordContentVersion = ContentVersion;
        Opentif.ApplyColorVisionMetadata(Config, parameters);
        if (_publishingDecodedContent) _statusBarImageRevision = -1;
        else if (_statusBarImageInfo != null) RefreshImageStatusBar();
    }

    public IDisposable BeginImageContentPublication() => BeginImageContentPublication(null);

    public IDisposable BeginImageContentPublication(Func<bool>? shouldNotify)
    {
        Dispatcher.VerifyAccess();
        bool previous = _publishingDecodedContent;
        _publishingDecodedContent = true;
        return new PublicationScope(() =>
        {
            _publishingDecodedContent = previous;
            if (!previous && (shouldNotify?.Invoke() ?? true)) NotifyImageSourceLoaded();
        });
    }

    private sealed class PublicationScope(Action complete) : IDisposable
    {
        private Action? _complete = complete;
        public void Dispose() => Interlocked.Exchange(ref _complete, null)?.Invoke();
    }

    public void RegisterImageContentProvider(IImageContentProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!_contentProviders.Exists(item => item.GetType() == provider.GetType())) _contentProviders.Add(provider);
    }

    public Task PublishDecodedImageContentAsync(DecodedImageContent content, BitmapSource displaySource, CancellationToken cancellationToken = default)
        => PublishDecodedImageContentAsync(content, displaySource, cancellationToken, channelSourceMatchesDisplay: false, fileOpenToken: cancellationToken);

    internal async Task PublishDecodedImageContentAsync(DecodedImageContent content, BitmapSource displaySource,
        CancellationToken cancellationToken, bool channelSourceMatchesDisplay, CancellationToken fileOpenToken)
    {
        Dispatcher.VerifyAccess();
        long version = _document.ContentVersion;
        IImageContentCapability? capability = null;
        try
        {
            foreach (var provider in _contentProviders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { capability = await provider.PrepareAsync(EditorContext, content, cancellationToken); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { log.Warn("Image measurement metadata is unavailable; retaining decoded pixels.", ex); }
                if (capability != null) break;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (version != _document.ContentVersion || !string.Equals(content.FilePath, Config.GetProperties<string>(ImageViewPropertyKeys.FilePath), StringComparison.OrdinalIgnoreCase))
                throw new OperationCanceledException("The target image content has changed.");
            _publishingDecodedContent = true;
            try
            {
                WriteableBitmap publishedSource = displaySource is WriteableBitmap writable ? writable : new WriteableBitmap(displaySource);
                long revision = _document.Revision;
                SetImageSourceCore(publishedSource, EnableEditorImageServices, true, ImageDocumentMutationKind.ImageSourceReplaced, filePath: content.FilePath);
                cancellationToken.ThrowIfCancellationRequested();
                // Source publication can synchronously clear or replace this content, even
                // with the same bitmap and path. Only our own single replacement may proceed.
                if (_document.IsDisposed || _document.ContentVersion != version + 1 || _document.Revision != revision + 1
                    || !ReferenceEquals(_document.Source, publishedSource)
                    || !string.Equals(content.FilePath, Config.GetProperties<string>(ImageViewPropertyKeys.FilePath), StringComparison.OrdinalIgnoreCase))
                    throw new OperationCanceledException("The target image content changed during source publication.");
                DecodedImageContent retainedContent = content.Parameters != null || content.Pixels.Format == System.Windows.Media.PixelFormats.Gray32Float
                    ? content : new DecodedImageContent((BitmapSource)ViewBitmapSource, null, content.FilePath);
                _document.SetDecodedContent(retainedContent, channelSourceMatchesDisplay && retainedContent.HasIndependentPixelSnapshot
                    && retainedContent.Pixels.Format == PixelFormats.Rgb48 && publishedSource.Format == PixelFormats.Rgb48);
                _document.ParameterRecord = content.Parameters;
                IImageContentCapability? publishingCapability = capability;
                capability = null;
                AttachImageContentCapability(publishingCapability);
                _cameraRecordContentVersion = ContentVersion;
            }
            finally { _publishingDecodedContent = false; }
            FitOpenedImage(fileOpenToken);
            NotifyImageSourceLoaded();
        }
        finally { capability?.Dispose(); }
    }

    public void AttachImageContentCapability(IImageContentCapability? capability)
    {
        Dispatcher.VerifyAccess();
        long installedContentVersion = -1;
        try
        {
            _document.ReplaceCapability(capability, out installedContentVersion);
            if (_document.IsDisposed || !ReferenceEquals(_document.Capability, capability) || _document.ContentVersion != installedContentVersion)
                throw new OperationCanceledException("The image content capability was replaced during retirement.");
            capability?.Activate();
            if (_document.IsDisposed || !ReferenceEquals(_document.Capability, capability) || _document.ContentVersion != installedContentVersion)
                throw new OperationCanceledException("The image content capability was replaced during activation.");
            bool toolsAccepted = IEditorToolFactory.ApplyImageContentTools(capability ?? (object?)EditorContext.IImageOpen);
            if (!toolsAccepted || _document.IsDisposed || !ReferenceEquals(_document.Capability, capability) || _document.ContentVersion != installedContentVersion)
                throw new OperationCanceledException("The image content capability was replaced during tool publication.");
        }
        catch
        {
            if (installedContentVersion < 0) capability?.Dispose();
            else _document.RetireCapabilityIfCurrent(capability, installedContentVersion);
            throw;
        }
    }

    /// <summary>Changes the selected display/algorithm layer without changing acquisition identity.</summary>
    public void SetDisplayLayerSource(ImageSource source)
    {
        SetImageSourceCore(source, EnableEditorImageServices, false, ImageDocumentMutationKind.DisplayLayerChanged);
    }

    private async Task OpenStaticImageAsync(IAsyncImageOpen opener, string path, CancellationToken token)
    {
        try { await opener.OpenImageAsync(EditorContext, path, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { log.Error($"Failed to open image: {path}", ex); throw; }
    }

    /// <summary>Fits a decoded image unless its open request is preserving an existing viewport.</summary>
    public void FitOpenedImage(CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested && (!cancellationToken.CanBeCanceled || cancellationToken != _preserveViewportOpenToken))
            UpdateZoomAndScale();
    }

    private void BeginFileOpen(IImageOpen opener, string path, bool showOpenError, bool preserveViewport)
    {
        var request = new CancellationTokenSource();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _preserveViewportOpenToken = preserveViewport ? request.Token : default;
        ImageOpenCompletion = completion.Task;
        _ = opener is IPreparedImageOpen prepared
            ? CompletePreparedFileOpenAsync(prepared, path, request, completion)
            : CompleteUnpreparedFileOpenAsync(opener, path, request, completion, showOpenError);
    }

    private async Task CompleteUnpreparedFileOpenAsync(IImageOpen opener, string path, CancellationTokenSource request,
        TaskCompletionSource completion, bool showOpenError)
    {
        CancellationToken token = request.Token;
        bool registered = false;
        bool awaitingDecoder = false;
        try
        {
            long? cachedLength = opener.GetCachedFileLength(path);
            if (!ReferenceEquals(ImageOpenCompletion, completion.Task) || _document.IsDisposed)
                throw new OperationCanceledException(token);

            bool fileExists = cachedLength.HasValue || File.Exists(path);
            registered = true;
            ReleaseImageContent(fileExists ? opener : null, request);
            ResetFileOpenMetadata(path, token);
            if (!fileExists)
            {
                completion.TrySetException(new FileNotFoundException("Image file was not found.", path));
                return;
            }

            long fileSize = cachedLength ?? new FileInfo(path).Length;
            Config.SetImageMetadata(ImageViewPropertyKeys.FileSize, fileSize, nameof(ImageView), Properties.Resources.ImageView_MetadataDesc_FileSize);
            BitmapOpenRequests.VerifyTarget(EditorContext, path, token);
            EditorContext.IImageOpen = opener;

            if (opener is IAsyncImageOpen asyncOpen)
            {
                Task opening = OpenStaticImageAsync(asyncOpen, path, token);
                if (!token.IsCancellationRequested) IEditorToolFactory.ApplyImageOpenTools(opener);
                awaitingDecoder = true;
                await opening;
            }
            else
            {
                opener.OpenImage(EditorContext, path);
                BitmapOpenRequests.VerifyTarget(EditorContext, path, token);
                IEditorToolFactory.ApplyImageOpenTools(opener);
            }
            BitmapOpenRequests.VerifyTarget(EditorContext, path, token);
            completion.TrySetResult();
        }
        catch (OperationCanceledException canceled)
        {
            completion.TrySetCanceled(canceled.CancellationToken);
        }
        catch (Exception error)
        {
            // A legacy async decoder can report a real failure after ignoring cancellation.
            if (awaitingDecoder)
            {
                completion.TrySetException(error);
                return;
            }
            if (token.IsCancellationRequested || !ReferenceEquals(ImageOpenCompletion, completion.Task))
            {
                completion.TrySetCanceled(token);
                return;
            }

            completion.TrySetException(error);
            if (registered)
            {
                ReleaseImageContent();
                if (ReferenceEquals(ImageOpenCompletion, completion.Task)) IEditorToolFactory.ApplyImageOpenTools(null);
            }
            log.Error($"Failed to open image: {path}", error);
            if (showOpenError && ReferenceEquals(ImageOpenCompletion, completion.Task)) WpfMessageBox.Show(error.Message);
        }
        finally
        {
            if (!registered) request.Dispose();
            else if (ReferenceEquals(_staticOpenCancellation, request)
                && (EditorContext.IImageOpen == null || opener is not IAsyncImageOpen))
            {
                _staticOpenCancellation = null;
                request.Dispose();
            }
        }
    }

    private async Task CompletePreparedFileOpenAsync(IPreparedImageOpen opener, string path, CancellationTokenSource request, TaskCompletionSource completion)
    {
        CancellationToken token = request.Token;
        Exception? failure = null;
        try
        {
            ReleaseImageContent(opener, request);
            // On a standalone first open, probing during the UI reset lets decoding start
            // before Window.Show performs its first layout. Never wait for disk on the UI thread.
            Task<ImageFileMetadata> ProbeAsync() => Task.Run(() => opener.ReadFileMetadata(path), token);
            Task<ImageFileMetadata>? probe = IsFileViewer && !IsLoaded ? ProbeAsync() : null;
            try { ResetFileOpenMetadata(path, token); }
            catch
            {
                if (probe != null)
                    await ((Task)probe).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }
            ImageFileMetadata file = await (probe ?? ProbeAsync());
            BitmapOpenRequests.VerifyTarget(EditorContext, path, token);
            Config.SetImageMetadata(ImageViewPropertyKeys.FileSize, file.Length, nameof(ImageView), Properties.Resources.ImageView_MetadataDesc_FileSize);
            IEditorToolFactory.ApplyImageOpenTools(opener);
            BitmapOpenRequests.VerifyTarget(EditorContext, path, token);
            _retainedOpenerDuringProbe = null;
            EditorContext.IImageOpen = opener;
            await opener.OpenPreparedImageAsync(EditorContext, path, file, token);
        }
        catch (Exception error) { failure = error; }
        finally
        {
            if (ReferenceEquals(_staticOpenCancellation, request) && EditorContext.IImageOpen == null)
            {
                _staticOpenCancellation = null;
                var retained = _retainedOpenerDuringProbe;
                _retainedOpenerDuringProbe = null;
                request.Dispose();
                if (retained is IImageOpenContentLifetime lifetime) TrackContentRelease(lifetime, reuseBuffers: false);
            }
        }

        if (failure == null) completion.TrySetResult();
        else if (failure is OperationCanceledException canceled) completion.TrySetCanceled(canceled.CancellationToken);
        else if (token.IsCancellationRequested) completion.TrySetCanceled(token);
        else
        {
            if (failure is not FileNotFoundException) log.Error($"Failed to open image: {path}", failure);
            completion.TrySetException(failure);
        }
    }

    private void ResetFileOpenMetadata(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Config.ClearProperties();
        token.ThrowIfCancellationRequested();
        IEditorToolFactory.ApplyImageOpenTools(null);
        token.ThrowIfCancellationRequested();
        SetLayerController(null);
        token.ThrowIfCancellationRequested();
        Config.SetImageMetadata(ImageViewPropertyKeys.FilePath, path, nameof(ImageView), Properties.Resources.ImageView_MetadataDesc_FilePath);
        token.ThrowIfCancellationRequested();
    }
}
