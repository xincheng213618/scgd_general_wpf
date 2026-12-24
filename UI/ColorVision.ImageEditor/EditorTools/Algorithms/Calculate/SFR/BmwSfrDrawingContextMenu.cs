using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using ColorVision.Algorithms;
using ColorVision.Core;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Draw;
using ColorVision.UI;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SFR;

internal sealed class BmwDrawingAnalysisState
{
    public BmwDrawingAnalysisState() { }
    private readonly ConditionalWeakTable<IRectangle, Identity> _identities = new();
    private readonly Dictionary<string, Identity> _known = new();
    private Identity? _temporary;
    private int _nextId;
    private DrawEditorContext? _draw;
    private ImageProcessingContext? _image;
    private ImageSelectionScope? _scope;
    public SfrAnalysisOptions Options { get; set; } = new();
    public BmwSfrRoiSettings MeasurementRoi { get; set; } = new();
    public string DisplayChannel { get; set; } = "L";
    public BmwSfrOverlaySettings DisplaySettings { get; set; } = new();
    public bool Busy { get; set; }
    private sealed class Identity(string id, IRectangle? rectangle)
    {
        public string Id { get; } = id;
        public WeakReference<IRectangle>? Rectangle { get; } = rectangle == null ? null : new(rectangle);
        public IAlgorithmOverlayRegistration? Overlay { get; set; }
        public BmwSfrRoiInteraction? Interaction { get; set; }
        public BmwTargetAnalysis? Target { get; set; }
        public BmwSfrRoiSettings? WorkbenchSettings { get; set; }
        public WeakReference<BmwSfrResultWindow>? Window { get; set; }
        public void Clear() { Overlay?.Remove(); Overlay = null; Interaction?.Dispose(); Interaction=null; Target=null; Window=null; WorkbenchSettings=null; }
        public void Changed(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName is "Rect" or "Rotation") Clear();
        }
    }
    public void Bind(DrawEditorContext? draw)
    {
        if (draw == null || ReferenceEquals(draw,_draw)) return;
        if (_draw != null)
        {
            foreach(var identity in _known.Values) identity.Clear();
            CollectionChangedEventManager.RemoveHandler(_draw.DrawingVisualLists,DrawingsChanged);
            _draw.Zoombox.PreviewMouseLeftButtonDown-=PreviewMouseDown;
            _draw.Zoombox.ContentMatrixChanged-=ZoomChanged;
            _draw.DrawCanvas.VisualsChanged-=CanvasChanged;
        }
        _draw=draw;
        CollectionChangedEventManager.AddHandler(draw.DrawingVisualLists,DrawingsChanged);
        draw.Zoombox.PreviewMouseLeftButtonDown+=PreviewMouseDown;
        draw.Zoombox.ContentMatrixChanged+=ZoomChanged;
        draw.DrawCanvas.VisualsChanged+=CanvasChanged;
    }
    private void CanvasChanged(object? sender,VisualChangedEventArgs e)
    {
        if(e.ChangeType==VisualChangeType.Clear) foreach(var identity in _known.Values) identity.Clear();
    }
    private void ZoomChanged(object? sender,EventArgs e)
    {
        if(_image==null || _scope==null)return;
        ShowOverlays(_image,_scope,_known.Values.Where(i=>i.Target!=null).Select(i=>i.Target!).ToArray());
    }
    private void SourceChanged(object? sender,EventArgs e)
    {
        if(_image==null || _scope==null || TransientRoiSelectionSession.IsSourceScopeCurrent(_image,_scope))return;
        foreach(var identity in _known.Values) identity.Clear();
    }
    private void OverlaysChanged(object? sender, AlgorithmOverlayStoreChangedEventArgs e)
    {
        // Clearing the workbench marks must also retire the draggable edge handles and zoom redraws.
        if (e.ChangeKind != AlgorithmOverlayStoreChangeKind.Cleared || _draw == null) return;
        void ClearRemoved()
        {
            if (_image == null || !ReferenceEquals(sender, _image.AlgorithmOverlays)) return;
            var remaining = _image.AlgorithmOverlays.Snapshot().Select(a => a.Name).ToHashSet();
            foreach (var identity in _known.Values)
                if (identity.Overlay != null && !remaining.Contains(BmwSfrOverlay.Name(identity.Id))) identity.Clear();
        }
        var dispatcher = _draw.DrawCanvas.Dispatcher;
        if (dispatcher.CheckAccess()) ClearRemoved();
        else dispatcher.InvokeAsync(ClearRemoved);
    }
    private void PreviewMouseDown(object sender,MouseButtonEventArgs e)
    {
        if(_draw==null || !_draw.IsImageEditMode || _draw.DrawEditorManager.Current!=null)return;
        if(_draw.Zoombox.ActivateOn!=ModifierKeys.None && Keyboard.Modifiers.HasFlag(_draw.Zoombox.ActivateOn))return;
        Point point=e.GetPosition(_draw.DrawCanvas);
        if(e.ClickCount==1 && _draw.SelectionVisual.PrimarySelectedVisual is BmwSfrEdgeSelectionVisual && _draw.SelectionVisual.GetContainingRect(point))return;
        if(SelectEdgeAt(point,e.ClickCount==2) && e.ClickCount==2)e.Handled=true;
    }
    internal BmwSfrEdgeSelectionVisual? FindEdgeAt(Point point) => _known.Values.Where(i=>i.Interaction!=null)
        .SelectMany(i=>i.Interaction!.Handles).Where(v=>v.GetRect().Contains(point)).OrderBy(v=>v.GetRect().Width*v.GetRect().Height).FirstOrDefault();
    internal bool SelectEdgeAt(Point point,bool showDetails=false)
    {
        if(_image==null || _draw==null || _scope==null || !TransientRoiSelectionSession.IsSourceScopeCurrent(_image,_scope))return false;
        var visual=FindEdgeAt(point); if(visual==null)return false;
        _draw.SelectionVisual.SetRender(visual);
        var target=visual.Owner.Target;
        var identity=_known[target.Id];
        if(identity.Window?.TryGetTarget(out var window)==true && !window.IsClosed)
        {
            window.SelectEdge(target.Id,visual.Edge);
            if(showDetails)window.Activate();
        }
        else if(showDetails) BmwDrawingAnalysisRunner.OpenWindow(_image,this,_scope,[target],target.Id,visual.Edge,workbenchSettings:identity.WorkbenchSettings);
        return true;
    }
    internal void TrackWindow(BmwSfrResultWindow window,IReadOnlyList<BmwTargetAnalysis> targets)
    {
        foreach(var target in targets) if(_known.TryGetValue(target.Id,out var identity))identity.Window=new(window);
    }
    private void DrawingsChanged(object? sender,NotifyCollectionChangedEventArgs e)
    {
        foreach(var identity in _known.Values)
            if(identity.Rectangle is { } source && (!source.TryGetTarget(out var rectangle)||_draw?.DrawingVisualLists.Any(v=>ReferenceEquals(v,rectangle))!=true)) identity.Clear();
    }
    internal void ClearTemporary()
    {
        if (_temporary == null) return;
        _temporary.Clear();
        _known.Remove(_temporary.Id);
        _temporary = null;
    }
    internal BmwSearchRegion CaptureTemporary(RoiRect area)
    {
        // A transient search region owns overlay handles, never a drawing or an undo entry.
        _temporary = new Identity($"ROI_{++_nextId}", null);
        _known.Add(_temporary.Id, _temporary);
        return new BmwSearchRegion(_temporary.Id, area);
    }
    public IReadOnlyList<BmwSearchRegion> Capture(IEnumerable<IRectangle> rectangles,ImageSelectionScope scope)
    {
        return rectangles.Distinct(ReferenceEqualityComparer.Instance).Cast<IRectangle>().Select(rectangle=>
        {
            var identity=_identities.GetValue(rectangle,r=>
            {
                var entry=new Identity($"ROI_{++_nextId}",r); _known.Add(entry.Id,entry);
                if(r is DrawingVisualBase visual) PropertyChangedEventManager.AddHandler(visual.BaseAttribute,entry.Changed,string.Empty);
                else if(r is INotifyPropertyChanged observable) PropertyChangedEventManager.AddHandler(observable,entry.Changed,string.Empty);
                return entry;
            });
            return new BmwSearchRegion(identity.Id,PixelRoi(rectangle,scope));
        }).ToArray();
    }
    internal static RoiRect PixelRoi(IRectangle rectangle,ImageSelectionScope scope)
    {
        Rect bounds=rectangle is ISelectVisual visual?visual.GetRect():rectangle.Rect;
        if(bounds.IsEmpty||!new[]{bounds.Left,bounds.Top,bounds.Right,bounds.Bottom}.All(double.IsFinite))return default;
        try
        {
            int x=checked((int)Math.Floor(bounds.Left*scope.DpiX/96)), y=checked((int)Math.Floor(bounds.Top*scope.DpiY/96));
            int right=checked((int)Math.Ceiling(bounds.Right*scope.DpiX/96)),bottom=checked((int)Math.Ceiling(bounds.Bottom*scope.DpiY/96));
            return new(x,y,checked(right-x),checked(bottom-y));
        }
        catch(OverflowException) { return default; }
    }
    internal void Publish(ImageProcessingContext image, ImageSelectionScope scope, IReadOnlyList<BmwTargetAnalysis> results,
        BmwSfrRoiSettings? workbenchSettings)
    {
        if (!TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope)) return;
        foreach (var result in results)
            if (_known.TryGetValue(result.Id, out var identity)) identity.WorkbenchSettings = workbenchSettings;
        ShowOverlays(image, scope, results);
    }
    private void ShowOverlays(ImageProcessingContext image,ImageSelectionScope scope,IReadOnlyList<BmwTargetAnalysis> results)
    {
        if(!TransientRoiSelectionSession.IsSourceScopeCurrent(image,scope))return;
        if(!ReferenceEquals(_image,image))
        {
            if (_image != null)
            {
                _image.DocumentScopeChanged -= SourceChanged;
                _image.AlgorithmOverlays.Changed -= OverlaysChanged;
            }
            _image = image;
            image.DocumentScopeChanged += SourceChanged;
            image.AlgorithmOverlays.Changed += OverlaysChanged;
        }
        _scope=scope;
        foreach(var target in results)
        {
            if(!_known.TryGetValue(target.Id,out var identity))continue;
            if (_draw == null || identity.Rectangle is { } source && (!source.TryGetTarget(out var rectangle)
                || !PixelRoi(rectangle,scope).Equals(target.SearchRoi)
                || !_draw.DrawingVisualLists.Any(v=>ReferenceEquals(v,rectangle)))) { identity.Clear(); continue; }
            identity.Overlay?.Remove();
            identity.Target=target;
            identity.Overlay=BmwSfrOverlay.Apply(image,target,scope,_draw.ZoomRatio,DisplayChannel,DisplaySettings);
            if(target.Located)
            {
                if(identity.Interaction==null)identity.Interaction=new(image,_draw,scope,target,()=>Options,updated=>ShowOverlays(image,scope,[updated]));
                else identity.Interaction.UpdateTarget(target);
            }
            else { identity.Interaction?.Dispose(); identity.Interaction=null; }
            if(identity.Window?.TryGetTarget(out var window)==true && !window.IsClosed)window.UpdateTarget(target);
        }
        if(_draw?.SelectionVisual?.PrimarySelectedVisual is BmwSfrEdgeSelectionVisual)
            _draw.DrawCanvas.TopVisual(_draw.SelectionVisual);
    }
}

internal static class BmwDrawingAnalysisRunner
{
    private static readonly ConditionalWeakTable<ImageProcessingContext,BmwDrawingAnalysisState> States=new();
    internal static IRectangle[] SelectRectangles(DrawEditorContext? draw,IRectangle? clicked=null)
    {
        var selected=draw?.SelectionVisual?.SelectVisuals.OfType<IRectangle>().ToArray()??[];
        if(clicked!=null)return selected.Length>1&&selected.Any(r=>ReferenceEquals(r,clicked))?selected:[clicked];
        return selected.Length>0?selected:draw?.DrawingVisualLists.OfType<IRectangle>().ToArray()??[];
    }
    public static void Run(ImageProcessingContext image, DrawEditorContext? draw, IEnumerable<IRectangle> rectangles)
        => _ = RunAsync(image, draw, rectangles, null, null, null);

    internal static Task RunCurrentAsync(EditorContext editor, BmwSfrRoiSettings draft, AnalysisWorkbenchReport report, RoiRect? roi = null)
        => RunAsync(editor.ProcessingContext, editor.DrawEditorContext, SelectRectangles(editor.DrawEditorContext), draft, report, roi);

    private static async Task RunAsync(ImageProcessingContext image, DrawEditorContext? draw, IEnumerable<IRectangle> rectangles,
        BmwSfrRoiSettings? draft, AnalysisWorkbenchReport? report, RoiRect? roi)
    {
        var state = States.GetOrCreateValue(image);
        if (state.Busy) { report?.Invoke(LocalizedText.Get("分析中…"), true); return; }
        var scope = TransientRoiSelectionSession.CaptureSourceScope(image);
        if (scope == null) return;
        state.Busy = true;
        ImageFrameLease? lease = null;
        try
        {
            state.Bind(draw);
            var options = state.Options with { };
            var settings = (draft ?? state.MeasurementRoi) with { };
            settings.Validate();
            if (draft != null) state.ClearTemporary();
            IReadOnlyList<BmwSearchRegion> regions = roi is { } area ? [state.CaptureTemporary(area)] : state.Capture(rectangles, scope);
            if (regions.Count == 0)
            {
                string message = LocalizedText.Get("请先在图像上绘制矩形，每框包含一个完整 BMW 靶标或一个居中的棋盘格交叉点。");
                if (report != null) report(message, true);
                else MessageBox.Show(message, LocalizedText.Get("四边 SFR"));
                return;
            }
            lease = image.AcquireImageFrame();
            if (lease == null || lease.Revision != scope.SourceRevision) return;
            if (draft == null)
            {
                bool submitted = false;
                var dialog = new PropertyEditorWindow(settings, PropertyEditorEditMode.Transactional)
                    { Owner = Application.Current.GetActiveWindow(), Title = LocalizedText.Get("四边 SFR · 图卡与测量框"), Width = 720, Height = 560, WindowStartupLocation = WindowStartupLocation.CenterOwner };
                dialog.Submitted += (_, _) => submitted = true;
                dialog.ShowDialog();
                if (!submitted || !TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope)) return;
                settings.Validate();
                state.MeasurementRoi = settings with { };
            }
            else LocalAlgorithmPreferences.Current.Commit(settings);
            var snapshot = lease.Image;
            var results = await Task.Run(() => BmwSfrAnalyzer.Analyze(snapshot, regions, options, settings));
            if (!TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope)) return;
            state.Publish(image, scope, results, draft == null ? null : settings);
            if (report == null)
            {
                OpenWindow(image, state, scope, results, null, null, lease);
                lease = null;
                return;
            }

            BmwSfrResultWindow? details = null;
            void ShowDetails()
            {
                if (!TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope)) return;
                if (details is { IsClosed: false }) { details.Activate(); return; }
                details = OpenWindow(image, state, scope, results, null, null, workbenchSettings: settings);
            }
            ReportMeasurement(report, results, state.DisplayChannel, ShowDetails);
        }
        catch (Exception ex)
        {
            if (!TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope)) return;
            if (report != null) report(ex.Message, true);
            else MessageBox.Show(ex.Message, LocalizedText.Get("四边 SFR"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { state.Busy = false; lease?.Dispose(); }
    }

    private static void ReportMeasurement(AnalysisWorkbenchReport report, IReadOnlyList<BmwTargetAnalysis> results, string channel, Action details)
    {
        List<AnalysisWorkbenchMetric> metrics = [];
        bool warning = false;
        foreach (var target in results)
        foreach (var edge in target.Edges)
        {
            warning |= !edge.Valid;
            if (edge.Analysis == null) continue;
            foreach (var value in edge.Analysis.Channels)
            {
                warning |= value.Warnings.Length != 0;
                string name = $"{target.Id}_{edge.Id}_{value.Channel}";
                metrics.Add(new($"{name}_MTF50", value.Valid ? value.Mtf50 : null, edge.Analysis.Unit));
                metrics.Add(new($"{name}_MTF10", value.Valid ? value.Mtf10 : null, edge.Analysis.Unit));
            }
        }
        var rows = results.Take(12).Select(target => target.Id + "   " + (!target.Located
            ? BmwSfrPresentation.Reason(target.Reason)
            : string.Join("   ", target.Edges.Select(edge =>
                $"{BmwSfrPresentation.EdgeName(edge.Id)} {BmwSfrPresentation.Number(BmwSfrPresentation.Mtf50(edge, channel))}"))));
        string text = $"{channel} MTF50 (cy/px)\n" + string.Join(Environment.NewLine, rows) + (results.Count > 12 ? "\n…" : "");
        report(text, warning, details, metrics);
    }

    internal static BmwSfrResultWindow? OpenWindow(ImageProcessingContext image,BmwDrawingAnalysisState state,ImageSelectionScope scope,
        IReadOnlyList<BmwTargetAnalysis> results,string? targetId,BmwEdgeId? edgeId,ImageFrameLease? suppliedLease=null,
        BmwSfrRoiSettings? workbenchSettings=null)
    {
        var lease=suppliedLease??image.AcquireImageFrame(); if(lease==null)return null;
        try
        {
            var window=new BmwSfrResultWindow(lease,results,state.Options)
                { Owner=Application.Current.GetActiveWindow(),DisplayChannel=state.DisplayChannel,DisplaySettings=state.DisplaySettings,MeasurementRoi=(workbenchSettings ?? state.MeasurementRoi) with { } };
            window.DisplayUpdated+=(updated,next,channel)=>
            {
                if (!TransientRoiSelectionSession.IsSourceScopeCurrent(image, scope)) return;
                state.Options=next with { }; state.DisplayChannel=channel; state.DisplaySettings=window.DisplaySettings;
                if (workbenchSettings == null) state.MeasurementRoi = window.MeasurementRoi with { };
                state.Publish(image, scope, updated, workbenchSettings == null ? null : window.MeasurementRoi with { });
            };
            state.TrackWindow(window,results);
            if(targetId!=null && edgeId.HasValue)window.SelectEdge(targetId,edgeId.Value);
            window.Show();
            return window;
        }
        catch { if(suppliedLease==null)lease.Dispose(); throw; }
    }
}

public sealed class BmwSfrRectangleContextMenu(ImageProcessingContext image,DrawEditorContext draw) : IDVContextMenu
{
    public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.ImageQuality;

    public Type ContextType=>typeof(IRectangle);
    public IEnumerable<MenuItem> GetContextMenuItems(object obj)
    {
        if(obj is not IRectangle rectangle)return [];
        var run=new MenuItem { Header=Properties.Resources.Algorithm_FourEdgeSfr };
        run.Click+=(_,_)=>BmwDrawingAnalysisRunner.Run(image,draw,BmwDrawingAnalysisRunner.SelectRectangles(draw,rectangle));
        return [run];
    }
}
