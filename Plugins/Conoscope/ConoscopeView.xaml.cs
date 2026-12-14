#pragma warning disable CA1822
using ColorVision.ImageEditor;
using ColorVision.UI;
using ColorVision.Themes;
using Conoscope.Presentation;
using ColorVision.Core;
using log4net;
using Microsoft.Win32;
using Conoscope.Core;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ColorVision.Common.MVVM;
using System.Runtime.CompilerServices;
using Conoscope.ApplicationServices.Preprocess;
using Conoscope.Processing.Preprocess;
using Conoscope.Presentation.Formatters;
using System.Windows.Threading;
using Conoscope.ApplicationServices.Analysis;
using Conoscope.ApplicationServices.FocusPoints;
using ColorVision.Engine.Media;
using ColorVision.Engine.Services.Devices.Spectrum.Views;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.POI;
using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ColorVision.ImageEditor.Draw;
using Conoscope.Analysis;
using System.Collections.ObjectModel;
using System.ComponentModel.DataAnnotations;
#pragma warning disable CA1863

namespace Conoscope
{
    /// <summary>
    /// The bindable semantic state of one open document. WPF controls project this
    /// state; they are not used as backing storage.
    /// </summary>
    internal sealed class ConoscopeViewState : ViewModelBase
    {
        private ExportChannel displayChannel = ExportChannel.Y;
        private ColormapTypes pseudoColorMap = ColormapTypes.COLORMAP_JET;
        private bool usePseudoColor = true;
        private bool usePseudoColorRangeLimit = true;
        private bool applyFilterOnOpen = true;
        private bool clampNonPositiveXyzOnLoad = true;
        private ImageFilterType filterType = ImageFilterType.Gaussian;
        private int filterKernelSize = 7;
        private double filterSigma = 1.0;
        private int filterD = 5;
        private double filterSigmaColor = 75;
        private double filterSigmaSpace = 75;
        private bool dustRemovalEnabled;
        private DustRemovalMode dustRemovalMode = DustRemovalMode.DarkSpot;
        private double dustThresholdPercent = 12;
        private int dustMinArea = 1;
        private int dustMaxArea = 500;
        private int dustRepairRadius = 3;
        private ColorDifferenceReferenceMode colorDifferenceReferenceMode = ColorDifferenceReferenceMode.D65;
        private double colorDifferenceCustomU = 0.1978;
        private double colorDifferenceCustomV = 0.4684;
        private ContrastReferenceKind contrastImageKind = ContrastReferenceKind.Black;
        private bool hasDisplayData;
        private bool canUseDerivedChannels;
        private bool canUseContrastChannel;
        private ConoscopeCoordinateSystem coordinateSystem;

        public ExportChannel DisplayChannel { get => displayChannel; set => Set(ref displayChannel, value); }
        public ColormapTypes PseudoColorMap { get => pseudoColorMap; set => Set(ref pseudoColorMap, value); }
        public bool UsePseudoColor { get => usePseudoColor; set => Set(ref usePseudoColor, value); }
        public bool UsePseudoColorRangeLimit { get => usePseudoColorRangeLimit; set => Set(ref usePseudoColorRangeLimit, value); }
        public bool ApplyFilterOnOpen { get => applyFilterOnOpen; set => Set(ref applyFilterOnOpen, value); }
        public bool ClampNonPositiveXyzOnLoad { get => clampNonPositiveXyzOnLoad; set => Set(ref clampNonPositiveXyzOnLoad, value); }
        public ImageFilterType FilterType { get => filterType; set => Set(ref filterType, value); }
        public int FilterKernelSize { get => filterKernelSize; set => Set(ref filterKernelSize, value); }
        public double FilterSigma { get => filterSigma; set => Set(ref filterSigma, value); }
        public int FilterD { get => filterD; set => Set(ref filterD, value); }
        public double FilterSigmaColor { get => filterSigmaColor; set => Set(ref filterSigmaColor, value); }
        public double FilterSigmaSpace { get => filterSigmaSpace; set => Set(ref filterSigmaSpace, value); }
        public bool DustRemovalEnabled { get => dustRemovalEnabled; set => Set(ref dustRemovalEnabled, value); }
        public DustRemovalMode DustRemovalMode { get => dustRemovalMode; set => Set(ref dustRemovalMode, value); }
        public double DustThresholdPercent { get => dustThresholdPercent; set => Set(ref dustThresholdPercent, value); }
        public int DustMinArea { get => dustMinArea; set => Set(ref dustMinArea, value); }
        public int DustMaxArea { get => dustMaxArea; set => Set(ref dustMaxArea, value); }
        public int DustRepairRadius { get => dustRepairRadius; set => Set(ref dustRepairRadius, value); }
        public ColorDifferenceReferenceMode ColorDifferenceReferenceMode { get => colorDifferenceReferenceMode; set => Set(ref colorDifferenceReferenceMode, value); }
        public double ColorDifferenceCustomU { get => colorDifferenceCustomU; set => Set(ref colorDifferenceCustomU, value); }
        public double ColorDifferenceCustomV { get => colorDifferenceCustomV; set => Set(ref colorDifferenceCustomV, value); }
        public ContrastReferenceKind ContrastImageKind { get => contrastImageKind; set => Set(ref contrastImageKind, value); }
        public bool HasDisplayData { get => hasDisplayData; private set => Set(ref hasDisplayData, value); }
        public bool CanUseDerivedChannels { get => canUseDerivedChannels; private set => Set(ref canUseDerivedChannels, value); }
        public bool CanUseContrastChannel { get => canUseContrastChannel; private set => Set(ref canUseContrastChannel, value); }
        public ConoscopeCoordinateSystem CoordinateSystem { get => coordinateSystem; set => Set(ref coordinateSystem, value); }
        public ConoscopeCoordinateAxisParam CoordinateAxis { get; } = new();

        internal void SetCapabilities(bool displayDataAvailable, bool derivedChannelsAvailable, bool contrastChannelAvailable)
        {
            HasDisplayData = displayDataAvailable;
            CanUseDerivedChannels = derivedChannelsAvailable;
            CanUseContrastChannel = contrastChannelAvailable;
        }

        internal void RefreshDisplayChannelBinding()
        {
            OnPropertyChanged(nameof(DisplayChannel));
        }

        private bool Set<T>(ref T storage, T value, [CallerMemberName] string propertyName = "")
        {
            if (EqualityComparer<T>.Default.Equals(storage, value))
            {
                return false;
            }

            storage = value;
            OnPropertyChanged(propertyName);
            return true;
        }
    }

    /// <summary>
    /// ConoscopeView.xaml 的交互逻辑
    /// </summary>
    public partial class ConoscopeView : UserControl, IDisposable, IActiveDocumentStatusProvider
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ConoscopeView));
        private readonly ConoscopeDocument document = new(log);

        private ReferenceCurve? selectedReferenceCurve;
        private PolarAngleLine? selectedPolarLine => selectedReferenceCurve as PolarAngleLine;
        private ConcentricCircleLine? selectedCircleLine => selectedReferenceCurve as ConcentricCircleLine;
        
        // Current image state for dynamic angle addition
        private BitmapSource? currentBitmapSource;
        private Point currentImageCenter;
        private int currentImageRadius;
        private double currentPixelsPerDegree;
        private Point sourceImageCenter;
        private int sourceImageRadius;
        private double sourcePixelsPerDegree;
        private ConoscopeHorizontalVerticalProjection? horizontalVerticalProjection;
        private ExportChannel currentReferenceScaleChannel = ExportChannel.Y;
        private double currentReferenceScaleMaximum = 1;
        private ConoscopeCoordinateAxisController? coordinateAxisController;
        private ReferenceCurve? coordinateAxisReferenceCurve;
        private WindowCIE? cieWindow;
        private ConoscopeModelProfile? subscribedModelProfile;
        private DispatcherOperation? pendingModelProfileRefreshOperation;
        private int appliedProfileMaxAngle;
        private double appliedProfileCalculationDiameterPixels = double.NaN;
        private double appliedProfileManualCoefficient = double.NaN;
        private bool disposed;
        private DispatcherOperation? pendingThemeRefreshOperation;
        private readonly ThemeManager viewThemeManager = ThemeManager.Current;
        private const float MinPositiveXyzValue = 0.000001f;
        private const double Conoscope3DInitialHeightScale = 160.0;
        private ConoscopeImageZoomMode imageZoomMode = ConoscopeImageZoomMode.Fit;
        private bool applyCircleFitOnNextRefresh;
        private bool isApplyingImageZoomMode;
        private bool isUpdatingCoordinateSystemControl;
        internal ConoscopeViewState State { get; } = new();

        public event EventHandler StatusBarItemsChanged;

        private enum ConoscopeImageZoomMode
        {
            Fit,
            Fill,
            ActualSize,
            CircleFit,
            Custom
        }

        public double MaxAngle => ConoscopeConfig.CurrentModelProfile.MaxAngle;

        public ConoscopeModelProfile CurrentModelProfile => ConoscopeConfig.CurrentModelProfile;
        public string FileName => document.FileName;
        public OpenCvSharp.Mat? XMat => document.X;
        public OpenCvSharp.Mat? YMat => document.Y;
        public OpenCvSharp.Mat? ZMat => document.Z;
        public bool HasCaptureExposureSummary => !string.IsNullOrWhiteSpace(document.ExposureSummary);
        public string CaptureExposureSummary => document.ExposureSummary ?? Properties.Resources.StatusNotRecorded;

        private void RefreshModelDependentUi()
        {
            NotifyReferenceStateChanged();
            SetReferencePlotLimits();
        }

        internal void RefreshRenderingFromConfig()
        {
            RefreshChannelAvailability();
            UpdatePseudoColorMapPreview();
            if (document.HasDisplayData) RefreshDisplayedImage();
        }

        internal void RefreshGlobalReferenceState()
        {
            ExportChannel previousChannel = State.DisplayChannel;
            RefreshChannelAvailability();

            if (!document.HasDisplayData)
            {
                return;
            }

            ExportChannel channel = State.DisplayChannel;
            bool channelFellBack = channel != previousChannel;
            bool usesGlobalReference = previousChannel == ExportChannel.Contrast
                || (previousChannel == ExportChannel.ColorDifference && State.ColorDifferenceReferenceMode == ColorDifferenceReferenceMode.ReferenceImage);

            if (!usesGlobalReference && !channelFellBack)
            {
                return;
            }

            try
            {
                RefreshDisplayedImage();
                UpdateReferencePlot();
            }
            catch (Exception ex)
            {
                log.Warn($"刷新全局基准图状态失败: {ex.Message}", ex);
            }
        }

        public IEnumerable<StatusBarMeta> GetActiveStatusBarItems()
        {
            List<StatusBarMeta> items = new();
            if (!string.IsNullOrEmpty(DocumentLoadStatus))
                items.Add(new StatusBarMeta { Id = "ConoscopeLoadStatus", Name = DocumentLoadStatus,
                    Description = DocumentLoadError ?? string.Empty, Type = StatusBarType.Text,
                    Alignment = StatusBarAlignment.Right, Order = 99, Source = this });
            if (YMat != null)
            {
                items.Add(new StatusBarMeta
                {
                    Id = "ConoscopeImageDimensions",
                    Name = Properties.Resources.StatusImageSize,
                    Description = $"{YMat.Cols} x {YMat.Rows}",
                    Type = StatusBarType.Text,
                    Alignment = StatusBarAlignment.Right,
                    Order = 100,
                    Source = this,
                });
            }

            if (!string.IsNullOrWhiteSpace(FileName))
            {
                items.Add(new StatusBarMeta
                {
                    Id = "ConoscopeFileType",
                    Name = Properties.Resources.StatusFileType,
                    Description = Path.GetExtension(FileName).ToUpperInvariant(),
                    Type = StatusBarType.Text,
                    Alignment = StatusBarAlignment.Right,
                    Order = 102,
                    Source = this,
                });
            }

            if (HasCaptureExposureSummary)
            {
                items.Add(new StatusBarMeta
                {
                    Id = "ConoscopeExposure",
                    Name = Properties.Resources.LabelExposure,
                    Description = CaptureExposureSummary,
                    Type = StatusBarType.Text,
                    Alignment = StatusBarAlignment.Right,
                    Order = 103,
                    Source = this,
                });
            }

            return items;
        }

        public ConoscopeView()
        {
            InitializeComponent();
            document.Changed += Document_Changed;
            document.LoadFailed += Document_LoadFailed;
            document.LoadStateChanged += Document_LoadStateChanged;
            InitializeLocalViewStateFromDefaults();
            viewThemeManager.CurrentUIThemeChanged += CurrentUIThemeChanged;
            ImageView.FocusCircleCalculationRequested += ImageView_FocusCircleCalculationRequested;
            ImageView.FocusCircleEditRequested += ImageView_FocusCircleEditRequested;
            ImageView.FocusCirclesChanged += ImageView_FocusCirclesChanged;
            ImageView.FocusCircleSelectionChanged += ImageView_FocusCircleSelectionChanged;
            ImageView.ScreenshotRequested += ImageView_ScreenshotRequested;
        }

        private async void ImageView_ScreenshotRequested(object? sender, EventArgs e)
        {
            if (Window.GetWindow(this) is not Window owner)
            {
                return;
            }

            try
            {
                SaveFileDialog dialog = new()
                {
                    Title = Properties.Resources.Conoscope_Screenshot,
                    Filter = "PNG (*.png)|*.png",
                    DefaultExt = ".png",
                    AddExtension = true,
                    FileName = $"{Path.GetFileNameWithoutExtension(FileName)}_{DateTime.Now:yyyyMMdd_HHmmss}.png"
                };
                if (dialog.ShowDialog(owner) != true || disposed || ImageView.Source == null)
                {
                    return;
                }

                BitmapSource bitmap = CaptureImageSnapshot();
                string path = dialog.FileName;
                await Task.Run(() =>
                {
                    PngBitmapEncoder encoder = new();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    ConoscopeAtomicFile.WriteStream(path, encoder.Save);
                });
            }
            catch (Exception ex)
            {
                log.Error("Failed to save Conoscope screenshot.", ex);
                if (!disposed)
                {
                    MessageBox.Show(owner, string.Format(Properties.Resources.MsgExportFailed, ex.Message),
                        Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private BitmapSource CaptureImageSnapshot()
        {
            ImageSnapshotSurface.UpdateLayout();
            DpiScale dpi = VisualTreeHelper.GetDpi(ImageSnapshotSurface);
            RenderTargetBitmap bitmap = new(
                Math.Max(1, (int)Math.Ceiling(ImageSnapshotSurface.ActualWidth * dpi.DpiScaleX)),
                Math.Max(1, (int)Math.Ceiling(ImageSnapshotSurface.ActualHeight * dpi.DpiScaleY)),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(ImageSnapshotSurface);
            bitmap.Freeze();
            return bitmap;
        }

        public void OpenConoscope(string filename, string? exposureSummary = null)
        {
            PrepareDocumentForLoad();
            // Start on the dispatcher context even before the host begins pumping messages.
            _ = Dispatcher.Invoke(() => document.OpenAsync(
                filename,
                exposureSummary,
                CreatePreprocessOptions(),
                State.ApplyFilterOnOpen && HasPreprocessEnabled()));
            RefreshChannelAvailability();
            StatusBarItemsChanged?.Invoke(this, EventArgs.Empty);
        }

        private void PrepareDocumentForLoad()
        {
            PrepareDisplayStateForNewImage();
            HideCoordinateDragOverlay();
            DisposeCoordinateAxis();
            DisposePseudoColorRangeMasks();
            DisposeHorizontalVerticalProjection();
            currentBitmapSource = null;
            sourceImageCenter = default;
            sourceImageRadius = 0;
            sourcePixelsPerDegree = 0;
            ImageView.ResetDocument();
            isFocusCircleModeEnabled = false;
            tglFocusCircleMode.IsChecked = false;
            SetFocusCircleToolSelection(FocusCircleInteractionMode.Select);
            UpdateFocusCircleModeState();
        }

        internal string DocumentLoadStatus => document.LoadError != null
            ? (document.HasDisplayData ? Properties.Resources.LoadYOnly : Properties.Resources.LoadFailedStatus)
            : document.IsLoading ? (document.HasDisplayData ? Properties.Resources.LoadingXz : Properties.Resources.LoadingDocument) : string.Empty;
        internal string? DocumentLoadError => document.LoadError?.Message;
        internal bool CanRetryDocumentLoad => document.CanRetryLoad;

        internal void RetryDocumentLoad()
        {
            if (!document.CanRetryLoad) return;
            PrepareDocumentForLoad();
            _ = Dispatcher.Invoke(document.RetryLoadAsync);
        }

        private void Document_LoadStateChanged(object? sender, EventArgs e)
        {
            RefreshChannelAvailability();
            StatusBarItemsChanged?.Invoke(this, EventArgs.Empty);
        }

        private void PrepareDisplayStateForNewImage()
        {
            State.DisplayChannel = ExportChannel.Y;
            currentReferenceScaleChannel = ExportChannel.Y;
            currentReferenceScaleMaximum = 1;
            ReferencePlot.Clear();

            if (!IsLoaded)
            {
                return;
            }

            RefreshChannelAvailability();
        }

        private void Document_Changed(object? sender, ConoscopeDocumentChangedEventArgs e)
        {
            RefreshChannelAvailability();
            if (e.Kind == ConoscopeDocumentChangeKind.InitialDisplayReady)
            {
                try
                {
                    applyCircleFitOnNextRefresh = true;
                    RefreshDisplayedImage();
                    SyncCieWindowFromCurrentPointer();
                }
                catch (Exception ex)
                {
                    log.Error($"Conoscope 文档已加载，但初始显示失败: {ex.Message}", ex);
                    MessageBox.Show(ex.Message, Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }

            StatusBarItemsChanged?.Invoke(this, EventArgs.Empty);
        }

        private void Document_LoadFailed(object? sender, ConoscopeDocumentLoadFailedEventArgs e)
        {
            if (!e.InitialDisplayCompleted)
            {
                MessageBox.Show(
                    Conoscope.Core.CompositeFormatCache.Format(Properties.Resources.MsgOpenImageFailed, e.Exception.Message),
                    Properties.Resources.TitleError,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void ImageView_FocusCirclesChanged(object? sender, EventArgs e)
        {
            UpdateFocusCircleToolbarState();
            UpdateSelectedFocusPointInfo();
        }

        private void ImageView_FocusCircleSelectionChanged(object? sender, EventArgs e)
        {
            UpdateSelectedFocusPointInfo();
        }

        public ConoscopeConfig ConoscopeConfig => ConoscopeManager.Instance.Config;
        private ConoscopeGlobalReferenceStore GlobalReferences => ConoscopeManager.Instance.GlobalReferences;
        private void InitializeLocalViewStateFromDefaults()
        {
            ApplyDefaultRenderingStateFromConfig();
            ApplyDefaultPreprocessStateFromConfig();
            State.ColorDifferenceReferenceMode = ConoscopeConfig.ColorDifferenceReferenceMode;
            State.ColorDifferenceCustomU = ConoscopeConfig.ColorDifferenceCustomU;
            State.ColorDifferenceCustomV = ConoscopeConfig.ColorDifferenceCustomV;
            State.ContrastImageKind = ConoscopeConfig.ContrastReferenceKind;
            InitializeLocalCoordinateAxisState(preserveReferenceState: false);
        }

        private void ApplyDefaultRenderingStateFromConfig()
        {
            State.DisplayChannel = ConoscopeConfig.DisplayChannel;
            State.PseudoColorMap = ConoscopeConfig.PseudoColorMap;
            State.UsePseudoColor = ConoscopeConfig.UsePseudoColor;
            State.UsePseudoColorRangeLimit = ConoscopeConfig.UsePseudoColorRangeLimit;
        }

        private void ApplyDefaultPreprocessStateFromConfig()
        {
            State.ApplyFilterOnOpen = ConoscopeConfig.ApplyFilterOnOpen;
            State.ClampNonPositiveXyzOnLoad = ConoscopeConfig.ClampNonPositiveXyzOnLoad;
            State.FilterType = ConoscopeConfig.FilterType;
            State.FilterKernelSize = ConoscopeConfig.FilterKernelSize;
            State.FilterSigma = ConoscopeConfig.FilterSigma;
            State.FilterD = ConoscopeConfig.FilterD;
            State.FilterSigmaColor = ConoscopeConfig.FilterSigmaColor;
            State.FilterSigmaSpace = ConoscopeConfig.FilterSigmaSpace;
            State.DustRemovalEnabled = ConoscopeConfig.DustRemovalEnabled;
            State.DustRemovalMode = ConoscopeConfig.DustRemovalMode;
            State.DustThresholdPercent = ConoscopeConfig.DustThresholdPercent;
            State.DustMinArea = ConoscopeConfig.DustMinArea;
            State.DustMaxArea = ConoscopeConfig.DustMaxArea;
            State.DustRepairRadius = ConoscopeConfig.DustRepairRadius;

        }

        internal void ApplyWindowRenderingDefaults()
        {
            ApplyDefaultRenderingStateFromConfig();
            RefreshRenderingFromConfig();
        }

        internal void ApplyWindowPreprocessDefaults()
        {
            ApplyDefaultPreprocessStateFromConfig();
        }

        private void InitializeLocalCoordinateAxisState(bool preserveReferenceState)
        {
            ConoscopeCoordinateAxisParam source = CurrentModelProfile.CoordinateAxisParam;
            ConoscopeCoordinateReferenceMode referenceMode = State.CoordinateAxis.ReferenceMode;
            double referenceAngle = State.CoordinateAxis.ReferenceAngle;
            double referenceRadiusAngle = State.CoordinateAxis.ReferenceRadiusAngle;
            bool isInteractionEnabled = State.CoordinateAxis.IsInteractionEnabled;

            State.CoordinateAxis.IsInteractionEnabled = preserveReferenceState ? isInteractionEnabled : source.IsInteractionEnabled;
            State.CoordinateAxis.MaxAngle = source.MaxAngle;
            State.CoordinateAxis.ConoscopeCoefficient = source.ConoscopeCoefficient;
            State.CoordinateAxis.CenterX = source.CenterX;
            State.CoordinateAxis.CenterY = source.CenterY;
            State.CoordinateAxis.AxisRadius = source.AxisRadius;
            State.CoordinateAxis.AzimuthStep = source.AzimuthStep;
            State.CoordinateAxis.PolarStep = source.PolarStep;
            State.CoordinateAxis.LineWidth = source.LineWidth;
            State.CoordinateAxis.AxisBrush = source.AxisBrush;
            State.CoordinateAxis.ReferenceMode = preserveReferenceState ? referenceMode : source.ReferenceMode;
            if (State.CoordinateSystem == ConoscopeCoordinateSystem.Polar && IsHorizontalVerticalReference)
                State.CoordinateAxis.ReferenceMode = ConoscopeCoordinateReferenceMode.AzimuthLine;
            State.CoordinateAxis.ReferenceHorizontalAngle = Math.Clamp(preserveReferenceState ? State.CoordinateAxis.ReferenceHorizontalAngle : source.ReferenceHorizontalAngle, -source.MaxAngle, source.MaxAngle);
            State.CoordinateAxis.ReferenceVerticalAngle = Math.Clamp(preserveReferenceState ? State.CoordinateAxis.ReferenceVerticalAngle : source.ReferenceVerticalAngle, -source.MaxAngle, source.MaxAngle);
            State.CoordinateAxis.ReferenceAngle = preserveReferenceState ? referenceAngle : source.ReferenceAngle;
            State.CoordinateAxis.ReferenceRadiusAngle = preserveReferenceState
                ? Math.Max(0, Math.Min(referenceRadiusAngle, source.MaxAngle))
                : Math.Max(0, Math.Min(source.ReferenceRadiusAngle, source.MaxAngle));
            State.CoordinateAxis.ReferenceLineWidth = source.ReferenceLineWidth;
            State.CoordinateAxis.ReferenceBrush = source.ReferenceBrush;
            State.CoordinateAxis.IsMaskVisible = source.IsMaskVisible;
            State.CoordinateAxis.MaskOpacity = source.MaskOpacity;
            State.CoordinateAxis.MaskColor = source.MaskColor;
            State.CoordinateAxis.IsTextVisible = source.IsTextVisible;
            State.CoordinateAxis.FontSize = source.FontSize;
            State.CoordinateAxis.TextBrush = source.TextBrush;
        }

        private void Window_Initialized(object sender, EventArgs e)
        {
            RefreshChannelAvailability();
            NotifyReferenceStateChanged();
            AttachCurrentModelProfile();

            ConoscopeConfig.ModelTypeChanged -= ConoscopeConfig_ModelTypeChanged;
            ConoscopeConfig.ModelTypeChanged += ConoscopeConfig_ModelTypeChanged;
            ConoscopeConfig_ModelTypeChanged(sender, ConoscopeConfig.CurrentModel);
            ReferencePlot.Initialize(MaxAngle);
            UpdateReferencePlotHeader();

            ImageView.ZoomChanged -= ImageView_ZoomChanged;
            ImageView.ZoomChanged += ImageView_ZoomChanged;
            UpdatePseudoColorMapPreview();
            InitializeFocusPointTools();
            UpdatePanModeState();
        }

        private void CurrentUIThemeChanged(Theme theme)
        {
            if (disposed)
            {
                return;
            }

            pendingThemeRefreshOperation?.Abort();
            pendingThemeRefreshOperation = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                pendingThemeRefreshOperation = null;
                if (disposed)
                {
                    return;
                }

                ReferencePlot.RefreshTheme();
            }));
        }

        private void ImageView_ZoomChanged(object? sender, EventArgs e)
        {
            if (!isApplyingImageZoomMode)
            {
                imageZoomMode = ConoscopeImageZoomMode.Custom;
            }
        }

        private void ConoscopeConfig_ModelTypeChanged(object? sender, ConoscopeModelType e)
        {
            AttachCurrentModelProfile();
            ApplyCurrentModelDefaults(geometryChanged: true, refreshNow: true);
        }

        private void AttachCurrentModelProfile()
        {
            if (ReferenceEquals(subscribedModelProfile, CurrentModelProfile))
            {
                return;
            }

            if (subscribedModelProfile != null)
            {
                subscribedModelProfile.PropertyChanged -= CurrentModelProfile_PropertyChanged;
            }

            subscribedModelProfile = CurrentModelProfile;
            subscribedModelProfile.PropertyChanged -= CurrentModelProfile_PropertyChanged;
            subscribedModelProfile.PropertyChanged += CurrentModelProfile_PropertyChanged;
        }

        private void CurrentModelProfile_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(ConoscopeModelProfile.MaxAngle)
                && e.PropertyName != nameof(ConoscopeModelProfile.CalculationDiameterPixels)
                && e.PropertyName != nameof(ConoscopeModelProfile.ManualConoscopeCoefficient))
            {
                return;
            }

            if (HaveAppliedProfileGeometrySettings()
                || pendingModelProfileRefreshOperation?.Status == DispatcherOperationStatus.Pending)
            {
                return;
            }

            pendingModelProfileRefreshOperation = Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
            {
                pendingModelProfileRefreshOperation = null;
                if (!disposed && !HaveAppliedProfileGeometrySettings())
                {
                    ApplyCurrentModelDefaults(geometryChanged: true, refreshNow: true);
                }
            }));
        }

        private bool HaveAppliedProfileGeometrySettings()
        {
            return appliedProfileMaxAngle == CurrentModelProfile.MaxAngle
                && appliedProfileCalculationDiameterPixels == CurrentModelProfile.CalculationDiameterPixels
                && appliedProfileManualCoefficient == CurrentModelProfile.ManualConoscopeCoefficient;
        }

        internal void ApplyCurrentModelDefaults(bool geometryChanged, bool refreshNow)
        {
            pendingModelProfileRefreshOperation?.Abort();
            pendingModelProfileRefreshOperation = null;
            bool hasDisplayData = document.HasDisplayData;
            if (hasDisplayData)
            {
                // Stop the old visual before copying the parameter set so a single
                // settings apply does not render the discarded overlay per property.
                DisposeCoordinateAxis();
            }

            bool wasProjected = ConoscopeHorizontalVerticalProjection.IsProjectedCoordinateSystem(State.CoordinateSystem);
            if (geometryChanged)
            {
                DisposeHorizontalVerticalProjection();
                UpdateProjectionAvailability();
            }

            InitializeLocalCoordinateAxisState(preserveReferenceState: true);
            appliedProfileMaxAngle = CurrentModelProfile.MaxAngle;
            appliedProfileCalculationDiameterPixels = CurrentModelProfile.CalculationDiameterPixels;
            appliedProfileManualCoefficient = CurrentModelProfile.ManualConoscopeCoefficient;
            RefreshModelDependentUi();
            UpdateReferencePlotHeader();

            if (!refreshNow || !hasDisplayData)
            {
                return;
            }

            // A projection and its probe mapping share the same model geometry, even without a range mask.
            if (geometryChanged && (State.UsePseudoColorRangeLimit || wasProjected))
            {
                RefreshDisplayedImage();
                return;
            }

            CreateAndAnalyzePolarLines();
        }


        /// <summary>
        /// 直接从XMat/YMat/ZMat提取XYZ通道值（参考VAMdemo简洁方式）
        /// </summary>
        private void ExtractXYZValues(int ix, int iy, out double X, out double Y, out double Z)
        {
            X = Y = Z = 0;
            if (XMat != null)
                X = XMat.At<float>(iy, ix);
            if (YMat != null)
                Y = YMat.At<float>(iy, ix);
            if (ZMat != null)
                Z = ZMat.At<float>(iy, ix);
        }



        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            viewThemeManager.CurrentUIThemeChanged -= CurrentUIThemeChanged;
            pendingThemeRefreshOperation?.Abort();
            pendingThemeRefreshOperation = null;
            pendingModelProfileRefreshOperation?.Abort();
            pendingModelProfileRefreshOperation = null;
            document.Changed -= Document_Changed;
            document.LoadFailed -= Document_LoadFailed;
            document.LoadStateChanged -= Document_LoadStateChanged;
            ConoscopeConfig.ModelTypeChanged -= ConoscopeConfig_ModelTypeChanged;
            if (subscribedModelProfile != null)
            {
                subscribedModelProfile.PropertyChanged -= CurrentModelProfile_PropertyChanged;
                subscribedModelProfile = null;
            }
            ImageView.ZoomChanged -= ImageView_ZoomChanged;
            ImageView.FocusCircleCalculationRequested -= ImageView_FocusCircleCalculationRequested;
            ImageView.FocusCircleEditRequested -= ImageView_FocusCircleEditRequested;
            ImageView.FocusCirclesChanged -= ImageView_FocusCirclesChanged;
            ImageView.FocusCircleSelectionChanged -= ImageView_FocusCircleSelectionChanged;
            ImageView.ScreenshotRequested -= ImageView_ScreenshotRequested;
            cieWindow?.Close();
            cieWindow = null;
            SnapshotRequested = null;
            if (snapshotWindow != null)
            {
                snapshotWindow.KeepSessionOnClose = false;
                snapshotWindow.Close();
            }
            snapshotWindow = null;
            document.Dispose();
            DisposePseudoColorRangeMasks();
            DisposeHorizontalVerticalProjection();
            DisposeCoordinateAxis();
            ImageView?.Dispose();
            GC.SuppressFinalize(this);
        }

        private readonly record struct PixelChromaticitySample(
            int XyzX,
            int XyzY,
            double X,
            double Y,
            double Z,
            ConoscopeChromaticity Chromaticity);

        internal void ApplyPreprocessFromCurrentSettings()
        {
            try
            {
                if (!document.HasXyzData)
                {
                    MessageBox.Show(Properties.Resources.MsgLoadImageFirst, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                bool applyPreprocess = HasPreprocessEnabled();
                if (!document.Reload(CreatePreprocessOptions(), applyPreprocess)) return;

                RefreshChannelAvailability();
                StatusBarItemsChanged?.Invoke(this, EventArgs.Empty);
                RefreshDisplayedImage();

                log.Info(applyPreprocess ? "预处理应用成功，数据已更新" : "已恢复原始数据");
                MessageBox.Show(
                    applyPreprocess ? Properties.Resources.MsgPreprocessApplied : Properties.Resources.MsgOriginalDataRestored,
                    Properties.Resources.TitleSuccess, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                log.Error($"应用滤波失败: {ex.Message}", ex);
                MessageBox.Show(Conoscope.Core.CompositeFormatCache.Format(Properties.Resources.MsgPreprocessFailedDetail, ex.Message), Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private ConoscopePreprocessOptions CreatePreprocessOptions()
        {
            int minArea = Math.Max(1, State.DustMinArea);
            int maxArea = Math.Max(minArea, State.DustMaxArea);
            ImageFilterType filterType = NormalizeFilterType(State.FilterType);

            return new ConoscopePreprocessOptions(
                State.ClampNonPositiveXyzOnLoad,
                MinPositiveXyzValue,
                State.DustRemovalEnabled,
                new DustRemovalOptions(
                    State.DustRemovalMode,
                    State.DustThresholdPercent,
                    minArea,
                    maxArea,
                    Math.Max(1, State.DustRepairRadius)),
                new ImageFilterOptions(
                    filterType,
                    ConoscopeNumericHelper.NormalizeOddKernelSize(State.FilterKernelSize),
                    State.FilterSigma,
                    Math.Max(1, State.FilterD),
                    State.FilterSigmaColor,
                    State.FilterSigmaSpace));
        }

        private static ImageFilterType NormalizeFilterType(ImageFilterType filterType)
        {
            return Enum.IsDefined(filterType) ? filterType : ImageFilterType.None;
        }

        private bool HasPreprocessEnabled()
        {
            return State.ClampNonPositiveXyzOnLoad
                || State.DustRemovalEnabled
                || NormalizeFilterType(State.FilterType) != ImageFilterType.None;
        }

        private OpenCvSharp.Mat? pseudoColorRangeMask;
        private OpenCvSharp.Mat? pseudoColorRangeOutsideMask;
        private int pseudoColorRangeMaskWidth;
        private int pseudoColorRangeMaskHeight;
        private int pseudoColorRangeMaskCenterX;
        private int pseudoColorRangeMaskCenterY;
        private int pseudoColorRangeMaskRadius;

        private void RefreshDisplayedImage()
        {
            if (!document.HasDisplayData)
            {
                UpdatePseudoColorLegendVisibility(false);
                return;
            }

            RefreshChannelAvailability();
            ExportChannel displayChannel = State.DisplayChannel;
            var channels = BorrowChannels(displayChannel);
            OpenCvSharp.Mat displayBaseMat = channels.Y!;
            OpenCvSharp.Mat? rangeMask = GetPseudoColorRangeMask(displayBaseMat.Width, displayBaseMat.Height);
            ConoscopeHorizontalVerticalProjection? projection = ConoscopeHorizontalVerticalProjection.IsProjectedCoordinateSystem(State.CoordinateSystem)
                ? GetOrCreateHorizontalVerticalProjection(displayBaseMat.Width, displayBaseMat.Height)
                : null;
            ConoscopePseudoColorRenderResult renderResult = ConoscopePseudoColorRenderer.Render(
                channels.X ?? displayBaseMat, displayBaseMat, channels.Z ?? displayBaseMat,
                displayChannel,
                State.PseudoColorMap,
                channels.CreateColorDifferenceMat, channels.CreateContrastMat,
                State.UsePseudoColor,
                rangeMask,
                rangeMask == null ? null : pseudoColorRangeOutsideMask,
                projection);

            UpdateReferenceScale(renderResult.Channel, renderResult.MaxValue);
            if (State.UsePseudoColor)
            {
                UpdatePseudoColorLegend(renderResult.Channel, renderResult.MinValue, renderResult.MaxValue);
            }
            else
            {
                UpdatePseudoColorLegendVisibility(false);
            }

            DisposeCoordinateAxis();
            ImageView.ReplaceDisplayedImage(renderResult.Bitmap);
            CreateAndAnalyzePolarLines();
            ApplyZoomAfterDisplayRefresh();
        }

        private ConoscopeHorizontalVerticalProjection GetOrCreateHorizontalVerticalProjection(int sourceWidth, int sourceHeight)
        {
            Point center = new Point(sourceWidth / 2.0, sourceHeight / 2.0);
            double pixelsPerDegree = CurrentModelProfile.GetConoscopeCoefficient(sourceWidth, sourceHeight);
            if (horizontalVerticalProjection != null
                && horizontalVerticalProjection.SourceWidth == sourceWidth
                && horizontalVerticalProjection.SourceHeight == sourceHeight
                && horizontalVerticalProjection.SourceCenter == center
                && Math.Abs(horizontalVerticalProjection.SourcePixelsPerDegree - pixelsPerDegree) < 0.000001
                && Math.Abs(horizontalVerticalProjection.MaxPolarAngle - MaxAngle) < 0.000001
                && horizontalVerticalProjection.CoordinateSystem == State.CoordinateSystem)
            {
                return horizontalVerticalProjection;
            }

            DisposeHorizontalVerticalProjection();
            horizontalVerticalProjection = ConoscopeHorizontalVerticalProjection.Create(
                sourceWidth,
                sourceHeight,
                center,
                pixelsPerDegree,
                MaxAngle,
                State.CoordinateSystem);
            return horizontalVerticalProjection;
        }

        private void DisposeHorizontalVerticalProjection()
        {
            horizontalVerticalProjection?.Dispose();
            horizontalVerticalProjection = null;
        }

        private void UpdateProjectionAvailability()
        {
            bool available = ConoscopeHorizontalVerticalProjection.SupportsMaxAngle(MaxAngle);
            cbImageCoordinateSystem.IsEnabled = available;
            if (available || State.CoordinateSystem == ConoscopeCoordinateSystem.Polar) return;

            // Keep the model's actual field of view, including the 90° Polar endpoint.
            State.CoordinateSystem = ConoscopeCoordinateSystem.Polar;
            if (IsHorizontalVerticalReference) State.CoordinateAxis.ReferenceMode = ConoscopeCoordinateReferenceMode.AzimuthLine;
            SyncCoordinateSystemSelection();
            UpdateFocusCircleModeState();
        }

        private void SyncCoordinateSystemSelection()
        {
            isUpdatingCoordinateSystemControl = true;
            try { cbImageCoordinateSystem.SelectedIndex = GetCoordinateSystemSelectedIndex(State.CoordinateSystem); }
            finally { isUpdatingCoordinateSystemControl = false; }
        }

        private void cbImageCoordinateSystem_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isUpdatingCoordinateSystemControl || cbImageCoordinateSystem?.SelectedItem is not ComboBoxItem selectedItem)
            {
                return;
            }

            ConoscopeCoordinateSystem requestedSystem = Enum.TryParse(selectedItem.Tag?.ToString(), out ConoscopeCoordinateSystem parsedSystem)
                && Enum.IsDefined(parsedSystem)
                ? parsedSystem
                : ConoscopeCoordinateSystem.Polar;
            if (requestedSystem == State.CoordinateSystem)
            {
                return;
            }

            bool requestedProjection = ConoscopeHorizontalVerticalProjection.IsProjectedCoordinateSystem(requestedSystem);
            if (requestedProjection && !ConoscopeHorizontalVerticalProjection.SupportsMaxAngle(MaxAngle))
            {
                SyncCoordinateSystemSelection();
                return;
            }

            if (requestedProjection && ImageView?.FocusCircles.Count > 0)
            {
                SyncCoordinateSystemSelection();
                MessageBox.Show(Properties.Resources.MsgHorizontalVerticalFocusPointsUnsupported, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            ConoscopeCoordinateSystem previousSystem = State.CoordinateSystem;
            ConoscopeCoordinateReferenceMode previousReferenceMode = State.CoordinateAxis.ReferenceMode;
            State.CoordinateSystem = requestedSystem;
            if (requestedSystem == ConoscopeCoordinateSystem.Polar && IsHorizontalVerticalReference)
                State.CoordinateAxis.ReferenceMode = ConoscopeCoordinateReferenceMode.AzimuthLine;
            isFocusCircleModeEnabled = false;
            if (tglFocusCircleMode != null)
            {
                tglFocusCircleMode.IsChecked = false;
            }

            UpdateFocusCircleModeState();
            if (!document.HasDisplayData)
            {
                return;
            }

            try
            {
                applyCircleFitOnNextRefresh = true;
                RefreshDisplayedImage();
                SyncCieWindowFromCurrentPointer();
            }
            catch (Exception ex)
            {
                log.Error($"切换 Conoscope 坐标显示失败: {ex.Message}", ex);
                State.CoordinateSystem = previousSystem;
                State.CoordinateAxis.ReferenceMode = previousReferenceMode;
                SyncCoordinateSystemSelection();
                UpdateFocusCircleModeState();
                try
                {
                    RefreshDisplayedImage();
                }
                catch (Exception restoreException)
                {
                    log.Error($"恢复 Conoscope 坐标显示失败: {restoreException.Message}", restoreException);
                }

                MessageBox.Show(ex.Message, Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static int GetCoordinateSystemSelectedIndex(ConoscopeCoordinateSystem coordinateSystem)
        {
            return coordinateSystem switch
            {
                ConoscopeCoordinateSystem.HorizontalVertical => 1,
                ConoscopeCoordinateSystem.NorthPolar => 2,
                ConoscopeCoordinateSystem.EastPolar => 3,
                _ => 0
            };
        }

        private static string GetCoordinateSystemDisplayName(ConoscopeCoordinateSystem coordinateSystem)
        {
            return coordinateSystem switch
            {
                ConoscopeCoordinateSystem.Polar => "Polar",
                ConoscopeCoordinateSystem.HorizontalVertical => "H/V",
                ConoscopeCoordinateSystem.NorthPolar => "North Polar",
                ConoscopeCoordinateSystem.EastPolar => "East Polar",
                _ => throw new ArgumentOutOfRangeException(nameof(coordinateSystem))
            };
        }

        private void UpdatePseudoColorLegend(ExportChannel channel, double minValue, double maxValue)
        {
            UpdateReferenceScale(channel, maxValue);

            if (tbPseudoColorLegendTitle == null || tbPseudoColorLegendMin == null || tbPseudoColorLegendMax == null)
            {
                return;
            }

            UpdatePseudoColorMapPreview();
            tbPseudoColorLegendTitle.Text = ConoscopeChannelDisplayFormatter.GetLabel(channel);
            tbPseudoColorLegendMin.Text = ConoscopeChannelDisplayFormatter.FormatValue(minValue, channel);
            tbPseudoColorLegendMax.Text = ConoscopeChannelDisplayFormatter.FormatValue(maxValue, channel);
            UpdatePseudoColorLegendVisibility(true);
        }

        private void UpdateReferenceScale(ExportChannel channel, double maxValue)
        {
            currentReferenceScaleChannel = channel;
            currentReferenceScaleMaximum = maxValue;
        }

        private OpenCvSharp.Mat? GetPseudoColorRangeMask(int imageWidth, int imageHeight)
        {
            if (!State.UsePseudoColorRangeLimit)
            {
                return null;
            }

            if (imageWidth <= 0 || imageHeight <= 0)
            {
                return null;
            }

            double pixelsPerDegree = CurrentModelProfile.GetConoscopeCoefficient(imageWidth, imageHeight);
            double radiusValue = MaxAngle * pixelsPerDegree;
            if (!double.IsFinite(radiusValue) || radiusValue <= 0)
            {
                return null;
            }

            int centerX = (int)Math.Round(imageWidth / 2.0);
            int centerY = (int)Math.Round(imageHeight / 2.0);
            int radius = Math.Max(1, (int)Math.Round(radiusValue));

            if (pseudoColorRangeMask != null
                && pseudoColorRangeOutsideMask != null
                && pseudoColorRangeMaskWidth == imageWidth
                && pseudoColorRangeMaskHeight == imageHeight
                && pseudoColorRangeMaskCenterX == centerX
                && pseudoColorRangeMaskCenterY == centerY
                && pseudoColorRangeMaskRadius == radius)
            {
                return pseudoColorRangeMask;
            }

            DisposePseudoColorRangeMasks();

            pseudoColorRangeMaskWidth = imageWidth;
            pseudoColorRangeMaskHeight = imageHeight;
            pseudoColorRangeMaskCenterX = centerX;
            pseudoColorRangeMaskCenterY = centerY;
            pseudoColorRangeMaskRadius = radius;

            pseudoColorRangeMask = new OpenCvSharp.Mat(imageHeight, imageWidth, OpenCvSharp.MatType.CV_8UC1, OpenCvSharp.Scalar.All(0));
            OpenCvSharp.Cv2.Circle(
                pseudoColorRangeMask,
                new OpenCvSharp.Point(centerX, centerY),
                radius,
                OpenCvSharp.Scalar.All(255),
                -1,
                OpenCvSharp.LineTypes.Link8);

            pseudoColorRangeOutsideMask = new OpenCvSharp.Mat();
            OpenCvSharp.Cv2.BitwiseNot(pseudoColorRangeMask, pseudoColorRangeOutsideMask);
            return pseudoColorRangeMask;
        }

        private void DisposePseudoColorRangeMasks()
        {
            pseudoColorRangeMask?.Dispose();
            pseudoColorRangeMask = null;
            pseudoColorRangeOutsideMask?.Dispose();
            pseudoColorRangeOutsideMask = null;
            pseudoColorRangeMaskWidth = 0;
            pseudoColorRangeMaskHeight = 0;
            pseudoColorRangeMaskCenterX = 0;
            pseudoColorRangeMaskCenterY = 0;
            pseudoColorRangeMaskRadius = 0;
        }

        private void UpdatePseudoColorMapPreview()
        {
            if (imgPseudoColorLegend == null)
            {
                return;
            }

            imgPseudoColorLegend.Source = ColormapConstats.CreatePreviewImage(State.PseudoColorMap);
        }

        private void UpdatePseudoColorLegendVisibility(bool isVisible)
        {
            if (PseudoColorLegendPanel == null)
            {
                return;
            }

            PseudoColorLegendPanel.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RefreshChannelAvailability()
        {
            if (GetChannelNotReadyReason(State.DisplayChannel) != null)
            {
                State.DisplayChannel = ExportChannel.Y;
            }

            UpdateStateCapabilities();
        }

        private void UpdateStateCapabilities()
        {
            State.SetCapabilities(
                document.HasDisplayData,
                document.HasXyzData,
                document.HasDisplayData && GetChannelNotReadyReason(ExportChannel.Contrast) == null);
        }

        private void UpdatePanModeState()
        {
            bool isFocusCircleInteractionEnabled = ImageView.InteractionMode != FocusCircleInteractionMode.Browse;
            ImageView.SetPanModifier(isFocusCircleInteractionEnabled ? ModifierKeys.Control : ModifierKeys.None);
            if (!isFocusCircleInteractionEnabled)
            {
                ImageView.ResetInteractionCursor();
            }
        }

        private void btnCircleFit_Click(object sender, RoutedEventArgs e)
        {
            ApplyCircleFitZoomMode();
        }

        internal void OpenCieForCurrentView()
        {
            if (!document.HasXyzData || currentBitmapSource == null || coordinateAxisController == null)
            {
                MessageBox.Show(Properties.Resources.MsgLoadImageFirst, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (cieWindow == null)
            {
                cieWindow = new WindowCIE();
                Window? owner = Window.GetWindow(this);
                if (owner != null)
                {
                    cieWindow.Owner = owner;
                }

                cieWindow.Closed += (_, _) => cieWindow = null;
            }

            cieWindow.Show();
            cieWindow.Activate();
            SyncCieWindowFromCurrentPointer();
        }

        private void SyncCieWindowFromCurrentPointer()
        {
            if (cieWindow == null || coordinateAxisController == null)
            {
                return;
            }

            Point point = ImageView.GetPointerPosition();
            if (!coordinateAxisController.Axis.ContainsInteractivePoint(point))
            {
                return;
            }

            UpdateCieWindowSelection(point);
        }

        private void ApplyZoomAfterDisplayRefresh()
        {
            if (applyCircleFitOnNextRefresh)
            {
                applyCircleFitOnNextRefresh = false;
                imageZoomMode = ConoscopeImageZoomMode.CircleFit;
            }

            switch (imageZoomMode)
            {
                case ConoscopeImageZoomMode.ActualSize:
                    ApplyImageZoomMode(ConoscopeImageZoomMode.ActualSize, ImageView.ZoomActualSize);
                    break;
                case ConoscopeImageZoomMode.Fill:
                    ApplyImageZoomMode(ConoscopeImageZoomMode.Fill, ImageView.ZoomToFill);
                    break;
                case ConoscopeImageZoomMode.CircleFit:
                    ApplyImageZoomMode(ConoscopeImageZoomMode.CircleFit, () =>
                    {
                        if (!TryApplyCircleFitZoom())
                        {
                            ImageView.ZoomToFit();
                        }
                    });
                    break;
                case ConoscopeImageZoomMode.Custom:
                    break;
                case ConoscopeImageZoomMode.Fit:
                default:
                    ApplyImageZoomMode(ConoscopeImageZoomMode.Fit, () => ImageView.UpdateZoomAndScale());
                    break;
            }
        }

        private void ApplyCircleFitZoomMode()
        {
            if (!document.HasDisplayData)
            {
                MessageBox.Show(Properties.Resources.MsgLoadImageFirst, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ApplyImageZoomMode(ConoscopeImageZoomMode.CircleFit, () =>
            {
                if (!TryApplyCircleFitZoom())
                {
                    ImageView.ZoomToFit();
                }
            });
        }

        private void ApplyImageZoomMode(ConoscopeImageZoomMode zoomMode, Action zoomAction)
        {
            imageZoomMode = zoomMode;
            isApplyingImageZoomMode = true;
            try
            {
                zoomAction();
            }
            finally
            {
                Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => isApplyingImageZoomMode = false));
            }
        }

        private bool TryApplyCircleFitZoom()
        {
            if (!TryGetCurrentCircleBounds(out Rect circleBounds))
            {
                return false;
            }

            ImageView.ZoomToImageRect(circleBounds);
            return true;
        }

        private bool TryGetCurrentCircleBounds(out Rect circleBounds)
        {
            circleBounds = Rect.Empty;

            int imageWidth = currentBitmapSource?.PixelWidth ?? YMat?.Width ?? 0;
            int imageHeight = currentBitmapSource?.PixelHeight ?? YMat?.Height ?? 0;
            if (imageWidth <= 0 || imageHeight <= 0)
            {
                return false;
            }

            Point center = currentImageCenter;
            double radius = currentImageRadius;
            if (!double.IsFinite(center.X) || !double.IsFinite(center.Y) || radius <= 0)
            {
                center = new Point(imageWidth / 2.0, imageHeight / 2.0);
                double pixelsPerDegree = CurrentModelProfile.GetConoscopeCoefficient(imageWidth, imageHeight);
                radius = MaxAngle * pixelsPerDegree;
            }

            if (!double.IsFinite(radius) || radius <= 0)
            {
                return false;
            }

            double left = Math.Max(0, center.X - radius);
            double top = Math.Max(0, center.Y - radius);
            double right = Math.Min(imageWidth, center.X + radius);
            double bottom = Math.Min(imageHeight, center.Y + radius);
            double width = right - left;
            double height = bottom - top;
            if (width <= 0 || height <= 0)
            {
                return false;
            }

            circleBounds = new Rect(left, top, width, height);
            return true;
        }

        internal void Open3DForCurrentView()
        {
            ExportChannel channel = State.DisplayChannel;
            var channels = BorrowChannels(channel);
            string? channelError = channels.GetUnavailableReason(channel);
            if (currentBitmapSource == null || channelError != null)
            {
                MessageBox.Show(channelError ?? Properties.Resources.Msg3DViewNotReady, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                OpenCvSharp.Mat fallback = channels.Y!;
                WriteableBitmap heightBitmap = ConoscopePseudoColorRenderer.CreateHeightMapBitmap(
                    channels.X ?? fallback, fallback, channels.Z ?? fallback,
                    channel,
                    channels.CreateColorDifferenceMat, channels.CreateContrastMat,
                    sourceImageCenter,
                    sourceImageRadius);
                Window3D window3D = new(heightBitmap, Conoscope3DInitialHeightScale)
                {
                    Owner = Window.GetWindow(this)
                };
                window3D.Show();
            }
            catch (Exception ex)
            {
                log.Error("打开 Conoscope 3D 视图失败", ex);
                MessageBox.Show(Conoscope.Core.CompositeFormatCache.Format(Properties.Resources.Msg3DViewOpenFailed, ex.Message), Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        public ContrastReferenceKind GetCurrentContrastImageKind()
        {
            return State.ContrastImageKind;
        }

        private ContrastReferenceKind GetRequiredContrastReferenceKind()
        {
            return State.ContrastImageKind == ContrastReferenceKind.Black
                ? ContrastReferenceKind.White
                : ContrastReferenceKind.Black;
        }

        private void ApplyContrastImageKind(ContrastReferenceKind kind, bool refreshDisplay)
        {
            if (State.ContrastImageKind == kind)
            {
                return;
            }

            ContrastReferenceKind previousKind = State.ContrastImageKind;
            State.ContrastImageKind = kind;
            UpdateStateCapabilities();

            if (!refreshDisplay || State.DisplayChannel != ExportChannel.Contrast || !document.HasDisplayData)
            {
                return;
            }

            if (!EnsureChannelReady(ExportChannel.Contrast, Properties.Resources.TitleContrastCalc))
            {
                State.ContrastImageKind = previousKind;
                UpdateStateCapabilities();
                return;
            }

            try
            {
                RefreshDisplayedImage();
                UpdateReferencePlot();
            }
            catch (Exception ex)
            {
                State.ContrastImageKind = previousKind;
                UpdateStateCapabilities();
                RestoreDisplayAfterRejectedStateChange();
                log.Error($"切换对比度图像类型失败: {ex.Message}", ex);
                MessageBox.Show(ex.Message, Properties.Resources.GroupContrast, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        public void SaveCurrentAsGlobalContrastReference(ContrastReferenceKind referenceKind)
        {
            if (YMat == null)
            {
                MessageBox.Show(Properties.Resources.MsgLoadImageFirst, Properties.Resources.TitleContrastCalc, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            GlobalReferences.SaveContrastReference(referenceKind, YMat, FileName);
        }

        private void ApplyColorDifferenceReferenceMode(ColorDifferenceReferenceMode mode, bool refreshDisplay)
        {
            ColorDifferenceReferenceMode previousMode = State.ColorDifferenceReferenceMode;
            State.ColorDifferenceReferenceMode = mode;
            if (refreshDisplay
                && State.DisplayChannel == ExportChannel.ColorDifference
                && !EnsureChannelReady(ExportChannel.ColorDifference, Properties.Resources.PanelColorDiff))
            {
                State.ColorDifferenceReferenceMode = previousMode;
                return;
            }

            try
            {
                RefreshColorDifferenceDisplayIfNeeded(refreshDisplay);
            }
            catch (Exception ex)
            {
                State.ColorDifferenceReferenceMode = previousMode;
                RestoreDisplayAfterRejectedStateChange();
                log.Error($"刷新色差显示失败: {ex.Message}", ex);
                MessageBox.Show(ex.Message, Properties.Resources.PanelColorDiff, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ApplyColorDifferenceCustomReference(double u, double v, bool refreshDisplay)
        {
            double previousU = State.ColorDifferenceCustomU;
            double previousV = State.ColorDifferenceCustomV;
            State.ColorDifferenceCustomU = u;
            State.ColorDifferenceCustomV = v;
            if (refreshDisplay
                && State.DisplayChannel == ExportChannel.ColorDifference
                && State.ColorDifferenceReferenceMode == ColorDifferenceReferenceMode.Custom
                && !EnsureChannelReady(ExportChannel.ColorDifference, Properties.Resources.PanelColorDiff))
            {
                State.ColorDifferenceCustomU = previousU;
                State.ColorDifferenceCustomV = previousV;
                return;
            }

            try
            {
                RefreshColorDifferenceDisplayIfNeeded(refreshDisplay && State.ColorDifferenceReferenceMode == ColorDifferenceReferenceMode.Custom);
            }
            catch (Exception ex)
            {
                State.ColorDifferenceCustomU = previousU;
                State.ColorDifferenceCustomV = previousV;
                RestoreDisplayAfterRejectedStateChange();
                log.Error($"刷新色差显示失败: {ex.Message}", ex);
                MessageBox.Show(ex.Message, Properties.Resources.PanelColorDiff, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void RefreshColorDifferenceDisplayIfNeeded(bool refreshDisplay)
        {
            if (!refreshDisplay || State.DisplayChannel != ExportChannel.ColorDifference || !document.HasXyzData)
            {
                return;
            }

            RefreshDisplayedImage();
            UpdateReferencePlot();
        }

        internal void SetColorDifferenceReferenceMode(ColorDifferenceReferenceMode mode)
        {
            if (State.ColorDifferenceReferenceMode == mode)
            {
                return;
            }

            ApplyColorDifferenceReferenceMode(mode, refreshDisplay: true);
        }

        internal void SetColorDifferenceCustomReference(double u, double v)
        {
            ApplyColorDifferenceCustomReference(u, v, refreshDisplay: true);
        }

        public void SaveCurrentAsGlobalColorDifferenceReference()
        {
            if (XMat == null || YMat == null || ZMat == null)
            {
                MessageBox.Show(Properties.Resources.MsgLoadImageFirstColorDiff, Properties.Resources.PanelColorDiff, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            using OpenCvSharp.Mat referenceUMat = new();
            using OpenCvSharp.Mat referenceVMat = new();
            ConoscopeColorimetry.CreateUvChannelMats(XMat, YMat, ZMat, referenceUMat, referenceVMat);
            GlobalReferences.SaveColorDifferenceReference(referenceUMat, referenceVMat, FileName);

            ApplyColorDifferenceReferenceMode(ColorDifferenceReferenceMode.ReferenceImage, refreshDisplay: true);
        }

        private ConoscopeUvReference? ResolvePointReference() =>
            State.ColorDifferenceReferenceMode == ColorDifferenceReferenceMode.ImageCenter
                ? document.GetCenterReference()
                : ConoscopeChannels.ResolveFixedPoint(State.ColorDifferenceReferenceMode, State.ColorDifferenceCustomU, State.ColorDifferenceCustomV);

        // Borrow live planes for this operation only. Capture reference choices once, outside sample loops.
        private ConoscopeChannels BorrowChannels(ExportChannel? channel = null)
        {
            bool difference = channel is null or ExportChannel.ColorDifference;
            bool image = difference && State.ColorDifferenceReferenceMode == ColorDifferenceReferenceMode.ReferenceImage;
            var kind = GetRequiredContrastReferenceKind();
            return new(XMat, YMat, ZMat)
            {
                DifferenceMode = State.ColorDifferenceReferenceMode,
                PointReference = difference && !image ? ResolvePointReference() : null,
                ReferenceU = image ? GlobalReferences.ColorDifferenceReferenceUMat : null,
                ReferenceV = image ? GlobalReferences.ColorDifferenceReferenceVMat : null,
                ContrastKind = kind,
                ReferenceY = channel is null or ExportChannel.Contrast ? GlobalReferences.GetContrastReferenceYMat(kind) : null
            };
        }

        private (double[] Positions, double[] Values) GetPolarSeries(ReferenceCurve curve, ExportChannel channel)
        {
            var channels = BorrowChannels(channel);
            double[] positions = new double[curve.Samples.Count];
            double[] values = new double[curve.Samples.Count];
            for (int index = 0; index < curve.Samples.Count; index++)
            {
                RgbSample sample = curve.Samples[index];
                positions[index] = sample.Position;
                values[index] = channels.GetPixelValue(sample.DX, sample.DY, new(sample.X, sample.Y, sample.Z), channel);
            }
            return (positions, values);
        }

        private void NotifyReferenceStateChanged()
        {
            SyncReferenceInteractionToggle();
        }

        private void InitializeCoordinateAxis(Point center, int radius)
        {
            ConoscopeCoordinateAxisParam axisParam = State.CoordinateAxis;
            axisParam.PropertyChanged -= CoordinateAxisParam_PropertyChanged;
            axisParam.PropertyChanged += CoordinateAxisParam_PropertyChanged;
            axisParam.MaxAngle = MaxAngle;
            axisParam.ConoscopeCoefficient = currentPixelsPerDegree;
            axisParam.CoordinateSystem = State.CoordinateSystem;
            axisParam.CenterX = center.X;
            axisParam.CenterY = center.Y;
            axisParam.AxisRadius = radius;
            axisParam.ReferenceRadiusAngle = Math.Max(0, Math.Min(axisParam.ReferenceRadiusAngle, MaxAngle));

            coordinateAxisController?.ReferenceChanged -= CoordinateAxisController_ReferenceChanged;
            coordinateAxisController?.PointerMoved -= CoordinateAxisController_PointerMoved;
            coordinateAxisController?.PointerLeft -= CoordinateAxisController_PointerLeft;
            coordinateAxisController?.Dispose();
            coordinateAxisController = new ConoscopeCoordinateAxisController(ImageView.DrawingCanvas, ImageView.Viewport, axisParam);
            coordinateAxisController.ReferenceChanged += CoordinateAxisController_ReferenceChanged;
            coordinateAxisController.PointerMoved += CoordinateAxisController_PointerMoved;
            coordinateAxisController.PointerLeft += CoordinateAxisController_PointerLeft;
            coordinateAxisController.Configure(center, radius, MaxAngle, currentPixelsPerDegree);
            coordinateAxisController.Show();
            UpdateReferencePlotHeader();
        }

        private void CoordinateAxisParam_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            NotifyReferenceStateChanged();

            if (e.PropertyName == nameof(ConoscopeCoordinateAxisParam.ReferenceMode))
            {
                ApplyCoordinateAxisReference();
                return;
            }

            if (e.PropertyName == nameof(ConoscopeCoordinateAxisParam.ReferenceAngle)
                || e.PropertyName == nameof(ConoscopeCoordinateAxisParam.ReferenceRadiusAngle)
                || e.PropertyName == nameof(ConoscopeCoordinateAxisParam.ReferenceHorizontalAngle)
                || e.PropertyName == nameof(ConoscopeCoordinateAxisParam.ReferenceVerticalAngle))
            {
                if (coordinateAxisController?.IsUpdatingReference != true)
                {
                    ApplyCoordinateAxisReference();
                }
            }
        }

        private void CoordinateAxisController_ReferenceChanged(object? sender, ConoscopeCoordinateReferenceChangedEventArgs e)
        {
            if (currentBitmapSource == null)
            {
                return;
            }

            UpdateCieWindowSelection(e.Position);
            HideCoordinateDragOverlay();

            if (!e.IsValueChanged)
            {
                return;
            }

            if (IsHorizontalVerticalReference)
            {
                UpdateHorizontalVerticalReference();
            }
            else if (e.Mode == ConoscopeCoordinateReferenceMode.AzimuthLine)
            {
                UpdateCoordinateAxisAzimuth(e.Angle);
            }
            else
            {
                UpdateCoordinateAxisPolar(e.RadiusAngle);
            }
        }

        private void CoordinateAxisController_PointerMoved(object? sender, ConoscopeCoordinateReferenceChangedEventArgs e)
        {
            if (currentBitmapSource == null)
            {
                return;
            }

            UpdateCieWindowSelection(e.Position);
            ShowCoordinateDragOverlay(e);
        }

        private void CoordinateAxisController_PointerLeft(object? sender, EventArgs e)
        {
            HideCoordinateDragOverlay();
        }

        private void ShowCoordinateDragOverlay(ConoscopeCoordinateReferenceChangedEventArgs e)
        {
            CoordinateDragOverlayText.Text = GetCoordinateDragOverlayText(e);
            CoordinateDragOverlay.Visibility = Visibility.Visible;
        }

        private string GetCoordinateDragOverlayText(ConoscopeCoordinateReferenceChangedEventArgs e)
        {
            if (currentBitmapSource == null)
            {
                return GetReferenceValueText(e.Mode, e.Angle, e.RadiusAngle);
            }

            if (!TryGetChromaticityAtPosition(e.Position, out PixelChromaticitySample sample))
            {
                return GetReferenceValueText(e.Mode, e.Angle, e.RadiusAngle);
            }

            ExportChannel displayChannel = State.DisplayChannel;
            double displayValue = BorrowChannels(displayChannel).GetPixelValue(sample.XyzX, sample.XyzY, new(sample.X, sample.Y, sample.Z), displayChannel);
            if (!TryGetAngularCoordinatesAtPosition(e.Position, out double horizontalAngle, out double verticalAngle, out double polarAngle, out double azimuthAngle))
            {
                return GetReferenceValueText(e.Mode, e.Angle, e.RadiusAngle);
            }

            StringBuilder builder = new StringBuilder();
            builder.AppendLine(Conoscope.Core.CompositeFormatCache.Format(Properties.Resources.ReferenceFormat, GetReferenceValueText(e.Mode, e.Angle, e.RadiusAngle)));
            builder.AppendLine(Conoscope.Core.CompositeFormatCache.Format(Properties.Resources.PixelCoordFormat, sample.XyzX, sample.XyzY));
            builder.AppendLine(Conoscope.Core.CompositeFormatCache.Format(Properties.Resources.PolarCoordFormat, azimuthAngle.ToString("F2"), polarAngle.ToString("F2")));
            if (ConoscopeHorizontalVerticalProjection.IsProjectedCoordinateSystem(State.CoordinateSystem))
            {
                builder.AppendLine($"{GetCoordinateSystemDisplayName(State.CoordinateSystem)}: H={horizontalAngle:F2}°, V={verticalAngle:F2}°");
            }
            builder.AppendLine($"{ConoscopeChannelDisplayFormatter.GetLabel(displayChannel)}: {ConoscopeChannelDisplayFormatter.FormatValue(displayValue, displayChannel)}");
            builder.AppendLine($"XYZ: X={sample.X:F4}, Y={sample.Y:F4}, Z={sample.Z:F4}");
            builder.AppendLine($"xy: x={sample.Chromaticity.x:F6}, y={sample.Chromaticity.y:F6}");
            builder.Append($"uv: u={sample.Chromaticity.u:F6}, v={sample.Chromaticity.v:F6}, CCT={(sample.Chromaticity.Cct > 0 ? $"{sample.Chromaticity.Cct:F0}K" : "--")}");
            return builder.ToString();
        }

        private void UpdateCieWindowSelection(Point position)
        {
            if (cieWindow == null)
            {
                return;
            }

            if (TryGetChromaticityAtPosition(position, out PixelChromaticitySample sample))
            {
                cieWindow.ChangeSelect(sample.Chromaticity.x, sample.Chromaticity.y);
            }
        }

        private bool TryGetChromaticityAtPosition(Point position, out PixelChromaticitySample sample)
        {
            sample = default;
            if (currentBitmapSource == null || !document.HasXyzData)
            {
                return false;
            }

            int imageWidth = currentBitmapSource.PixelWidth;
            int imageHeight = currentBitmapSource.PixelHeight;
            if (imageWidth <= 0 || imageHeight <= 0)
            {
                return false;
            }

            Point sourcePoint = position;
            if (ConoscopeHorizontalVerticalProjection.IsProjectedCoordinateSystem(State.CoordinateSystem))
            {
                if (horizontalVerticalProjection == null
                    || !horizontalVerticalProjection.TryMapDisplayPointToSource(position, out sourcePoint, out _, out _, out _, out _))
                {
                    return false;
                }
            }

            int xyzWidth = YMat?.Width ?? XMat?.Width ?? ZMat?.Width ?? imageWidth;
            int xyzHeight = YMat?.Height ?? XMat?.Height ?? ZMat?.Height ?? imageHeight;
            if (xyzWidth <= 0 || xyzHeight <= 0)
            {
                return false;
            }

            int xyzX = ConoscopeNumericHelper.ClampToInt((int)Math.Round(sourcePoint.X), 0, xyzWidth - 1);
            int xyzY = ConoscopeNumericHelper.ClampToInt((int)Math.Round(sourcePoint.Y), 0, xyzHeight - 1);
            ExtractXYZValues(xyzX, xyzY, out double X, out double Y, out double Z);
            ConoscopeChromaticity chromaticity = ConoscopeColorimetry.Calculate(X, Y, Z);
            sample = new PixelChromaticitySample(xyzX, xyzY, X, Y, Z, chromaticity);
            return true;
        }

        private bool TryGetAngularCoordinatesAtPosition(Point position, out double horizontalAngle, out double verticalAngle, out double polarAngle, out double azimuthAngle)
        {
            horizontalAngle = double.NaN;
            verticalAngle = double.NaN;
            polarAngle = double.NaN;
            azimuthAngle = double.NaN;
            if (ConoscopeHorizontalVerticalProjection.IsProjectedCoordinateSystem(State.CoordinateSystem))
            {
                return horizontalVerticalProjection != null
                    && horizontalVerticalProjection.TryMapDisplayPointToSource(
                        position,
                        out _,
                        out horizontalAngle,
                        out verticalAngle,
                        out polarAngle,
                        out azimuthAngle);
            }

            if (currentImageRadius <= 0)
            {
                return false;
            }

            azimuthAngle = FocusPointMeasurementService.GetFullAzimuthAngle(position, currentImageCenter);
            polarAngle = FocusPointMeasurementService.GetPolarRadiusAngle(position, currentImageCenter, currentImageRadius, MaxAngle);
            if (!ConoscopeHorizontalVerticalProjection.TryConvertPolarToHorizontalVertical(
                ConoscopeCoordinateSystem.HorizontalVertical,
                polarAngle,
                azimuthAngle,
                MaxAngle,
                out horizontalAngle,
                out verticalAngle))
            {
                horizontalAngle = double.NaN;
                verticalAngle = double.NaN;
            }

            return polarAngle <= MaxAngle + 0.000001;
        }

        private void HideCoordinateDragOverlay()
        {
            CoordinateDragOverlay.Visibility = Visibility.Collapsed;
        }

        private void ApplyCoordinateAxisReference()
        {
            if (coordinateAxisController == null)
            {
                SetReferencePlotLimits();
                UpdateReferencePlotHeader();
                return;
            }

            if (IsHorizontalVerticalReference)
            {
                UpdateHorizontalVerticalReference();
            }
            else if (coordinateAxisController.Axis.Attribute.ReferenceMode == ConoscopeCoordinateReferenceMode.AzimuthLine)
            {
                UpdateCoordinateAxisAzimuth(coordinateAxisController.Axis.Attribute.ReferenceAngle);
            }
            else
            {
                UpdateCoordinateAxisPolar(coordinateAxisController.Axis.Attribute.ReferenceRadiusAngle);
            }

            SetReferencePlotLimits();
            UpdateReferencePlotHeader();
        }

        private void UpdateCoordinateAxisAzimuth(double angle)
        {
            if (currentBitmapSource == null)
            {
                return;
            }

            angle = ConoscopeCoordinateAxisParam.NormalizeAzimuthAngle(angle);

            PolarAngleLine curve = coordinateAxisReferenceCurve as PolarAngleLine ?? new PolarAngleLine();
            curve.Angle = angle;
            curve.Samples.Clear();

            (Point Start, Point End) endpoints = ConoscopeCoordinateAxisVisual.GetAzimuthLineEndpoints(sourceImageCenter, sourceImageRadius, angle);
            ExtractRgbAlongLine(curve, endpoints.End, endpoints.Start);

            coordinateAxisReferenceCurve = curve;
            selectedReferenceCurve = curve;
            SetReferencePlotLimits();
            UpdateReferencePlotHeader();
            UpdateReferencePlot();
        }

        private void UpdateCoordinateAxisPolar(double radiusAngle)
        {
            if (currentBitmapSource == null)
            {
                return;
            }

            radiusAngle = Math.Clamp(radiusAngle, 0, MaxAngle);

            ConcentricCircleLine curve = coordinateAxisReferenceCurve as ConcentricCircleLine ?? new ConcentricCircleLine();
            curve.RadiusAngle = radiusAngle;
            curve.Samples.Clear();
            ExtractRgbAlongCircle(curve, sourceImageCenter, radiusAngle);

            coordinateAxisReferenceCurve = curve;
            selectedReferenceCurve = curve;
            SetReferencePlotLimits();
            UpdateReferencePlotHeader();
            UpdateReferencePlot();
        }

        private void DisposeCoordinateAxis()
        {
            if (coordinateAxisController != null)
            {
                coordinateAxisController.ReferenceChanged -= CoordinateAxisController_ReferenceChanged;
                coordinateAxisController.PointerMoved -= CoordinateAxisController_PointerMoved;
                coordinateAxisController.PointerLeft -= CoordinateAxisController_PointerLeft;
                coordinateAxisController.Axis.Attribute.PropertyChanged -= CoordinateAxisParam_PropertyChanged;
                coordinateAxisController.Dispose();
                coordinateAxisController = null;
            }

            selectedReferenceCurve = null;
            coordinateAxisReferenceCurve = null;
            horizontalVerticalReferenceSamples = Array.Empty<ConoscopeHorizontalVerticalSample>();
        }

        private void CreateAndAnalyzePolarLines()
        {
            try
            {
                if (ImageView.Source == null)
                {
                    log.Warn("图像未加载，无法创建极角线");
                    return;
                }

                BitmapSource? bitmapSource = ImageView.Source as BitmapSource;
                if (bitmapSource == null)
                {
                    log.Error("无法获取图像源");
                    return;
                }

                int imageWidth = bitmapSource.PixelWidth;
                int imageHeight = bitmapSource.PixelHeight;
                int sourceWidth = YMat?.Width ?? imageWidth;
                int sourceHeight = YMat?.Height ?? imageHeight;
                sourcePixelsPerDegree = CurrentModelProfile.GetConoscopeCoefficient(sourceWidth, sourceHeight);
                sourceImageRadius = (int)Math.Round(MaxAngle * sourcePixelsPerDegree);
                sourceImageCenter = new Point(sourceWidth / 2.0, sourceHeight / 2.0);

                Point center;
                int radius;
                if (ConoscopeHorizontalVerticalProjection.IsProjectedCoordinateSystem(State.CoordinateSystem) && horizontalVerticalProjection != null)
                {
                    center = horizontalVerticalProjection.OutputCenter;
                    radius = (int)Math.Round(horizontalVerticalProjection.OutputRadius);
                    currentPixelsPerDegree = horizontalVerticalProjection.OutputPixelsPerDegree;
                }
                else
                {
                    center = new Point(imageWidth / 2.0, imageHeight / 2.0);
                    currentPixelsPerDegree = CurrentModelProfile.GetConoscopeCoefficient(imageWidth, imageHeight);
                    radius = (int)Math.Round(MaxAngle * currentPixelsPerDegree);
                }

                currentBitmapSource = bitmapSource;
                currentImageCenter = center;
                currentImageRadius = radius;

                if (State.CoordinateSystem == ConoscopeCoordinateSystem.Polar)
                {
                    ImageView.SetFocusCircleBoundary(center, radius);
                }
                else
                {
                    ImageView.ClearFocusCircleBoundary();
                }

                InitializeCoordinateAxis(center, radius);

                log.Info($"图像尺寸: {imageWidth}x{imageHeight}, 坐标: {State.CoordinateSystem}, 中心: ({center.X}, {center.Y}), 半径: {radius}, 系数: {currentPixelsPerDegree:F6}px/deg");

                selectedReferenceCurve = null;
                coordinateAxisReferenceCurve = null;

                coordinateAxisController?.BringToFront();
                ApplyCoordinateAxisReference();
            }
            catch (Exception ex)
            {
                log.Error($"创建极角线失败: {ex.Message}", ex);
                MessageBox.Show(Conoscope.Core.CompositeFormatCache.Format(Properties.Resources.MsgPolarLineCreateFailed, ex.Message), Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void UpdateReferencePlotHeader()
        {
            var axis = State.CoordinateAxis;
            ReferencePlot.SetHeader(axis.ReferenceMode, GetReferenceValueText(axis.ReferenceMode, axis.ReferenceAngle, axis.ReferenceRadiusAngle));
        }

        private string GetReferenceValueText(ConoscopeCoordinateReferenceMode mode, double angle, double radiusAngle)
        {
            return mode switch
            {
                ConoscopeCoordinateReferenceMode.FixedHorizontal => $"H={State.CoordinateAxis.ReferenceHorizontalAngle:F2}°",
                ConoscopeCoordinateReferenceMode.FixedVertical => $"V={State.CoordinateAxis.ReferenceVerticalAngle:F2}°",
                ConoscopeCoordinateReferenceMode.AzimuthLine => $"{angle:F2}°",
                _ => $"θ={radiusAngle:F2}°"
            };
        }

        private void SetReferencePlotLimits() => ReferencePlot.SetLimits(State.CoordinateAxis.ReferenceMode, MaxAngle);

        private void UpdateReferencePlot()
        {
            if (IsHorizontalVerticalReference)
            {
                UpdateHorizontalVerticalReferencePlot();
                return;
            }
            ReferenceCurve? curve = State.CoordinateAxis.ReferenceMode == ConoscopeCoordinateReferenceMode.AzimuthLine
                ? selectedPolarLine
                : selectedCircleLine;
            UpdateReferenceCurvePlot(curve);
        }

        private void ExtractRgbAlongLine(PolarAngleLine curve, Point start, Point end)
        {
            try
            {
                if (YMat == null)
                {
                    return;
                }

                int imageWidth = YMat.Width;
                int imageHeight = YMat.Height;

                double deltaX = end.X - start.X;
                double deltaY = end.Y - start.Y;
                double lineLength = Math.Sqrt(deltaX * deltaX + deltaY * deltaY);
                int numSamples = (int)lineLength;

                if (numSamples <= 1)
                {
                    log.Warn($"线长度太短 ({numSamples} 像素)，无法采样");
                    return;
                }

                curve.Samples.EnsureCapacity(numSamples);
                for (int i = 0; i < numSamples; i++)
                {
                    double t = i / (double)(numSamples - 1);
                    double x = start.X + t * deltaX;
                    double y = start.Y + t * deltaY;

                    int ix = Math.Clamp((int)Math.Round(x), 0, imageWidth - 1);
                    int iy = Math.Clamp((int)Math.Round(y), 0, imageHeight - 1);

                    double position = -MaxAngle + t * MaxAngle * 2;

                    ExtractXYZValues(ix, iy, out double X, out double Y, out double Z);
                    curve.Samples.Add(new RgbSample(position, ix, iy, X, Y, Z));
                }

                log.Info($"完成采样: 方位角{curve.Angle}°, 采样点数{curve.Samples.Count}");
            }
            catch (Exception ex)
            {
                log.Error($"提取数据失败: {ex.Message}", ex);
            }
        }

        private void ExtractRgbAlongCircle(ConcentricCircleLine curve, Point center, double radiusAngle)
        {
            try
            {
                if (YMat == null)
                {
                    return;
                }

                int imageWidth = YMat.Width;
                int imageHeight = YMat.Height;
                double radiusPixels = radiusAngle * sourcePixelsPerDegree;

                const int numSamples = 360;
                curve.Samples.EnsureCapacity(numSamples);
                for (int i = 0; i < numSamples; i++)
                {
                    double anglePos = i * 360.0 / numSamples;
                    double radians = anglePos * Math.PI / 180.0;
                    double x = center.X + radiusPixels * Math.Cos(radians);
                    double y = center.Y - radiusPixels * Math.Sin(radians);

                    int ix = Math.Clamp((int)Math.Round(x), 0, imageWidth - 1);
                    int iy = Math.Clamp((int)Math.Round(y), 0, imageHeight - 1);

                    ExtractXYZValues(ix, iy, out double X, out double Y, out double Z);
                    curve.Samples.Add(new RgbSample(anglePos, ix, iy, X, Y, Z));
                }

                log.Info($"完成采样: 极角半径角度{curve.RadiusAngle}°, 采样点数{curve.Samples.Count}");
            }
            catch (Exception ex)
            {
                log.Error($"提取极角数据失败: {ex.Message}", ex);
            }
        }

        private void UpdateReferenceCurvePlot(ReferenceCurve? curve)
        {
            try
            {
                if (curve == null || curve.Samples.Count == 0)
                {
                    ReferencePlot.Clear();
                    return;
                }

                ExportChannel channel = State.DisplayChannel;
                var (positions, values) = GetPolarSeries(curve, channel);

                string format = curve.IsClosed ? Properties.Resources.Conoscope_CircleDistributionTitle : Properties.Resources.Conoscope_PolarDistributionTitle;
                string title = CompositeFormatCache.Format(format, curve.ReferenceValue.ToString("F2"), ConoscopeChannelDisplayFormatter.GetLabel(channel));
                string axisLabel = curve.IsClosed ? Properties.Resources.Conoscope_CircleAngleDegrees : Properties.Resources.Conoscope_AngleDegrees;
                ReferencePlot.SetSeries(new(channel, positions, values, title, axisLabel, curve.IsClosed,
                    ScaleMaximum: channel == currentReferenceScaleChannel ? currentReferenceScaleMaximum : 0));

                log.Info($"更新参考曲线: {curve}");
            }
            catch (Exception ex)
            {
                log.Error($"更新参考曲线失败: {ex.Message}", ex);
            }
        }

        private bool isUpdatingFocusCircleToolSelection;
        private bool isFocusCircleModeEnabled;
        private FocusCircleInteractionMode selectedFocusCircleTool = FocusCircleInteractionMode.Select;
        private int lastFocusPoiTemplateId = -1;
        private bool isUpdatingFocusPoiTemplateSelection;

        private void InitializeFocusPointTools()
        {
            SyncReferenceInteractionToggle();
            SetFocusCircleToolSelection(FocusCircleInteractionMode.Select);
            UpdateFocusCircleModeState();
            LoadFocusPoiTemplates();
            UpdateSelectedFocusPointInfo();
        }

        private void LoadFocusPoiTemplates(int preferredTemplateId = -1, bool applySelectedTemplate = true)
        {
            int templateId = preferredTemplateId > 0 ? preferredTemplateId : lastFocusPoiTemplateId;
            SetFocusPoiTemplateControlsEnabled(false);

            if (!FocusPoiTemplateRepository.IsAvailable || cbFocusPoiTemplate == null)
            {
                return;
            }

            ObservableCollection<TemplateModel<PoiParam>> templates = FocusPoiTemplateRepository.Load();

            isUpdatingFocusPoiTemplateSelection = true;
            try
            {
                cbFocusPoiTemplate.ItemsSource = templates;
                int selectedIndex = 0;
                if (templateId > 0)
                {
                    int matchedIndex = templates.Select((item, index) => new { item, index })
                        .FirstOrDefault(item => item.item.Value.Id == templateId)?.index ?? -1;
                    if (matchedIndex >= 0)
                    {
                        selectedIndex = matchedIndex;
                    }
                }

                cbFocusPoiTemplate.SelectedIndex = selectedIndex;
            }
            finally
            {
                isUpdatingFocusPoiTemplateSelection = false;
            }

            SetFocusPoiTemplateControlsEnabled(true);
            if (applySelectedTemplate && cbFocusPoiTemplate.SelectedValue is PoiParam poiParam && poiParam.Id != -1)
            {
                ApplyFocusPoiTemplate(poiParam);
            }
        }

        private void SetFocusPoiTemplateControlsEnabled(bool isEnabled)
        {
            if (cbFocusPoiTemplate != null)
            {
                cbFocusPoiTemplate.IsEnabled = isEnabled;
            }

            if (btnSaveFocusPoiTemplate != null)
            {
                btnSaveFocusPoiTemplate.IsEnabled = isEnabled;
            }

            if (btnManageFocusPoiTemplate != null)
            {
                btnManageFocusPoiTemplate.IsEnabled = isEnabled;
            }
        }

        private void cbFocusPoiTemplate_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isUpdatingFocusPoiTemplateSelection || cbFocusPoiTemplate.SelectedValue is not PoiParam poiParam)
            {
                return;
            }

            if (poiParam.Id == -1)
            {
                lastFocusPoiTemplateId = -1;
                ImageView.ClearFocusCircles();
                UpdateFocusCircleToolbarState();
                return;
            }

            lastFocusPoiTemplateId = poiParam.Id;
            ApplyFocusPoiTemplate(poiParam);
        }

        private void btnSaveFocusPoiTemplate_Click(object sender, RoutedEventArgs e)
        {
            if (ImageView.FocusCircles.Count == 0)
            {
                MessageBox.Show(Properties.Resources.MsgDrawFocusPointsFirst, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!TryGetFocusPoiTemplateForSave(out PoiParam? poiParam) || poiParam == null || !SaveFocusPoiTemplate(poiParam))
            {
                return;
            }

            lastFocusPoiTemplateId = poiParam.Id;
            LoadFocusPoiTemplates(poiParam.Id, applySelectedTemplate: false);
            MessageBox.Show(Conoscope.Core.CompositeFormatCache.Format(Properties.Resources.MsgFocusPoiTemplateSaved, poiParam.Name), Properties.Resources.TitleSuccess, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void btnManageFocusPoiTemplate_Click(object sender, RoutedEventArgs e)
        {
            int selectedIndex = cbFocusPoiTemplate.SelectedIndex > 0 ? cbFocusPoiTemplate.SelectedIndex - 1 : 0;
            PoiTemplateManagerWindow templateEditorWindow = new(new TemplatePoi(), selectedIndex)
            {
                Owner = Window.GetWindow(this),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            templateEditorWindow.ShowDialog();
            LoadFocusPoiTemplates(lastFocusPoiTemplateId, applySelectedTemplate: false);
        }

        private bool TryGetFocusPoiTemplateForSave(out PoiParam? poiParam)
        {
            poiParam = null;
            if (!FocusPoiTemplateRepository.IsAvailable)
            {
                MessageBox.Show(Properties.Resources.MsgFocusPoiTemplateSaveRequiresDatabase, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            string templateName = string.Format(Properties.Resources.Conoscope_FocusPointTemplateName, DateTime.Now.ToString("yyyyMMddHHmmss"));
            poiParam = FocusPoiTemplateRepository.GetOrCreate(cbFocusPoiTemplate.SelectedValue as PoiParam, templateName);
            if (poiParam != null)
            {
                return true;
            }

            MessageBox.Show(Properties.Resources.MsgFocusPoiTemplateCreateFailed, Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        private void ApplyFocusPoiTemplate(PoiParam poiParam)
        {
            if (poiParam.Id == -1)
            {
                return;
            }

            lastFocusPoiTemplateId = poiParam.Id;
            FocusPoiTemplateRepository.LoadDetails(poiParam);
            ImageView.ReplaceFocusCirclesFromPoiPoints(poiParam.PoiPoints);
            UpdateFocusCircleToolbarState();
        }

        private bool SaveFocusPoiTemplate(PoiParam poiParam)
        {
            if (ImageView.Source is BitmapSource bmp)
            {
                poiParam.Width = bmp.PixelWidth;
                poiParam.Height = bmp.PixelHeight;
            }
            else if (ImageView.Source != null)
            {
                poiParam.Width = (int)Math.Round(ImageView.Source.Width);
                poiParam.Height = (int)Math.Round(ImageView.Source.Height);
            }
            poiParam.PoiPoints.Clear();
            foreach (DVCircleText circle in ImageView.FocusCircles)
            {
                double radiusX = Math.Max(circle.Attribute.Radius, ConoscopeImageHost.MinimumFocusCircleRadius);
                double radiusY = Math.Max(circle.Attribute.RadiusY, ConoscopeImageHost.MinimumFocusCircleRadius);
                poiParam.PoiPoints.Add(new PoiPoint
                {
                    Id = 0,
                    Name = ResolveFocusCircleName(circle),
                    PointType = PoiShape.Circle,
                    PixX = circle.Attribute.Center.X,
                    PixY = circle.Attribute.Center.Y,
                    PixWidth = Math.Max(1, radiusX * 2),
                    PixHeight = Math.Max(1, radiusY * 2)
                });
            }
            try
            {
                if (!FocusPoiTemplateRepository.Save(poiParam))
                {
                    MessageBox.Show(Properties.Resources.MsgFocusPoiTemplateSaveFailedCheckLog, Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return false;
                }
            }
            catch (Exception ex)
            {
                log.Error("保存 Conoscope 关注点 POI 模板失败", ex);
                MessageBox.Show(Conoscope.Core.CompositeFormatCache.Format(Properties.Resources.MsgFocusPoiTemplateSaveFailedDetail, ex.Message), Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }

            return true;
        }

        private void SyncReferenceInteractionToggle()
        {
            bool isInteractionEnabled = !isFocusCircleModeEnabled;
            if (State.CoordinateAxis.IsInteractionEnabled != isInteractionEnabled)
            {
                State.CoordinateAxis.IsInteractionEnabled = isInteractionEnabled;
            }

            if (!isInteractionEnabled)
            {
                HideCoordinateDragOverlay();
            }
        }

        private void tglFocusCircleMode_Checked(object sender, RoutedEventArgs e)
        {
            isFocusCircleModeEnabled = true;
            UpdateFocusCircleModeState();
        }

        private void tglFocusCircleMode_Unchecked(object sender, RoutedEventArgs e)
        {
            isFocusCircleModeEnabled = false;
            UpdateFocusCircleModeState();
        }

        private void UpdateFocusCircleModeState()
        {
            if (ImageView == null)
            {
                return;
            }

            bool supportsFocusCircles = State.CoordinateSystem == ConoscopeCoordinateSystem.Polar;
            if (!supportsFocusCircles)
            {
                isFocusCircleModeEnabled = false;
            }

            SyncReferenceInteractionToggle();
            ImageView.InteractionMode = supportsFocusCircles && isFocusCircleModeEnabled
                ? selectedFocusCircleTool
                : FocusCircleInteractionMode.Browse;
            if (FocusToolbarPanel != null)
            {
                FocusToolbarPanel.IsEnabled = supportsFocusCircles;
                FocusToolbarPanel.ToolTip = supportsFocusCircles ? null : Properties.Resources.TipHorizontalVerticalFocusPointsUnsupported;
            }
            UpdateFocusCircleToolbarState();
            UpdatePanModeState();
        }

        private void UpdateFocusCircleToolbarState()
        {
            bool supportsFocusCircles = State.CoordinateSystem == ConoscopeCoordinateSystem.Polar;
            if (tglFocusCircleDrawTool != null)
            {
                tglFocusCircleDrawTool.IsEnabled = supportsFocusCircles && isFocusCircleModeEnabled;
            }

            if (tglFocusCircleSelectTool != null)
            {
                tglFocusCircleSelectTool.IsEnabled = supportsFocusCircles && isFocusCircleModeEnabled;
            }

            if (tglFocusCircleEraseTool != null)
            {
                tglFocusCircleEraseTool.IsEnabled = supportsFocusCircles && isFocusCircleModeEnabled;
            }

            bool hasFocusCircles = ImageView.FocusCircles.Count > 0;
            // Imported POI may draw an ellipse. The established ROI uses the horizontal radius.
            if (tbCircleSamplingNotice != null)
                tbCircleSamplingNotice.Visibility = ImageView.FocusCircles.Any(circle =>
                    circle.Attribute.RadiusY > 0 && Math.Abs(circle.Attribute.RadiusY - circle.Attribute.Radius) > 1e-6)
                    ? Visibility.Visible : Visibility.Collapsed;

            if (btnCalculateFocusCircles != null)
            {
                btnCalculateFocusCircles.IsEnabled = hasFocusCircles;
            }

            if (btnClearFocusCircles != null)
            {
                btnClearFocusCircles.IsEnabled = hasFocusCircles;
            }
        }

        private void SetFocusCircleToolSelection(FocusCircleInteractionMode toolKind)
        {
            if (isUpdatingFocusCircleToolSelection)
            {
                return;
            }

            selectedFocusCircleTool = toolKind == FocusCircleInteractionMode.Browse
                ? FocusCircleInteractionMode.Select
                : toolKind;
            isUpdatingFocusCircleToolSelection = true;
            try
            {
                if (tglFocusCircleDrawTool != null)
                {
                    tglFocusCircleDrawTool.IsChecked = selectedFocusCircleTool == FocusCircleInteractionMode.Draw;
                }

                if (tglFocusCircleSelectTool != null)
                {
                    tglFocusCircleSelectTool.IsChecked = selectedFocusCircleTool == FocusCircleInteractionMode.Select;
                }

                if (tglFocusCircleEraseTool != null)
                {
                    tglFocusCircleEraseTool.IsChecked = selectedFocusCircleTool == FocusCircleInteractionMode.Erase;
                }
            }
            finally
            {
                isUpdatingFocusCircleToolSelection = false;
            }
        }

        private void tglFocusCircleDrawTool_Checked(object sender, RoutedEventArgs e)
        {
            if (isUpdatingFocusCircleToolSelection)
            {
                return;
            }

            SetFocusCircleToolSelection(FocusCircleInteractionMode.Draw);
            UpdateFocusCircleModeState();
        }

        private void tglFocusCircleDrawTool_Unchecked(object sender, RoutedEventArgs e)
        {
            if (isUpdatingFocusCircleToolSelection)
            {
                return;
            }

            if (selectedFocusCircleTool == FocusCircleInteractionMode.Draw)
            {
                SetFocusCircleToolSelection(FocusCircleInteractionMode.Select);
            }

            UpdateFocusCircleModeState();
        }

        private void tglFocusCircleSelectTool_Checked(object sender, RoutedEventArgs e)
        {
            if (isUpdatingFocusCircleToolSelection)
            {
                return;
            }

            SetFocusCircleToolSelection(FocusCircleInteractionMode.Select);
            UpdateFocusCircleModeState();
        }

        private void tglFocusCircleSelectTool_Unchecked(object sender, RoutedEventArgs e)
        {
            if (isUpdatingFocusCircleToolSelection)
            {
                return;
            }

            UpdateFocusCircleModeState();
        }

        private void tglFocusCircleEraseTool_Checked(object sender, RoutedEventArgs e)
        {
            if (isUpdatingFocusCircleToolSelection)
            {
                return;
            }

            SetFocusCircleToolSelection(FocusCircleInteractionMode.Erase);
            UpdateFocusCircleModeState();
        }

        private void tglFocusCircleEraseTool_Unchecked(object sender, RoutedEventArgs e)
        {
            if (isUpdatingFocusCircleToolSelection)
            {
                return;
            }

            if (selectedFocusCircleTool == FocusCircleInteractionMode.Erase)
            {
                SetFocusCircleToolSelection(FocusCircleInteractionMode.Select);
            }

            UpdateFocusCircleModeState();
        }

        private void btnCalculateFocusCircles_Click(object sender, RoutedEventArgs e)
        {
            CalculateFocusPoints(ImageView.FocusCircles);
            UpdateFocusCircleToolbarState();
        }

        private void btnClearFocusCircles_Click(object sender, RoutedEventArgs e)
        {
            ImageView.ClearFocusCircles();
            UpdateFocusCircleToolbarState();
        }

        private void ImageView_FocusCircleCalculationRequested(object? sender, ConoscopeFocusCircleCalculationRequestedEventArgs e)
        {
            CalculateFocusPoints(e.Circles);
        }

        private void ImageView_FocusCircleEditRequested(object? sender, ConoscopeFocusCircleEditRequestedEventArgs e)
        {
            OpenFocusPointPolarEditor(e.Circle);
        }

        private void OpenFocusPointPolarEditor(DVCircleText circle)
        {
            FocusPointPolarEditModel editModel = new(
                circle,
                currentImageCenter,
                currentImageRadius,
                currentPixelsPerDegree,
                MaxAngle);

            PropertyEditorWindow editorWindow = new(editModel)
            {
                Owner = Window.GetWindow(this),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Title = Properties.Resources.TitleFocusPointPolarEditor
            };
            editorWindow.Submitted += (_, _) =>
            {
                editModel.ApplyTo(circle);
                ImageView.ConstrainFocusCircleToBoundary(circle);
                ImageView.RefreshFocusCircleSelection();
                UpdateSelectedFocusPointInfo();
            };
            editorWindow.ShowDialog();
        }

        private void UpdateSelectedFocusPointInfo()
        {
            if (tbSelectedFocusPointInfo == null || sepSelectedFocusPointInfo == null || ImageView == null)
            {
                return;
            }

            DVCircleText? circle = isFocusCircleModeEnabled ? null : ImageView.SelectedFocusCircle;
            if (circle == null)
            {
                tbSelectedFocusPointInfo.Text = string.Empty;
                tbSelectedFocusPointInfo.ToolTip = Properties.Resources.TipSelectedFocusPoint;
                tbSelectedFocusPointInfo.Visibility = Visibility.Collapsed;
                sepSelectedFocusPointInfo.Visibility = Visibility.Collapsed;
                return;
            }

            string text = BuildSelectedFocusPointInfo(circle, includeMeasurement: true);
            tbSelectedFocusPointInfo.Text = text;
            tbSelectedFocusPointInfo.ToolTip = text;
            tbSelectedFocusPointInfo.Visibility = Visibility.Visible;
            sepSelectedFocusPointInfo.Visibility = Visibility.Visible;
        }

        private FocusPointSampler CreateFocusPointSampler() => new(
            FileName, XMat, YMat, ZMat, currentBitmapSource?.PixelWidth ?? 0, currentBitmapSource?.PixelHeight ?? 0,
            currentImageCenter, currentImageRadius, currentPixelsPerDegree, MaxAngle);

        private static FocusPointRegion ToFocusRegion(DVCircleText circle) => new(
            ResolveFocusCircleName(circle), circle.Attribute.Center, Math.Max(circle.Attribute.Radius, ConoscopeImageHost.MinimumFocusCircleRadius));

        private string BuildSelectedFocusPointInfo(DVCircleText circle, bool includeMeasurement)
        {
            var sampler = CreateFocusPointSampler();
            var region = ToFocusRegion(circle);
            var angles = sampler.GetAngles(region);
            string info = string.Format(Properties.Resources.Conoscope_FocusPointInfo, region.Name, angles.Azimuth, angles.Polar, region.RadiusPixels, angles.Radius);
            if (includeMeasurement && sampler.TryAverage(region, out var average, out int sampleCount))
                info += $"  N {sampleCount}  Y {average.Y:F3}";

            return info;
        }

        public bool TryGetFocusPointMeasurementCapture(string slotName, out MeasurementCapture capture, out string? errorMessage)
            => CreateFocusPointSampler().TryCapture(slotName, ImageView.FocusCircles.Select(ToFocusRegion), out capture, out errorMessage);

        private void CalculateFocusPoints(IReadOnlyList<DVCircleText> circles)
        {
            var sampler = CreateFocusPointSampler();
            if (!sampler.IsReady)
            {
                MessageBox.Show(Properties.Resources.MsgFocusPointNotReady, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (circles.Count == 0)
            {
                MessageBox.Show(Properties.Resources.MsgDrawFocusPointsFirst, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            ObservableCollection<PoiResultCIExyuvData> results = new();
            List<string> failedCircles = new();

            foreach (DVCircleText circle in circles.Where(static item => item != null).Distinct())
            {
                if (!sampler.TryMeasure(ToFocusRegion(circle), out var point, out int sampleCount, out string? errorMessage))
                {
                    if (!string.IsNullOrWhiteSpace(errorMessage)) failedCircles.Add(errorMessage);
                    continue;
                }

                PoiResultCIExyuvData result = CreateFocusPointResult(circle, point);
                results.Add(result);
                string yuv = CompositeFormatCache.Format(Properties.Resources.FocusPointYUV, result.Y.ToString("F3"), result.u.ToString("F4"), result.v.ToString("F4"));
                circle.Attribute.Msg = $"{yuv}  R:{point.RadiusDegrees:F2}°  N:{sampleCount}";
            }

            if (results.Count == 0)
            {
                string message = failedCircles.Count > 0 ? string.Join(Environment.NewLine, failedCircles) : Properties.Resources.MsgNoFocusPointPixelsCalc;
                MessageBox.Show(message, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            WindowCVCIE cieResultWindow = new(results)
            {
                Owner = Window.GetWindow(this)
            };
            cieResultWindow.Show();
            cieResultWindow.Activate();

            if (failedCircles.Count > 0)
            {
                MessageBox.Show(string.Join(Environment.NewLine, failedCircles), Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Information);
            }

            UpdateFocusCircleToolbarState();
            UpdateSelectedFocusPointInfo();
        }

        private static PoiResultCIExyuvData CreateFocusPointResult(DVCircleText circle, MeasurementPoint point)
        {
            ImageMeasurement measurement = point.Measurement;
            ConoscopeChromaticity chromaticity = measurement.Chromaticity;
            double dominantWave = ColorimetryHelper.CalculateDominantWavelength(chromaticity.x, chromaticity.y);
            return new PoiResultCIExyuvData
            {
                Point = new PoiPoint
                {
                    Name = point.Name,
                    PixelX = (int)Math.Round(circle.Attribute.Center.X),
                    PixelY = (int)Math.Round(circle.Attribute.Center.Y),
                    PointType = PoiShape.Circle,
                    Width = (int)Math.Round(circle.Attribute.Radius * 2),
                    Height = (int)Math.Round(circle.Attribute.RadiusY * 2)
                },
                X = measurement.X,
                Y = measurement.Y,
                Z = measurement.Z,
                x = chromaticity.x,
                y = chromaticity.y,
                u = chromaticity.u,
                v = chromaticity.v,
                CCT = chromaticity.Cct,
                Wave = double.IsFinite(dominantWave) && dominantWave >= 0 ? dominantWave : 0
            };
        }

        private static string ResolveFocusCircleName(DVCircleText circle)
        {
            return FocusPointMeasurementService.ResolveFocusCircleName(circle.Attribute.Text, circle.Attribute.Id);
        }

        public sealed class FocusPointPolarEditModel : ViewModelBase
        {
            private readonly Point imageCenter;
            private readonly double imageRadius;
            private readonly double pixelsPerDegree;
            private readonly double maxAngle;
            private string name;
            private double azimuthDegrees;
            private double polarDegrees;
            private double distancePixels;
            private double radiusPixels;
            private double radiusDegrees;

            public FocusPointPolarEditModel(
                DVCircleText circle,
                Point imageCenter,
                double imageRadius,
                double pixelsPerDegree,
                double maxAngle)
            {
                ArgumentNullException.ThrowIfNull(circle);

                this.imageCenter = imageCenter;
                this.imageRadius = Math.Max(0, imageRadius);
                this.pixelsPerDegree = Math.Max(0, pixelsPerDegree);
                this.maxAngle = Math.Max(0, maxAngle);

                name = ResolveFocusCircleName(circle);
                Point center = circle.Attribute.Center;
                azimuthDegrees = FocusPointMeasurementService.GetFullAzimuthAngle(center, imageCenter);
                polarDegrees = FocusPointMeasurementService.GetPolarRadiusAngle(center, imageCenter, this.imageRadius, this.maxAngle);
                distancePixels = (center - imageCenter).Length;
                radiusPixels = Math.Max(circle.Attribute.Radius, ConoscopeImageHost.MinimumFocusCircleRadius);
                radiusDegrees = FocusPointMeasurementService.GetFocusCircleRadiusAngle(radiusPixels, this.pixelsPerDegree, this.imageRadius, this.maxAngle);
            }

            [Display(Name = "Con_FP_Name", GroupName = "Con_Category_FocusPoint", ResourceType = typeof(Properties.Resources))]
            public string Name
            {
                get => name;
                set
                {
                    string newValue = value ?? string.Empty;
                    if (name == newValue) return;
                    name = newValue;
                    OnPropertyChanged();
                }
            }

            [Display(Name = "Con_FP_Azimuth", GroupName = "Con_Category_Position", ResourceType = typeof(Properties.Resources))]
            public double AzimuthDegrees
            {
                get => azimuthDegrees;
                set
                {
                    double normalized = FocusPointMeasurementService.NormalizeFullAzimuthAngle(value);
                    if (AreClose(azimuthDegrees, normalized)) return;
                    azimuthDegrees = normalized;
                    OnPropertyChanged();
                }
            }

            [Display(Name = "Con_FP_Polar", GroupName = "Con_Category_Position", ResourceType = typeof(Properties.Resources))]
            public double PolarDegrees
            {
                get => polarDegrees;
                set
                {
                    double clamped = Math.Max(0, Math.Min(value, maxAngle));
                    if (AreClose(polarDegrees, clamped)) return;
                    polarDegrees = clamped;
                    distancePixels = PolarDegreesToPixels(clamped, pixelsPerDegree, imageRadius, maxAngle);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(DistancePixels));
                }
            }

            [Display(Name = "Con_FP_Distance", GroupName = "Con_Category_Position", ResourceType = typeof(Properties.Resources))]
            public double DistancePixels
            {
                get => distancePixels;
                set
                {
                    double clamped = imageRadius > 0 ? Math.Max(0, Math.Min(value, imageRadius)) : Math.Max(0, value);
                    if (AreClose(distancePixels, clamped)) return;
                    distancePixels = clamped;
                    polarDegrees = PixelsToPolarDegrees(clamped, pixelsPerDegree, imageRadius, maxAngle);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(PolarDegrees));
                }
            }

            [Display(Name = "Con_FP_RadiusPx", GroupName = "Con_Category_Size", ResourceType = typeof(Properties.Resources))]
            public double RadiusPixels
            {
                get => radiusPixels;
                set
                {
                    double clamped = Math.Max(value, ConoscopeImageHost.MinimumFocusCircleRadius);
                    if (AreClose(radiusPixels, clamped)) return;
                    radiusPixels = clamped;
                    radiusDegrees = RadiusPixelsToDegrees(clamped, pixelsPerDegree, imageRadius, maxAngle);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(RadiusDegrees));
                }
            }

            [Display(Name = "Con_FP_RadiusDeg", GroupName = "Con_Category_Size", ResourceType = typeof(Properties.Resources))]
            public double RadiusDegrees
            {
                get => radiusDegrees;
                set
                {
                    double clamped = Math.Max(0, Math.Min(value, maxAngle));
                    if (AreClose(radiusDegrees, clamped)) return;
                    radiusDegrees = clamped;
                    radiusPixels = RadiusDegreesToPixels(clamped, pixelsPerDegree, imageRadius, maxAngle, ConoscopeImageHost.MinimumFocusCircleRadius);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(RadiusPixels));
                }
            }

            public void ApplyTo(DVCircleText circle)
            {
                ArgumentNullException.ThrowIfNull(circle);

                circle.Attribute.Text = name;
                circle.Attribute.Center = FocusPointMeasurementService.CreatePointFromPolar(
                    azimuthDegrees,
                    distancePixels,
                    imageCenter);
                circle.Attribute.Radius = radiusPixels;
                circle.Attribute.RadiusY = radiusPixels;
            }

            private static bool AreClose(double left, double right)
            {
                return Math.Abs(left - right) < 0.000001;
            }

            private static double PolarDegreesToPixels(double angle, double pixelsPerDegree, double imageRadius, double maxAngle)
            {
                double clamped = Math.Max(0, Math.Min(angle, maxAngle));
                if (pixelsPerDegree > double.Epsilon) return clamped * pixelsPerDegree;
                if (imageRadius > 0 && maxAngle > double.Epsilon) return clamped / maxAngle * imageRadius;
                return 0;
            }

            private static double PixelsToPolarDegrees(double distance, double pixelsPerDegree, double imageRadius, double maxAngle)
            {
                distance = Math.Max(0, distance);
                if (pixelsPerDegree > double.Epsilon) return Math.Max(0, Math.Min(distance / pixelsPerDegree, maxAngle));
                if (imageRadius > 0) return Math.Max(0, Math.Min(distance / imageRadius * maxAngle, maxAngle));
                return 0;
            }

            private static double RadiusPixelsToDegrees(double radius, double pixelsPerDegree, double imageRadius, double maxAngle)
            {
                if (pixelsPerDegree > double.Epsilon) return Math.Max(0, radius / pixelsPerDegree);
                if (imageRadius > 0) return Math.Max(0, Math.Min(radius / imageRadius * maxAngle, maxAngle));
                return 0;
            }

            private static double RadiusDegreesToPixels(double angle, double pixelsPerDegree, double imageRadius, double maxAngle, double minimumRadius)
            {
                angle = Math.Max(0, angle);
                if (pixelsPerDegree > double.Epsilon) return Math.Max(minimumRadius, angle * pixelsPerDegree);
                if (imageRadius > 0 && maxAngle > double.Epsilon) return Math.Max(minimumRadius, angle / maxAngle * imageRadius);
                return minimumRadius;
            }
        }

        public async void ExportAngleMode()
        {
            try
            {
                if (!TryPrepareSimpleExport(out ExportChannel channel, out string? filePath, "DiameterLine_Export_"))
                {
                    return;
                }

                int digits = ConoscopeManager.Instance.Config.ExportDecimalPlaces;
                await RunExportJobsAsync(new[] { new ConoscopeExportJob(filePath!, (path, context) => ConoscopeExportService.ExportAngleModeToCsv(path, channel, context, digits)) });
            }
            catch (Exception ex)
            {
                log.Error($"方位角模式导出失败: {ex.Message}", ex);
                MessageBox.Show(CompositeFormatCache.Format(Properties.Resources.MsgAzimuthExportFailed, ex.Message), Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        public async void ExportCircleMode()
        {
            try
            {
                if (!TryPrepareSimpleExport(out ExportChannel channel, out string? filePath, "RCircle_Export_", ConoscopeConfig.CurrentModel.ToString()))
                {
                    return;
                }

                int digits = ConoscopeManager.Instance.Config.ExportDecimalPlaces;
                await RunExportJobsAsync(new[] { new ConoscopeExportJob(filePath!, (path, context) => ConoscopeExportService.ExportCircleModeToCsv(path, channel, context, digits)) });
            }
            catch (Exception ex)
            {
                log.Error($"极角模式导出失败: {ex.Message}", ex);
                MessageBox.Show(CompositeFormatCache.Format(Properties.Resources.MsgPolarExportFailed, ex.Message), Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private bool TryPrepareSimpleExport(out ExportChannel channel, out string? filePath, string filePrefix, string? suffix = null)
        {
            channel = default;
            filePath = null;

            if (currentBitmapSource == null)
            {
                MessageBox.Show(Properties.Resources.MsgLoadImageFirst, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            channel = State.DisplayChannel;
            if (!EnsureExportChannelReady(channel))
            {
                return false;
            }

            string suffixPart = string.IsNullOrEmpty(suffix) ? "" : $"{suffix}_";
            string fileName = $"{filePrefix}{channel}_{suffixPart}{DateTime.Now:yyyyMMdd_HHmmss}.csv";
            filePath = TrySelectCsvSavePath(fileName);
            return filePath != null && EnsureExportChannelReady(channel);
        }

        private bool EnsureExportChannelReady(ExportChannel channel)
        {
            return EnsureChannelReady(channel, Properties.Resources.TitleHint);
        }

        private bool EnsureChannelReady(ExportChannel channel, string title)
        {
            string? error = GetChannelNotReadyReason(channel);
            if (error == null)
            {
                return true;
            }

            MessageBox.Show(error, title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        private string? GetChannelNotReadyReason(ExportChannel channel) => BorrowChannels(channel).GetUnavailableReason(channel);

        private string? TrySelectCsvSavePath(string defaultFileName)
        {
            SaveFileDialog saveFileDialog = new SaveFileDialog
            {
                Filter = Properties.Resources.LabelSaveFilterCsv,
                DefaultExt = "csv",
                FileName = defaultFileName,
                RestoreDirectory = true
            };

            return saveFileDialog.ShowDialog() == true ? saveFileDialog.FileName : null;
        }

        private ConoscopeSourceGeometry GetSourceGeometry()
        {
            if (YMat == null) throw new InvalidOperationException(Properties.Resources.MsgLoadImageFirst);
            double scale = sourcePixelsPerDegree > 0 ? sourcePixelsPerDegree : CurrentModelProfile.GetConoscopeCoefficient(YMat.Width, YMat.Height);
            return new(ConoscopeConfig.CurrentModel.ToString(), sourceImageCenter, MaxAngle, scale);
        }

        private async Task RunExportJobsAsync(IReadOnlyList<ConoscopeExportJob> jobs)
        {
            ConoscopeExportSource source = new(GetSourceGeometry(), BorrowChannels());
            Exception? error = await ConoscopeExportProgressWindow.ExecuteAsync(source, jobs, Window.GetWindow(this));
            if (error != null) log.Error("CSV export failed", error);
        }

        internal ConoscopeExportContext CreateExportContext() =>
            ConoscopeExportSource.CreateBorrowedContext(GetSourceGeometry(), BorrowChannels());

        public async void AdvancedExport()
        {
            try
            {
                if (currentBitmapSource == null)
                {
                    MessageBox.Show(Properties.Resources.MsgLoadImageFirst, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                ConoscopeConfig config = ConoscopeManager.Instance.Config;
                AdvancedExportDialog dialog = new AdvancedExportDialog(config.AdvancedExport, config.ExportDecimalPlaces) { Owner = Window.GetWindow(this), ExportMaxAngle = MaxAngle };
                if (dialog.ShowDialog() == true)
                {
                    AdvancedExportSettings settings = dialog.Settings;
                    SaveAdvancedExportSettings(settings);

                    if (!settings.Channels.All(EnsureExportChannelReady))
                    {
                        return;
                    }

                    await PerformAdvancedExportAsync(settings);
                }
            }
            catch (Exception ex)
            {
                log.Error($"高级导出失败: {ex.Message}", ex);
                MessageBox.Show(CompositeFormatCache.Format(Properties.Resources.MsgAdvancedExportFailed, ex.Message), Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static void SaveAdvancedExportSettings(AdvancedExportSettings settings)
        {
            ConoscopeConfig config = ConoscopeManager.Instance.Config;
            config.AdvancedExport = settings;

            try
            {
                ConfigService.Instance.Save<ConoscopeConfig>();
            }
            catch (Exception ex)
            {
                log.Warn($"保存高级导出配置失败: {ex.Message}");
            }
        }

        private async Task PerformAdvancedExportAsync(AdvancedExportSettings settings)
        {
            using System.Windows.Forms.FolderBrowserDialog folderDialog = new()
            {
                Description = Properties.Resources.MsgSelectExportFolder, ShowNewFolderButton = true
            };
            if (folderDialog.ShowDialog() != System.Windows.Forms.DialogResult.OK || !settings.Channels.All(EnsureExportChannelReady)) return;
            string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string model = ConoscopeConfig.CurrentModel.ToString();
            List<ConoscopeExportJob> jobs = new();
            foreach (ExportChannel channel in settings.Channels)
            {
                if (settings.ExportAzimuth)
                    jobs.Add(new(Path.Combine(folderDialog.SelectedPath, $"{settings.FilePrefix}_Azimuth_{channel}_{timestamp}.csv"),
                        (path, context) => ConoscopeExportService.ExportAzimuthWithStep(path, channel, context, settings.AzimuthStep, settings.RadialStep, settings.DecimalPlaces)));
                if (settings.ExportPolar)
                    jobs.Add(new(Path.Combine(folderDialog.SelectedPath, $"{settings.FilePrefix}_Polar_{channel}_{model}_{timestamp}.csv"),
                        (path, context) => ConoscopeExportService.ExportPolarWithStep(path, channel, context, settings.PolarStep, settings.CircumferentialStep, settings.DecimalPlaces)));
                if (settings.EnableCrossSection)
                {
                    bool azimuth = settings.CrossSectionType == CrossSectionType.Azimuth;
                    string sectionType = azimuth ? "Azimuth" : "Polar";
                    ConoscopeCrossSectionExportOptions options = new()
                    {
                        StepDegrees = azimuth ? settings.RadialStep : settings.CircumferentialStep,
                        IncludeMetadata = true, DecimalPlaces = settings.DecimalPlaces
                    };
                    string angle = settings.CrossSectionAngle.ToString(CultureInfo.InvariantCulture);
                    jobs.Add(new(Path.Combine(folderDialog.SelectedPath, $"{settings.FilePrefix}_CrossSection_{sectionType}_{angle}deg_{channel}_{timestamp}.csv"),
                        (path, context) =>
                        {
                            if (azimuth) ConoscopeExportService.ExportAzimuthCrossSection(path, channel, context, settings.CrossSectionAngle, options);
                            else ConoscopeExportService.ExportPolarCrossSection(path, channel, context, settings.CrossSectionAngle, options);
                        }));
                }
            }
            await RunExportJobsAsync(jobs);
        }

        private void btnExportCurrentReference_Click(object sender, RoutedEventArgs e)
        {
            if (IsHorizontalVerticalReference)
            {
                ExportCurrentHorizontalVerticalReference();
            }
            else if (State.CoordinateAxis.ReferenceMode == ConoscopeCoordinateReferenceMode.AzimuthLine)
            {
                btnExportCurrentAzimuth_Click(sender, e);
            }
            else
            {
                btnExportCurrentPolar_Click(sender, e);
            }
        }

        private ConoscopeCrossSectionExportOptions? ShowCurrentCurveExportDialog()
        {
            ConoscopeConfig exportConfig = ConoscopeManager.Instance.Config;
            ConoscopeCrossSectionExportOptions currentOptions = new ConoscopeCrossSectionExportOptions
            {
                StepDegrees = exportConfig.CurrentCurveExportStepDegrees,
                IncludeMetadata = exportConfig.CurrentCurveExportIncludeMetadata,
                DecimalPlaces = exportConfig.ExportDecimalPlaces
            };

            CurrentCurveExportDialog dialog = new CurrentCurveExportDialog(currentOptions)
            {
                Owner = Window.GetWindow(this)
            };

            return dialog.ShowDialog() == true ? dialog.ExportOptions : null;
        }

        private void btnExportCurrentAzimuth_Click(object sender, RoutedEventArgs e)
        {
            if (selectedPolarLine == null)
            {
                MessageBox.Show(Properties.Resources.MsgSelectAzimuthFirst, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            TryExportCurrentCrossSection(
                "Azimuth",
                selectedPolarLine.Angle,
                ConoscopeExportService.ExportAzimuthCrossSection);
        }

        private void btnExportCurrentPolar_Click(object sender, RoutedEventArgs e)
        {
            if (selectedCircleLine == null)
            {
                MessageBox.Show(Properties.Resources.MsgSelectPolarFirst, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            TryExportCurrentCrossSection(
                "Polar",
                selectedCircleLine.RadiusAngle,
                ConoscopeExportService.ExportPolarCrossSection);
        }

        private void TryExportCurrentCrossSection(
            string sectionLabel,
            double angle,
            Action<string, ExportChannel, ConoscopeExportContext, double, ConoscopeCrossSectionExportOptions> exportAction)
        {
            try
            {
                if (YMat == null)
                {
                    MessageBox.Show(Properties.Resources.MsgLoadImageFirst, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                ExportChannel channel = State.DisplayChannel;
                if (!EnsureExportChannelReady(channel))
                {
                    return;
                }

                ConoscopeCrossSectionExportOptions? exportOptions = ShowCurrentCurveExportDialog();
                if (exportOptions == null)
                {
                    return;
                }

                string? filePath = TrySelectCsvSavePath($"{sectionLabel}_{angle}deg_{channel}_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
                if (filePath == null || !EnsureExportChannelReady(channel))
                {
                    return;
                }

                exportAction(filePath, channel, CreateExportContext(), angle, exportOptions);

                ConoscopeConfig exportConfig = ConoscopeManager.Instance.Config;
                exportConfig.CurrentCurveExportStepDegrees = exportOptions.StepDegrees;
                exportConfig.CurrentCurveExportIncludeMetadata = exportOptions.IncludeMetadata;
                exportConfig.ExportDecimalPlaces = exportOptions.DecimalPlaces;
                try
                {
                    ConfigService.Instance.Save<ConoscopeConfig>();
                }
                catch (Exception ex)
                {
                    log.Warn($"保存当前曲线导出选项失败: {ex.Message}");
                }

                log.Info($"{sectionLabel}截面导出成功: {filePath}");
            }
            catch (Exception ex)
            {
                log.Error($"{sectionLabel}截面导出失败: {ex.Message}", ex);
                MessageBox.Show(CompositeFormatCache.Format(Properties.Resources.MsgExportFailed, ex.Message), Properties.Resources.TitleError, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        internal bool HasActiveViewState => State.HasDisplayData;
        internal bool CanUseDerivedChannels => State.CanUseDerivedChannels;
        internal bool CanUseContrastChannel => State.CanUseContrastChannel;

        internal void SetDisplayChannel(ExportChannel channel)
        {
            ExportChannel previousChannel = State.DisplayChannel;
            if (previousChannel == channel)
            {
                return;
            }

            if (!EnsureChannelReady(channel, Properties.Resources.TitleHint))
            {
                State.RefreshDisplayChannelBinding();
                return;
            }

            State.DisplayChannel = channel;
            try
            {
                RefreshDisplayedImage();
                UpdateReferencePlot();
            }
            catch (Exception ex)
            {
                State.DisplayChannel = previousChannel;
                RestoreDisplayAfterRejectedStateChange();
                log.Error($"刷新显示通道失败: {ex.Message}", ex);
                MessageBox.Show(ex.Message, Properties.Resources.TitleHint, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void RestoreDisplayAfterRejectedStateChange()
        {
            try
            {
                RefreshDisplayedImage();
                UpdateReferencePlot();
            }
            catch (Exception ex)
            {
                log.Warn($"回滚显示状态后重新渲染失败: {ex.Message}", ex);
            }
        }

        internal void SetReferenceMode(ConoscopeCoordinateReferenceMode mode)
        {
            if (!Enum.IsDefined(mode) || (State.CoordinateSystem == ConoscopeCoordinateSystem.Polar
                && mode is ConoscopeCoordinateReferenceMode.FixedHorizontal or ConoscopeCoordinateReferenceMode.FixedVertical)) return;
            ConoscopeCoordinateAxisParam axisParam = State.CoordinateAxis;
            if (axisParam.ReferenceMode == mode)
            {
                return;
            }

            axisParam.ReferenceMode = mode;
            if (coordinateAxisController == null)
            {
                NotifyReferenceStateChanged();
                ApplyCoordinateAxisReference();
            }
        }

        internal void SetContrastImageKind(ContrastReferenceKind kind)
        {
            ApplyContrastImageKind(kind, refreshDisplay: true);
        }

        internal void SaveColorDifferenceReference()
        {
            SaveCurrentAsGlobalColorDifferenceReference();
        }

        internal void SetReferenceValue(double value)
        {
            if (!double.IsFinite(value)) return;
            ConoscopeCoordinateAxisParam axisParam = State.CoordinateAxis;
            if (axisParam.ReferenceMode == ConoscopeCoordinateReferenceMode.FixedHorizontal)
            {
                axisParam.ReferenceHorizontalAngle = Math.Clamp(value, -MaxAngle, MaxAngle);
            }
            else if (axisParam.ReferenceMode == ConoscopeCoordinateReferenceMode.FixedVertical)
            {
                axisParam.ReferenceVerticalAngle = Math.Clamp(value, -MaxAngle, MaxAngle);
            }
            else if (axisParam.ReferenceMode == ConoscopeCoordinateReferenceMode.AzimuthLine)
            {
                axisParam.ReferenceAngle = ConoscopeCoordinateAxisParam.NormalizeAzimuthAngle(value);
            }
            else
            {
                axisParam.ReferenceRadiusAngle = Math.Max(0, Math.Min(value, MaxAngle));
            }

            if (coordinateAxisController == null)
            {
                NotifyReferenceStateChanged();
                ApplyCoordinateAxisReference();
            }
        }

        private const double LiveCrossSectionStep = 0.1;
        private IReadOnlyList<ConoscopeHorizontalVerticalSample> horizontalVerticalReferenceSamples = Array.Empty<ConoscopeHorizontalVerticalSample>();
        private ConoscopeCurveSnapshotWindow? snapshotWindow;
        internal Action<ConoscopeCurveSnapshot?>? SnapshotRequested { get; set; }
        private int snapshotNumber;

        private bool IsHorizontalVerticalReference => State.CoordinateAxis.ReferenceMode is
            ConoscopeCoordinateReferenceMode.FixedHorizontal or ConoscopeCoordinateReferenceMode.FixedVertical;
        private ConoscopeFixedAxis FixedAxis => State.CoordinateAxis.ReferenceMode == ConoscopeCoordinateReferenceMode.FixedHorizontal
            ? ConoscopeFixedAxis.Horizontal : ConoscopeFixedAxis.Vertical;
        private double FixedAngle => FixedAxis == ConoscopeFixedAxis.Horizontal
            ? State.CoordinateAxis.ReferenceHorizontalAngle : State.CoordinateAxis.ReferenceVerticalAngle;
        private string VariableAxisLabel => FixedAxis == ConoscopeFixedAxis.Horizontal ? "V (°)" : "H (°)";

        private void UpdateHorizontalVerticalReference()
        {
            horizontalVerticalReferenceSamples = YMat != null && ConoscopeHorizontalVerticalProjection.IsProjectedCoordinateSystem(State.CoordinateSystem)
                ? ConoscopeHorizontalVerticalCrossSection.Sample(CreateExportContext(), State.CoordinateSystem, FixedAxis, FixedAngle, LiveCrossSectionStep)
                : Array.Empty<ConoscopeHorizontalVerticalSample>();
            UpdateReferencePlotHeader();
            UpdateHorizontalVerticalReferencePlot();
        }

        private void UpdateHorizontalVerticalReferencePlot()
        {
            ExportChannel channel = State.DisplayChannel;
            var (positions, values) = GetHorizontalVerticalSeries(channel);
            string title = $"{GetCoordinateSystemDisplayName(State.CoordinateSystem)} · {GetReferenceValueText(State.CoordinateAxis.ReferenceMode, 0, 0)}";
            ReferencePlot.SetSeries(new(channel, positions, values, title, VariableAxisLabel, CrossSectionLimit: MaxAngle));
        }

        private (double[] Positions, double[] Values) GetHorizontalVerticalSeries(ExportChannel channel)
        {
            var channels = BorrowChannels(channel);
            var samples = horizontalVerticalReferenceSamples;
            var positions = new double[samples.Count];
            var values = new double[samples.Count];
            for (int i = 0; i < samples.Count; i++)
            {
                positions[i] = samples[i].PositionDegrees;
                values[i] = ConoscopeHorizontalVerticalCrossSection.GetValue(samples[i], channel, channels);
            }
            return (positions, values);
        }

        private string GetCurveMetadata()
        {
            ConoscopeUvReference? uv = ResolvePointReference();
            return FormattableString.Invariant($"{document.DescribeSource(GetSourceGeometry())}; ColorDifferenceReference={State.ColorDifferenceReferenceMode}; ReferenceUV=({uv?.U:R},{uv?.V:R}); ColorReferenceSource={Path.GetFileName(GlobalReferences.ColorDifferenceReferenceFileName)}; ContrastKind={GetRequiredContrastReferenceKind()}; ContrastSource={Path.GetFileName(GlobalReferences.GetContrastReferenceFileName(GetRequiredContrastReferenceKind()))}");
        }

        internal ConoscopeCurveSnapshot? CreateCurrentCurveSnapshot()
        {
            if (YMat == null) return null;
            ExportChannel channel = State.DisplayChannel;
            double[] positions, values;
            string axisLabel, axisKey, sampling;
            if (IsHorizontalVerticalReference)
            {
                (positions, values) = GetHorizontalVerticalSeries(channel);
                axisLabel = VariableAxisLabel;
                axisKey = $"{State.CoordinateSystem}:{(FixedAxis == ConoscopeFixedAxis.Horizontal ? "V" : "H")}-degrees";
                sampling = "SourceXYZ=Bilinear; ReferenceImages=Bilinear; DerivedChannels=AfterInterpolation; StepDegrees=0.1; Invalid=NaN";
            }
            else
            {
                ReferenceCurve? curve = State.CoordinateAxis.ReferenceMode == ConoscopeCoordinateReferenceMode.AzimuthLine ? selectedPolarLine : selectedCircleLine;
                if (curve == null) return null;
                (positions, values) = GetPolarSeries(curve, channel);
                axisLabel = curve.IsClosed ? Properties.Resources.Conoscope_CircleAngleDegrees : Properties.Resources.Conoscope_AngleDegrees;
                axisKey = curve.IsClosed ? "polar-circumference-angle" : "polar-diameter-angle";
                sampling = "SourceXYZ=LegacyNearestPixel; Samples=CapturedLiveCurve; ReferenceCoordinates=SourcePolar";
            }
            if (positions.Length == 0 || !values.Any(double.IsFinite)) return null;
            string reference = $"{ConoscopeReferencePlotPanel.GetModeLabel(State.CoordinateAxis.ReferenceMode)} {GetReferenceValueText(State.CoordinateAxis.ReferenceMode, State.CoordinateAxis.ReferenceAngle, State.CoordinateAxis.ReferenceRadiusAngle)}";
            return new ConoscopeCurveSnapshot($"{reference} · {++snapshotNumber}", Path.GetFileName(FileName),
                ConoscopeConfig.CurrentModel.ToString(), GetCoordinateSystemDisplayName(State.CoordinateSystem), reference,
                axisLabel, ConoscopeChannelDisplayFormatter.GetLabel(channel), ConoscopeColorimetry.GetCurveUnit(channel), positions, values, DateTimeOffset.UtcNow, FileName,
                $"{sampling}; {GetCurveMetadata()}", axisKey);
        }

        internal Task<IReadOnlyList<ConoscopeCurveSnapshot>> CreateAngularSnapshotsAsync(CancellationToken cancellationToken,
            ConoscopeAngularAnalysisOptions? options = null)
        {
            Dispatcher.VerifyAccess();
            ObjectDisposedException.ThrowIf(disposed, this);
            return ConoscopeAngularSnapshots.CreateAsync(document, GetSourceGeometry(), options ?? new(), cancellationToken);
        }

        private void ShowSnapshotWindow()
        {
            if (SnapshotRequested != null)
            {
                SnapshotRequested(null);
                return;
            }
            if (snapshotWindow == null)
            {
                snapshotWindow = new ConoscopeCurveSnapshotWindow { Owner = Window.GetWindow(this), KeepSessionOnClose = true };
                snapshotWindow.Closed += (_, _) => snapshotWindow = null;
            }
            snapshotWindow.Show();
            snapshotWindow.Activate();
        }

        private void btnShowSnapshots_Click(object sender, RoutedEventArgs e) => ShowSnapshotWindow();

        private void btnCaptureCurve_Click(object sender, RoutedEventArgs e)
        {
            if (!EnsureExportChannelReady(State.DisplayChannel)) return;
            ConoscopeCurveSnapshot? snapshot = CreateCurrentCurveSnapshot();
            if (snapshot == null)
            {
                MessageBox.Show(Properties.Resources.MsgNoValidCurve, Properties.Resources.TitleCurveSnapshots, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (SnapshotRequested != null) SnapshotRequested(snapshot);
            else
            {
                ShowSnapshotWindow();
                snapshotWindow!.AddSnapshot(snapshot);
            }
        }

        private void ExportCurrentHorizontalVerticalReference()
        {
            var axis = FixedAxis;
            var system = State.CoordinateSystem;
            TryExportCurrentCrossSection(axis == ConoscopeFixedAxis.Horizontal ? "FixedH" : "FixedV", FixedAngle,
                (path, channel, context, angle, options) => ConoscopeExportService.ExportHorizontalVerticalCrossSection(
                    path, channel, context, system, axis, angle, options, Path.GetFileName(FileName),
                    options.IncludeMetadata ? GetCurveMetadata() : string.Empty));
        }
    }
}
