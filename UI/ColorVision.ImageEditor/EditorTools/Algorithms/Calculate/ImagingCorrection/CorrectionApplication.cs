using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.GeometricTransform;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.LensDistortionCorrection;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImagingCorrection;

/// <summary>Commits one correction against the source captured before loading any reference files.</summary>
internal static class CorrectionApplication
{
    internal static async Task RunAsync(ImageProcessingContext image, IAlgorithmParameters parameters, string? presetId)
    {
        using var result = await ApplyAsync(image, parameters, presetId);
        if (result.Status != AlgorithmResultStatus.Succeeded)
            throw new InvalidDataException(string.Join(Environment.NewLine, result.Failures.Select(f => $"[{f.Code}] {f.Message}")));

        Window detail = result.AlgorithmId switch
        {
            var id when id == StandardAlgorithmIds.GeometricTransform => new GeometricTransformResultWindow(result),
            var id when id == StandardAlgorithmIds.LensDistortionCorrection => new LensDistortionCorrectionResultWindow(result),
            var id when id == StandardAlgorithmIds.ImagingCorrection => new ImagingCorrectionResultWindow(result),
            _ => throw new InvalidOperationException(result.AlgorithmId.Value)
        };
        detail.Owner = Application.Current.GetActiveWindow();
        detail.ShowDialog();
    }

    private static async Task<AlgorithmResult> ApplyAsync(ImageProcessingContext image,
        IAlgorithmParameters parameters, string? presetId)
    {
        using var session = ImageAlgorithmPreviewSession.StartForCatalogPreview(image);
        AlgorithmId id = parameters switch
        {
            GeometricTransformParameters => StandardAlgorithmIds.GeometricTransform,
            LensDistortionCorrectionParameters => StandardAlgorithmIds.LensDistortionCorrection,
            ImagingCorrectionParameters => StandardAlgorithmIds.ImagingCorrection,
            _ => throw new ArgumentOutOfRangeException(nameof(parameters))
        };
        IReadOnlyList<AlgorithmInput> references = [];
        try
        {
            if (parameters is ImagingCorrectionParameters correction)
                references = await Task.Run(() => AlgorithmReferenceImageLoader.LoadEnabledReferences(correction));

            AlgorithmInvocation invocation = new()
            {
                AlgorithmId = id,
                ParameterSchemaVersion = parameters.SchemaVersion,
                Parameters = AlgorithmJson.ToElement(parameters),
                PresetId = presetId,
                Inputs = parameters is ImagingCorrectionParameters
                    ? [new AlgorithmInputReference("source"), .. references.Select(r => new AlgorithmInputReference(r.Name, r.SourceUri, r.SourceRevision, r.Checksum))]
                    : []
            };
            return await ImageAlgorithmApplier.ApplyAsync(session, invocation, references);
        }
        finally
        {
            foreach (AlgorithmInput reference in references)
                if (reference.Ownership == AlgorithmInputOwnership.Transferred && !reference.Image.IsDisposed) reference.Image.Dispose();
        }
    }
}
