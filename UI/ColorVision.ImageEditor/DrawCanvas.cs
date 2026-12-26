using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
#pragma warning disable CS8604
using ColorVision.Common.MVVM;
using ColorVision.UI;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor
{   
    
    public enum VisualChangeType { Add, Remove, Top, Clear, AddRange }
    public class VisualChangedEventArgs : EventArgs
    {
        public Visual? Visual { get; }
        public IReadOnlyList<Visual> Visuals { get; }
        public VisualChangeType ChangeType { get; }
        public VisualChangedEventArgs(Visual? visual, VisualChangeType changeType)
        {
            Visual = visual;
            Visuals = visual == null ? Array.Empty<Visual>() : new[] { visual };
            ChangeType = changeType;
        }

        private VisualChangedEventArgs(IReadOnlyList<Visual> visuals, VisualChangeType changeType)
        {
            Visual = null;
            Visuals = visuals;
            ChangeType = changeType;
        }

        internal static VisualChangedEventArgs CreateRange(IReadOnlyList<Visual> visuals)
        {
            return new VisualChangedEventArgs(visuals, VisualChangeType.AddRange);
        }
    }

    public class DrawCanvas : Image,IDisposable
    {
        // The image has its own rendering surface. Annotation collections, selection and
        // undo history contain only editor visuals, while Image still owns layout/stretch.
        private readonly DrawingVisual imageVisual = new();
        // Apply image-only effects below annotations, without modifying Source or the render proxy.
        internal System.Windows.Media.Effects.Effect? ImageEffect
        {
            get => imageVisual.Effect;
            set => imageVisual.Effect = value;
        }
        private DrawingGroup? _rgb48ImageDrawing;
        private BitmapSource? _renderProxy;
        private BitmapSource? _interactivePreview;
        private ImageSource? _renderProxyOwner;
        // 使用只读集合，防止外部直接修改
        private readonly List<Visual> visuals = new();
        private readonly HashSet<Visual> visualSet = new();
        private readonly List<Visual> overlayVisuals = new();
        private Dictionary<ContainerVisual, Geometry?>? _hiddenClips;

        public IReadOnlyList<Visual> Visuals => visuals;

        // An empty clip suppresses both rendering and hit testing. The image lives outside visuals.
        internal bool MarksHidden
        {
            get => _hiddenClips != null;
            set
            {
                if (value == MarksHidden) return;
                if (value)
                {
                    _hiddenClips = new();
                    foreach (var visual in visuals) HideMark(visual);
                }
                else
                {
                    foreach (var (visual, clip) in _hiddenClips!) visual.Clip = clip;
                    _hiddenClips = null;
                }
            }
        }

        private void HideMark(Visual visual)
        {
            if (_hiddenClips != null && visual is ContainerVisual mark && _hiddenClips.TryAdd(mark, mark.Clip))
                mark.Clip = Geometry.Empty;
        }

        internal TransientRoiSelectionSession? ActiveRoiSelection { get; set; }

        public DrawCanvas()
        {
            AddVisualChild(imageVisual);
            this.Focusable = true;
            this.MouseLeftButtonDown += OnMouseLeftButtonDown;
            PreviewMouseDown += (s, e) => Focus();
            PreviewKeyDown += (s, e) => Focus();
            this.CommandBindings.Add(new CommandBinding(ApplicationCommands.Undo, (s, e) => Undo(), (s, e) => { e.CanExecute = UndoStack.Count > 0; }));
            this.CommandBindings.Add(new CommandBinding(ApplicationCommands.Redo, (s, e) => Redo(), (s, e) => { e.CanExecute = RedoStack.Count > 0; }));
            this.CommandBindings.Add(new CommandBinding(Commands.UndoHistory, null, (s, e) =>{ e.CanExecute = UndoStack.Count > 0;  if (e.Parameter is MenuItem m1 && m1.ItemsSource != UndoStack) m1.ItemsSource = UndoStack; }));
        }
        #region ActionCommand
        public ObservableCollection<ActionCommand> UndoStack { get; } = new();
        public ObservableCollection<ActionCommand> RedoStack { get; } = new();
        private ActionCommand? _executingActionCommand;
        private bool _discardExecutingActionCommand;
        private bool _isExecutingHistoryAction;
        private readonly HashSet<Visual> _visualRemovalCommandTargets = new();
        private readonly HashSet<Visual> _visualCommandAdditionsInProgress = new();

        public void ClearActionCommand()
        {
            if (_executingActionCommand != null)
                _discardExecutingActionCommand = true;
            UndoStack.Clear();
            RedoStack.Clear();
        }

        public void AddActionCommand(ActionCommand actionCommand)
        {
            UndoStack.Add(actionCommand);
            RedoStack.Clear();
        }

        public void Undo()
        {
            if (_isExecutingHistoryAction || UndoStack.Count == 0)
                return;

            ActionCommand undoAction = UndoStack[^1];
            _isExecutingHistoryAction = true;
            _executingActionCommand = undoAction;
            _discardExecutingActionCommand = false;
            try
            {
                UndoStack.RemoveAt(UndoStack.Count - 1);
                undoAction.UndoAction();

                if (!_discardExecutingActionCommand)
                    RedoStack.Add(undoAction);

                if (_discardExecutingActionCommand)
                {
                    UndoStack.Remove(undoAction);
                    RedoStack.Remove(undoAction);
                }
            }
            finally
            {
                _executingActionCommand = null;
                _discardExecutingActionCommand = false;
                _isExecutingHistoryAction = false;
            }
        }

        public void Redo()
        {
            if (_isExecutingHistoryAction || RedoStack.Count == 0)
                return;

            ActionCommand redoAction = RedoStack[^1];
            _isExecutingHistoryAction = true;
            _executingActionCommand = redoAction;
            _discardExecutingActionCommand = false;
            try
            {
                RedoStack.RemoveAt(RedoStack.Count - 1);
                redoAction.RedoAction();

                if (!_discardExecutingActionCommand)
                    UndoStack.Add(redoAction);

                if (_discardExecutingActionCommand)
                {
                    UndoStack.Remove(redoAction);
                    RedoStack.Remove(redoAction);
                }
            }
            finally
            {
                _executingActionCommand = null;
                _discardExecutingActionCommand = false;
                _isExecutingHistoryAction = false;
            }
        }

        internal void DiscardActionCommand(ActionCommand actionCommand)
        {
            ArgumentNullException.ThrowIfNull(actionCommand);
            if (ReferenceEquals(_executingActionCommand, actionCommand))
            {
                _discardExecutingActionCommand = true;
                return;
            }

            UndoStack.Remove(actionCommand);
            RedoStack.Remove(actionCommand);
        }

        internal bool IsVisualRemovalCommandInProgress(Visual visual)
        {
            return _visualRemovalCommandTargets.Contains(visual);
        }
        #endregion

        #region doubleClick
        private DateTime lastClickTime;
        private const int DoubleClickTime = 300; // ms

        public static readonly RoutedEvent MouseDoubleClickEvent = EventManager.RegisterRoutedEvent("MouseDoubleClick", RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(DrawCanvas));
        public event RoutedEventHandler MouseDoubleClick
        {
            add { AddHandler(MouseDoubleClickEvent, value); }
            remove { RemoveHandler(MouseDoubleClickEvent, value); }
        }

        private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            DateTime now = DateTime.Now;
            if ((now - lastClickTime).TotalMilliseconds <= DoubleClickTime)
            {
                RaiseEvent(new RoutedEventArgs(MouseDoubleClickEvent));
            }
            lastClickTime = now;
        }
        #endregion


        protected override Visual GetVisualChild(int index) => index == 0 ? imageVisual : visuals[index - 1];
        protected override int VisualChildrenCount => visuals.Count + 1;

        private static readonly DependencyPropertyKey HasImagePropertyKey = DependencyProperty.RegisterReadOnly(
            nameof(HasImage), typeof(bool), typeof(DrawCanvas), new PropertyMetadata(false));

        public static readonly DependencyProperty HasImageProperty = HasImagePropertyKey.DependencyProperty;

        public bool HasImage => (bool)GetValue(HasImageProperty);

        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (e.Property == SourceProperty && !ReferenceEquals(e.OldValue, e.NewValue))
            {
                _interactivePreview = null;
                if (!ReferenceEquals(_renderProxyOwner, e.NewValue)) SetRenderProxy(null, null);
                ClearImageDrawing();
                if ((e.OldValue == null) != (e.NewValue == null))
                {
                    SetValue(HasImagePropertyKey, e.NewValue != null);
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        private void ClearImageDrawing()
        {
            // Unloaded controls do not render again, so invalidating Source alone
            // leaves the old bitmap referenced by this separate drawing surface.
            _rgb48ImageDrawing = null;
            using DrawingContext imageContext = imageVisual.RenderOpen();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            _rgb48ImageDrawing = null;
            using DrawingContext imageContext = imageVisual.RenderOpen();
            if (ActiveRenderProxy is BitmapSource proxy)
            {
                imageContext.DrawImage(proxy, new Rect(new Point(), RenderSize));
                return;
            }
            if (Source is BitmapSource bitmap && bitmap.Format == PixelFormats.Rgb48)
            {
                DrawingGroup imageDrawing = new();
                using (DrawingContext image = imageDrawing.Open())
                    base.OnRender(image);
                imageContext.DrawDrawing(imageDrawing);
                _rgb48ImageDrawing = imageDrawing;
                return;
            }
            base.OnRender(imageContext);
        }

        internal void RenderSnapshot(RenderTargetBitmap target)
        {
            if (_rgb48ImageDrawing is not { } imageDrawing || Source is not BitmapSource bitmap
                || ActiveRenderProxy != null || ImageEffect != null || Effect != null || CacheMode != null || OpacityMask != null
                || RenderTransform?.Value.IsIdentity == false || LayoutTransform?.Value.IsIdentity == false
                || FlowDirection != FlowDirection.LeftToRight
                || target.PixelWidth != bitmap.PixelWidth || target.PixelHeight != bitmap.PixelHeight
                || RenderSize.Width != bitmap.PixelWidth * 96.0 / target.DpiX
                || RenderSize.Height != bitmap.PixelHeight * 96.0 / target.DpiY)
            {
                target.Render(this);
                return;
            }

            // WPF can freeze the recorded drawing. Swap only the base image commands
            // during the synchronous capture and restore the original drawing afterwards.
            DrawingGroup snapshotImage = new();
            RenderOptions.SetBitmapScalingMode(snapshotImage, BitmapScalingMode.NearestNeighbor);
            snapshotImage.Children.Add(imageDrawing);
            try
            {
                using (DrawingContext context = imageVisual.RenderOpen())
                    context.DrawDrawing(snapshotImage);
                target.Render(this);
            }
            finally
            {
                using DrawingContext context = imageVisual.RenderOpen();
                context.DrawDrawing(imageDrawing);
            }
        }

        internal BitmapSource? ActiveRenderProxy => _interactivePreview ?? (ReferenceEquals(_renderProxyOwner, Source) ? _renderProxy : null);

        // A temporary display can cover a frame's own rendering proxy without replacing it.
        internal void SetInteractivePreview(BitmapSource? preview)
        {
            if (ReferenceEquals(_interactivePreview, preview)) return;
            _interactivePreview = preview;
            InvalidateVisual();
        }

        /// <summary>Draws <paramref name="proxy"/> while <paramref name="owner"/> is Source; Source stays the pixel contract.</summary>
        internal void SetRenderProxy(ImageSource? owner, BitmapSource? proxy)
        {
            _renderProxyOwner = proxy == null ? null : owner;
            _renderProxy = proxy;
        }

        public bool ContainsVisual(Visual visual) => visualSet.Contains(visual);


        public event EventHandler? ImageInitialized;
        public void RaiseImageInitialized() => ImageInitialized?.Invoke(this, EventArgs.Empty);

        // 事件使用 WeakEvent 防止内存泄漏（可选）
        public event EventHandler<VisualChangedEventArgs>? VisualsChanged;
        public event EventHandler<VisualChangedEventArgs>? VisualsAdd;
        public event EventHandler<VisualChangedEventArgs>? VisualsRemove;

        // 批量操作支持
        public void Clear()
        {
            ClearActionCommand();
            foreach (Visual item in visuals.ToList())
                TryRemoveVisual(item, raiseEvents: !overlayVisuals.Contains(item));

            overlayVisuals.Clear();
            VisualsChanged?.Invoke(this, new VisualChangedEventArgs((Visual?)null, VisualChangeType.Clear));
        }

        public bool IsLayoutUpdated { get; set; } = true;

        public double Scale { get; set; } = 1;

        public double Sacle { get => Scale; set => Scale = value; }

        public double TextFontSizeOverride { get; set; }

        public void ApplyLayoutScaleToVisuals()
        {
            DrawingVisualScaleContext context = CreateScaleContext();
            foreach (var visual in visuals)
                ApplyLayoutScale(visual, context);
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            if (HasSameDpi(oldDpi, newDpi))
                return;

            foreach (Visual visual in visuals)
            {
                if (visual is IDrawingVisual drawingVisual
                    && visual is DrawingVisual renderedVisual
                    && renderedVisual.Drawing != null)
                {
                    drawingVisual.Render();
                }
            }
        }

        private DrawingVisualScaleContext CreateScaleContext()
        {
            return new DrawingVisualScaleContext(IsLayoutUpdated, Scale, TextFontSizeOverride);
        }

        private static void ApplyLayoutScale(Visual visual, DrawingVisualScaleContext context)
        {
            if (visual is ILayoutScaleDrawingVisual scalableVisual)
                scalableVisual.ApplyLayoutScale(context);
        }

        internal bool TrySynchronizeDetachedVisualDpi(Visual visual)
        {
            if (!Dispatcher.CheckAccess()
                || VisualTreeHelper.GetParent(visual) != null
                || PresentationSource.FromVisual(visual) != null)
            {
                return false;
            }

            DpiScale visualDpi = VisualTreeHelper.GetDpi(visual);
            DpiScale canvasDpi = VisualTreeHelper.GetDpi(this);
            if (HasSameDpi(visualDpi, canvasDpi))
                return false;

            VisualTreeHelper.SetRootDpi(visual, canvasDpi);
            return true;
        }

        private static bool HasSameDpi(DpiScale left, DpiScale right)
        {
            return left.DpiScaleX == right.DpiScaleX && left.DpiScaleY == right.DpiScaleY;
        }

        internal ColorVision.ImageEditor.Draw.DefalutTextAttribute? Calibration { get; set; }

        private bool TryAddVisual(Visual? visual, int? index = null, bool raiseEvents = true, DrawingVisualScaleContext? scaleContext = null)
        {
            if (visual == null || !visualSet.Add(visual)) return false;

            try
            {
                bool hadDrawing = visual is DrawingVisual drawingVisual && drawingVisual.Drawing != null;
                bool dpiChanged = TrySynchronizeDetachedVisualDpi(visual);
                ApplyLayoutScale(visual, scaleContext ?? CreateScaleContext());
                if (dpiChanged && hadDrawing && visual is IDrawingVisual drawable)
                    drawable.Render();

                if (index.HasValue)
                {
                    int targetIndex = index.Value;
                    if (targetIndex < 0) targetIndex = 0;
                    if (targetIndex > visuals.Count) targetIndex = visuals.Count;
                    visuals.Insert(targetIndex, visual);
                }
                else
                {
                    visuals.Add(visual);
                }

                AddVisualTree(visual);
                HideMark(visual);
                if (visual is ColorVision.ImageEditor.Draw.DrawingVisualRuler ruler && Calibration != null)
                    ruler.Calibration = Calibration;
            }
            catch
            {
                visuals.Remove(visual);
                visualSet.Remove(visual);
                throw;
            }

            if (raiseEvents)
                RaiseVisualAdded(visual);

            return true;
        }

        private bool TryRemoveVisual(Visual? visual, bool raiseEvents = true)
        {
            if (visual == null || !visualSet.Remove(visual)) return false;

            // A detached drawing can be reused or returned by Undo after the workbench closes.
            if (visual is ContainerVisual mark && _hiddenClips != null && _hiddenClips.Remove(mark, out var clip))
                mark.Clip = clip;
            visuals.Remove(visual);
            RemoveVisualTree(visual);

            if (raiseEvents)
                RaiseVisualRemoved(visual);

            return true;
        }

        private void RaiseVisualAdded(Visual visual)
        {
            VisualChangedEventArgs args = new(visual, VisualChangeType.Add);
            VisualsAdd?.Invoke(this, args);
            VisualsChanged?.Invoke(this, args);
        }

        private void RaiseVisualRemoved(Visual visual)
        {
            VisualChangedEventArgs args = new(visual, VisualChangeType.Remove);
            VisualsRemove?.Invoke(this, args);
            VisualsChanged?.Invoke(this, args);
        }

        public void AddVisual(Visual visual)
        {
            TryAddVisual(visual);
        }

        public int AddVisuals(IEnumerable<Visual> items)
        {
            ArgumentNullException.ThrowIfNull(items);

            List<Visual> addedVisuals = new();
            DrawingVisualScaleContext context = CreateScaleContext();
            try
            {
                foreach (Visual visual in items)
                {
                    if (!TryAddVisual(visual, raiseEvents: false, scaleContext: context))
                        continue;

                    addedVisuals.Add(visual);
                }
            }
            catch
            {
                for (int i = addedVisuals.Count - 1; i >= 0; i--)
                    TryRemoveVisual(addedVisuals[i], raiseEvents: false);
                throw;
            }

            if (addedVisuals.Count > 0)
            {
                VisualChangedEventArgs args = VisualChangedEventArgs.CreateRange(addedVisuals);
                VisualsAdd?.Invoke(this, args);
                VisualsChanged?.Invoke(this, args);
            }

            return addedVisuals.Count;
        }
        public void RemoveVisual(Visual visual)
        {
            TryRemoveVisual(visual);
        }

        /// <summary>
        /// 在指定位置插入 Visual（用于 Undo/Redo 恢复时保持顺序）
        /// </summary>
        public void InsertVisual(int index, Visual visual)
        {
            TryAddVisual(visual, index);
        }


        public void AddVisualCommand(Visual visual)
        {
            if (!TryAddVisual(visual)) return;
            AddVisualActionCommand(visual);
        }

        internal ActionCommand? AddVisualCommandCore(Visual visual)
        {
            bool ownsAdditionMarker = _visualCommandAdditionsInProgress.Add(visual);
            bool added;
            try
            {
                added = TryAddVisual(visual);
            }
            finally
            {
                if (ownsAdditionMarker)
                    _visualCommandAdditionsInProgress.Remove(visual);
            }

            if (!added || !ContainsVisual(visual)) return null;
            return AddVisualActionCommand(visual);
        }

        private ActionCommand AddVisualActionCommand(Visual visual)
        {
            Action undoaction = () => RemoveVisual(visual);
            Action redoaction = () => AddVisual(visual);
            ActionCommand command = new(undoaction, redoaction) { Header = LocalizedText.Get("添加") };
            AddActionCommand(command);
            return command;
        }

        public void RemoveVisualCommand(Visual? visual)
        {
            int index = visuals.IndexOf(visual);
            if (visual == null || !TryRemoveVisualForCommand(visual)) return;
            if (_visualCommandAdditionsInProgress.Contains(visual)) return;

            Action undoaction = () => InsertVisual(index, visual);
            Action redoaction = () => RemoveVisual(visual);
            AddActionCommand(new ActionCommand(undoaction, redoaction) { Header = LocalizedText.Get("移除") });
        }

        internal bool TryRemoveVisualForCommand(Visual visual)
        {
            bool ownsRemovalMarker = _visualRemovalCommandTargets.Add(visual);
            try { return TryRemoveVisual(visual); }
            finally
            {
                if (ownsRemovalMarker)
                    _visualRemovalCommandTargets.Remove(visual);
            }
        }

        public void AddOverlayVisual(Visual visual)
        {
            if (visual == null) return;
            if (!TryAddVisual(visual, raiseEvents: false)) return;
            if (!overlayVisuals.Contains(visual))
            {
                overlayVisuals.Add(visual);
            }
        }

        public void RemoveOverlayVisual(Visual? visual)
        {
            if (visual == null) return;
            overlayVisuals.Remove(visual);
            TryRemoveVisual(visual, raiseEvents: false);
        }

        public void ClearOverlayVisuals()
        {
            foreach (Visual visual in overlayVisuals.ToList())
            {
                TryRemoveVisual(visual, raiseEvents: false);
            }
            overlayVisuals.Clear();
        }

        public void TopVisual(Visual visual)
        {
            int count = visuals.Count;
            if (count == 0) return;
            int index = visuals.IndexOf(visual);

            // 已经在最上层，无需处理
            if (index == -1 || index == count - 1) return;

            visuals.RemoveAt(index);
            visuals.Add(visual);

            RemoveVisualTree(visual);
            AddVisualTree(visual);

            VisualsChanged?.Invoke(this, new VisualChangedEventArgs(visual, VisualChangeType.Top));
        }

        // 批量置顶
        public void BatchTopVisuals(IEnumerable<Visual> topVisuals)
        {
            // Materialize once because callers may provide a lazy view over Visuals.
            // Distinct also avoids rebuilding the visual tree repeatedly for duplicate input.
            var toMove = topVisuals?.Where(visualSet.Contains).Distinct().ToList();
            if (toMove == null || toMove.Count == 0) return;

            foreach (var visual in toMove)
            {
                visuals.Remove(visual);
                visuals.Add(visual);
                RemoveVisualTree(visual);
                AddVisualTree(visual);
            }

            VisualsChanged?.Invoke(this, new VisualChangedEventArgs((Visual?)null, VisualChangeType.Top));
        }

        // 集中管理视觉树
        private void AddVisualTree(Visual visual)
        {
            AddVisualChild(visual);
            try
            {
                AddLogicalChild(visual);
            }
            catch
            {
                RemoveVisualChild(visual);
                throw;
            }
        }

        private void RemoveVisualTree(Visual visual)
        {
            RemoveVisualChild(visual);
            RemoveLogicalChild(visual);
        }

        // 支持泛型
        public TVisual? GetVisual<TVisual>(Point point) where TVisual : Visual
        {
            var hitResult = VisualTreeHelper.HitTest(this, point);
            if (ReferenceEquals(hitResult?.VisualHit, imageVisual)) return this as TVisual;
            return hitResult?.VisualHit as TVisual;
        }

        private readonly List<DrawingVisual> hits = new();
        public List<DrawingVisual> GetVisuals(Geometry region)
        {
            hits.Clear();
            GeometryHitTestParameters parameters = new(region);
            HitTestResultCallback callback = new(HitTestCallback);
            VisualTreeHelper.HitTest(this, null, callback, parameters);
            return hits;
        }

        private HitTestResultBehavior HitTestCallback(HitTestResult result)
        {
            if (result is GeometryHitTestResult geometryResult
                && geometryResult.VisualHit is DrawingVisual visual
                && !ReferenceEquals(visual, imageVisual)
                && geometryResult.IntersectionDetail == IntersectionDetail.FullyInside)
            {
                hits.Add(visual);
            }
            return HitTestResultBehavior.Continue;
        }

        public void Dispose()
        {
            Clear();
            SetCurrentValue(SourceProperty, null);
            ClearImageDrawing();
            MouseLeftButtonDown -= OnMouseLeftButtonDown;
            this.CommandBindings.Clear();
            GC.SuppressFinalize(this);
        }
    }

}
