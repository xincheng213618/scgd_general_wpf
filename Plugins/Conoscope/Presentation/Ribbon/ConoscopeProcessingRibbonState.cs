using ColorVision.Common.MVVM;
using ColorVision.Core;
using Conoscope.Core;
using Conoscope.Presentation.Formatters;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace Conoscope.Presentation.Ribbon;

/// <summary>Workspace defaults. Editing a field never reads back another control's rounded display text.</summary>
internal sealed class ConoscopeProcessingRibbonState : ViewModelBase, IDisposable
{
    private readonly ConoscopeConfig config;
    private readonly Action persist;
    private ImageFilterType lastEnabled = ImageFilterType.LowPass;
    private bool disposed;

    internal ConoscopeProcessingRibbonState(ConoscopeConfig config, Action persist)
    {
        this.config = config;
        this.persist = persist;
        if (FilterEnabled) lastEnabled = config.FilterType;
        config.PropertyChanged += ConfigChanged;
    }

    public sealed record MapOption(string Name, ColormapTypes Value);
    public IReadOnlyList<MapOption> ColorMaps { get; } = Enum.GetValues<ColormapTypes>()
        .Select(value => new MapOption(ColormapNameFormatter.Format(value), value)).ToArray();

    public bool ApplyFilterOnOpen
    {
        get => config.ApplyFilterOnOpen;
        set => Change(config.ApplyFilterOnOpen, value, x => config.ApplyFilterOnOpen = x);
    }

    public bool DustRemovalEnabled
    {
        get => config.DustRemovalEnabled;
        set => Change(config.DustRemovalEnabled, value, x => config.DustRemovalEnabled = x);
    }

    public bool UsePseudoColor
    {
        get => config.UsePseudoColor;
        set => Change(config.UsePseudoColor, value, x => config.UsePseudoColor = x);
    }

    public bool UsePseudoColorRangeLimit
    {
        get => config.UsePseudoColorRangeLimit;
        set => Change(config.UsePseudoColorRangeLimit, value, x => config.UsePseudoColorRangeLimit = x);
    }

    public ColormapTypes PseudoColorMap
    {
        get => config.PseudoColorMap;
        set { if (Enum.IsDefined(value)) Change(config.PseudoColorMap, value, x => config.PseudoColorMap = x); }
    }

    public bool FilterEnabled
    {
        get => config.FilterType != ImageFilterType.None && Enum.IsDefined(config.FilterType);
        set => Change(config.FilterType, value ? lastEnabled : ImageFilterType.None, x => config.FilterType = x);
    }

    public ImageFilterType FilterType
    {
        get => lastEnabled;
        set
        {
            if (FilterEnabled && value != ImageFilterType.None && Enum.IsDefined(value))
                Change(config.FilterType, value, x => config.FilterType = x);
        }
    }

    public bool ShowKernel => FilterEnabled && FilterType is ImageFilterType.LowPass or ImageFilterType.MovingAverage or ImageFilterType.Gaussian or ImageFilterType.Median;
    public bool ShowSigma => FilterEnabled && FilterType == ImageFilterType.Gaussian;
    public bool ShowBilateral => FilterEnabled && FilterType == ImageFilterType.Bilateral;

    public string FilterKernelSize
    {
        get => config.FilterKernelSize.ToString();
        set
        {
            if (ShowKernel && TryPositiveInt(value, out int size))
                Change(config.FilterKernelSize, ConoscopeNumericHelper.NormalizeOddKernelSize(size), x => config.FilterKernelSize = x);
        }
    }

    public string FilterSigma
    {
        get => config.FilterSigma.ToString("0.0");
        set
        {
            if (ShowSigma && value != FilterSigma && TryNumber(value, out double sigma))
                Change(config.FilterSigma, sigma, x => config.FilterSigma = x);
        }
    }

    public string FilterD
    {
        get => config.FilterD.ToString();
        set
        {
            if (ShowBilateral && TryPositiveInt(value, out int diameter))
                Change(config.FilterD, diameter, x => config.FilterD = x);
        }
    }

    public string FilterSigmaColor
    {
        get => config.FilterSigmaColor.ToString("0");
        set
        {
            if (ShowBilateral && value != FilterSigmaColor && TryNumber(value, out double sigma))
                Change(config.FilterSigmaColor, sigma, x => config.FilterSigmaColor = x);
        }
    }

    public string FilterSigmaSpace
    {
        get => config.FilterSigmaSpace.ToString("0");
        set
        {
            if (ShowBilateral && value != FilterSigmaSpace && TryNumber(value, out double sigma))
                Change(config.FilterSigmaSpace, sigma, x => config.FilterSigmaSpace = x);
        }
    }

    private void Change<T>(T previous, T next, Action<T> write)
    {
        if (disposed || EqualityComparer<T>.Default.Equals(previous, next)) return;
        write(next);
        persist();
    }

    private static bool TryNumber(string text, out double value) =>
        ConoscopeNumericHelper.TryParseDouble(text, out value) && double.IsFinite(value);

    private static bool TryPositiveInt(string text, out int value)
    {
        value = 0;
        if (!TryNumber(text, out double parsed) || Math.Round(parsed) > int.MaxValue) return false;
        value = (int)Math.Max(1, Math.Round(parsed));
        return true;
    }

    private void ConfigChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FilterType))
        {
            if (FilterEnabled) lastEnabled = config.FilterType;
            OnPropertyChanged(nameof(FilterEnabled));
            OnPropertyChanged(nameof(ShowKernel));
            OnPropertyChanged(nameof(ShowSigma));
            OnPropertyChanged(nameof(ShowBilateral));
        }
        OnPropertyChanged(e.PropertyName ?? string.Empty);
    }

    public void Dispose()
    {
        disposed = true;
        config.PropertyChanged -= ConfigChanged;
    }
}
