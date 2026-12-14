using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Tooling;
using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

/// <summary>Only an explicit Apply promotes a workbench preview to the current source.</summary>
internal sealed class WorkbenchImageProcessing : IDisposable
{
    private ImageAlgorithmPreviewSession? _preview;
    private AlgorithmInvocation? _completed;

    public bool IsPreviewing => _completed != null && _preview?.IsCurrent(_completed.InvocationId) == true;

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

    public async Task<bool> RunAsync(ImageProcessingContext image, AnalysisAction action, IAlgorithmParameters draft, bool apply)
    {
        if (action.Provider is not AlgorithmsContextMenu menu || menu.GetProcessingDescriptor(action.Id) is not { } descriptor
            || descriptor.ParameterType != draft.GetType() || !action.CanExecute()) return false;
        var validation = draft.Validate();
        if (!validation.IsValid) throw new InvalidOperationException(string.Join(Environment.NewLine, validation.Issues.Select(i => i.Message)));

        var invocation = AlgorithmInvocation.Create(descriptor.Id, draft);
        if (apply && _completed is { } previous && IsPreviewing && previous.AlgorithmId == invocation.AlgorithmId
            && JsonElement.DeepEquals(previous.Parameters, invocation.Parameters))
            return Commit();

        Cancel();
        var preview = ImageAlgorithmPreviewSession.StartForCatalogPreview(image);
        _preview = preview;
        try
        {
            using (var result = await preview.PreviewAsync(invocation))
            {
                if (result.Status is AlgorithmResultStatus.Cancelled or AlgorithmResultStatus.Superseded) return false;
                if (result.Status != AlgorithmResultStatus.Succeeded)
                    throw new InvalidOperationException(string.Join(Environment.NewLine, result.Failures.Select(f => f.Message)));
            }
            if (_preview != preview || !preview.IsCurrent(invocation.InvocationId)) return false;
            _completed = invocation;
            return !apply || Commit();
        }
        finally
        {
            if (_preview == preview && _completed == null) Cancel();
        }
    }

    private bool Commit()
    {
        // The commit synchronously invalidates readings and previews for the previous revision.
        using var preview = _preview;
        _preview = null;
        _completed = null;
        return preview?.Commit() == true;
    }

    public void Cancel()
    {
        var preview = _preview;
        _preview = null;
        _completed = null;
        preview?.Dispose();
    }

    public void Dispose() => Cancel();
}
