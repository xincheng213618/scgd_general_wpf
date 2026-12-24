using ColorVision.Algorithms;
using ColorVision.Common.MVVM;
using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Algorithms.Mtf;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.BlobAnalysis;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ContourAnalysis;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.FindCross;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.FindLightBeads;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.FindLuminousArea;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.GridDistortion;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.Mtf;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.RoiStatistics;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.CircleFit;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.DistortionP9;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageComparison;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.ImageProfile;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.LineFit;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SFR;
using ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SubpixelEdge;
using ColorVision.ImageEditor.Tooling;
using System.Linq;
using ColorVision.UI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Workbench;

[ConfigSection("Workbench")]
public sealed class AnalysisWorkbenchConfig : ViewModelBase
{
    [JsonProperty] internal WorkbenchMode LastMode { get; set => SetProperty(ref field, value); } = WorkbenchMode.Analysis;
    [JsonProperty] private Dictionary<WorkbenchMode, string> Selected { get; set => SetProperty(ref field, value ?? []); } = [];
    public string[] Favorites { get; set => SetProperty(ref field, value ?? []); } = ["FindLuminousAreaCorner", "FindCrossLocal", "GridDistortionV2", "StripeMtf.Local"];
    public string[] ProcessingFavorites { get; set => SetProperty(ref field, value ?? []); } = ["BasicAdjustment", "Threshold", "GaussianBlur", "InvertImage"];
    public string[] ServiceFavorites { get; set => SetProperty(ref field, value ?? []); } = [];

    internal string? SelectedId(WorkbenchMode mode) => Selected.GetValueOrDefault(mode);

    internal void Choose(WorkbenchMode mode, string id)
    {
        if (SelectedId(mode) == id) return;
        Selected[mode] = id;
        OnPropertyChanged(nameof(Selected));
    }
}

/// <summary>Drafts belong to the view. Readings and optional details are scoped to a single image revision.</summary>
internal sealed class AnalysisWorkbenchSession(WorkbenchMode mode = WorkbenchMode.Analysis)
{
    private sealed record Draft(object Value, JObject Baseline, JObject? Saved);
    private readonly Dictionary<(Type?, string), Draft> _drafts = [];
    private readonly Dictionary<string, (IAnalysisWorkbenchProvider Provider, AnalysisWorkbenchEditor Editor)> _extensions = [];
    private readonly Dictionary<(Type?, string), Reading> _readings = [];
    internal sealed record Reading(string Text, bool Warning, DateTime Time, Action? Details,
        AnalysisWorkbenchMeasurement? Measurement, WorkbenchCsv? Csv, SelectResult? Selection, bool ByPoi);

    internal void Record(AnalysisAction action, string text, bool warning, Action? details, AnalysisWorkbenchMeasurement? measurement = null,
        IReadOnlyList<AnalysisWorkbenchMetric>? metrics = null, string? imageFile = null, SelectResult? selection = null, bool byPoi = false)
    {
        var key = (action.Provider?.GetType(), action.Id);
        ClearResult(action);
        // A comparison owns two input frames and a difference image. Keep only the latest completed shape.
        if (action.Provider is ImageComparisonContextMenu && measurement != null)
        {
            foreach (var prior in _readings.Keys.Where(k => k.Item1 == key.Item1).ToArray())
                if (_readings.Remove(prior, out var reading)) reading.Measurement?.Dispose();
        }
        DateTime time = DateTime.Now;
        var csv = metrics is { Count: > 0 } ? new WorkbenchCsv(action.Id, imageFile, time, metrics.ToArray()) : null;
        _readings[key] = new(text, warning, time, details, measurement, csv, selection, byPoi);
    }

    internal Reading? ResultFor(AnalysisAction? action) =>
        action == null ? null : _readings.GetValueOrDefault((action.Provider?.GetType(), action.Id));

    internal void ClearWarning(AnalysisAction action)
    {
        if (ResultFor(action) is { Warning: true }) ClearResult(action);
    }

    internal void ClearResult(AnalysisAction action)
    {
        if (_readings.Remove((action.Provider?.GetType(), action.Id), out var previous))
            previous.Measurement?.Dispose();
    }

    internal void ClearResults()
    {
        if (_readings.Count == 0) return;
        var readings = _readings.Values.ToArray();
        _readings.Clear();
        foreach (var reading in readings) reading.Measurement?.Dispose();
    }

    internal AnalysisWorkbenchEditor? GetExtension(AnalysisAction action, bool reset)
    {
        if (action.Provider is not IAnalysisWorkbenchProvider provider) return null;
        if (_extensions.TryGetValue(action.Id, out var saved))
        {
            if (ReferenceEquals(saved.Provider, provider) && saved.Editor.IsCurrent())
            {
                if (!reset) return saved.Editor;
            }
            else ClearResult(action);
            _extensions.Remove(action.Id);
        }
        var editor = provider.CreateWorkbenchEditor(action.Id);
        if (editor != null) _extensions[action.Id] = (provider, editor);
        return editor;
    }

    public WorkbenchMode Mode { get; } = mode;
    public string? SelectedId => Preferences.SelectedId(Mode);
    public string SearchText { get; set; } = "";
    public double ScrollOffset { get; set; }
    public List<string> Recent { get; } = [];
    public AnalysisWorkbenchConfig Preferences => ImageViewPreferences.GetGlobal<AnalysisWorkbenchConfig>();
    public string[] Favorites
    {
        get => Mode switch
        {
            WorkbenchMode.Processing => Preferences.ProcessingFavorites,
            WorkbenchMode.Service => Preferences.ServiceFavorites,
            _ => Preferences.Favorites
        };
        set
        {
            switch (Mode)
            {
                case WorkbenchMode.Processing: Preferences.ProcessingFavorites = value; break;
                case WorkbenchMode.Service: Preferences.ServiceFavorites = value; break;
                default: Preferences.Favorites = value; break;
            }
        }
    }

    public void Remember(string id)
    {
        Recent.Remove(id);
        Recent.Insert(0, id);
        if (Recent.Count > 4) Recent.RemoveAt(4);
    }

    // Only adapt known providers from the actual menu. A plugin using the same identifier keeps its own command.
    public object? GetDraft(AnalysisAction action, bool reset = false)
    {
        if (Mode == WorkbenchMode.Service) return null;
        var key = (action.Provider?.GetType(), WorkbenchRegion.DraftId(action));
        string? command = Mode == WorkbenchMode.Processing ? action.Id : null;
        var preferences = LocalAlgorithmPreferences.Current;
        if (_drafts.TryGetValue(key, out var draft) && !reset)
        {
            var latest = preferences.Saved(draft.Value.GetType(), command);
            if (ReferenceEquals(latest, draft.Saved)) return draft.Value;
            var current = LocalAlgorithmPreferences.Snapshot(draft.Value);
            if (JToken.DeepEquals(current, latest))
            {
                _drafts[key] = new(draft.Value, current, latest);
                return draft.Value;
            }
            // A different view completed this algorithm. Keep edits that have not been submitted here.
            if (!JToken.DeepEquals(current, draft.Baseline)) return draft.Value;
        }

        var defaults = CreateDraft(action);
        if (defaults == null) return null;
        var saved = preferences.Saved(defaults.GetType(), command);
        var value = reset ? defaults : LocalAlgorithmPreferences.Restore(defaults, saved, draft?.Value);
        _drafts[key] = new(value, reset && saved != null ? saved : LocalAlgorithmPreferences.Snapshot(value), saved);
        return value;
    }

    private object? CreateDraft(AnalysisAction action)
    {
        if (Mode == WorkbenchMode.Processing)
            return WorkbenchImageProcessing.CreateDraft(action);
        return action.Provider switch
        {
            CMFindLuminousArea when action.Id == "FindLuminousAreaCorner" => new FindLuminousAreaOptions(),
            AlgorithmsContextMenu when action.Id == "SFR" => new SfrAnalysisOptions(),
            AlgorithmsContextMenu when action.Id == "BmwSfr" => new BmwSfrRoiSettings(),
            AlgorithmsContextMenu when action.Id == "Artculation" => new ArtculationConfig(),
            ImageProfileContextMenu => new ImageProfileParameters(),
            LineFitContextMenu => new LineFitParameters(),
            CircleFitContextMenu => new CircleFitParameters(),
            SubpixelEdgeContextMenu => new SubpixelEdgeParameters(),
            CMFindCrossLocal => new FindCrossImageViewOptions(),
            CMGridDistortion => new GridDistortionOptions(),
            CMStripeMtf => new StripeMtfParameters(),
            CMFindLightBeads => new FindLightBeadsConfig(),
            RoiStatisticsContextMenu => new RoiStatisticsParameters(),
            BlobAnalysisContextMenu => new BlobAnalysisParameters(),
            ContourAnalysisContextMenu => new ContourAnalysisParameters(),
            AlgorithmsContextMenu menu when menu.GetWorkbenchDescriptor(action.Id) is { } descriptor =>
                DisplayMetrologyEditorTool.CreateParameters(descriptor),
            _ => null
        };
    }

    internal static bool Parameterless(AnalysisAction action) => action.Provider is CMDistortionP9
        || action.Provider is CMFindLuminousArea && action.Id == "FindLuminousAreaCurvedBoundary";

    internal static Task RunAsync(EditorContext editor, AnalysisAction action, object? snapshot, WorkbenchRun run)
    {
        var image = editor.ProcessingContext;
        var draw = editor.DrawEditorContext;
        var (selection, report, present) = run;
        RoiRect? rectangle = run.Rectangle;
        if (action.Provider is CMDistortionP9)
            return DistortionP9AnalysisRunner.RunAsync(image, rectangle.GetValueOrDefault(), draw, report);
        if (action.Provider is CMFindLuminousArea && action.Id == "FindLuminousAreaCurvedBoundary")
            snapshot = new FindLuminousAreaCorner { Algorithm = LuminousAreaDetectionMode.CurvedBoundary };
        if (snapshot is SfrAnalysisOptions sfr && rectangle is { } edgeRoi)
            return SfrAnalysisRunner.RunAsync(image, edgeRoi, report, sfr);
        if (selection != null && snapshot is ImageProfileParameters or SubpixelEdgeParameters or LineFitParameters or CircleFitParameters)
            return RunPathAsync(image, draw, action.Id, snapshot, selection, present);
        if (snapshot is IAlgorithmParameters parameters && action.Provider is AlgorithmsContextMenu menu &&
            menu.GetWorkbenchDescriptor(action.Id) is { } descriptor)
            return new DisplayMetrologyEditorTool(image, draw).ExecuteAsync(descriptor, parameters, selection?.Rect, selection?.SourceScope, present);

        AlgorithmRoi? roi = selection == null ? null : RoiStatisticsEditorTool.FromSelection(selection, image.ViewBitmapSource as BitmapSource);
        switch (snapshot)
        {
            case FindLuminousAreaCorner luminous:
                return new Calculate.FindLuminousArea.FindLuminousArea(image, draw).Execute(luminous, rectangle.GetValueOrDefault(), report);
            case ArtculationConfig focus:
                return new ArtculationEditorTool(image).ExecuteAsync(focus, report, rectangle);
            case BmwSfrRoiSettings settings:
                return BmwDrawingAnalysisRunner.RunCurrentAsync(editor, settings, report, rectangle);
            case FindCrossImageViewOptions cross:
                return FindCrossImageViewRunner.RunAsync(image, draw, rectangle.GetValueOrDefault(), cross, report);
            case GridDistortionOptions grid:
                return GridDistortionImageViewRunner.RunAsync(image, draw, rectangle.GetValueOrDefault(), grid, report);
            case StripeMtfParameters mtf:
                return StripeMtfImageViewRunner.RunCurrentAsync(editor, mtf, report, rectangle);
            case FindLightBeadsConfig beads:
                return new FindLightBeads(image, draw).ExecuteAsync(beads, rectangle.GetValueOrDefault(), report);
            case RoiStatisticsParameters statistics when roi != null:
                return new RoiStatisticsEditorTool(image, draw).ExecuteAsync(roi, statistics, selection?.SourceScope, workbench: present);
            case BlobAnalysisParameters blobs:
                return new BlobAnalysisEditorTool(image, draw).ExecuteAsync(roi, blobs, selection?.SourceScope);
            case ContourAnalysisParameters contour:
                return new ContourAnalysisEditorTool(image, draw).ExecuteAsync(roi, contour, selection?.SourceScope);
            default:
                throw new InvalidOperationException(DisplayText.Get("请重新选择算法。"));
        }
    }

    private static Task RunPathAsync(ImageProcessingContext image, DrawEditorContext draw, string id, object snapshot,
        SelectResult selection, Action<AlgorithmResult, Func<AlgorithmResult, Window>> present)
    {
        if (image.ViewBitmapSource is not BitmapSource bitmap) return Task.CompletedTask;
        var (sx, sy) = ImageProfileEditorTool.PixelScale(bitmap);
        var rect = selection.Rect;
        double x = rect.Left * sx + rect.Width * sx / 2;
        double y = rect.Top * sy + rect.Height * sy / 2;
        PolylineAlgorithmRoi path = id switch
        {
            "ImageProfileHorizontal" => new([new(0, y), new(bitmap.PixelWidth - 1, y)]),
            "ImageProfileVertical" => new([new(x, 0), new(x, bitmap.PixelHeight - 1)]),
            "SubpixelEdgeHorizontal" => new([new(rect.Left * sx, y), new(rect.Right * sx, y)]),
            "SubpixelEdgeVertical" => new([new(x, rect.Top * sy), new(x, rect.Bottom * sy)]),
            _ => new(selection.Points.Select(p => new AlgorithmPoint(p.X * sx, p.Y * sy)).ToArray())
        };
        return snapshot switch
        {
            ImageProfileParameters profile => new ImageProfileEditorTool(image, draw).ExecuteAsync(path, profile, selection.SourceScope, workbench: present),
            SubpixelEdgeParameters edge => new SubpixelEdgeEditorTool(image, draw).ExecuteAsync(path, edge, selection.SourceScope),
            LineFitParameters line => new LineFitEditorTool(image, draw).ExecuteAsync(path, line, selection.SourceScope),
            CircleFitParameters circle => new CircleFitEditorTool(image, draw).ExecuteAsync(path, circle, selection.SourceScope),
            _ => throw new InvalidOperationException()
        };
    }
}
