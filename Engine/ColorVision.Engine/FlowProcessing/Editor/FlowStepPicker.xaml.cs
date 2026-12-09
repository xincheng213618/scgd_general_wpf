using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ColorVision.Engine.FlowProcessing.Editor;

internal sealed record FlowStepPickerItem(Type NodeType, string Title, string Category);

internal partial class FlowStepPicker : UserControl
{
    private readonly IReadOnlyList<FlowStepPickerItem> _steps;
    private readonly Action<Type> _choose;
    private readonly Action _close;

    internal FlowStepPicker(IReadOnlyList<FlowStepPickerItem> steps, string placementLabel, Action<Type> choose, Action close)
    {
        _steps = steps;
        _choose = choose;
        _close = close;
        InitializeComponent();
        PlacementText.Text = placementLabel;
        RefreshResults();
    }

    internal void FocusSearch()
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (IsVisible)
                SearchBox.Focus();
        }));
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (EmptyText != null)
            RefreshResults();
    }

    private void RefreshResults()
    {
        string[] terms = SearchBox.Text.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        ResultList.ItemsSource = terms.Length == 0 ? _steps : _steps.Where(step => terms.All(term =>
            step.Title.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
            step.Category.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
            step.NodeType.Name.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
        bool hasResults = ResultList.HasItems;
        ResultList.SelectedIndex = hasResults ? 0 : -1;
        EmptyText.Visibility = hasResults ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ResultList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(ResultList, source) is not ListBoxItem { Content: FlowStepPickerItem step })
            return;

        e.Handled = true;
        _choose(step.NodeType);
    }

    private void Picker_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _close();
        }
        else if (e.Key == Key.Enter && ResultList.SelectedItem is FlowStepPickerItem step)
        {
            e.Handled = true;
            _choose(step.NodeType);
        }
        else if (SearchBox.IsKeyboardFocusWithin && ResultList.HasItems && e.Key is Key.Down or Key.Up)
        {
            e.Handled = true;
            int offset = e.Key == Key.Down ? 1 : -1;
            ResultList.SelectedIndex = Math.Clamp(ResultList.SelectedIndex + offset, 0, ResultList.Items.Count - 1);
            ResultList.ScrollIntoView(ResultList.SelectedItem);
        }
    }
}
