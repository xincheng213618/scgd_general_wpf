using ColorVision.Themes;
using ColorVision.UI;
using cvColorVision;
using Newtonsoft.Json.Linq;
using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

public partial class VidRangeFocusWindow : Window
{
    private readonly DisplayCameraConfig display;
    private readonly LocalMotorSettings motor;
    private JObject? mapping;

    internal VidRangeFocusWindow(DisplayCameraConfig display, LocalMotorSettings motor)
    {
        this.display = display;
        this.motor = motor;
        InitializeComponent();
        this.ApplyCaption();
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 24);
        var value = display.VidRangeFocus;
        Strategy.Text = EngineLocalization.Get(value.Fast ? "VidRange_Fast" : "VidRange_Standard");
        Rule.Text = EngineLocalization.Get(value.Fast ? "VidRange_FastRule" : "VidRange_StandardRule");
        StartMeters.Text = value.StartMeters.ToString(CultureInfo.CurrentCulture);
        EndMeters.Text = value.EndMeters.ToString(CultureInfo.CurrentCulture);
        Coarse.Text = value.CoarseDiopters.ToString(CultureInfo.CurrentCulture);
        Fine.Text = value.FineDiopters.ToString(CultureInfo.CurrentCulture);
        Tolerance.Text = value.FitTolerancePercent.ToString(CultureInfo.CurrentCulture);
        Score.Text = value.MinimumScore.ToString(CultureInfo.CurrentCulture);
        TimeoutSeconds.Text = (value.TimeoutMs / 1000m).ToString(CultureInfo.CurrentCulture);
        Evaluation.ItemsSource = Enum.GetValues<EvaFunc>();
        Evaluation.SelectedItem = value.Evaluation;
        Form.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => PreviewPlan()));
        Evaluation.SelectionChanged += (_, _) => PreviewPlan();
        PreviewPlan();
    }

    private static double Number(TextBox box) =>
        double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value) && double.IsFinite(value)
            ? value : throw new FormatException(EngineLocalization.Get("VidRange_InvalidNumber"));

    private VidRangeFocusPlan? PreviewPlan()
    {
        try
        {
            if (!decimal.TryParse(TimeoutSeconds.Text, NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out decimal seconds)
                || seconds <= 0 || seconds > int.MaxValue / 1000m || seconds * 1000 != decimal.Truncate(seconds * 1000))
                throw new FormatException(EngineLocalization.Get("Focus_Edit_InvalidTimeout"));
            if (Evaluation.SelectedItem is not EvaFunc evaluation) throw new FormatException(EngineLocalization.Get("Focus_Edit_EvaluationRequired"));
            var value = new VidRangeFocusParameters(Number(StartMeters), Number(EndMeters), Number(Coarse), Number(Fine),
                evaluation, Number(Score), Number(Tolerance), (int)(seconds * 1000), display.VidRangeFocus.Fast);
            var plan = VidRangeFocusPlan.Create(value, motor, mapping);
            mapping = plan.Mapping;
            Status.ClearValue(TextBlock.ForegroundProperty);
            Status.Text = string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("VidRange_PreviewText"),
                1 / value.StartMeters, 1 / value.EndMeters, plan.Minimum, plan.Maximum, (long)plan.Maximum - plan.Minimum, plan.Coarse.Length);
            ApplyButton.IsEnabled = true;
            return plan;
        }
        catch (Exception ex)
        {
            ApplyButton.IsEnabled = false;
            ShowError(ex.Message);
            return null;
        }
    }

    private void ShowError(string message)
    {
        Status.SetResourceReference(TextBlock.ForegroundProperty, "EditorSyntaxErrorBrush");
        Status.Text = message;
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        mapping = null;
        if (PreviewPlan() is not { } plan) return;
        var previous = display.VidRangeFocus;
        try
        {
            display.VidRangeFocus = plan.Parameters;
            if (!ConfigHandler.GetInstance().TrySave(DisplayConfigManager.Instance, out string error))
                throw new InvalidOperationException(error);
        }
        catch (Exception ex)
        {
            display.VidRangeFocus = previous;
            ShowError(ex.Message);
            return;
        }
        DialogResult = true;
    }
}
