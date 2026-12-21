using ColorVision.Common.MVVM;
using ColorVision.Engine.Templates;
using System;
using System.Collections;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Globalization;
using System.Windows;
using System.Windows.Input;

namespace ColorVision.Engine.Services.Devices.Algorithm
{
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class DisplayAlgorithmFileAttribute : Attribute
    {
        public string Filter { get; }

        public DisplayAlgorithmFileAttribute(string filter = "")
        {
            Filter = filter;
        }
    }

    public abstract class DisplayAlgorithmConfigBase : ViewModelBase
    {
        [DisplayAlgorithmFile]
        [Display(Order = -1000)]
        public string ImageFilePath
        {
            get => _imageFilePath;
            set
            {
                _imageFilePath = value;
                OnPropertyChanged();
            }
        }
        private string _imageFilePath = string.Empty;
    }

    public class SingleTemplateDisplayAlgorithmConfig : DisplayAlgorithmConfigBase
    {
        private DisplayAlgorithmPreferences? _preferences;
        private SubmittedTemplates? _baseline;
        private DisplayAlgorithmTemplateSelection? Secondary => (this as DualTemplateDisplayAlgorithmConfig)?.SecondaryTemplate;

        [Display(Order = 0)]
        public DisplayAlgorithmTemplateSelection Template { get; set; }

        public SingleTemplateDisplayAlgorithmConfig(DisplayAlgorithmTemplateSelection template)
        {
            Template = template;
        }

        internal void BindPreferences(string algorithm, string deviceCode)
        {
            _preferences = DisplayAlgorithmPreferences.Current;
            _baseline = new(algorithm, deviceCode, Template.SelectedName, Secondary?.SelectedName);
            var saved = _preferences.Selections.FirstOrDefault(item => item.Algorithm == algorithm && item.DeviceCode == deviceCode);
            if (saved != null) RestoreTemplates(saved);
            PropertyChangedEventManager.AddHandler(_preferences, PreferencesChanged, nameof(DisplayAlgorithmPreferences.Selections));
        }

        private void PreferencesChanged(object? sender, PropertyChangedEventArgs e)
        {
            // Another window may have submitted while this editor has an unfinished pair.
            if (_baseline == null || Template.SelectedName != _baseline.Main || Secondary?.SelectedName != _baseline.Secondary)
                return;
            var latest = _preferences!.Selections.FirstOrDefault();
            if (latest != null && latest != _baseline && latest.Algorithm == _baseline.Algorithm && latest.DeviceCode == _baseline.DeviceCode)
                RestoreTemplates(latest);
        }

        private void RestoreTemplates(SubmittedTemplates saved)
        {
            Template.Restore(saved.Main);
            Secondary?.Restore(saved.Secondary);
            _baseline = saved with { Main = Template.SelectedName, Secondary = Secondary?.SelectedName };
        }

        internal string? MissingTemplate => Template.MissingMessage ?? Secondary?.MissingMessage;

        internal void RememberSubmission()
        {
            if (_baseline == null || _preferences != DisplayAlgorithmPreferences.Current) return;
            _baseline = _baseline with { Main = Template.SelectedName, Secondary = Secondary?.SelectedName };
            _preferences.Remember(_baseline);
        }
    }

    public class DualTemplateDisplayAlgorithmConfig : SingleTemplateDisplayAlgorithmConfig
    {
        [Display(Order = 10)]
        public DisplayAlgorithmTemplateSelection SecondaryTemplate { get; set; }

        public DualTemplateDisplayAlgorithmConfig(
            DisplayAlgorithmTemplateSelection template,
            DisplayAlgorithmTemplateSelection secondaryTemplate)
            : base(template)
        {
            SecondaryTemplate = secondaryTemplate;
        }
    }

    public class CieFileDisplayAlgorithmConfig : SingleTemplateDisplayAlgorithmConfig
    {
        [DisplayName("CIE文件")]
        [DisplayAlgorithmFile]
        public string CIEFileName { get; set; } = string.Empty;

        public CieFileDisplayAlgorithmConfig(DisplayAlgorithmTemplateSelection template)
            : base(template)
        {
        }
    }

    public sealed class DisplayAlgorithmTemplateSelection : ViewModelBase
    {
        private readonly IEnumerable _itemsSource;
        private readonly Func<int>? _selectedIndexGetter;
        private readonly Action<int>? _selectedIndexSetter;
        private readonly int _editorIndexOffset;

        [Browsable(false)]
        public string DisplayName => Properties.Resources.ResourceManager.GetString(_displayName, CultureInfo.CurrentUICulture) ?? _displayName;
        private readonly string _displayName;

        [Browsable(false)]
        public ITemplate Template { get; }

        [Browsable(false)]
        public string ValidationMessage => Properties.Resources.ResourceManager.GetString(_validationMessage, CultureInfo.CurrentUICulture) ?? _validationMessage;
        private readonly string _validationMessage;

        [Browsable(false)]
        public IEnumerable ItemsSource => _itemsSource;

        [Browsable(false)]
        public ICommand EditCommand { get; }

        public int SelectedIndex
        {
            get => _selectedIndexGetter?.Invoke() ?? _selectedIndex;
            set
            {
                _selectedIndex = value;
                _selectedIndexSetter?.Invoke(value);
                if (value >= 0) _expectedName = SelectedName;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedValue));
                OnPropertyChanged(nameof(SelectedName));
                OnPropertyChanged(nameof(MissingMessage));
            }
        }
        private int _selectedIndex;

        [Browsable(false)]
        public object? SelectedValue => GetSelectedValue();

        [Browsable(false)]
        public string SelectedName => GetSelectedName();

        private string? _expectedName;
        [Browsable(false)]
        public string? MissingMessage => SelectedIndex < 0 && !string.IsNullOrEmpty(_expectedName) && FindUniqueIndex(_expectedName) < 0
            ? $"{ValidationMessage} ({_expectedName})" : null;

        internal void Restore(string? name)
        {
            _expectedName = name;
            SelectedIndex = string.IsNullOrEmpty(name) ? -1 : FindUniqueIndex(name);
        }

        private int FindUniqueIndex(string name)
        {
            // Use the actual picker order. Some algorithms expose a custom list, and database IDs can change on reorder.
            int index = 0, match = -1;
            foreach (object item in ItemsSource)
            {
                if (ItemName(item) == name)
                {
                    if (match != -1) return -1;
                    match = index;
                }
                index++;
            }
            return match;
        }

        public DisplayAlgorithmTemplateSelection(
            string displayName,
            ITemplate template,
            string validationMessage,
            Func<IEnumerable>? itemsSource = null,
            int selectedIndex = 0,
            Func<int>? selectedIndexGetter = null,
            Action<int>? selectedIndexSetter = null,
            int editorIndexOffset = 0)
        {
            _displayName = displayName;
            Template = template;
            _validationMessage = validationMessage;
            _itemsSource = itemsSource?.Invoke() ?? template.ItemsSource;
            _selectedIndex = selectedIndex;
            _selectedIndexGetter = selectedIndexGetter;
            _selectedIndexSetter = selectedIndexSetter;
            _editorIndexOffset = editorIndexOffset;
            EditCommand = new RelayCommand(_ => OpenTemplateEditor());
        }

        public bool TryGetValue<T>(out T value)
        {
            if (SelectedValue is T typedValue)
            {
                value = typedValue;
                return true;
            }

            value = default!;
            return false;
        }

        public bool IsSelectionValid()
        {
            return SelectedIndex >= 0 && SelectedIndex < ItemsSource.Cast<object>().Count();
        }

        private object? GetSelectedValue()
        {
            object? selectedItem = ItemsSource.Cast<object>().ElementAtOrDefault(SelectedIndex);
            if (selectedItem == null)
            {
                return null;
            }

            return selectedItem.GetType().GetProperty("Value")?.GetValue(selectedItem) ?? selectedItem;
        }

        private string GetSelectedName() => ItemName(ItemsSource.Cast<object>().ElementAtOrDefault(SelectedIndex));

        private static string ItemName(object? selectedItem)
        {
            if (selectedItem == null) return string.Empty;
            if (selectedItem is TemplateBase template) return template.Key;

            return selectedItem.GetType().GetProperty("Key")?.GetValue(selectedItem)?.ToString()
                ?? selectedItem.ToString()
                ?? string.Empty;
        }

        private void OpenTemplateEditor()
        {
            var window = Template.CreateManagerWindow(SelectedIndex + _editorIndexOffset);
            window.Owner = Application.Current.GetActiveWindow();
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            window.Show();
        }
    }
}
