using ColorVision.Database;
using ColorVision.Engine.Services.Devices.Camera.Templates.AutoFocus;
using ColorVision.Engine.Services.PhyCameras.Configs;
using ColorVision.Themes;
using cvColorVision;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ColorVision.Engine.Services.Devices.Camera.Local;

public partial class LocalAutoFocusConfigurationWindow : Window
{
    internal const string TemplateKind = "camera.auto-focus";
    private const int TemplateVersion = 1;
    private sealed record SourceItem(string Label, Func<LocalAutoFocusParameters> Read, bool FollowDevice = false);

    private readonly DisplayCameraConfig display;
    private readonly MotorConfig motor;
    private readonly LocalTemplateStore store;
    private readonly bool maxDiff;
    private bool updating;
    private bool linked;
    private int? savedOverride;
    private bool followDevice;
    private LocalAutoFocusTiming? timing;
    private LocalAutoFocusSettings? previewSettings;
    internal string? NodeJson { get; private set; }

    internal LocalAutoFocusConfigurationWindow(DisplayCameraConfig display, MotorConfig motor, LocalTemplateStore? store = null,
        string? nodeJson = null, string? legacyName = null, string? cameraId = null)
    {
        this.display = display;
        this.motor = motor;
        NodeJson = nodeJson;
        this.store = store ?? new LocalTemplateStore(LocalTemplateStore.DefaultDatabasePath);
        maxDiff = motor.FindFuncModel == FindFuncModel.FindMaxDiff;
        InitializeComponent();
        HelpButton.MouseLeave += (_, _) => HelpTip.IsOpen = false;
        HelpButton.LostKeyboardFocus += (_, _) => HelpTip.IsOpen = false;
        Deactivated += (_, _) => HelpTip.IsOpen = false;
        if (NodeJson != null)
        {
            ApplyButton.Content = EngineLocalization.Get("应用到节点");
            RestoreDeviceButton.Visibility = Visibility.Visible;
        }
        this.ApplyCaption();
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 24);
        MethodLabel.Text = Text(motor.FindFuncModel.ToString());
        SearchHelp.Text = Text(motor.FindFuncModel + "Help");
        if (!maxDiff)
        {
            StepLabel.Text = Text("Initial");
            FineLabel.Text = Text("Stop");
            StopPanel.Visibility = FitPanel.Visibility = FitHelp.Visibility = TolerancePanel.Visibility = Visibility.Collapsed;
        }
        Evaluation.ItemsSource = Enum.GetValues<EvaFunc>();
        FitMode.ItemsSource = new Dictionary<FocusFitMode, string>
        {
            [FocusFitMode.FullRangeQuadratic] = Text("FitFullRange"),
            [FocusFitMode.LocalFivePointQuadratic] = Text("FitLocalFive"),
            [FocusFitMode.GaussianWeightedQuadratic] = Text("FitGaussian")
        };
        Form.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(FieldChanged));
        RefreshSources(legacyName: legacyName);
        if (maxDiff && !string.IsNullOrWhiteSpace(cameraId))
        {
            Loaded += async (_, _) =>
            {
                string? path = ColorVision.UI.Environments.DirLog;
                timing = await Task.Run(() => LocalAutoFocusTiming.ReadRecent(path, cameraId.Trim()));
                if (IsLoaded) UpdateDuration();
            };
        }
    }

    private static string Text(string key, params object[] values) =>
        string.Format(CultureInfo.CurrentCulture, EngineLocalization.Get("Focus_Edit_" + key), values);

    private void RefreshSources(string? savedName = null, string? legacyName = null)
    {
        var items = new List<SourceItem>();
        SourceItem? selected = null;
        if (!string.IsNullOrEmpty(NodeJson))
        {
            selected = new SourceItem(EngineLocalization.Get("节点"), () => LocalAutoFocusParameters.FromJson(NodeJson));
            items.Add(selected);
        }
        else if (!string.IsNullOrWhiteSpace(legacyName))
        {
            selected = new SourceItem(Text("Shared", legacyName), () => LocalAutoFocusParameters.ReadLegacy(display, legacyName, out _)
                ?? throw new InvalidOperationException($"找不到自动对焦模板：{legacyName}"));
            items.Add(selected);
        }
        if (NodeJson != null || LocalAutoFocusParameters.HasDeviceParameters(display) || LocalAutoFocusParameters.HasLegacySelection(display))
        {
            var device = new SourceItem(EngineLocalization.Get(NodeJson != null ? "跟随设备" : "CameraPanel_LocalExposure"),
                () => LocalAutoFocusParameters.ReadDevice(display) ?? CreateDefaults(), NodeJson != null);
            items.Add(device);
            selected ??= device;
        }
        var defaults = new SourceItem(Text("Defaults"), CreateDefaults);
        items.Add(defaults);
        foreach (var copy in display.LocalAutoFocusCopies)
            items.Add(new SourceItem(Text("Shared", copy.Key), () => LocalAutoFocusParameters.FromJson(copy.Value)));
        string? storageError = null;
        try
        {
            foreach (var document in store.List(TemplateKind).Where(item => item.SchemaVersion == TemplateVersion))
            {
                var preset = new SourceItem(Text("Local", document.Name), () => LocalAutoFocusParameters.FromJson(document.Payload));
                items.Add(preset);
                if (document.Name == savedName) selected = preset;
            }
        }
        catch (Exception ex) { storageError = ex.Message; }
        Sources.ItemsSource = items;
        Sources.SelectedItem = selected ?? defaults;
        if (storageError != null) ShowStatus(storageError, true);
        else if (savedName != null) ShowStatus(Text("Saved"));
    }

    private LocalAutoFocusParameters CreateDefaults()
    {
        var defaults = LocalAutoFocusParameters.FromTemplate(new AutoFocusParam());
        int span = (int)Math.Clamp((long)motor.MaxPosition - motor.MinPosition, 2, int.MaxValue);
        int initial = Math.Min(defaults.InitialStep, span);
        return defaults with
        {
            Minimum = motor.MinPosition, Maximum = motor.MaxPosition, InitialStep = initial,
            StopStep = Math.Min(defaults.StopStep, initial - 1), Swing = Math.Min(defaults.Swing, span)
        };
    }

    private void Sources_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Sources.SelectedItem is not SourceItem source) return;
        followDevice = source.FollowDevice;
        Naming.Visibility = Visibility.Collapsed;
        updating = true;
        try
        {
            var value = source.Read();
            Form.Visibility = Visibility.Visible;
            Form.IsEnabled = true;
            Minimum.Text = value.Minimum.ToString();
            Maximum.Text = value.Maximum.ToString();
            Initial.Text = value.InitialStep.ToString();
            Score.Text = value.MinimumScore.ToString("R");
            Evaluation.SelectedItem = value.Evaluation;
            FitMode.SelectedValue = value.FitMode ?? display.FocusFitMode;
            Tolerance.Text = (value.FitScoreTolerancePercent ?? display.FitScoreTolerancePercent).ToString("R");
            SigmaSteps.Text = (value.FitSigmaSteps ?? display.FocusFitSigmaSteps).ToString("R");
            TimeoutSeconds.Text = (value.Timeout / 1000m).ToString();
            Stop.Text = value.StopStep.ToString();
            Swing.Text = value.Swing.ToString("R");
            Reduction.Text = value.Reduction.ToString("R");
            savedOverride = value.MaxDiffStepOverride;
            linked = !savedOverride.HasValue;
            Fine.Text = maxDiff ? savedOverride?.ToString() ?? string.Empty : Stop.Text;
        }
        catch (Exception ex)
        {
            Form.Visibility = Visibility.Collapsed;
            Form.IsEnabled = ApplyButton.IsEnabled = SaveAsButton.IsEnabled = false;
            previewSettings = null;
            PreviewText.Text = Summary.Text = string.Empty;
            UpdateDuration();
            ShowStatus(ex.Message, true);
            return;
        }
        finally { updating = false; }
        UpdatePreview();
    }

    private void FieldChanged(object sender, TextChangedEventArgs e)
    {
        if (updating) return;
        followDevice = false;
        if (e.OriginalSource == Fine && maxDiff) linked = false;
        UpdatePreview();
    }

    private void RestoreDevice_Click(object sender, RoutedEventArgs e)
    {
        Sources.SelectedItem = null;
        Sources.SelectedItem = Sources.Items.OfType<SourceItem>().First(item => item.FollowDevice);
    }

    private void OptionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating) return;
        followDevice = false;
        UpdatePreview();
    }

    private void Link_Click(object sender, RoutedEventArgs e)
    {
        followDevice = false;
        linked = true;
        UpdatePreview();
    }

    private static int Integer(TextBox field) => int.TryParse(field.Text, out int value)
        ? value : throw new FormatException(Text("Integer"));

    private static double Number(TextBox field) =>
        double.TryParse(field.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value) && double.IsFinite(value)
            ? value : throw new FormatException(Text("Number"));

    internal bool TryRead(out LocalAutoFocusParameters parameters, out LocalAutoFocusSettings settings)
    {
        parameters = null!;
        settings = null!;
        if (!Form.IsEnabled) return false;
        try
        {
            if (!decimal.TryParse(TimeoutSeconds.Text, NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out decimal seconds)
                || seconds <= 0 || seconds > int.MaxValue / 1000m || seconds * 1000 != decimal.Truncate(seconds * 1000))
                throw new FormatException(Text("InvalidTimeout"));
            if (Evaluation.SelectedItem is not EvaFunc evaluation) throw new FormatException(Text("EvaluationRequired"));
            var mode = FitMode.SelectedValue as FocusFitMode?;
            if (maxDiff && mode == null) throw new FormatException(Text("InvalidFitMode"));
            int? step = maxDiff ? (linked ? null : Integer(Fine)) : savedOverride;
            parameters = new(evaluation, Integer(Minimum), Integer(Maximum), Integer(Initial), Number(Swing), Number(Reduction),
                Integer(maxDiff ? Stop : Fine), Number(Score), (int)(seconds * 1000), step)
            {
                FitMode = maxDiff ? mode : null,
                FitScoreTolerancePercent = maxDiff ? Number(Tolerance) : null,
                FitSigmaSteps = maxDiff && mode == FocusFitMode.GaussianWeightedQuadratic ? Number(SigmaSteps) : null
            };
            settings = parameters.Build(motor, display);
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            ShowStatus(EngineLocalization.Get(ex.Message), true);
            return false;
        }
    }

    private void UpdatePreview()
    {
        LinkButton.Visibility = maxDiff && !linked ? Visibility.Visible : Visibility.Collapsed;
        SigmaPanel.Visibility = maxDiff && FitMode.SelectedValue is FocusFitMode.GaussianWeightedQuadratic
            ? Visibility.Visible : Visibility.Collapsed;
        Rule.Text = Text(!maxDiff ? "OtherRule" : linked ? "LinkedRule" : "ManualRule");
        bool valid = TryRead(out _, out var settings);
        VerificationHelp.Text = valid ? Text("VerificationHelp", settings.FitScoreTolerancePercent) : Text("FitToleranceHint");
        previewSettings = valid ? settings : null;
        UpdateDuration();
        ApplyButton.IsEnabled = SaveAsButton.IsEnabled = SaveButton.IsEnabled = valid;
        if (maxDiff && linked && valid)
        {
            updating = true;
            Fine.Text = Math.Max(1, settings.MaxDiffStep).ToString("R");
            updating = false;
        }
        if (!valid)
        {
            PreviewText.Text = Summary.Text = string.Empty;
            return;
        }
        var counts = LocalAutoFocusParameters.Estimate(settings);
        PreviewText.Text = counts is { } n
            ? Text("Estimate", n.Coarse, n.MinFine == n.MaxFine ? n.MinFine.ToString() : $"{n.MinFine}–{n.MaxFine}")
            : Text(maxDiff ? "Variable" : motor.FindFuncModel == FindFuncModel.FindDichotomy ? "Dichotomy" : "MaxSearch");
        Summary.Text = Text("Summary", settings.MicroInitialStep);
        ShowStatus(NodeJson == null ? Text("Scope") : EngineLocalization.Get(followDevice
            ? "载入设备参数，点击应用后恢复跟随设备。" : "默认跟随设备。修改后应用，参数将随流程保存。"));
    }

    private void UpdateDuration()
    {
        DurationText.Visibility = Visibility.Collapsed;
        if (previewSettings is not { } settings || LocalAutoFocusParameters.Estimate(settings) is not { } points
            || timing?.Estimate(settings.Evaluation, points) is not { } estimate) return;
        bool warn = estimate.MaximumMs > settings.Timeout;
        DurationText.Text = Text("Duration", estimate.MinimumMs / 1000, estimate.MaximumMs / 1000, estimate.Runs)
            + (warn ? Text("TimeoutWarning") : string.Empty);
        DurationText.SetResourceReference(TextBlock.ForegroundProperty, warn ? "WarningBrush" : "GlobalTextBrush");
        DurationText.Visibility = Visibility.Visible;
    }

    private void Help_Click(object sender, RoutedEventArgs e)
    {
        HelpTip.PlacementTarget = HelpButton;
        HelpTip.IsOpen = true;
    }

    private void ShowStatus(string message, bool error = false)
    {
        Status.Text = message;
        Status.SetResourceReference(TextBlock.ForegroundProperty, error ? "EditorSyntaxErrorBrush" : "SecondaryTextBrush");
    }

    private void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        Naming.Visibility = Visibility.Visible;
        PresetName.Clear();
        PresetName.Focus();
    }

    private void CancelSave_Click(object sender, RoutedEventArgs e)
    {
        Naming.Visibility = Visibility.Collapsed;
        UpdatePreview();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        string name = PresetName.Text.Trim();
        if (name.Length == 0) { ShowStatus(Text("EnterName"), true); return; }
        if (!TryRead(out var value, out _)) return;
        try
        {
            if (!store.TryInsertDocuments(TemplateKind, name, TemplateVersion, (documents, insert) =>
            {
                if (documents.Any(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase))) return false;
                insert(value.ToJson());
                return true;
            }, static () => true))
            {
                ShowStatus(Text("Duplicate"), true);
                return;
            }
            RefreshSources(name);
        }
        catch (Exception ex) { ShowStatus(ex.Message, true); }
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!TryRead(out var value, out _)) return;
        try
        {
            if (NodeJson != null) NodeJson = followDevice ? string.Empty : value.ToJson();
            else value.Apply(display, LocalAutoFocusParameters.SaveDisplaySettings);
        }
        catch (Exception ex)
        {
            ShowStatus(ex.Message, true);
            return;
        }
        DialogResult = true;
    }
}
