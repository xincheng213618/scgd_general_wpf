using ColorVision.Common.MVVM;
using Conoscope.Core;
using Conoscope.Properties;
using System;
using System.ComponentModel;
using System.Globalization;

namespace Conoscope.Presentation.Ribbon;

/// <summary>
/// One active tab's Ribbon bindings. The document remains authoritative, including
/// validation and rollback. A detached binding must never edit another tab.
/// </summary>
internal sealed class ConoscopeRibbonState : ViewModelBase, IDisposable
{
    private bool disposed;
    internal ConoscopeView View { get; }
    public ConoscopeViewState State => View.State;
    private ConoscopeCoordinateAxisParam Axis => State.CoordinateAxis;
    private bool CanEdit => !disposed && State.HasDisplayData;
    public bool CanRecordFocus => CanEdit && State.CanMeasureFocusPoints;

    public ConoscopeRibbonState(ConoscopeView view)
    {
        View = view;
        State.PropertyChanged += StateChanged;
        Axis.PropertyChanged += AxisChanged;
    }

    public ExportChannel DisplayChannel
    {
        get => State.DisplayChannel;
        set { if (CanEdit) View.SetDisplayChannel(value); }
    }

    public ContrastReferenceKind ContrastImageKind
    {
        get => State.ContrastImageKind;
        set { if (CanEdit) View.SetContrastImageKind(value); }
    }

    public ColorDifferenceReferenceMode ColorDifferenceReferenceMode
    {
        get => State.ColorDifferenceReferenceMode;
        set { if (CanEdit) View.SetColorDifferenceReferenceMode(value); }
    }

    public bool ShowCustomUv => ColorDifferenceReferenceMode == ColorDifferenceReferenceMode.Custom;
    public bool ShowFixedReferences => State.CoordinateSystem != ConoscopeCoordinateSystem.Polar;
    public bool IsAzimuth
    {
        get => Axis.ReferenceMode == ConoscopeCoordinateReferenceMode.AzimuthLine;
        set => Select(value, ConoscopeCoordinateReferenceMode.AzimuthLine);
    }

    public bool IsCircle
    {
        get => Axis.ReferenceMode == ConoscopeCoordinateReferenceMode.PolarCircle;
        set => Select(value, ConoscopeCoordinateReferenceMode.PolarCircle);
    }

    public bool IsHorizontal
    {
        get => Axis.ReferenceMode == ConoscopeCoordinateReferenceMode.FixedHorizontal;
        set => Select(value, ConoscopeCoordinateReferenceMode.FixedHorizontal);
    }

    public bool IsVertical
    {
        get => Axis.ReferenceMode == ConoscopeCoordinateReferenceMode.FixedVertical;
        set => Select(value, ConoscopeCoordinateReferenceMode.FixedVertical);
    }

    private void Select(bool selected, ConoscopeCoordinateReferenceMode mode)
    {
        if (selected && CanEdit) View.SetReferenceMode(mode);
    }

    public string ReferenceText => (Axis.ReferenceMode switch
    {
        ConoscopeCoordinateReferenceMode.AzimuthLine => Axis.ReferenceAngle,
        ConoscopeCoordinateReferenceMode.FixedHorizontal => Axis.ReferenceHorizontalAngle,
        ConoscopeCoordinateReferenceMode.FixedVertical => Axis.ReferenceVerticalAngle,
        _ => Axis.ReferenceRadiusAngle
    }).ToString("F2", CultureInfo.InvariantCulture);

    public string ReferenceTip => Axis.ReferenceMode switch
    {
        ConoscopeCoordinateReferenceMode.AzimuthLine => Resources.TipEnterAzimuth,
        ConoscopeCoordinateReferenceMode.FixedHorizontal => Resources.TipFixedHorizontal,
        ConoscopeCoordinateReferenceMode.FixedVertical => Resources.TipFixedVertical,
        _ => CompositeFormatCache.Format(Resources.TipEnterPolarAngle, Axis.MaxAngle)
    };

    public string CustomUText => State.ColorDifferenceCustomU.ToString("F4", CultureInfo.InvariantCulture);
    public string CustomVText => State.ColorDifferenceCustomV.ToString("F4", CultureInfo.InvariantCulture);

    // Merely moving focus must not round a measured value to its display precision.
    public void CommitReference(string text)
    {
        if (!CanEdit || text == ReferenceText) return;
        if (TryNumber(text, out double value)) View.SetReferenceValue(value);
        else OnPropertyChanged(nameof(ReferenceText));
    }

    public bool TryCommitCustomUv(string uText, string vText)
    {
        if (!CanEdit || !ShowCustomUv || (uText == CustomUText && vText == CustomVText)) return true;
        double u = State.ColorDifferenceCustomU, v = State.ColorDifferenceCustomV;
        bool valid = (uText == CustomUText || TryNumber(uText, out u))
            && (vText == CustomVText || TryNumber(vText, out v));
        if (valid && (u != State.ColorDifferenceCustomU || v != State.ColorDifferenceCustomV))
            View.SetColorDifferenceCustomReference(u, v);
        else
        {
            OnPropertyChanged(nameof(CustomUText));
            OnPropertyChanged(nameof(CustomVText));
        }
        return valid;
    }

    private static bool TryNumber(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    private void StateChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(State.HasDisplayData):
            case nameof(State.CanMeasureFocusPoints):
                OnPropertyChanged(nameof(CanRecordFocus));
                break;
            case nameof(State.DisplayChannel): OnPropertyChanged(nameof(DisplayChannel)); break;
            case nameof(State.ContrastImageKind): OnPropertyChanged(nameof(ContrastImageKind)); break;
            case nameof(State.ColorDifferenceReferenceMode):
                OnPropertyChanged(nameof(ColorDifferenceReferenceMode));
                OnPropertyChanged(nameof(ShowCustomUv));
                break;
            case nameof(State.ColorDifferenceCustomU): OnPropertyChanged(nameof(CustomUText)); break;
            case nameof(State.ColorDifferenceCustomV): OnPropertyChanged(nameof(CustomVText)); break;
            case nameof(State.CoordinateSystem): OnPropertyChanged(nameof(ShowFixedReferences)); break;
        }
    }

    private void AxisChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Axis.ReferenceMode))
        {
            OnPropertyChanged(nameof(IsAzimuth));
            OnPropertyChanged(nameof(IsCircle));
            OnPropertyChanged(nameof(IsHorizontal));
            OnPropertyChanged(nameof(IsVertical));
            OnPropertyChanged(nameof(ReferenceTip));
        }
        else if (e.PropertyName == nameof(Axis.MaxAngle))
        {
            OnPropertyChanged(nameof(ReferenceTip));
            return;
        }
        else if (e.PropertyName is not (nameof(Axis.ReferenceAngle) or nameof(Axis.ReferenceRadiusAngle)
            or nameof(Axis.ReferenceHorizontalAngle) or nameof(Axis.ReferenceVerticalAngle))) return;
        OnPropertyChanged(nameof(ReferenceText));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        State.PropertyChanged -= StateChanged;
        Axis.PropertyChanged -= AxisChanged;
        OnPropertyChanged(nameof(CanRecordFocus));
    }
}
