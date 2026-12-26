#pragma warning disable CA1863,CS8625
using ColorVision.Common.Utilities;
using ColorVision.Core;
using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.Draw.Annotations;
using ColorVision.ImageEditor.Draw.Special;
using ColorVision.ImageEditor.EditorTools.FullScreen;
using ColorVision.ImageEditor.Layers;
using ColorVision.ImageEditor.Navigation;
using ColorVision.ImageEditor.Tooling;
using ColorVision.ImageEditor.Realtime;
using ColorVision.ImageEditor.Settings;
using ColorVision.ImageEditor.Documents;
using ColorVision.ImageEditor.Presentation;
using ColorVision.UI;
using log4net;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WpfMessageBox = System.Windows.MessageBox;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfWindow = System.Windows.Window;

namespace ColorVision.ImageEditor
{
    /// <summary>
    /// ImageShow.xaml 的交互逻辑
    /// </summary>
    public partial class ImageView : UserControl, IDisposable, IActiveDocumentStatusProvider, INotifyPropertyChanged
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ImageView));
        private DefaultImageViewDisplayConfig _defaultDisplayConfig = DefaultImageViewDisplayConfig.Current;
        private readonly ImageDocument _document;
        private readonly ImageEditorSession _session;
        private ImagePresentation _presentation = null!;
        private ImageChannelPresenter _channels = null!;
        private ImageDrawingPresentation _drawing = null!;
        private ImageContextMenuComposer _contextMenus = null!;
        private readonly List<Func<IEnumerable<ImageViewSettingsEntry>>> _settingsEntries = new();
        private int _disposed;
        private ImageStatusBarInfo? _statusBarImageInfo;
        private long _statusBarImageRevision = -1;
        private (int Width, int Height, int Channels, int Depth, PixelFormat Format) _liveStatusGeometry;

        public event PropertyChangedEventHandler? PropertyChanged;

        public ImageViewConfig Config => EditorContext.Config;
        public IEditorToolFactory IEditorToolFactory => EditorContext.IEditorToolFactory;
        public ImageDocument Document => _document;
        public ImagePresentation Presentation => _presentation;
        public bool EnableEditorImageServices { get; set; } = true;
        public ImageLayerDescriptor? SelectedLayer { get; private set; }
        private string? _userSelectedLayerId;
        public string? UserSelectedLayerId => _userSelectedLayerId;
        public bool AutoFollowImageGroup
        {
            get => _imageGroup.AutoFollow;
            set => _imageGroup.AutoFollow = value;
        }
        public IReadOnlyList<ImageViewImageItem> ImageGroupItems => _imageGroup.Items;
        public int SelectedImageIndex => _imageGroup.SelectedIndex;

        public static readonly DependencyProperty ForwardUnsupportedFileDropsProperty = DependencyProperty.RegisterAttached(
            "ForwardUnsupportedFileDrops", typeof(bool), typeof(ImageView), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

        public static bool GetForwardUnsupportedFileDrops(DependencyObject element) => (bool)element.GetValue(ForwardUnsupportedFileDropsProperty);

        public static void SetForwardUnsupportedFileDrops(DependencyObject element, bool value) => element.SetValue(ForwardUnsupportedFileDropsProperty, value);

        private readonly ImageGroupNavigation _imageGroup;

        private RealtimeFramePresenter? _realtime;
        public RealtimeFramePresenter Realtime
        {
            get
            {
                if (_realtime == null)
                {
                    _realtime = new RealtimeFramePresenter(this);
                    _realtime.FrameDisplayed += Realtime_FrameDisplayed;
                }
                return _realtime;
            }
        }
        private ImageFullScreenMode? _fullScreenMode;
        private Matrix _windowedImageMatrix;
        private WpfWindow? _shortcutWindow;

        public event EventHandler ClearImageEventHandler;
        internal Task PendingContentRelease { get; private set; } = Task.CompletedTask;
        public event EventHandler StatusBarItemsChanged;
        public event EventHandler<ImageViewImageChangedEventArgs>? SelectedImageChanged;

        /// <summary>Raised after a new pixel source is assigned to this view.</summary>
        public event EventHandler<ImageViewImageSourceLoadedEventArgs>? ImageSourceLoaded;

        /// <summary>
        /// Raised only when an external renderer explicitly reports that it has finished updating the scene.
        /// </summary>
        public event EventHandler<ImageViewExternalRenderCompletedEventArgs>? ExternalRenderCompleted;

        /// <summary>Publishes that the current pixel source was loaded or updated in place.</summary>
        public void NotifyImageSourceLoaded()
        {
            Dispatcher.VerifyAccess();
            if (_publishingDecodedContent) return;
            ImageSource? source = ViewBitmapSource ?? ImageShow.Source;
            if (source == null)
                return;

            ImageShow.RaiseImageInitialized();
            ImageSourceLoaded?.Invoke(
                this,
                new ImageViewImageSourceLoadedEventArgs(source, ImageRevision));
            if (_statusBarImageRevision != ImageRevision)
                RefreshImageStatusBar();
        }

        /// <summary>Notifies listeners that external scene rendering for the current image has finished.</summary>
        public void NotifyExternalRenderCompleted(object? context = null, bool succeeded = true)
        {
            Dispatcher.VerifyAccess();
            ImageSource? source = ViewBitmapSource ?? ImageShow.Source;
            ExternalRenderCompleted?.Invoke(
                this,
                new ImageViewExternalRenderCompletedEventArgs(
                    source,
                    ImageRevision,
                    context,
                    succeeded));
        }

        public EditorContext EditorContext { get; private set; } = null!;

        [DisplayName("最大缩放")]
        public double MaxZoom
        {
            get => _defaultDisplayConfig.MaxZoom;
            set
            {
                if (_defaultDisplayConfig.MaxZoom == value)
                {
                    return;
                }

                _defaultDisplayConfig.MaxZoom = value;
                OnPropertyChanged();
            }
        }

        [DisplayName("最小缩放")]
        public double MinZoom
        {
            get => _defaultDisplayConfig.MinZoom;
            set
            {
                if (_defaultDisplayConfig.MinZoom == value)
                {
                    return;
                }

                _defaultDisplayConfig.MinZoom = value;
                OnPropertyChanged();
            }
        }

        private readonly string _pixelValueOverlayRefreshDebounceKey = $"PixelValueOverlayRefresh_{Guid.NewGuid():N}";
        private Crosshair? _crosshair;
        private bool _isUpdatingLayerSelection;
        private IImageLayerController? _layerController;
        private bool _isLayerSelectorEnabled = true;


        private readonly AlgorithmRuntime _algorithmRuntime;

        public ImageView()
            : this(ImageAlgorithmPlatform.Runtime)
        {
        }

        public ImageView(AlgorithmRuntime algorithmRuntime)
            : this(algorithmRuntime, isFileViewer: false) { }

        /// <summary>Standalone file viewers can wait until first use to load optional component data.</summary>
        public bool IsFileViewer { get; }

        /// <summary>Open directly into the canvas. The normal toolbars follow the first file's presentation.</summary>
        public static ImageView CreateForFile(string filePath) => CreateForFile(filePath, null);

        /// <summary>Supply an already prepared first frame to this view's opener before starting the normal open.</summary>
        public static ImageView CreateForFile(string filePath, Action<IImageOpen>? prepareOpener)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
            var view = new ImageView(ImageAlgorithmPlatform.Runtime, isFileViewer: true);
            try
            {
                if (prepareOpener != null && view.FindImageOpener(filePath) is { } opener)
                    prepareOpener(opener);
                if (!view.TryOpenImage(filePath))
                    throw new NotSupportedException(string.Format(Properties.Resources.ImageView_UnsupportedImageFormat, Path.GetExtension(filePath)));
                _ = view.ShowFileToolbarsAsync();
                return view;
            }
            catch
            {
                view.Dispose();
                throw;
            }
        }

        private async Task ShowFileToolbarsAsync()
        {
            await ImageOpenCompletion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            // Let rendering run first, but install commands before the next input or template query.
            _ = Dispatcher.InvokeAsync(() => IEditorToolFactory.EnsureFileTools(), DispatcherPriority.Loaded);
        }

        private ImageView(AlgorithmRuntime algorithmRuntime, bool isFileViewer)
        {
            _algorithmRuntime = algorithmRuntime ?? throw new ArgumentNullException(nameof(algorithmRuntime));
            IsFileViewer = isFileViewer;
            _document = new ImageDocument(Dispatcher);
            _document.CapabilityRetired += retirementVersion =>
            {
                void RefreshRetiredTools()
                {
                    if (_document.Capability != null || _document.ContentVersion != retirementVersion) return;
                    SetLayerController(null);
                    IEditorToolFactory?.ApplyImageOpenTools(null);
                }
                if (Dispatcher.CheckAccess()) RefreshRetiredTools();
                else Dispatcher.BeginInvoke(RefreshRetiredTools);
            };
            _session = new ImageEditorSession(_document);
            _imageGroup = new ImageGroupNavigation(path =>
            {
                if (FindImageOpener(path) is { } opener) OpenImageCore(path, opener);
            });
            _imageGroup.Changed += (_, _) => UpdateImageGroupNavigator();
            _imageGroup.SelectedImageChanged += (_, change) => SelectedImageChanged?.Invoke(this, change);
            InitializeComponent();
            ZoomGrid.SizeChanged += ToolbarLayoutChanged;
            foreach (FrameworkElement bar in new FrameworkElement[] { ToolBarTop, ToolBarLeft, ToolBarRight, DrawToolbarHost })
            {
                bar.SizeChanged += ToolbarLayoutChanged;
                bar.IsVisibleChanged += (_, _) => UpdateToolbarSpace();
            }
        }

        private EditorContext CreateEditorContext()
        {
            ImageViewConfig config = ImageEditorSession.CreateConfiguration();
            DrawEditorContext drawContext = new(ImageShow, Zoombox1);
            _presentation = new ImagePresentation(_document, ImageShow);
            ImageProcessingContext processingContext = new(
                config,
                drawContext.DrawCanvas,
                Dispatcher,
                new ImageProcessingContextBinding
                {
                    IsInitialized = () => IsInitialized,
                    GetDocumentInstanceId = () => _document.Id,
                    IsDisposed = () => Volatile.Read(ref _disposed) != 0,
                    GetImageRevision = () => _document.Revision,
                    AcquireImageFrame = AcquireImageFrame,
                    CanRestoreChannelFromCatalogSource = () => _layerController is BitmapImageLayerController,
                    CaptureSourceState = _document.CaptureSourceState,
                    GetOriginalGray32Float = _document.GetOriginalGray32Float,
                    GetLuminanceSource = () => _document.Capability as IImageLuminanceSource,
                    IsCurrentImageRevision = IsCurrentImageRevision,
                    NotifySourcePixelsChanged = NotifySourcePixelsChanged,
                    CommitSourcePixels = CommitSourcePixels,
                    CommitStreamFrame = source => _session.CommitSourcePixels(source, hasPixelEdits: false),
                    GetViewBitmapSource = () => _document.Source,
                    SetViewBitmapSource = _document.AssignSource,
                    GetSelectedLayerSourceChannelIndex = GetSelectedLayerSourceChannelIndex,
                    RestoreSelectedLayerDisplay = RestoreSelectedLayerDisplay,
                    SetImageSource = SetImageSource,
                    SetEditedImageSource = source => SetImageSourceCore(source, EnableEditorImageServices, true,
                        ImageDocumentMutationKind.ImageSourceReplaced, hasPixelEdits: true),
                    UpdateZoomAndScale = UpdateZoomAndScale,
                },
                _algorithmRuntime,
                _presentation);
            _session.Attach(processingContext);
            processingContext.DisplayEffects.Shader.BindPreferences(this);
            processingContext.DisplayEffects.PseudoColor.BindPreferences(this);
            _channels = new ImageChannelPresenter(processingContext);
            return new EditorContext(
                this,
                config,
                drawContext,
                processingContext,
                TextEditorOverlay);
        }


        private void UserControl_Initialized(object sender, EventArgs e)
        {
            ConfigService.ConfigurationsChanged += ConfigurationsChanged;
            _defaultDisplayConfig.PropertyChanged += DefaultDisplayConfig_PropertyChanged;


            RenderOptions.SetBitmapScalingMode(ImageShow, DefaultBitmapScalingConfig.Current.DefaultBitmapScalingMode);
            EditorContext = CreateEditorContext();
            CommandBindings.Add(new CommandBinding(ApplicationCommands.Open, (s, e) => OpenImage(), (s, e) => { e.CanExecute = true; }));
            CommandBindings.Add(new CommandBinding(ImageViewWindow.OpenCurrentImageCommand, OpenCurrentImageInNewWindow, CanOpenCurrentImageInNewWindow));
            CommandBindings.Add(new CommandBinding(ApplicationCommands.SaveAs, (s, e) => SaveAs(), CanExecuteImageCommand));
            CommandBindings.Add(new CommandBinding(ApplicationCommands.Close, (s, e) => Clear(), CanExecuteImageCommand));
            CommandBindings.Add(new CommandBinding(ApplicationCommands.Print, (s, e) => Print(), CanExecuteImageCommand));

            _drawing = new ImageDrawingPresentation(EditorContext.DrawEditorContext, Config);
            EditorContext.DrawEditorContext.SelectionVisual = new SelectEditorVisual(EditorContext.DrawEditorContext);
            EditorContext.DrawEditorContext.SelectionVisual.TextEditingContext = EditorContext.TextEditingContext;
            EditorContext.IEditorToolFactory = new IEditorToolFactory(this, EditorContext);
            _contextMenus = new ImageContextMenuComposer(EditorContext);
            EditorContext.CompactInspectorPresenter = new CompactInspectorPresenter(EditorContext);
            EditorContext.CompactInspectorPresenter.Refresh();

            ImageShow.PreviewKeyDown += HandleKeyDown;
            PreviewKeyDown += ImageView_PreviewKeyDown;
            Loaded += ImageView_Loaded;
            Unloaded += ImageView_Unloaded;
            ImageShow.ContextMenu = EditorContext.ContextMenu;
            ComboBoxLayers.SelectionChanged += ComboBoxLayers_SelectionChanged;
            Zoombox1.ContextMenuOpening += _contextMenus.HandleOpening;
            Zoombox1.ContextMenu = EditorContext.ContextMenu;
            _crosshair = new Crosshair(EditorContext.DrawEditorContext);

            DataContext = this;
            this.Focusable = true;
            this.Focus();

            Config.Cleared += Config_Cleared;
            IEditorToolFactory.ExecuteComponents();

            _drawing.Attach();
            Drop += ImageView_Drop;
            Zoombox1.LayoutUpdated += Zoombox1_LayoutUpdated;
            SetCompactInspectorVisibility(false);
            PixelValueOverlay.Attach(this);

        }

        private void CanExecuteImageCommand(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = ImageShow.HasImage;
            e.Handled = true;
        }

        private void DefaultDisplayConfig_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DefaultImageViewDisplayConfig.MaxZoom))
            {
                OnPropertyChanged(nameof(MaxZoom));
            }
            else if (e.PropertyName == nameof(DefaultImageViewDisplayConfig.MinZoom))
            {
                OnPropertyChanged(nameof(MinZoom));
            }
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        private void Config_Cleared(object? sender, EventArgs e)
        {
            _session.OnConfigurationCleared();
            _liveStatusGeometry = default;
            RefreshImageStatusBar();
        }

        private void Realtime_FrameDisplayed(object? sender, EventArgs e)
        {
            var geometry = (Config.GetProperties<int>(ImageViewPropertyKeys.Cols),
                Config.GetProperties<int>(ImageViewPropertyKeys.Rows),
                Config.GetProperties<int>(ImageViewPropertyKeys.Channel),
                Config.GetProperties<int>(ImageViewPropertyKeys.Depth),
                Config.GetProperties<PixelFormat>(ImageViewPropertyKeys.PixelFormat));
            if (geometry == _liveStatusGeometry) return;

            _liveStatusGeometry = geometry;
            RefreshImageStatusBar();
        }

        private void RefreshImageStatusBar()
        {
            _statusBarImageRevision = ImageRevision;
            _statusBarImageInfo = ViewBitmapSource == null ? null : ImageStatusBarInfo.Create(Config);
            StatusBarItemsChanged?.Invoke(this, EventArgs.Empty);
        }

        public bool ImageEditMode
        {
            get => EditorContext.DrawEditorContext.IsImageEditMode;
            set => SetImageEditModeCore(value, applyUiState: true, notifyPropertyChanged: true);
        }

        private void SetImageEditModeCore(bool value, bool applyUiState, bool notifyPropertyChanged)
        {
            if (EditorContext.DrawEditorContext.IsImageEditMode == value)
            {
                return;
            }

            if (applyUiState)
            {
                Config.IsToolBarDrawVisible = value;
            }

            EditorContext.DrawEditorContext.IsImageEditMode = value;

            if (applyUiState)
            {
                if (value)
                {
                    EditorContext.DrawEditorContext.Zoombox.ActivateOn = ModifierKeys.Control;
                    EditorContext.DrawEditorContext.Zoombox.Cursor = Cursors.Cross;
                }
                else
                {
                    EditorContext.DrawEditorContext.Zoombox.ActivateOn = ModifierKeys.None;
                    EditorContext.DrawEditorContext.Zoombox.Cursor = Cursors.Arrow;
                }

                EditorContext.DrawEditorContext.DrawEditorManager.SetCurrentDrawEditor(null);
            }

            if (notifyPropertyChanged)
            {
                OnPropertyChanged(nameof(ImageEditMode));
            }
        }

        private void HandleKeyDown(object sender, KeyEventArgs e)
        {
            if (!ImageEditMode)
            {
                if (e.Key == Key.Left)
                {
                    MoveView(-10, 0);
                    e.Handled = true;
                }
                else if (e.Key == Key.Right)
                {
                    MoveView(10, 0);
                    e.Handled = true;
                }
                else if (e.Key == Key.Up)
                {
                    MoveView(0, -10);
                    e.Handled = true;
                }
                else if (e.Key == Key.Down)
                {
                    MoveView(0, 10);
                    e.Handled = true;
                }
            }
        }

        private void ImageView_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Handled || e.Key != Key.F11 || Keyboard.Modifiers != ModifierKeys.None || !CanToggleFullScreen) return;
            e.Handled = true;
            if (!e.IsRepeat) ToggleFullScreen();
        }

        public Thickness OverlayInsets { get; private set; } = new(6);

        private void ToolbarLayoutChanged(object sender, SizeChangedEventArgs e) => UpdateToolbarSpace();

        private void UpdateToolbarSpace()
        {
            UpdateSideToolbarSpace();
            const double gap = 6;
            var insets = new Thickness(
                gap + (ToolBarLeft.IsVisible ? ToolBarLeft.Margin.Left + ToolBarLeft.ActualWidth : 0),
                gap + (ToolBarTop.IsVisible ? ToolBarTop.Margin.Top + ToolBarTop.ActualHeight : 0),
                gap + (ToolBarRight.IsVisible ? ToolBarRight.Margin.Right + ToolBarRight.ActualWidth : 0),
                gap + (DrawToolbarHost.IsVisible ? DrawToolbarHost.Margin.Bottom + DrawToolbarHost.ActualHeight : 0));
            if (OverlayInsets == insets) return;
            OverlayInsets = insets;
            OnPropertyChanged(nameof(OverlayInsets));
        }

        private void UpdateSideToolbarSpace()
        {
            // Let the vertical ToolBar overflow naturally only where the bottom inspector could
            // cover it. Reserving a full grid row also hides usable buttons on wide, short views.
            double sideSpace = (ZoomGrid.ActualWidth - DrawToolbarHost.ActualWidth) / 2;
            ReserveSpace(ToolBarLeft);
            ReserveSpace(ToolBarRight);

            void ReserveSpace(ToolBarTray tray)
            {
                const double gap = 4;
                var margin = tray.Margin;
                double bottom = DrawToolbarHost.Visibility == Visibility.Visible && DrawToolbarHost.ActualHeight > 0 &&
                    sideSpace < margin.Left + tray.ActualWidth + margin.Right + gap
                    ? DrawToolbarHost.ActualHeight + DrawToolbarHost.Margin.Bottom + gap : 0;
                if (margin.Bottom != bottom)
                    tray.Margin = new Thickness(margin.Left, margin.Top, margin.Right, bottom);
            }
        }

        private void ImageToolBar_Loaded(object sender, RoutedEventArgs e)
        {
            var toolbar = (ToolBar)sender;
            toolbar.ApplyTemplate();
            // HandyControl otherwise reserves a disabled overflow arrow even when every item fits.
            if (toolbar.Template?.FindName("ButtonOverflow", toolbar) is FrameworkElement overflow)
            {
                overflow.TargetUpdated -= ImageToolBarOverflow_TargetUpdated;
                overflow.TargetUpdated += ImageToolBarOverflow_TargetUpdated;
                overflow.SetBinding(VisibilityProperty, new Binding(nameof(ToolBar.HasOverflowItems))
                {
                    Source = toolbar,
                    Converter = new BooleanToVisibilityConverter(),
                    NotifyOnTargetUpdated = true
                });
            }
        }

        private void ImageToolBarOverflow_TargetUpdated(object? sender, DataTransferEventArgs e)
        {
            if (sender is not DependencyObject overflow || e.Property != VisibilityProperty || !ReferenceEquals(e.TargetObject, sender)) return;
            // HasOverflowItems changes during measurement. Remeasure the template grid afterwards
            // so the arrow stays inside the toolbar and its space disappears when it collapses.
            if (VisualTreeHelper.GetParent(overflow) is UIElement panel)
                panel.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(panel.InvalidateMeasure));
        }

        private void ImageView_Loaded(object sender, RoutedEventArgs e)
        {
            UpdateSnapshotCacheSource();
            var window = WpfWindow.GetWindow(this);
            if (ReferenceEquals(_shortcutWindow, window)) return;
            if (_shortcutWindow != null) _shortcutWindow.PreviewKeyDown -= ShortcutWindow_PreviewKeyDown;
            _shortcutWindow = window;
            if (_shortcutWindow != null) _shortcutWindow.PreviewKeyDown += ShortcutWindow_PreviewKeyDown;
        }

        private void ImageView_Unloaded(object sender, RoutedEventArgs e)
        {
            if (_shortcutWindow == null) return;
            _shortcutWindow.PreviewKeyDown -= ShortcutWindow_PreviewKeyDown;
            _shortcutWindow = null;
        }

        private void ShortcutWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Handled || e.Key != Key.F11 || Keyboard.Modifiers != ModifierKeys.None ||
                !CanToggleFullScreen || WindowFullScreenSession.GetIsActive((WpfWindow)sender) || (!IsKeyboardFocusWithin && !IsMouseOver)) return;
            e.Handled = true;
            if (!e.IsRepeat) ToggleFullScreen();
        }

        internal bool CanToggleFullScreen => ImageShow.HasImage || _fullScreenMode?.IsMax == true;

        public void ToggleFullScreen()
        {
            ImageContentGrid.DataContext = this;
            if (_fullScreenMode == null)
            {
                _fullScreenMode = new ImageFullScreenMode(ImageContentGrid);
                _fullScreenMode.FullScreenChanged += (_, _) =>
                {
                    if (_fullScreenMode.IsMax) Zoombox1.ZoomUniform();
                    else Zoombox1.RestoreView(_windowedImageMatrix);
                    CommandManager.InvalidateRequerySuggested();
                };
            }
            if (!_fullScreenMode.IsMax) _windowedImageMatrix = Zoombox1.ContentMatrix;
            _fullScreenMode.ToggleFullScreen();
        }

        private void MoveView(double x, double y)
        {
            Zoombox1.Pan(new Vector(x, y));
        }

        private void Zoombox1_LayoutUpdated(object? sender, EventArgs e) => SchedulePixelValueOverlayRefresh();

        public void RegisterSettings(Func<IEnumerable<ImageViewSettingsEntry>> getEntries)
        {
            RegisterSettingsProvider(getEntries);
        }

        public IDisposable RegisterSettingsProvider(Func<IEnumerable<ImageViewSettingsEntry>> getEntries)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ArgumentNullException.ThrowIfNull(getEntries);
            _settingsEntries.Add(getEntries);
            return new SettingsRegistration(_settingsEntries, getEntries);
        }

        internal IEnumerable<ImageViewSettingsEntry> GetRegisteredSettings()
        {
            var entries = new List<ImageViewSettingsEntry>();
            foreach (var provider in _settingsEntries.ToArray())
            {
                try { entries.AddRange(provider().Where(entry => entry != null && entry.Source != null).ToArray()); }
                catch (Exception ex) { log.Warn("Image settings provider failed.", ex); }
            }
            return entries;
        }

        private sealed class SettingsRegistration(List<Func<IEnumerable<ImageViewSettingsEntry>>> providers, Func<IEnumerable<ImageViewSettingsEntry>> provider) : IDisposable
        {
            private bool _disposed;
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                providers.Remove(provider);
            }
        }

        public void OpenSettingsWindow(string? initialGroup = null)
        {
            ImageViewSettingsWindow window = new(this, initialGroup)
            {
                Owner = WpfWindow.GetWindow(ImageContentGrid) ?? Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            window.ShowDialog();
        }

        internal void SetCompactInspectorVisibility(bool isVisible)
        {
            CompactInspectorOverlay.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
        }

        internal void SetCompactInspectorItems(IEnumerable<FrameworkElement> elements)
        {
            CompactInspectorPanel.Children.Clear();

            foreach (FrameworkElement element in elements)
            {
                CompactInspectorPanel.Children.Add(element);
            }

            SetCompactInspectorVisibility(CompactInspectorPanel.Children.Count > 0);
        }


        /// <summary>
        /// 打印图像
        /// </summary>
        public void Print()
        {
            PrintDialog printDialog = new();
            if (printDialog.ShowDialog() == true)
            {
                // 创建一个可打印的区域
                Size pageSize = new(printDialog.PrintableAreaWidth, printDialog.PrintableAreaHeight);
                ImageShow.Measure(pageSize);
                ImageShow.Arrange(new Rect(5, 5, pageSize.Width, pageSize.Height));

                // 开始打印
                printDialog.PrintVisual(ImageShow, "Printing");
            }
        }

        internal void SchedulePixelValueOverlayRefresh()
        {
            if (RenderOptions.GetBitmapScalingMode(ImageShow) == BitmapScalingMode.NearestNeighbor)
            {
                DebounceTimer.AddOrResetTimerDispatcher(_pixelValueOverlayRefreshDebounceKey, 24, RefreshPixelValueOverlay);
            }
        }


        private void RefreshPixelValueOverlay()
        {
            PixelValueOverlay.Refresh();
        }

        public void OpenImage()
        {
            using var openFileDialog = new System.Windows.Forms.OpenFileDialog();
            openFileDialog.RestoreDirectory = true;
            if (openFileDialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                OpenImage(openFileDialog.FileName);
            }
        }

        /// <summary>
        /// 显示"另存为"对话框
        /// </summary>
        public void SaveAs()
        {
            using var dialog = new System.Windows.Forms.SaveFileDialog();
            dialog.Filter = "Png (*.png) | *.png";
            dialog.FileName = DateTime.Now.ToString("yyyy-MM-dd-HH-mm-ss");
            dialog.RestoreDirectory = true;
            if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
            Save(dialog.FileName);
        }

        public void ClearAnnotations()
        {
            foreach (Visual visual in EditorContext.DrawEditorContext.DrawingVisualLists.OfType<Visual>().ToList())
            {
                ImageShow.RemoveVisual(visual);
            }
        }

        public void ExportAnnotations()
        {
            List<DrawingVisualBase> visuals = EditorContext.DrawEditorContext.DrawingVisualLists.OfType<DrawingVisualBase>().ToList();
            if (visuals.Count == 0)
            {
                WpfMessageBox.Show(Properties.Resources.ImageView_NoExportableAnnotations, Properties.Resources.ImageView_ExportAnnotations, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            AnnotationDocument document = AnnotationMapper.CreateDocument(visuals);
            if (document.Items.Count == 0)
            {
                WpfMessageBox.Show(Properties.Resources.ImageView_NoAnnotationTypes, Properties.Resources.ImageView_ExportAnnotations, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            using var dialog = new System.Windows.Forms.SaveFileDialog();
            dialog.Filter = "Annotation Files (*.cvanno.json)|*.cvanno.json|JSON Files (*.json)|*.json|All Files (*.*)|*.*";
            dialog.DefaultExt = "cvanno.json";
            dialog.AddExtension = true;
            dialog.RestoreDirectory = true;
            dialog.FileName = "annotations-" + DateTime.Now.ToString("yyyy-MM-dd-HH-mm-ss");
            if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

            CommitActiveDrawingEditsForOutput();
            visuals = EditorContext.DrawEditorContext.DrawingVisualLists.OfType<DrawingVisualBase>().ToList();
            document = AnnotationMapper.CreateDocument(visuals);
            if (document.Items.Count == 0)
            {
                WpfMessageBox.Show(Properties.Resources.ImageView_NoAnnotationTypes, Properties.Resources.ImageView_ExportAnnotations, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            File.WriteAllText(dialog.FileName, AnnotationMapper.Serialize(document));

            int skippedCount = visuals.Count - document.Items.Count;
            string message = skippedCount > 0
                ? string.Format(Properties.Resources.ImageView_ExportedAnnotationsWithSkip, document.Items.Count, skippedCount)
                : string.Format(Properties.Resources.ImageView_ExportedAnnotations, document.Items.Count);
            WpfMessageBox.Show(message, Properties.Resources.ImageView_ExportAnnotations, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void CommitActiveDrawingEditsForOutput() => _drawing.CommitActiveEdits();

        public void ImportAnnotations()
        {
            using var dialog = new System.Windows.Forms.OpenFileDialog();
            dialog.Filter = "Annotation Files (*.cvanno.json)|*.cvanno.json|JSON Files (*.json)|*.json|All Files (*.*)|*.*";
            dialog.RestoreDirectory = true;
            if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

            try
            {
                int count = ImportAnnotationsFromJson(File.ReadAllText(dialog.FileName));
                WpfMessageBox.Show(string.Format(Properties.Resources.ImageView_ImportedAnnotations, count), Properties.Resources.ImageView_ImportAnnotations, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                WpfMessageBox.Show(string.Format(Properties.Resources.ImageView_ImportAnnotationsFailed, ex.Message), Properties.Resources.ImageView_ImportAnnotations, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        internal int ImportAnnotationsFromJson(string json)
        {
            AnnotationDocument document = AnnotationMapper.Deserialize(json);
            IReadOnlyList<DrawingVisualBase> visuals = AnnotationMapper.ToVisuals(document);
            _drawing.ReplaceAnnotations(visuals);
            return visuals.Count;
        }





        public void OpenImages(IEnumerable<string>? filePaths, int selectedIndex = 0)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (!Dispatcher.CheckAccess())
            {
                var paths = filePaths?.ToList();
                Dispatcher.BeginInvoke(() => OpenImages(paths, selectedIndex));
                return;
            }

            var items = filePaths?
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => new ImageViewImageItem(path))
                .ToList() ?? new List<ImageViewImageItem>();

            OpenImageGroup(items, selectedIndex);
        }

        public void OpenImageGroup(IEnumerable<ImageViewImageItem>? images, int selectedIndex = 0)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (!Dispatcher.CheckAccess())
            {
                var imageList = images?.ToList();
                Dispatcher.BeginInvoke(() => OpenImageGroup(imageList, selectedIndex));
                return;
            }

            var items = images?.ToList();
            var unsupported = items?.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item.FilePath) && FindImageOpener(item.FilePath) == null);
            if (unsupported != null)
            {
                ShowUnsupportedImageFormat(unsupported.FilePath);
                return;
            }

            if (!_imageGroup.TryOpenGroup(items, selectedIndex)) Clear();
        }

        public void AppendImage(string? filePath, bool open = true)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(() => AppendImage(filePath, open));
                return;
            }

            if (!string.IsNullOrWhiteSpace(filePath) && FindImageOpener(filePath) == null)
            {
                ShowUnsupportedImageFormat(filePath);
                return;
            }

            _imageGroup.Append(filePath, open);
        }

        public void ClearImageGroup()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(ClearImageGroup);
                return;
            }

            _imageGroup.Clear();
        }

        public void SelectImage(int index)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(() => SelectImage(index));
                return;
            }

            _imageGroup.Select(index);
        }

        private void UpdateImageGroupNavigator()
        {
            if (ImageGroupNavigator == null) return;

            int count = _imageGroup.Items.Count;
            ImageGroupNavigator.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
            ImageGroupStatusText.Text = count > 0 && SelectedImageIndex >= 0 ? $"{SelectedImageIndex + 1}/{count}" : "0/0";
            ImageGroupPreviousButton.IsEnabled = count > 1 && SelectedImageIndex > 0;
            ImageGroupNextButton.IsEnabled = count > 1 && SelectedImageIndex < count - 1;
        }

        private void ImageGroupPreviousButton_Click(object sender, RoutedEventArgs e)
        {
            SelectImage(SelectedImageIndex - 1);
        }

        private void ImageGroupNextButton_Click(object sender, RoutedEventArgs e)
        {
            SelectImage(SelectedImageIndex + 1);
        }

        private void ImageView_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
                e.Handled = TryHandleFileDrop(paths[0]);
        }

        internal bool TryHandleFileDrop(string filePath)
        {
            if (!File.Exists(filePath)) return false;
            if (TryOpenImageCore(filePath, showOpenError: true)) return true;
            if (GetForwardUnsupportedFileDrops(this)) return false;

            ShowUnsupportedImageFormat(filePath);
            return true;
        }

        public void Clear()
        {
            _userSelectedLayerId = null;
            long releasedBytes = Math.Max(ImageMemoryReclaimer.GetPixelBytes(_document.Source),
                ImageMemoryReclaimer.GetPixelBytes(Presentation.DisplaySource));
            _drawing.CancelPendingZoom();
            _channels.CancelPending();
            _document.Invalidate(ImageDocumentMutationKind.ImageCleared);
            ClearImageGroup();
            ReleaseImageContent();
            ClearImageEventHandler?.Invoke(this, new EventArgs());
            IEditorToolFactory.ApplyImageOpenTools(null);
            SetLayerController(null);
            _session.ClearConfiguration();
            ViewBitmapSource = null;
            ImageShow.Clear();
            Presentation.Publish(null, null);
            ImageShow.UpdateLayout();
            ReleaseSnapshotBuffer();
            _ = ImageMemoryReclaimer.RequestCollection(releasedBytes);
        }

        public IEnumerable<StatusBarMeta> GetActiveStatusBarItems()
        {
            if (_statusBarImageInfo is not { } info) return [];

            return
            [
                new StatusBarMeta
                {
                    Id = "ImageDimensions",
                    Name = DisplayText.Get("图像信息"),
                    Description = info.Summary,
                    Alignment = StatusBarAlignment.Center,
                    Order = 100,
                    Source = info,
                    ContentFactory = () => new ImageStatusBarView(info, () => OpenSettingsWindow(ImageSettingsCategories.Information)),
                },
            ];
        }

        public void OpenImage(WriteableBitmap? writeableBitmap)
        {
            if (writeableBitmap != null)
            {
                SetImageSource(writeableBitmap);
            }
            else
            {
                log.Error("传入的 WriteableBitmap 为 null，无法打开图像。");
            }
        }

        public void OpenImage(string? filePath) => OpenImage(filePath, preserveViewport: false);

        /// <summary>Opens a file with the caller's choice of whether to retain the current zoom and pan.</summary>
        public void OpenImage(string? filePath, bool preserveViewport)
        {
            if (!TryOpenImageCore(filePath, showOpenError: true, preserveViewport: preserveViewport)) ShowUnsupportedImageFormat(filePath!);
        }

        /// <summary>Accepts a supported path. Observe <see cref="ImageOpenCompletion"/> for the file open result.</summary>
        public bool TryOpenImage(string? filePath) => TryOpenImageCore(filePath, showOpenError: false);

        /// <summary>Accepts a supported path with the caller's choice of whether to retain the current zoom and pan.</summary>
        public bool TryOpenImage(string? filePath, bool preserveViewport) => TryOpenImageCore(filePath, showOpenError: false, preserveViewport: preserveViewport);

        private bool TryOpenImageCore(string? filePath, bool showOpenError, bool preserveViewport = false)
        {
            if (!Dispatcher.CheckAccess())
                return Dispatcher.Invoke(() => TryOpenImageCore(filePath, showOpenError, preserveViewport));

            if (string.IsNullOrWhiteSpace(filePath))
            {
                ClearImageGroup();
                return true;
            }

            if (FindImageOpener(filePath) is not { } imageOpen) return false;

            if (_imageGroup.SetSingle(filePath))
                OpenImageCore(filePath, imageOpen, showOpenError: showOpenError, preserveViewport: preserveViewport);
            return true;
        }

        private IImageOpen? FindImageOpener(string filePath)
        {
            return IEditorToolFactory.IImageOpens.GetValueOrDefault(Path.GetExtension(filePath).ToLowerInvariant());
        }

        private static void ShowUnsupportedImageFormat(string filePath)
        {
            WpfMessageBox.Show(string.Format(Properties.Resources.ImageView_UnsupportedImageFormat, Path.GetExtension(filePath)));
        }

        private void OpenImageCore(string filePath, IImageOpen imageOpen, bool forceReload = false, bool showOpenError = true, bool preserveViewport = false)
        {
            // The configured path identifies the request even if no pixels were published.
            if (!forceReload && !ImageOpenCompletion.IsFaulted && !ImageOpenCompletion.IsCanceled
                && filePath.Equals(Config.GetProperties<string>(ImageViewPropertyKeys.FilePath), StringComparison.Ordinal))
            {
                log.Info("文件路径未改变，跳过打开图像。");
                return;
            }
            RetainDisplayedSnapshotMetadata();
            BeginFileOpen(imageOpen, filePath, showOpenError, preserveViewport);
        }

        /// <summary>Ends the file opener's content before replacing it with another file or a camera source.</summary>
        public void ReleaseImageContent(IImageOpen? nextOpener = null) => ReleaseImageContent(nextOpener, null);

        private void ReleaseImageContent(IImageOpen? nextOpener, CancellationTokenSource? nextRequest)
        {
            Dispatcher.VerifyAccess();
            long contentVersion = _document.ContentVersion;
            var previousRequest = _staticOpenCancellation;
            var activeOpener = EditorContext.IImageOpen;
            var opener = activeOpener ?? _retainedOpenerDuringProbe;
            bool reuse = ReferenceEquals(opener, nextOpener);
            bool retainForProbe = nextRequest != null && nextOpener is IPreparedImageOpen && reuse && opener is IImageOpenContentLifetime;
            // Transfer the retained allocation before retirement callbacks can start another open.
            _retainedOpenerDuringProbe = retainForProbe ? opener : null;
            _staticOpenCancellation = nextRequest;
            EditorContext.IImageOpen = null;
            try { previousRequest?.Cancel(); }
            finally
            {
                previousRequest?.Dispose();
                try
                {
                    if (ReferenceEquals(_staticOpenCancellation, nextRequest) && EditorContext.IImageOpen == null && _document.ContentVersion == contentVersion)
                    {
                        _document.ParameterRecord = null;
                        _document.RetireCapability(true);
                    }
                }
                finally
                {
                    if (opener is IImageOpenContentLifetime lifetime && !ReferenceEquals(EditorContext.IImageOpen, opener)
                        && (!retainForProbe || (activeOpener != null && ReferenceEquals(_retainedOpenerDuringProbe, opener))))
                    {
                        TrackContentRelease(lifetime, reuse);
                    }
                }
            }
        }

        private void TrackContentRelease(IImageOpenContentLifetime lifetime, bool reuseBuffers)
        {
            Task release = ObserveContentReleaseAsync(lifetime, reuseBuffers);
            PendingContentRelease = Task.WhenAll(PendingContentRelease, release);
        }

        private static async Task ObserveContentReleaseAsync(IImageOpenContentLifetime lifetime, bool reuseBuffers)
        {
            try { await lifetime.ReleaseContentAsync(reuseBuffers); }
            catch (Exception ex) { log.Error("Failed to release image content.", ex); }
        }

        internal bool HasPixelEdits => _document.HasPixelEdits;

        public bool CanRestoreOriginalImage
        {
            get
            {
                string? filePath = Config.GetProperties<string>(ImageViewPropertyKeys.FilePath);
                return EditorContext.IImageOpen != null && !string.IsNullOrWhiteSpace(filePath)
                    && (EditorContext.IImageOpen.GetCachedFileLength(filePath).HasValue || File.Exists(filePath));
            }
        }

        public bool RestoreOriginalImage()
        {
            if (!Dispatcher.CheckAccess())
            {
                return Dispatcher.Invoke(RestoreOriginalImage);
            }

            string? filePath = Config.GetProperties<string>(ImageViewPropertyKeys.FilePath);
            if (filePath == null || !CanRestoreOriginalImage || FindImageOpener(filePath) is not { } opener)
            {
                return false;
            }

            OpenImageCore(filePath, opener, forceReload: true);
            return true;
        }

        public long ImageRevision => _document.Revision;

        public bool IsCurrentImageRevision(long revision)
        {
            return _document.IsCurrent(revision);
        }

        public void NotifySourcePixelsChanged()
        {
            _document.Invalidate(ImageDocumentMutationKind.SourcePixelsChanged, hasPixelEdits: true);
        }

        /// <summary>Commits replacement pixels without reopening the source or resetting view preferences.</summary>
        public void CommitSourcePixels(ImageSource source)
        {
            _session.CommitSourcePixels(source, hasPixelEdits: !_publishingDecodedContent);
        }

        public ImageFrameLease? AcquireImageFrame()
        {
            if (Dispatcher.CheckAccess())
            {
                return AcquireImageFrameCore();
            }

            return Dispatcher.Invoke(AcquireImageFrameCore);
        }

        private ImageFrameLease? AcquireImageFrameCore()
        {
            Dispatcher.VerifyAccess();
            return _document.AcquireFrame();
        }


        public void SetImageSource(ImageSource imageSource)
        {
            SetImageSource(imageSource, EnableEditorImageServices, true);
        }


        public void SetImageSource(ImageSource imageSource, bool enableEditorImageServices, bool configureDefaultLayerController)
            => SetImageSourceCore(imageSource, enableEditorImageServices, configureDefaultLayerController, ImageDocumentMutationKind.ImageSourceReplaced);

        private void SetImageSourceCore(ImageSource imageSource, bool enableEditorImageServices, bool configureDefaultLayerController,
            ImageDocumentMutationKind mutationKind, bool? hasPixelEdits = null, string? filePath = null)
        {
            if (mutationKind != ImageDocumentMutationKind.DisplayLayerChanged) _drawing.CancelPendingZoom();
            _channels.CancelPending();
            if (!_session.TryReplaceSource(imageSource, enableEditorImageServices, () => _isLayerSelectorEnabled = enableEditorImageServices,
                mutationKind, hasPixelEdits))
            {
                PixelFormat unsupportedFormat = ((WriteableBitmap)imageSource).Format;
                WpfMessageBox.Show(string.Format(Properties.Resources.ImageView_UnsupportedPixelFormat, unsupportedFormat));
                throw new NotSupportedException("The pixel format is not supported.");
            }

            if (configureDefaultLayerController)
            {
                EditorContext.ProcessingContext.ProfileMeasurementSources = null;
                SetLayerController(BitmapImageLayerController.CreateForCurrentImage(this, filePath));
            }
            else
            {
                UpdateLayerSelectorVisibility();
            }
            if (!_publishingDecodedContent) NotifyImageSourceLoaded();
            CommandManager.InvalidateRequerySuggested();
            if (_publishingDecodedContent) RefreshImageStatusBar();
        }

        public ImageSource FunctionImage
        {
            get => _presentation.FunctionImage!;
            set => _presentation.FunctionImage = value;
        }

        public ImageSource ViewBitmapSource
        {
            get => _document.Source!;
            set => _document.AssignSource(value);
        }

        public void SetLayerController(IImageLayerController? controller)
        {
            if (!ReferenceEquals(_layerController, controller) && _layerController is IDisposable previous)
                previous.Dispose();
            _layerController = controller;
            _isUpdatingLayerSelection = true;
            try
            {
                ComboBoxLayers.ItemsSource = controller?.Layers;
                SelectedLayer = controller?.DefaultLayer;
                ComboBoxLayers.SelectedItem = SelectedLayer;

                if (SelectedLayer == null && controller != null && controller.Layers.Count > 0)
                {
                    SelectedLayer = controller.Layers[0];
                    ComboBoxLayers.SelectedItem = SelectedLayer;
                }
            }
            finally
            {
                _isUpdatingLayerSelection = false;
            }

            UpdateLayerSelectorVisibility();
        }

        public int GetSelectedLayerSourceChannelIndex()
        {
            return SelectedLayer?.SourceChannelIndex ?? -1;
        }

        private void RestoreSelectedLayerDisplay()
        {
            if (_layerController != null && SelectedLayer is ImageLayerDescriptor layer) _layerController.SelectLayer(layer);
            else _presentation.RestoreSource();
        }

        private void ComboBoxLayers_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingLayerSelection || _layerController == null)
            {
                return;
            }

            if (ComboBoxLayers.SelectedItem is not ImageLayerDescriptor layer)
            {
                return;
            }

            SelectedLayer = layer;
            _userSelectedLayerId = layer.Id;
            if (_layerController is BitmapImageLayerController)
            {
                if (_channels.SelectChannel(layer.SourceChannelIndex ?? -1, preferStream: true,
                    frozenSource: _document.CaptureFrozenRgb48ChannelSource()) != ChannelSelectionResult.Ordinary) return;
            }
            else _layerController.SelectLayer(layer);
            EditorContext.ProcessingContext.DisplayEffects.RefreshForSelectedLayer();
        }

        private void UpdateLayerSelectorVisibility()
        {
            var layers = _layerController?.Layers;
            string? source = layers is { Count: > 0 } ? layers[0].SourceDescription : null;
            ComboBoxLayers.ToolTip = source;
            ComboBoxLayers.Visibility = _isLayerSelectorEnabled && (layers?.Count > 1 || source != null)
                ? Visibility.Visible : Visibility.Collapsed;
        }

        public void AddVisual(Visual visual) => _drawing.AddVisual(visual);

        public void ExtractChannel(int channel)
        {
            _channels.SelectChannel(channel, frozenSource: _document.CaptureFrozenRgb48ChannelSource());
        }

        /// <summary>Applies the selected source channel to a newly published image.</summary>
        public void ApplySelectedSourceChannel()
        {
            ExtractChannel(GetSelectedLayerSourceChannelIndex());
            EditorContext.ProcessingContext.DisplayEffects.RefreshForSelectedLayer();
        }

        public void UpdateZoomAndScale() => _drawing.ZoomToFit();


        private void TextBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (sender is WpfTextBox textBox && textBox.AcceptsReturn)
            {
                return;
            }

            if (e.Key == Key.Enter)
            {
                Common.NativeMethods.Keyboard.PressKey(0x09);
                e.Handled = true;
            }
        }


        #region Transient Select Mode

        /// <summary>
        /// Start a transient (non-recording) selection mode on the current image.
        /// The user draws a single shape inline; on mouse-up the mode ends and returns the result.
        /// For Polygon mode: each click adds a point; press Enter/Space to complete, Escape to cancel.
        /// Returns null if cancelled (Escape) or too-small selection.
        /// </summary>
        /// <param name="shapeType">Rectangle, Circle, or Polygon</param>
        /// <returns>SelectResult with shape properties, or null if cancelled</returns>
        public Task<SelectResult> BeginSelectAsync(SelectShapeType shapeType)
        {
            var mode = new TransientRoiSelectionSession(EditorContext.DrawEditorContext, shapeType);
            return mode.Start();
        }

        #endregion

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _fullScreenMode?.Dispose();
            _fullScreenMode = null;
            snapshotCapture.Dispose();
            DebounceTimer.Cancel(_pixelValueOverlayRefreshDebounceKey);
            if (_realtime != null)
            {
                _realtime.FrameDisplayed -= Realtime_FrameDisplayed;
                _realtime.Dispose();
            }
            Clear();
            ConfigService.ConfigurationsChanged -= ConfigurationsChanged;
            _defaultDisplayConfig.PropertyChanged -= DefaultDisplayConfig_PropertyChanged;
            Config.Cleared -= Config_Cleared;
            IEditorToolFactory.Dispose();
            _settingsEntries.Clear();
            EditorContext?.DrawEditorContext.MouseInfoProvider.Dispose();
            EditorContext?.CompactInspectorPresenter?.Dispose();
            EditorContext?.DrawEditorContext.DrawingVisualLists?.Clear();
            _channels.Dispose();
            _session.Dispose();
            Preferences.Release();
            Zoombox1.LayoutUpdated -= Zoombox1_LayoutUpdated;
            Loaded -= ImageView_Loaded;
            Unloaded -= ImageView_Unloaded;
            if (_shortcutWindow != null) _shortcutWindow.PreviewKeyDown -= ShortcutWindow_PreviewKeyDown;
            PreviewKeyDown -= ImageView_PreviewKeyDown;
            ImageShow.PreviewKeyDown -= HandleKeyDown;
            Zoombox1.ContextMenuOpening -= _contextMenus.HandleOpening;
            _drawing.Dispose();
            ComboBoxLayers.SelectionChanged -= ComboBoxLayers_SelectionChanged;

            ImageShow.Dispose();
            Drop -= ImageView_Drop;

            Zoombox1.Child = null;
            ZoomGrid.Children.Clear();
            GC.SuppressFinalize(this);
        }

    }
}
