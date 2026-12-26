using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageComparison;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageRegistration;

/// <summary>Registers a moving image against the captured reference. The workbench owns successful results.</summary>
internal static class ImageRegistrationEditorTool
{
    internal static async Task ExecuteAsync(ImageProcessingContext image, string movingPath, ImageRegistrationParameters parameters,
        string? presetId, Action<AlgorithmResult, Func<AlgorithmResult, Window>> present)
    {
        var owner = AlgorithmAnalysisWindowOwner.Capture();
        Guid document = image.DocumentInstanceId;
        var reference = ImageAlgorithmInputFactory.Acquire(image, "reference");
        using var referenceBuffer = reference.Image;
        var moving = await Task.Run(() => ImageComparisonEditorTool.Load(movingPath));
        if (!long.TryParse(reference.SourceRevision, NumberStyles.Integer, CultureInfo.InvariantCulture, out long revision)
            || image.IsDisposed || image.DocumentInstanceId != document || !image.IsCurrentImageRevision(revision))
            throw new InvalidOperationException(DisplayText.Get("当前图像在创建配准快照时已改变，请重试。"));

        using var movingBuffer = ImageAlgorithmInputFactory.Copy(moving);
        var movingInput = new AlgorithmInput
        {
            Name = "moving",
            Image = movingBuffer,
            Ownership = AlgorithmInputOwnership.Transferred,
            SourceUri = Path.GetFullPath(movingPath),
            ColorSpace = "encoded-device-values",
        };
        var invocation = new AlgorithmInvocation
        {
            AlgorithmId = StandardAlgorithmIds.ImageRegistration,
            ParameterSchemaVersion = parameters.SchemaVersion,
            Parameters = AlgorithmJson.ToElement(parameters),
            PresetId = presetId,
            Inputs =
            [
                new AlgorithmInputReference("reference", Revision: reference.SourceRevision),
                new AlgorithmInputReference("moving", Uri: movingInput.SourceUri),
            ],
        };
        using var cancellation = ImageAlgorithmAnalysisSession.Begin(image, document, revision, Guid.NewGuid(), invocation.InvocationId);
        ImageAlgorithmProgressWindow? progress = null;
        AlgorithmResult? result = null;
        try
        {
            if (cancellation.IsCancellationRequested) return;
            progress = new ImageAlgorithmProgressWindow(DisplayText.Get("图像配准"), cancellation);
            if (!owner.TryAssign(progress)) return;
            progress.ShowDelayed();
            result = await image.AlgorithmRuntime.Runner.RunAsync(new AlgorithmRunRequest
            {
                Invocation = invocation,
                Inputs = [reference, movingInput],
                RequiredCapabilities = AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local | AlgorithmHostCapabilities.MultiInput,
                Progress = new Progress<AlgorithmProgress>(progress.Report),
            }, cancellation.Token);
            progress.Complete();
            if (result.Status == AlgorithmResultStatus.Cancelled || cancellation.IsCancellationRequested
                || !ImageAlgorithmAnalysisSession.IsCurrent(image, document, revision, invocation.InvocationId)) return;
            if (result.Status != AlgorithmResultStatus.Succeeded)
                throw new InvalidDataException(string.Join(Environment.NewLine, result.Failures.Select(f => $"[{f.Code}] {f.Message}")));

            string movingName = Path.GetFileName(movingPath);
            present(result, value => new ImageRegistrationResultWindow(value, movingName));
            result = null;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            result?.Dispose();
            progress?.Complete();
            ImageAlgorithmAnalysisSession.CompleteRun(image, invocation.InvocationId, cancellation);
            ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId);
        }
    }
}
