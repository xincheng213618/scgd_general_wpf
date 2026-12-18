using Conoscope.Analysis;
using Conoscope.ApplicationServices.Analysis;
using Conoscope.Core;
using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Strings = Conoscope.Properties.Resources;

namespace Conoscope.Presentation.Ribbon;

// The five captures belong to this workspace. Only recording needs the current document.
public partial class ConoscopeCapturePanel : UserControl
{
    private readonly ConoscopeAnalysisSession session = new();

    public ConoscopeCapturePanel()
    {
        InitializeComponent();
        GamutStandard.ItemsSource = ColorGamutStandards.All;
        GamutStandard.SelectedItem = ColorGamutStandards.All.FirstOrDefault(s =>
            string.Equals(s.Name, "sRGB", StringComparison.OrdinalIgnoreCase)) ?? ColorGamutStandards.All.FirstOrDefault();
        RefreshCaptures();
    }

    private ColorGamutStandard? Standard => GamutStandard.SelectedItem as ColorGamutStandard;

    private void StandardChanged(object sender, SelectionChangedEventArgs e) =>
        btnComputeGamut.IsEnabled = session.CanComputeGamut(Standard);

    private void RecordClicked(object sender, RoutedEventArgs e)
    {
        var slot = (CaptureSlot)((Button)sender).Tag;
        if (!TryRecord(slot, out string? error))
            MessageBox.Show(Window.GetWindow(this), error, Strings.TitleAnalysisRecord, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    internal bool TryRecord(CaptureSlot slot, out string? error)
    {
        if (DataContext is not ConoscopeRibbonState { CanRecordFocus: true } active)
        {
            error = session.DescribeRecordFailure(slot, DataContext == null ? Strings.MsgNoActiveView : Strings.MsgFocusPointsUnavailable);
            return false;
        }
        string name = slot switch
        {
            CaptureSlot.GamutRed => "R",
            CaptureSlot.GamutGreen => "G",
            CaptureSlot.GamutBlue => "B",
            CaptureSlot.ContrastWhite => Strings.SlotWhite,
            CaptureSlot.ContrastBlack => Strings.SlotBlack,
            _ => throw new ArgumentOutOfRangeException(nameof(slot))
        };
        if (!active.View.TryGetFocusPointMeasurementCapture(name, out var capture, out error))
        {
            error = session.DescribeRecordFailure(slot, error ?? Strings.MsgFocusPointsUnavailable);
            return false;
        }
        session.RecordCapture(slot, capture);
        RefreshCaptures();
        return true;
    }

    private void RefreshCaptures()
    {
        btnComputeGamut.IsEnabled = session.CanComputeGamut(Standard);
        btnClearGamut.IsEnabled = session.HasAnyGamutCapture;
        btnComputeContrast.IsEnabled = session.CanComputeContrast;
        btnClearContrast.IsEnabled = session.HasAnyContrastCapture;

        SetCapture(btnRecordGamutRed, session.GamutRedCapture, Color.FromRgb(214, 69, 65), Strings.TipRecordRData);
        SetCapture(btnRecordGamutGreen, session.GamutGreenCapture, Color.FromRgb(66, 165, 79), Strings.TipRecordGData);
        SetCapture(btnRecordGamutBlue, session.GamutBlueCapture, Color.FromRgb(52, 120, 246), Strings.TipRecordBData);
        SetCapture(btnRecordContrastWhite, session.ContrastWhiteCapture, Color.FromRgb(160, 160, 160), Strings.TipRecordWhiteData);
        SetCapture(btnRecordContrastBlack, session.ContrastBlackCapture, Color.FromRgb(90, 90, 90), Strings.TipRecordBlackData);
    }

    private static void SetCapture(Button button, MeasurementCapture? capture, Color accent, string hint)
    {
        if (capture == null)
        {
            button.ClearValue(BackgroundProperty);
            button.ClearValue(BorderBrushProperty);
            button.ClearValue(FontWeightProperty);
            button.ToolTip = hint;
            return;
        }
        // Retain the theme's foreground, especially on a light toolbar.
        button.Background = new SolidColorBrush(Color.FromArgb(64, accent.R, accent.G, accent.B));
        button.BorderBrush = new SolidColorBrush(accent);
        button.FontWeight = FontWeights.SemiBold;
        button.ToolTip = CompositeFormatCache.Format(Strings.MsgSlotRecordedDetail, capture.SlotName, capture.SourceLabel, capture.PointCount);
    }

    private void ClearGamut(object sender, RoutedEventArgs e)
    {
        session.ClearGamut();
        RefreshCaptures();
    }

    private void ClearContrast(object sender, RoutedEventArgs e)
    {
        session.ClearContrast();
        RefreshCaptures();
    }

    private void ComputeGamut(object sender, RoutedEventArgs e)
    {
        var (result, error) = session.ComputeGamut(Standard);
        if (error != null) MessageBox.Show(Window.GetWindow(this), error, Strings.TitleGamutCalc, MessageBoxButton.OK, MessageBoxImage.Warning);
        else ShowResult(new ColorGamutResultWindow(result!));
    }

    private void ComputeContrast(object sender, RoutedEventArgs e)
    {
        var (result, error) = session.ComputeContrast();
        if (error != null) MessageBox.Show(Window.GetWindow(this), error, Strings.TitleContrastCalc, MessageBoxButton.OK, MessageBoxImage.Warning);
        else ShowResult(new ContrastResultWindow(result!));
    }

    private void ShowResult(Window window)
    {
        window.Owner = Window.GetWindow(this);
        window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        window.Show();
        window.Activate();
    }
}
