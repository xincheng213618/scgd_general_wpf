using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Services.Devices.SMU.Views;
using ColorVision.UI;
using Microsoft.Win32;
using Newtonsoft.Json;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using FlowEngineLib;

namespace ColorVision.Engine.Services.Devices.SMU.Local;

public partial class LocalSmuWindow : Window
{
    private const string PulseCategory = "脉冲";
    private static readonly PropertyInfo[] EditableProperties = PropertyEditorHelper.GetEditableProperties(typeof(LocalSmuSettings));
    private static readonly string[] PulseFields =
    [
        nameof(LocalSmuSettings.Channel), nameof(LocalSmuSettings.IsSourceV), nameof(LocalSmuSettings.Operation),
        nameof(LocalSmuSettings.SourceValue), nameof(LocalSmuSettings.Limit), nameof(LocalSmuSettings.Points),
        nameof(LocalSmuSettings.PulseWidth), nameof(LocalSmuSettings.PulsePeriod), nameof(LocalSmuSettings.CloseOutput)
    ];
    private static readonly (string Title, string[] Fields)[] PulseAdvancedEditorGroups =
    [
        ("量程与采样", [nameof(LocalSmuSettings.SourceRange), nameof(LocalSmuSettings.MeasureRange), nameof(LocalSmuSettings.AutoZero),
            nameof(LocalSmuSettings.Measurement), nameof(LocalSmuSettings.Nplc), nameof(LocalSmuSettings.PulseMeasureDelay),
            nameof(LocalSmuSettings.Filter), nameof(LocalSmuSettings.FilterCount), nameof(LocalSmuSettings.HighCapacitance),
            nameof(LocalSmuSettings.Trigger), nameof(LocalSmuSettings.TriggerLine), nameof(LocalSmuSettings.Timeout)]),
        ("扫描", [nameof(LocalSmuSettings.Sweep), nameof(LocalSmuSettings.Start), nameof(LocalSmuSettings.Stop), nameof(LocalSmuSettings.Values)]),
        ("接线与关闭状态", [nameof(LocalSmuSettings.Bias), nameof(LocalSmuSettings.FourWire), nameof(LocalSmuSettings.Front), nameof(LocalSmuSettings.OffMode)])
    ];

    private readonly DeviceSMU device;
    private readonly ViewSMU curves = new();
    private readonly LocalSmuPulsePreview pulsePreview = new();
    private readonly DispatcherTimer resultRefreshTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(350) };
    private long communicationLogVersion = -1;
    private LocalSmuSettings settings;
    private Expander? pulseAdvancedEditor;
    private LocalSmuNode? node;
    private LocalSmuCapture? latest;
    private CancellationTokenSource? operation;
    internal LocalSmuSettings Settings => settings;

    private sealed record ReadingRow(int Index, double Source, double? RelativeTimeMs, double Voltage, double Current,
        double? Resistance, int? Status)
    {
        public double Power => Voltage * Current / 1000;
    }

    internal LocalSmuWindow(DeviceSMU device)
    {
        this.device = device;
        settings = device.DisplayConfig.LocalSettings?.Clone() ?? new();
        InitializeComponent();
        ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(this);
        DeviceTitle.Text = EngineLocalization.Format($"本地源表 · {device.Config.Name}");
        CurveHost.Content = curves;
        PulsePreviewHost.Content = pulsePreview;
        ParameterTabs.SelectionChanged += ParameterTabs_SelectionChanged;
        ResultTabs.SelectionChanged += ResultTabs_SelectionChanged;
        resultRefreshTimer.Tick += (_, _) => RefreshVisibleResultTab();
        BuildEditors(); RefreshIdentity();
        device.LocalResultAvailable += ResultAvailable;
        Closing += (_, e) =>
        {
            if (operation == null) return;
            e.Cancel = true; operation.Cancel(); Message.Text = EngineLocalization.Get("正在等待 SDK 返回并清理输出，完成后可关闭窗口。");
        };
        Closed += (_, _) =>
        {
            resultRefreshTimer.Stop();
            device.LocalResultAvailable -= ResultAvailable;
        };
    }

    internal void AttachNode(LocalSmuNode? value)
    {
        if (operation != null) { Message.Text = EngineLocalization.Get("正在执行，完成后再切换节点。"); return; }
        if (value == null && node != null)
        {
            settings = device.DisplayConfig.LocalSettings?.Clone() ?? new();
            BuildEditors();
        }
        if (value != null)
        {
            settings = value.LocalSettings?.Clone() ?? new LocalSmuSettings
            {
                FourWire = device.Config.Is4Wire, Front = device.Config.IsFront, Delay = device.Config.DelayTime,
                SourceRange = value.IsAutoRng ? 0 : value.SrcRng, MeasureRange = value.IsAutoRng ? 0 : value.LmtRng
            };
            settings.Channel = (Dao.SMUChannelType)(int)value.Channel;
            settings.IsSourceV = value.Source == SourceType.Voltage_V;
            settings.SourceValue = value.MeasureValue; settings.Limit = value.LimitValue;
            settings.CloseOutput = value.CloseOutputOnFinish;
            BuildEditors();
        }
        node = value;
        ApplyNodeButton.Visibility = value == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BuildEditors()
    {
        ParameterModeHost.Content = CreateEditor(EditableProperties.First(property => property.Name == nameof(LocalSmuSettings.Waveform)));
        BuildParameterTabs();
    }

    private void BuildParameterTabs()
    {
        bool pulse = settings.Waveform == SmuWaveform.Pulse;
        var tabs = EditableProperties
            .GroupBy(property => property.GetCustomAttribute<CategoryAttribute>()?.Category ?? "参数")
            .Where(group => (group.Key == PulseCategory) == pulse)
            .Select(group => new TabItem { Header = EngineLocalization.Get(group.Key), Tag = group })
            .ToArray();
        ParameterTabs.ItemsSource = tabs;
        ParameterTabs.SelectedItem = tabs[0];
        UpdateExecuteButton(settings.Waveform);
        if (ResultTabs.SelectedItem == PulsePreviewTab) RefreshVisibleResultTab();
    }

    private void ParameterTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, ParameterTabs)) return;
        foreach (TabItem tab in e.RemovedItems) tab.Content = null;
        pulseAdvancedEditor = null;
        if (ParameterTabs.SelectedItem is not TabItem selected || selected.Tag is not IGrouping<string, PropertyInfo> group) return;

        // Create the visible rows from the shared draft so overlapping fields always show the latest value.
        var panel = new StackPanel { Margin = new Thickness(12) };
        if (group.Key == PulseCategory)
        {
            AddFields(panel, PulseFields);
            var advanced = new StackPanel { Margin = new Thickness(0, 3, 0, 0) };
            foreach (var section in PulseAdvancedEditorGroups)
            {
                advanced.Children.Add(new TextBlock { Text = EngineLocalization.Get(section.Title), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 5) });
                AddFields(advanced, section.Fields);
            }
            pulseAdvancedEditor = new Expander
            {
                Header = EngineLocalization.Get("高级参数"), Content = advanced, Margin = new Thickness(0, 8, 0, 0),
                IsExpanded = settings.GetPulseControlError() != null
            };
            panel.Children.Add(pulseAdvancedEditor);
        }
        else
        {
            foreach (var property in group) panel.Children.Add(CreateEditor(property));
        }
        selected.Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = panel };
        UpdateParameterVisibility();
    }

    private void AddFields(Panel panel, string[] fields)
    {
        foreach (var field in fields)
            panel.Children.Add(CreateEditor(EditableProperties.First(property => property.Name == field)));
    }

    private DockPanel CreateEditor(PropertyInfo property)
    {
        DockPanel editor = PropertyEditorHelper.GenProperties(property, settings);
        editor.ToolTip = PropertyEditorHelper.GetDescription(Properties.Resources.ResourceManager, property);
        if (editor.Children.OfType<ComboBox>().FirstOrDefault() is { } choice)
        {
            if (property.Name == nameof(LocalSmuSettings.Sweep) && settings.Waveform == SmuWaveform.Pulse && settings.Sweep != SmuSweep.SourceMemory)
                choice.Items.Filter = item => item is not KeyValuePair<object?, string> { Key: SmuSweep.SourceMemory };
            choice.SelectionChanged += (_, _) =>
            {
                switch (choice.SelectedValue)
                {
                    case SmuWaveform waveform:
                        settings.Waveform = waveform;
                        BuildParameterTabs();
                        break;
                    case SmuSweep sweep:
                        settings.Sweep = sweep;
                        UpdateParameterVisibility();
                        break;
                    case SmuTrigger trigger:
                        settings.Trigger = trigger;
                        UpdateParameterVisibility();
                        break;
                }
            };
        }
        else if (property.Name == nameof(LocalSmuSettings.IsSourceV) && editor.Children.OfType<ToggleButton>().FirstOrDefault() is { } sourceMode)
        {
            sourceMode.Checked += (_, _) => { settings.IsSourceV = true; UpdateParameterVisibility(); };
            sourceMode.Unchecked += (_, _) => { settings.IsSourceV = false; UpdateParameterVisibility(); };
        }
        return editor;
    }

    private IEnumerable<DockPanel> VisibleTabEditors()
    {
        if ((ParameterTabs.SelectedItem as TabItem)?.Content is not ScrollViewer { Content: Panel panel }) return [];
        var rows = panel.Children.OfType<DockPanel>();
        return pulseAdvancedEditor?.Content is Panel advanced ? rows.Concat(advanced.Children.OfType<DockPanel>()) : rows;
    }

    private void UpdateParameterVisibility()
    {
        foreach (var editor in VisibleTabEditors())
        {
            string? property = (editor.Tag as PropertyInfo)?.Name;
            bool visible = property switch
            {
                nameof(LocalSmuSettings.SourceValue) => settings.Sweep == SmuSweep.Fixed,
                nameof(LocalSmuSettings.Start) or nameof(LocalSmuSettings.Stop) => settings.Sweep is SmuSweep.Linear or SmuSweep.Logarithmic,
                nameof(LocalSmuSettings.Points) => settings.Sweep is SmuSweep.Linear or SmuSweep.Logarithmic
                    || settings.Sweep == SmuSweep.Fixed && settings.Waveform == SmuWaveform.Pulse,
                nameof(LocalSmuSettings.Values) => settings.Sweep == SmuSweep.List
                    || settings.Sweep == SmuSweep.SourceMemory && settings.Waveform == SmuWaveform.DC,
                nameof(LocalSmuSettings.MemoryLimits) => settings.Sweep == SmuSweep.SourceMemory && settings.Waveform == SmuWaveform.DC,
                nameof(LocalSmuSettings.TriggerLine) => settings.Trigger == SmuTrigger.External,
                _ => true
            };
            editor.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            UpdateParameterUnit(editor, property);
        }
    }

    private void UpdateParameterUnit(DockPanel editor, string? property)
    {
        if (editor.Children.OfType<TextBlock>().FirstOrDefault() is not { } label) return;
        string sourceUnit = settings.IsSourceV ? "V" : "mA";
        string limitUnit = settings.IsSourceV ? "mA" : "V";
        string? caption = property switch
        {
            nameof(LocalSmuSettings.SourceValue) when settings.Waveform == SmuWaveform.Pulse => EngineLocalization.Format($"峰值 ({sourceUnit})"),
            nameof(LocalSmuSettings.SourceValue) => EngineLocalization.Format($"源值 ({sourceUnit})"),
            nameof(LocalSmuSettings.Points) when settings.Waveform == SmuWaveform.Pulse && settings.Sweep == SmuSweep.Fixed => EngineLocalization.Get("脉冲次数"),
            nameof(LocalSmuSettings.Points) => EngineLocalization.Get("扫描点数"),
            nameof(LocalSmuSettings.Limit) => EngineLocalization.Format($"保护限值 ({limitUnit})"),
            nameof(LocalSmuSettings.Bias) => EngineLocalization.Format($"基线 ({sourceUnit})"),
            nameof(LocalSmuSettings.SourceRange) when settings.Waveform == SmuWaveform.Pulse =>
                EngineLocalization.Format($"固定源量程 ({(settings.IsSourceV ? "V" : "A")})"),
            nameof(LocalSmuSettings.MeasureRange) when settings.Waveform == SmuWaveform.Pulse =>
                EngineLocalization.Format($"固定测量量程 ({(settings.IsSourceV ? "A" : "V")})"),
            _ => null
        };
        if (caption != null) label.Text = caption;
    }

    private void UpdateExecuteButton(SmuWaveform waveform)
    {
        ExecuteButton.Content = EngineLocalization.Get(waveform == SmuWaveform.Pulse ? "执行脉冲" : "执行直流");
        RefreshSuggestedPulseSettingsButton();
    }

    private bool CanFillSuggestedPulseSettings()
    {
        if (settings.Waveform != SmuWaveform.Pulse || !device.LocalSession.IsOpen) return false;
        string? model = device.LocalSession.Idn.Split(',', StringSplitOptions.TrimEntries).ElementAtOrDefault(1);
        return string.Equals(model, "MODEL 2604B", StringComparison.OrdinalIgnoreCase)
            || string.Equals(model, "2604B", StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshSuggestedPulseSettingsButton()
    {
        SuggestedPulseSettingsButton.Visibility = CanFillSuggestedPulseSettings() ? Visibility.Visible : Visibility.Collapsed;
        SuggestedPulseSettingsButton.IsEnabled = operation == null;
    }

    private void SuggestedPulseSettings_Click(object sender, RoutedEventArgs e)
    {
        if (operation != null || !CanFillSuggestedPulseSettings()) return;
        try
        {
            Keyboard.ClearFocus();
            ValidateEditorInput();
            settings.ApplyKeithley2604BPulseSettings();
            BuildParameterTabs();
            if (pulseAdvancedEditor != null) pulseAdvancedEditor.IsExpanded = true;
            Message.Text = EngineLocalization.Get("已填入 2604B 固定量程和兼容采样设置，请确认后执行。");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            if (pulseAdvancedEditor != null) pulseAdvancedEditor.IsExpanded = true;
            Message.Text = ex.Message;
        }
    }

    private void RefreshIdentity()
    {
        RefreshSuggestedPulseSettingsButton();
        Identity.Text = string.IsNullOrWhiteSpace(device.LocalSession.Idn) ? EngineLocalization.Get("尚未连接。连接只查询型号；点击执行才会开启输出。")
            : $"{device.LocalSession.Idn}  ·  {device.LocalSession.Status}";
        Capabilities.Text = device.LocalSession.LocalFamily switch
        {
            1 => EngineLocalization.Get("2400：V/I、直流电阻（自动/手动/偏置补偿）、线性/对数/列表/源记忆扫描、2/4 线及 Ohms Guard、SDM 间接脉冲、高阻/零/Guard 关闭状态。"),
            2 => EngineLocalization.Get("2430：2400 系列的直流测量与扫描，以及专用脉冲输出（当前仅输出，脉宽 0.15～5 ms）。专用脉冲不能并发测量 V/I。"),
            3 => EngineLocalization.Get("原始 2600：V/I、直流电阻、功率、线性/对数/列表扫描、2/4 线和关闭状态。本协议不在此型号上启用 A/B 定时脉冲。"),
            4 => EngineLocalization.Get("2600 A/B：V/I、直流电阻、功率、线性/对数/列表扫描、仪器定时脉冲、2/4 线及高电容模式。通道数、量程和脉冲指标取决于实际型号。"),
            _ => EngineLocalization.Get("尚未识别到支持高级功能的仪器。可先编辑参数；连接后按 IDN 和原生 SDK 判断能力。未知型号或旧 DLL 会明确拒绝执行。")
        };
    }

    private async void Command_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string command }) return;
        if (operation != null)
        {
            if (command is "Close" or "CloseOutput") { operation.Cancel(); Message.Text = EngineLocalization.Get("已请求停止；等待 SDK 返回后关闭输出并释放连接。"); }
            return;
        }
        Keyboard.ClearFocus();
        var snapshot = settings.Clone();
        var resultDatabase = device.CaptureLocalResultDatabase();
        var activeOperation = new CancellationTokenSource();
        operation = activeOperation;
        ParameterModeHost.IsEnabled = false;
        ParameterTabs.IsEnabled = false; ExecuteButton.IsEnabled = false;
        RefreshSuggestedPulseSettingsButton();
        LocalSmuCapture? acquired = null;
        ObservableCollection<ReadingRow>? liveReadings = null;
        IEnumerable? previousReadings = null;
        string? settingsSaveError = null;
        try
        {
            if (command == "Advanced") ValidateDraft(snapshot, execution: true);
            Message.Text = EngineLocalization.Get("正在执行…");
            var connection = LocalSmuConnection.From(device.Config, (int)device.DisplayConfig.LocalBaudRate);
            var parameters = new LocalSmuParameters { Channel = snapshot.Channel, AdvancedSettings = snapshot };
            Action<IReadOnlyList<LocalSmuPulsePoint>>? pulseProgress = null;
            if (command == "Advanced" && node == null && connection.DeviceType == cvColorVision.Pss_Type.Keithley_2600
                && snapshot.Waveform == SmuWaveform.Pulse && snapshot.Operation != SmuOperation.SourceOnly)
            {
                double[] sources = snapshot.SourceValues();
                var rows = new ObservableCollection<ReadingRow>();
                liveReadings = rows;
                pulseProgress = batch => Dispatcher.InvokeAsync(() =>
                {
                    if (!ReferenceEquals(operation, activeOperation) || activeOperation.IsCancellationRequested || acquired != null) return;
                    if (!ReferenceEquals(Readings.ItemsSource, rows))
                    {
                        previousReadings = Readings.ItemsSource;
                        Readings.ItemsSource = rows;
                    }
                    foreach (var point in batch)
                    {
                        if ((uint)point.Index >= (uint)sources.Length) continue;
                        double? resistance = LocalSmuDetails.ResistanceFromVI(point.Voltage, point.Current);
                        if (snapshot.Measurement == SmuMeasurement.Resistance)
                            resistance = double.IsFinite(point.Resistance) && Math.Abs(point.Resistance) < 1e36 ? point.Resistance : null;
                        rows.Add(new ReadingRow(point.Index + 1, sources[point.Index], point.TimestampSeconds * 1000,
                            point.Voltage, point.Current, resistance, point.Status));
                    }
                    Message.Text = EngineLocalization.Format($"正在读回脉冲测量结果（{rows.Count} / {sources.Length} 点）…");
                }, DispatcherPriority.Background);
            }
            var capture = await device.ExecuteLocalSmuAsync(command, connection, parameters, command == "Advanced",
                device.DisplayConfig.IsUseLimitSigned, activeOperation.Token, pulseProgress: pulseProgress);
            if (capture != null)
            {
                acquired = capture;
                if (command == "Advanced" && node == null && snapshot.Waveform == SmuWaveform.Pulse)
                    settingsSaveError = SaveDeviceSettings(snapshot);
                // Retain acquired data if persistence fails, while still reporting the failure.
                device.PublishLocalSmu(capture, 0, resultDatabase);
                int id = await System.Threading.Tasks.Task.Run(() => LocalSmuResultService.Save(capture, device.Code, resultDatabase));
                activeOperation.Token.ThrowIfCancellationRequested();
                Message.Text = capture.HasMeasurements ? EngineLocalization.Format($"完成：{capture.Voltages.Length} 点，{capture.TotalTime} ms，结果 ID {id}。") : EngineLocalization.Get("输出设置完成；本次未执行测量。");
            }
            else
            {
                if (command is "Close" or "CloseOutput") device.ClearLocalSmuReadings(snapshot.Channel, command == "Close");
                Message.Text = EngineLocalization.Get("操作完成。");
            }
        }
        catch (OperationCanceledException)
        {
            Message.Text = EngineLocalization.Get("已取消。");
            if (acquired != null && device.LocalSession.IsOpen)
            {
                try { await device.LocalSession.CloseOutputAsync(acquired.Parameters.Channel, expectedGeneration: acquired.Generation); }
                catch (Exception ex) { Message.Text = EngineLocalization.Format($"已取消；输出清理未完成：{ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            Message.Text = ex.Message;
            device.LocalSession.RecordCommunication(EngineLocalization.Format($"本地源表操作失败：{ex.Message}"));
            MQTTServiceBase.log.Error("本地源表操作失败", ex);
        }
        finally
        {
            if (liveReadings != null && ReferenceEquals(Readings.ItemsSource, liveReadings)) Readings.ItemsSource = previousReadings;
            if (settingsSaveError != null) Message.Text += Environment.NewLine + settingsSaveError;
            ParameterModeHost.IsEnabled = true;
            operation = null; activeOperation.Dispose(); ParameterTabs.IsEnabled = true; ExecuteButton.IsEnabled = true; RefreshIdentity();
        }
    }

    private void ResultAvailable(LocalSmuCapture capture)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => ResultAvailable(capture)); return; }
        latest = capture;
        var timestamps = capture.Details?.RelativeTimestampsSeconds;
        bool hasTimestamps = timestamps?.Length == capture.Voltages.Length;
        Readings.ItemsSource = Enumerable.Range(0, capture.Voltages.Length).Select(i => new ReadingRow(i + 1,
            capture.Details?.SourceValues[i] ?? capture.Parameters.MeasureValue, hasTimestamps ? timestamps![i] * 1000 : null,
            capture.Voltages[i], capture.Currents[i],
            capture.Details?.Settings.Measurement == SmuMeasurement.Resistance ? capture.Details.Resistance[i]
                : LocalSmuDetails.ResistanceFromVI(capture.Voltages[i], capture.Currents[i]), capture.Details?.Status[i])).ToArray();
        curves.ClearResults();
        if (capture.HasMeasurements) curves.AddViewResultSMU(LocalSmuResultService.CreateView(capture, device.Code, 0));
    }

    private void ResultTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, ResultTabs)) return;
        if (ResultTabs.SelectedItem == CommunicationTab || ResultTabs.SelectedItem == PulsePreviewTab)
        {
            RefreshVisibleResultTab();
            resultRefreshTimer.Start();
        }
        else resultRefreshTimer.Stop();
    }

    private void RefreshVisibleResultTab()
    {
        if (ResultTabs.SelectedItem == PulsePreviewTab)
        {
            pulsePreview.Update(settings, device.Config.DevType == cvColorVision.Pss_Type.Keithley_2600);
            return;
        }
        if (ResultTabs.SelectedItem != CommunicationTab || device.LocalSession.CommunicationLogVersion == communicationLogVersion) return;

        string text = device.LocalSession.GetCommunicationLog(out communicationLogVersion);
        int selectionStart = CommunicationLog.SelectionStart, selectionLength = CommunicationLog.SelectionLength;
        double vertical = CommunicationLog.VerticalOffset, horizontal = CommunicationLog.HorizontalOffset;
        bool follow = selectionLength == 0 && vertical + CommunicationLog.ViewportHeight >= CommunicationLog.ExtentHeight - 1;
        CommunicationLog.Text = text;
        if (follow) CommunicationLog.ScrollToEnd();
        else
        {
            selectionStart = Math.Min(selectionStart, text.Length);
            CommunicationLog.Select(selectionStart, Math.Min(selectionLength, text.Length - selectionStart));
            CommunicationLog.ScrollToVerticalOffset(vertical);
            CommunicationLog.ScrollToHorizontalOffset(horizontal);
        }
    }

    private void CopyCommunicationLog_Click(object sender, RoutedEventArgs e)
    {
        string text = device.LocalSession.GetCommunicationLog(out _);
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); Message.Text = EngineLocalization.Get("已复制通信日志。"); }
        catch (ExternalException ex) { Message.Text = EngineLocalization.Format($"复制日志失败：{ex.Message}"); }
    }

    private void ConnectionSettings_Click(object sender, RoutedEventArgs e)
    {
        if (operation == null) device.EditCommand.Execute(null);
    }
    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (operation == null) { Command_Click(new Button { Tag = "CloseOutput" }, e); return; }
        operation?.Cancel();
        if (operation != null) Message.Text = EngineLocalization.Get("已请求取消；等待正在执行的 SDK 调用返回后清理输出。");
    }
    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Keyboard.ClearFocus(); ValidateDraft(settings);
            Message.Text = SaveDeviceSettings(settings) ?? EngineLocalization.Get("本地源表参数已保存。");
        }
        catch (Exception ex) { Message.Text = ex.Message; }
    }

    private string? SaveDeviceSettings(LocalSmuSettings snapshot)
    {
        var previous = device.DisplayConfig.LocalSettings;
        device.DisplayConfig.LocalSettings = snapshot.Clone();
        if (ConfigHandler.GetInstance().TrySave(DisplayConfigManager.Instance, out string error)) return null;
        device.DisplayConfig.LocalSettings = previous;
        return EngineLocalization.Format($"本地源表参数保存失败：{error}");
    }
    private void ApplyNode_Click(object sender, RoutedEventArgs e)
    {
        if (node == null || operation != null) return;
        try
        {
            Keyboard.ClearFocus(); ValidateDraft(settings);
            node.LocalSettings = settings.Clone(); node.Channel = (SMUChannelType)(int)settings.Channel;
            node.Source = settings.IsSourceV ? SourceType.Voltage_V : SourceType.Current_I;
            node.MeasureValue = settings.SourceValue; node.LimitValue = settings.Limit;
            node.CloseOutputOnFinish = settings.CloseOutput;
            Message.Text = EngineLocalization.Get("参数已应用到节点，请保存流程。");
        }
        catch (Exception ex) { Message.Text = ex.Message; }
    }

    private void ValidateDraft(LocalSmuSettings draft, bool execution = false)
    {
        try
        {
            ValidateEditorInput();
            draft.Validate(device.Config.DevType, device.DisplayConfig.IsUseLimitSigned);
            if (execution && draft.Waveform == SmuWaveform.Pulse && draft.GetPulseControlError() is { } error)
                throw new ArgumentException(error);
        }
        catch (ArgumentException)
        {
            if (pulseAdvancedEditor != null) pulseAdvancedEditor.IsExpanded = true;
            throw;
        }
    }

    private void ValidateEditorInput()
    {
        foreach (var row in VisibleTabEditors())
        {
            if (row.Visibility == Visibility.Collapsed || row.Tag is not PropertyInfo property
                || !row.Children.OfType<TextBox>().Any(Validation.GetHasError)) continue;
            string title = PropertyEditorHelper.GetDisplayName(Properties.Resources.ResourceManager, property);
            throw new ArgumentException(EngineLocalization.Format($"{title} 输入无效，请输入数值。"));
        }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (latest == null) { Message.Text = EngineLocalization.Get("请先执行一次测量或输出操作。"); return; }
        var dialog = new SaveFileDialog { Filter = EngineLocalization.Get("源表结果 (*.json)|*.json"), FileName = $"SMU-{latest.CapturedAt:yyyyMMdd-HHmmss}.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, JsonConvert.SerializeObject(new { latest.CapturedAt, latest.TotalTime,
                VoltageUnit = "V", CurrentUnit = "mA", ResistanceUnit = "Ohm", PowerUnit = "W", latest.HasMeasurements,
                Voltage = latest.Voltages, Current = latest.Currents, Power = latest.Voltages.Zip(latest.Currents, (v, i) => v * i / 1000), latest.Details }, Formatting.Indented));
            Message.Text = EngineLocalization.Get("结果已导出。");
        }
        catch (Exception ex) { Message.Text = ex.Message; }
    }
}
