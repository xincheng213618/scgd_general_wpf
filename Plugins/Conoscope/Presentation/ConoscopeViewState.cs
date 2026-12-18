using ColorVision.Common.MVVM;
using ColorVision.Core;
using Conoscope.Core;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Conoscope;

/// <summary>
/// Per-document display, processing, reference and channel availability state.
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
    private bool canMeasureFocusPoints;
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
    public bool CanMeasureFocusPoints { get => canMeasureFocusPoints; set => Set(ref canMeasureFocusPoints, value); }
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
