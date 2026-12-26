using Conoscope.Core;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using Strings = Conoscope.Properties.Resources;

namespace Conoscope.MVS;

public partial class MVSGratingSettingsWindow : Window
{
    private readonly MVSViewManager viewManager;

    public MVSGratingSettingsWindow(MVSViewManager viewManager)
    {
        InitializeComponent();
        ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(this);
        Language = XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag);
        this.viewManager = viewManager;
        DataContext = viewManager;
    }

    private void NewDiameter_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        AddNewDiameter();
    }

    private void AddDiameter_Click(object sender, RoutedEventArgs e) => AddNewDiameter();

    private void AddNewDiameter()
    {
        bool added = ConoscopeNumericHelper.TryParseDouble(NewDiameter.Text, out double diameter) && viewManager.Config.TryAddGratingDiameter(diameter);
        DiameterError.Visibility = added ? Visibility.Collapsed : Visibility.Visible;
        if (added)
        {
            NewDiameter.Clear();
            DiameterList.ScrollIntoView(viewManager.Config.SelectedGratingDiameterMillimeters);
        }
        NewDiameter.Focus();
        NewDiameter.SelectAll();
    }

    private void RemoveDiameter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: double diameter })
            viewManager.Config.RemoveGratingDiameter(diameter);
    }

    private void Calibration_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.OriginalSource is not TextBox input) return;
        e.Handled = true;
        input.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
    }

    private void Calibration_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is not TextBox { DataContext: ConoscopeModelProfile profile } input) return;
        if (!ConoscopeNumericHelper.TryParseDouble(input.Text, out double value) || !double.IsFinite(value) || (input == ScaleInput && value < 0))
        {
            CalibrationError.Text = input == ScaleInput ? Strings.MvsScaleInvalid : Strings.MvsInvalidNumber;
            CalibrationError.Visibility = Visibility.Visible;
            input.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
            return;
        }

        CalibrationError.Visibility = Visibility.Collapsed;
        if (input == ScaleInput)
            profile.ObservationCameraScaleCoefficient = value;
        else if (input == CenterXInput)
            profile.ObservationCameraCenterX = value;
        else if (input == CenterYInput)
            profile.ObservationCameraCenterY = value;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
