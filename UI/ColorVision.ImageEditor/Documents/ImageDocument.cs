using ColorVision.Core;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Tif;
using System;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.ImageEditor.Documents;

/// <summary>Owns the loaded source and revision-safe pixel leases for one editor document.</summary>
public sealed class ImageDocument : IDisposable
{
    private readonly ImageFrameStore _frames = new();
    private readonly Dispatcher _dispatcher;
    private ImageSource? _source;
    private ImageSource? _cachedSource;
    private DecodedImageContent? _content;
    private ImageSource? _contentDisplaySource;
    private bool _decodedChannelSourceMatchesDisplay;
    private bool _hasPixelEdits;
    private int _disposed;
    private long _contentVersion;
    private readonly object _contentSync = new();
    private IImageContentCapability? _capability;

    internal ImageDocument(Dispatcher dispatcher) => _dispatcher = dispatcher;

    public Guid Id { get; } = Guid.NewGuid();
    public long Revision => _frames.Revision;
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    internal bool HasPixelEdits => Volatile.Read(ref _hasPixelEdits);
    public ImageSource? Source => _source;
    public DecodedImageContent? Content
    {
        get => _content;
        internal set => SetDecodedContent(value, channelSourceMatchesDisplay: false);
    }

    internal void SetDecodedContent(DecodedImageContent? content, bool channelSourceMatchesDisplay)
    {
        lock (_contentSync)
        {
            _content = content;
            _contentDisplaySource = content == null ? null : _source;
            _decodedChannelSourceMatchesDisplay = channelSourceMatchesDisplay;
        }
    }
    public ColorVisionTiffParameters? ParameterRecord { get; internal set; }
    internal (ColorVisionTiffParameters Record, double DpiX, double DpiY)? RetainedSnapshotMetadata { get; set; }
    public IImageContentCapability? Capability => Volatile.Read(ref _capability);
    public long ContentVersion => Volatile.Read(ref _contentVersion);
    internal event Action<long>? CapabilityRetired;

    internal void RetireCapability(bool clearContent)
    {
        CompleteRetirement(DetachCapability(clearContent));
    }

    internal void ReplaceCapability(IImageContentCapability? capability, out long installedContentVersion)
    {
        installedContentVersion = -1;
        (Action? Release, long Version) retirement;
        lock (_contentSync)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (ReferenceEquals(_capability, capability))
            {
                installedContentVersion = ContentVersion;
                return;
            }
            var previous = _capability;
            long version = Interlocked.Increment(ref _contentVersion);
            Volatile.Write(ref _capability, capability);
            // Ownership is established before either retirement phase can throw or reenter.
            installedContentVersion = version;
            retirement = (previous?.DetachForRetirement(version), version);
        }
        CompleteRetirement(retirement);
    }

    internal void RetireCapabilityIfCurrent(IImageContentCapability? capability, long installedContentVersion)
    {
        (Action? Release, long Version) retirement;
        lock (_contentSync)
        {
            if (!ReferenceEquals(_capability, capability) || ContentVersion != installedContentVersion) return;
            retirement = DetachCapability(clearContent: false);
        }
        CompleteRetirement(retirement);
    }

    private (Action? Release, long Version) DetachCapability(bool clearContent)
    {
        lock (_contentSync)
        {
            if (clearContent) Content = null;
            var previous = _capability;
            Volatile.Write(ref _capability, null);
            long version = Interlocked.Increment(ref _contentVersion);
            return (previous?.DetachForRetirement(version), version);
        }
    }

    private void CompleteRetirement((Action? Release, long Version) retirement)
    {
        if (retirement.Release == null) return;
        // Cancel old UI consumers before waiting for a reader that may still be computing a layer.
        try { CapabilityRetired?.Invoke(retirement.Version); }
        finally { retirement.Release(); }
    }

    internal event Action<ImageDocumentMutationKind, long, long>? Changed;

    // Compatibility assignments retain their historical semantics. Producers must explicitly
    // commit in-place writes; source captures and lease acquisition also detect reference changes.
    internal void AssignSource(ImageSource? source)
    {
        _dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        _source = source;
        RetainedSnapshotMetadata = null;
    }

    public bool IsCurrent(long revision) => !IsDisposed && _frames.IsCurrent(revision);

    internal void Invalidate(ImageDocumentMutationKind kind, bool? hasPixelEdits = null)
    {
        // In-place producers may notify from their worker after updating pixels. The frame
        // store serializes revision retirement; host cleanup dispatches to the UI separately.
        (Action? Release, long Version) retirement;
        long previous;
        long current;
        lock (_contentSync)
        {
            if (hasPixelEdits is bool edited) Volatile.Write(ref _hasPixelEdits, edited);
            else if (kind is ImageDocumentMutationKind.ImageSourceReplaced or ImageDocumentMutationKind.ImageCleared)
                Volatile.Write(ref _hasPixelEdits, false);
            retirement = kind == ImageDocumentMutationKind.DisplayLayerChanged
                ? (Release: null, Version: ContentVersion) : DetachCapability(true);
            _cachedSource = null;
            previous = Revision;
            current = _frames.Invalidate();
        }
        CompleteRetirement(retirement);
        // A slow retiring reader must not invalidate consumers of a replacement installed meanwhile.
        if (_frames.IsCurrent(current) && ContentVersion == retirement.Version)
            Changed?.Invoke(kind, previous, current);
    }

    internal (ImageSource? Source, long Revision) CaptureSourceState()
    {
        if (!_dispatcher.CheckAccess())
            return _dispatcher.Invoke(CaptureSourceState);

        while (true)
        {
            lock (_contentSync)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                ImageSource? source = Source;
                if (_cachedSource == null || ReferenceEquals(_cachedSource, source))
                {
                    _cachedSource = source;
                    return (source, Revision);
                }
            }
            // Retirement callbacks can capture an intermediate source and then replace it.
            // Reconcile that binding too; never hold the content lock across those callbacks.
            Invalidate(ImageDocumentMutationKind.ImageSourceReplaced);
        }
    }

    internal BitmapSource? GetOriginalGray32Float()
        => ReferenceEquals(_contentDisplaySource, _source) && Content?.Pixels is { } original
            && original.Format == PixelFormats.Gray32Float ? original : null;

    internal (BitmapSource Pixels, ImageSource Source, long Revision)? CaptureFrozenRgb48ChannelSource()
    {
        _dispatcher.VerifyAccess();
        lock (_contentSync)
        {
            if (!_decodedChannelSourceMatchesDisplay || !ReferenceEquals(_contentDisplaySource, _source)
                || _source == null || _content is not { HasIndependentPixelSnapshot: true } decoded)
                return null;
            return (decoded.Pixels, _source, Revision);
        }
    }

    internal ImageFrameLease? AcquireFrame()
    {
        if (!_dispatcher.CheckAccess())
            return _dispatcher.Invoke(AcquireFrame);

        ImageSource? source = CaptureSourceState().Source;
        ImageFrameLease? lease = _frames.AcquireOrCreate(
            () => source is WriteableBitmap bitmap ? bitmap.ToHImage() : null);
        lock (_contentSync)
        {
            // A worker may invalidate between source capture and native frame creation.
            // Only rebind the cache for a lease that still belongs to this source and revision.
            if (lease != null && _frames.IsCurrent(lease.Revision) && ReferenceEquals(Source, source))
                _cachedSource = source;
        }
        return lease;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _frames.Dispose();
        RetireCapability(true);
        ParameterRecord = null;
        RetainedSnapshotMetadata = null;
        _source = null;
        _cachedSource = null;
        Changed = null;
    }
}
