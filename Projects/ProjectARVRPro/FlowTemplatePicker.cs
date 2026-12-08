using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using ProjectARVRPro.Process;
using System.Collections.ObjectModel;
using System.Windows.Controls;
using System.Windows.Data;

namespace ProjectARVRPro;

internal sealed class FlowTemplatePicker : IDisposable
{
    private readonly ComboBox _selector;
    private readonly Action<int> _onSelectedIndex;
    private ObservableCollection<TemplateModel<FlowParam>>? _allTemplates;
    private ListCollectionView? _view;
    private HashSet<string>? _groupTemplateNames;
    private bool _updatingSelection;

    internal FlowTemplatePicker(ComboBox selector, Action<int> onSelectedIndex)
    {
        _selector = selector;
        _onSelectedIndex = onSelectedIndex;
        _selector.SelectionChanged += SelectionChanged;
    }

    internal void ShowTemplates(ObservableCollection<TemplateModel<FlowParam>> allTemplates, IEnumerable<ProcessMeta> groupSteps,
        bool onlyActiveGroup, int selectedFullIndex)
    {
        bool filterChanged = _groupTemplateNames != null || onlyActiveGroup;
        _groupTemplateNames = onlyActiveGroup
            ? groupSteps.Select(step => step.FlowTemplate).Where(name => !string.IsNullOrWhiteSpace(name)).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        _updatingSelection = true;
        try
        {
            if (!ReferenceEquals(allTemplates, _allTemplates))
            {
                var oldView = _view;
                _allTemplates = allTemplates;
                _view = new ListCollectionView(allTemplates) { Filter = IsVisible };
                _selector.ItemsSource = _view;
                oldView?.DetachFromSourceCollection();
            }
            else if (filterChanged)
            {
                _view?.Refresh();
            }

            ApplySelection(selectedFullIndex);
        }
        finally
        {
            _updatingSelection = false;
        }
    }

    internal void RestoreSelection(int selectedFullIndex)
    {
        _updatingSelection = true;
        try
        {
            ApplySelection(selectedFullIndex);
        }
        finally
        {
            _updatingSelection = false;
        }
    }

    private void ApplySelection(int fullIndex)
    {
        var template = _allTemplates != null && fullIndex >= 0 && fullIndex < _allTemplates.Count ? _allTemplates[fullIndex] : null;
        _selector.SelectedItem = template != null && _view?.Contains(template) == true ? template : null;
    }

    private bool IsVisible(object item) => item is TemplateModel<FlowParam> template &&
        (_groupTemplateNames == null || _groupTemplateNames.Contains(template.Key));

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingSelection || _allTemplates == null || _selector.SelectedItem is not TemplateModel<FlowParam> template)
            return;

        int index = _allTemplates.IndexOf(template);
        if (index >= 0) _onSelectedIndex(index);
    }

    public void Dispose()
    {
        _selector.SelectionChanged -= SelectionChanged;
        _selector.ItemsSource = null;
        _view?.DetachFromSourceCollection();
        _view = null;
        _allTemplates = null;
    }
}
