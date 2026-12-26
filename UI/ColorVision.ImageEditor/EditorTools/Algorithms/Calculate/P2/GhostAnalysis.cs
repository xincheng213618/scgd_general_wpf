using ColorVision.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI.Menus;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Windows.Controls;
using LocalizedText = global::ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.P2;

public sealed record CMGhostLocalAnalysis(
    ImageProcessingContext ImageContext,
    DrawEditorContext DrawContext,
    ImageViewConfig Config) : IIEditorToolContextMenu
{
    internal const string ActionId = "P2GhostLocalAnalysis";

    public List<MenuItemMetadata> GetContextMenuItems() =>
    [
        new()
        {
            OwnerGuid = AlgorithmMenuGroups.Defects.Id,
            GuidId = ActionId,
            Order = 3,
            Header = Properties.Resources.Algorithm_GhostDetection + "...",
            Command = new RelayCommand(_ => AnalysisWorkbenchTool.Open(ImageContext, WorkbenchMode.Analysis, ActionId))
        }
    ];
}

public sealed class GhostLocalAnalysisIDVContextMenu(ImageProcessingContext imageContext) : IDVContextMenu
{
    public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.Defects;
    public Type ContextType => typeof(IRectangle);

    public IEnumerable<MenuItem> GetContextMenuItems(object obj) =>
        WorkbenchDefectEditor.RectangleMenu(imageContext, obj, CMGhostLocalAnalysis.ActionId, Properties.Resources.Algorithm_GhostDetection);
}

internal static class GhostLocalAnalysis
{
    internal static P2NativeResult RunNative(HImage image, RoiRect roi, string config) => P2NativeJson.Invoke(
        ColorVision.ImageEditor.Properties.Resources.Algorithm_GhostDetection,
        (out IntPtr result) => OpenCVMediaHelper.M_DetectGhosts(image, roi, config, out result));

    internal static string CreateDefaultConfig()
    {
        var config = new
        {
            channel = -1,
            brightThresholdMode = "auto",
            ghostThresholdMode = "auto",
            brightGridRows = 1,
            brightGridCols = 1,
            brightMinArea = 16,
            brightMaxArea = 0,
            ghostMinArea = 4,
            ghostMaxArea = 200000,
            sourceMaskPadding = 3,
            minDistanceFromBright = 10.0,
            minRelativeIntensity = 0.0,
            maxCandidates = 128,
            normalizeExposure = false,
            exposureLowPercentile = 0.01,
            exposureHighPercentile = 0.995,
            backgroundKernel = 0,
            backgroundSigma = 0.0,
            multiScaleLevels = 1,
            multiScaleFactor = 1.6,
            multiScaleThresholdFactor = 0.85,
            useDirectionalConfidence = false,
            minDirectionConfidence = 0.0
        };
        return JsonConvert.SerializeObject(config, Formatting.Indented);
    }

    internal static string BuildSummary(JObject result)
    {
        JObject? summary = result["summary"] as JObject;
        int bright = summary?.Value<int?>("brightSourceCount") ?? 0;
        int ghosts = summary?.Value<int?>("candidateCount") ?? 0;
        double severity = summary?.Value<double?>("maxSeverity") ?? 0;
        double confidence = summary?.Value<double?>("meanConfidence") ?? 0;
        return LocalizedText.Format($"亮源 {bright} · 鬼影 {ghosts} · 最大严重度 {severity:F3} · 平均置信度 {confidence:F3}");
    }
}
