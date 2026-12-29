using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using ColorVision.UI;
using log4net;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ColorVision.Engine.FlowProcessing;

public partial class FlowQuickPicker : UserControl
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(FlowQuickPicker));
    private FlowPickerCatalog? catalog;
    private RadioButton? scope;

    public static readonly DependencyProperty CurrentFlowProperty = DependencyProperty.Register(
        nameof(CurrentFlow), typeof(FlowParam), typeof(FlowQuickPicker));

    public FlowParam? CurrentFlow
    {
        get => (FlowParam?)GetValue(CurrentFlowProperty);
        set => SetValue(CurrentFlowProperty, value);
    }

    public static readonly DependencyProperty RecentManualFlowsProperty = DependencyProperty.Register(
        nameof(RecentManualFlows), typeof(string[]), typeof(FlowQuickPicker),
        new FrameworkPropertyMetadata(Array.Empty<string>(), FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public string[] RecentManualFlows
    {
        get => (string[]?)GetValue(RecentManualFlowsProperty) ?? [];
        set => SetValue(RecentManualFlowsProperty, value);
    }

    public IFlowPickerGroupProvider? GroupProvider { get; set; }
    public Func<TemplateModel<FlowParam>, Task<bool>>? SelectTemplateAsync { get; set; }

    public FlowQuickPicker() => InitializeComponent();

    private IReadOnlyList<FlowPickerGroup> ReadGroups()
    {
        var groups = new List<FlowPickerGroup>();
        IEnumerable<IFlowPickerGroupProvider> providers = GroupProvider is { } project
            ? [project] : AssemblyHandler.Instance.LoadImplementations<IFlowPickerGroupProvider>();
        foreach (var provider in providers)
        {
            try { groups.AddRange(provider.GetGroups()); }
            catch (Exception ex) { Log.Warn($"Could not read flow groups from {provider.GetType().FullName}.", ex); }
        }
        return groups;
    }

    private void Flyout_Opened(object sender, EventArgs e)
    {
        Search.Clear();
        catalog = new FlowPickerCatalog(TemplateFlow.Params, ReadGroups());
        GroupTab.Visibility = catalog.Group.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        GroupTab.Content = EngineLocalization.Format($"当前组 {catalog.Group.Length}");
        AllTab.Content = EngineLocalization.Format($"全部 {catalog.All.Length}");
        scope = catalog.Group.Length > 0 ? GroupTab : catalog.Recent(RecentManualFlows).Length > 0 ? RecentTab : AllTab;
        RefreshRows();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (Flyout.IsOpen) Keyboard.Focus(Search);
        });
    }

    private void Flyout_Closed(object sender, EventArgs e)
    {
        catalog = null;
        Results.ItemsSource = null;
    }

    private void Picker_Unloaded(object sender, RoutedEventArgs e) => TriggerButton.IsChecked = false;

    private void RefreshRows(bool selectFirstMatch = false)
    {
        if (catalog == null || scope == null) return;
        bool searching = !string.IsNullOrWhiteSpace(Search.Text);
        var tab = searching ? AllTab : scope;
        tab.IsChecked = true;
        var items = searching ? catalog.Search(Search.Text) : tab == GroupTab ? catalog.Group :
            tab == RecentTab ? catalog.Recent(RecentManualFlows) : catalog.All;
        var rows = items.Select(item => item with { IsCurrent = item.Template.Id == CurrentFlow?.Id, Query = Search.Text }).ToArray();
        ScopeLabel.Text = searching && catalog.Group.Length > 0 ? EngineLocalization.Get("FlowPickerMatches") :
            tab == GroupTab ? EngineLocalization.Format($"{catalog.GroupName} · 按步骤顺序") :
            tab == RecentTab ? EngineLocalization.Get("FlowPickerRecent") : EngineLocalization.Get("FlowPickerByName");
        CountLabel.Text = EngineLocalization.Format($"共 {rows.Length} 项");
        Empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = EngineLocalization.Get(tab == RecentTab ? "FlowPickerNoRecent" : "FlowPickerNoResults");
        Results.ItemsSource = rows;
        Results.SelectedIndex = selectFirstMatch && searching && rows.Length > 0 ? 0 : Array.FindIndex(rows, r => r.IsCurrent);
        if (rows.Length > 0) Results.ScrollIntoView(Results.SelectedItem ?? rows[0]);
    }

    private void Scope_Click(object sender, RoutedEventArgs e)
    {
        scope = (RadioButton)sender;
        if (Search.Text.Length == 0) RefreshRows();
        else Search.Clear();
        Search.Focus();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => RefreshRows(selectFirstMatch: true);

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        Search.Clear();
        Search.Focus();
    }

    private void Panel_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            TriggerButton.IsChecked = false;
            TriggerButton.Focus();
        }
        else if (e.Key == Key.Enter && (Search.IsKeyboardFocusWithin || Results.IsKeyboardFocusWithin))
        {
            e.Handled = true;
            if (Results.SelectedItem is FlowPickerItem item) Commit(item);
        }
        else if (Search.IsKeyboardFocusWithin && e.Key is Key.Down or Key.Up && Results.Items.Count > 0)
        {
            e.Handled = true;
            int index = Results.SelectedIndex;
            if (index < 0 && e.Key == Key.Up) index = 0;
            Results.SelectedIndex = (index + (e.Key == Key.Down ? 1 : -1) + Results.Items.Count) % Results.Items.Count;
            Results.ScrollIntoView(Results.SelectedItem);
        }
    }

    private void Results_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Results, e.OriginalSource as DependencyObject) is ListBoxItem { IsSelected: true, DataContext: FlowPickerItem item })
        {
            e.Handled = true;
            Commit(item);
        }
    }

    private async void Commit(FlowPickerItem item)
    {
        if (SelectTemplateAsync is not { } select || !IsEnabled || !TemplateFlow.Params.Contains(item.Template))
        {
            TriggerButton.IsChecked = false;
            return;
        }
        if (Pin.IsChecked != true)
        {
            TriggerButton.IsChecked = false;
            TriggerButton.Focus();
        }
        if (await select(item.Template))
            SetCurrentValue(RecentManualFlowsProperty, RecentManualFlows.Prepend(item.HistoryKey).Distinct().Take(9).ToArray());

        if (Flyout.IsOpen)
        {
            RefreshRows();
            Search.Focus();
        }
    }
}
