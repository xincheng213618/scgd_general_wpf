using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Tooling;
using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

/// <summary>Only an explicit Apply promotes a workbench preview to the current source.</summary>
internal sealed class WorkbenchImageProcessing : IDisposable
{
    private ImageAlgorithmPreviewSession? _preview;
    private AlgorithmInvocation? _completed;
    private AlgorithmImageBuffer? _toneSample;
    private long _request;

    public bool IsPreviewing => _completed != null && _preview?.IsCurrent(_completed.InvocationId) == true;
    internal bool OwnsPreview => _preview?.OwnsHostPreview == true;

    internal static IAlgorithmParameters? CreateDraft(AnalysisAction action)
    {
        if (action.Provider is not AlgorithmsContextMenu menu || menu.GetProcessingDescriptor(action.Id) is not { } descriptor)
            return null;

        var draft = descriptor.ParameterSchema.Defaults.Deserialize(descriptor.ParameterType, AlgorithmJson.Options) as IAlgorithmParameters;
        // The same descriptor backs several distinct menu commands. Match their dedicated editors.
        if (draft is MorphologyParameters morphology)
            morphology.Operation = action.Id switch
            {
                "Dilate" => StandardMorphologyOperation.Dilate,
                "MorphologyEx" => StandardMorphologyOperation.Open,
                _ => StandardMorphologyOperation.Erode
            };
        if (draft is DenoiseParameters denoise)
        {
            denoise.Operation = action.Id == "Blur" ? StandardDenoiseOperation.MeanBlur : StandardDenoiseOperation.Bilateral;
            denoise.SigmaSpace = 1.5;
        }
        return draft;
    }

    private ImageAlgorithmPreviewSession GetPreview(ImageProcessingContext image)
    {
        if (_preview is { OwnsHostPreview: true } && _preview.UsesSource(image.ViewBitmapSource)) return _preview;
        Cancel();
        return _preview = ImageAlgorithmPreviewSession.StartForCatalogPreview(image);
    }

    internal async Task<bool> PreviewToneFrameAsync(ImageProcessingContext image, BasicAdjustmentParameters parameters, CancellationToken token)
    {
        var preview = GetPreview(image);
        long request = ++_request;
        _completed = null;
        if (_toneSample == null)
        {
            using var source = preview.TryRetainSourceForDisplay(image.ViewBitmapSource, preview.SourceRevision);
            if (source == null) return false;
            var sample = await Task.Run(() => WorkbenchTonePreview.Sample(source), token);
            if (request != _request || token.IsCancellationRequested || !preview.OwnsHostPreview)
            {
                sample.Dispose();
                return false;
            }
            _toneSample = sample;
        }

        using var frame = _toneSample.RetainReadOnly();
        BitmapSource proxy = await Task.Run(() => WorkbenchTonePreview.Render(frame, parameters, token), token);
        return request == _request && !token.IsCancellationRequested && preview.TryDisplayProxy(proxy);
    }

    public async Task<bool> RunAsync(ImageProcessingContext image, AnalysisAction action, IAlgorithmParameters draft, bool apply,
        CancellationToken cancellationToken = default)
    {
        if (action.Provider is not AlgorithmsContextMenu menu || menu.GetProcessingDescriptor(action.Id) is not { } descriptor
            || descriptor.ParameterType != draft.GetType() || !action.CanExecute()) return false;
        var validation = draft.Validate();
        if (!validation.IsValid) throw new InvalidOperationException(string.Join(Environment.NewLine, validation.Issues.Select(i => i.Message)));

        var invocation = AlgorithmInvocation.Create(descriptor.Id, draft);
        if (apply && _completed is { } previous && IsPreviewing && previous.AlgorithmId == invocation.AlgorithmId
            && JsonElement.DeepEquals(previous.Parameters, invocation.Parameters))
            return Commit();

        // A new invocation in the same session keeps the previous frame visible until publication.
        var preview = GetPreview(image);
        long request = ++_request;
        _completed = null;
        try
        {
            using (var result = await preview.PreviewAsync(invocation, cancellationToken: cancellationToken,
                canContinue: () => !cancellationToken.IsCancellationRequested))
            {
                if (result.Status is AlgorithmResultStatus.Cancelled or AlgorithmResultStatus.Superseded) return false;
                if (result.Status != AlgorithmResultStatus.Succeeded)
                    throw new InvalidOperationException(string.Join(Environment.NewLine, result.Failures.Select(f => f.Message)));
            }
            if (request != _request || cancellationToken.IsCancellationRequested || !preview.IsCurrent(invocation.InvocationId)) return false;
            _completed = invocation;
            return !apply || Commit();
        }
        finally
        {
            if (request == _request && _completed == null && !cancellationToken.IsCancellationRequested) Cancel();
        }
    }

    private bool Commit()
    {
        // The commit synchronously invalidates readings and previews for the previous revision.
        using var preview = _preview;
        _preview = null;
        _completed = null;
        _toneSample?.Dispose();
        _toneSample = null;
        return preview?.Commit() == true;
    }

    public void Cancel()
    {
        ++_request;
        var preview = _preview;
        _preview = null;
        _completed = null;
        _toneSample?.Dispose();
        _toneSample = null;
        preview?.Dispose();
    }

    public void Dispose() => Cancel();
}
