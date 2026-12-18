using LocalizedText = global::ProjectKB.DisplayText;
using ColorVision.Common.Utilities;
using ColorVision.Engine.Templates.Flow;
using ColorVision.UI;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ProjectKB
{
    /// <summary>
    /// EditRecipeWindow.xaml 的交互逻辑
    /// </summary>
    public partial class EditRecipeWindow : Window
    {
        private readonly ObservableCollection<RecipeEditorItem> _recipeRows = new();
        private RecipeManager _recipeManager = null!;
        private RecipeEditorItem? _selectedRecipeRow;
        private KBRecipeConfig? _observedRecipeConfig;
        private bool _isClosed;

        public EditRecipeWindow()
        {
            InitializeComponent();
            ColorVision.Themes.ThemeManagerExtensions.ApplyCaption(this);
        }

        private void Window_Initialized(object sender, EventArgs e)
        {
            _recipeManager = RecipeManager.GetInstance();
            _recipeManager.SyncTemplateRecipes(removeDeletedRecipes: true);

            RecipeDataGrid.ItemsSource = _recipeRows;
            CopySourceComboBox.ItemsSource = _recipeRows;

            string currentTemplateName = GetCurrentTemplateName();
            if (!string.IsNullOrWhiteSpace(currentTemplateName))
            {
                _recipeManager.SetCurrentTemplate(currentTemplateName);
            }

            RefreshRecipeRows();
            SelectInitialRecipe();
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            _recipeManager.Save();
            this.Close();
        }

        private void Reset_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedRecipeRow == null) return;

            _recipeManager.ApplyDefaultTo(_selectedRecipeRow.Config);
            RefreshSelectedRecipeEditor();
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            _recipeManager.Save();
            this.Close();
        }

        private void RecipeDataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            SelectRecipe(RecipeDataGrid.SelectedItem as RecipeEditorItem);
        }

        private void CopyFrom_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedRecipeRow == null || CopySourceComboBox.SelectedItem is not RecipeEditorItem sourceRow) return;

            _recipeManager.CopyRecipe(sourceRow.Config, _selectedRecipeRow.Config);
            RefreshSelectedRecipeEditor();
        }

        private void ApplyDefault_Click(object sender, RoutedEventArgs e)
        {
            Reset_Click(sender, e);
        }

        private void ApplyDefaultToAll_Click(object sender, RoutedEventArgs e)
        {
            if (_recipeRows.Count == 0) return;

            MessageBoxResult result = MessageBox.Show(
                this,
                LocalizedText.Format($"确定将当前初始值应用到全部 {_recipeRows.Count} 个模板吗？\n此操作会覆盖各模板当前的Recipe参数。"),
                LocalizedText.Get("全部应用初始值"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (result != MessageBoxResult.Yes) return;

            _recipeManager.ApplyDefaultToAll();
            RefreshRecipeRows();
        }

        private void SetDefault_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedRecipeRow == null) return;

            _recipeManager.SetDefaultFrom(_selectedRecipeRow.Config);
            RefreshSelectedStatus();
        }

        private void EditDefault_Click(object sender, RoutedEventArgs e)
        {
            PropertyEditorWindow propertyEditorWindow = new(_recipeManager.DefaultRecipeConfig, PropertyEditorEditMode.Transactional)
            {
                Title = LocalizedText.Get("Recipe初始值"),
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            propertyEditorWindow.ShowDialog();
            _recipeManager.Save();
        }

        private void RefreshTemplates_Click(object sender, RoutedEventArgs e)
        {
            RefreshRecipeRows();
        }

        private void OpenRecipeFolder_Click(object sender, RoutedEventArgs e)
        {
            PlatformHelper.OpenFolder(RecipeManager.RecipeDirectoryPath);
        }

        private void RefreshRecipeRows()
        {
            string selectedName = _selectedRecipeRow?.TemplateName ?? GetCurrentTemplateName();
            _recipeRows.Clear();

            foreach (RecipeEditorItem item in _recipeManager.GetRecipeEditorItems())
            {
                _recipeRows.Add(item);
            }

            RecipeDataGrid.Items.Refresh();
            CopySourceComboBox.Items.Refresh();

            RecipeEditorItem? selected = _recipeRows.FirstOrDefault(item => string.Equals(item.TemplateName, selectedName, StringComparison.OrdinalIgnoreCase))
                ?? _recipeRows.FirstOrDefault();
            RecipeDataGrid.SelectedItem = selected;
        }

        private void SelectInitialRecipe()
        {
            string currentTemplateName = GetCurrentTemplateName();
            RecipeEditorItem? current = _recipeRows.FirstOrDefault(item => string.Equals(item.TemplateName, currentTemplateName, StringComparison.OrdinalIgnoreCase));
            RecipeDataGrid.SelectedItem = current ?? _recipeRows.FirstOrDefault();
        }

        private string GetCurrentTemplateName()
        {
            int selectedIndex = ProjectKBConfig.Instance.TemplateSelectedIndex;
            if (selectedIndex >= 0 && selectedIndex < TemplateFlow.Params.Count)
                return TemplateFlow.Params[selectedIndex].Key;

            if (!string.IsNullOrWhiteSpace(_recipeManager.CurrentTemplateName))
                return _recipeManager.CurrentTemplateName;

            return string.Empty;
        }

        private void SelectRecipe(RecipeEditorItem? row)
        {
            if (_isClosed) return;

            _selectedRecipeRow = row;
            ReplaceRecipeConfigSubscription(ref _observedRecipeConfig, row?.Config, RecipeConfig_PropertyChanged);

            if (row == null)
            {
                CopySourceComboBox.SelectedItem = null;
                RefreshSelectedRecipeEditor();
                return;
            }

            foreach (RecipeEditorItem item in _recipeRows)
            {
                item.IsCurrentTemplate = string.Equals(item.TemplateName, GetCurrentTemplateName(), StringComparison.OrdinalIgnoreCase);
            }

            CopySourceComboBox.SelectedItem = _recipeRows.FirstOrDefault(item => item != row && item.HasLimit) ?? _recipeRows.FirstOrDefault(item => item != row);
            RefreshSelectedRecipeEditor();
        }

        private void RecipeConfig_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_isClosed || !ReferenceEquals(sender, _observedRecipeConfig)) return;
            RefreshSelectedStatus();
        }

        internal static void ReplaceRecipeConfigSubscription(ref KBRecipeConfig? current, KBRecipeConfig? next, PropertyChangedEventHandler handler)
        {
            if (ReferenceEquals(current, next)) return;

            if (current != null)
                current.PropertyChanged -= handler;

            current = next;

            if (current != null)
                current.PropertyChanged += handler;
        }

        private void RefreshSelectedRecipeEditor()
        {
            EditStackPanel.Children.Clear();
            if (_selectedRecipeRow == null) return;

            EditStackPanel.Children.Add(PropertyEditorHelper.GenPropertyEditorControl(_selectedRecipeRow.Config));
            RefreshSelectedStatus();
        }

        private void RefreshSelectedStatus()
        {
            if (_selectedRecipeRow == null) return;

            _selectedRecipeRow.RefreshStatus();
            RecipeDataGrid.Items.Refresh();

            SelectedTemplateTextBlock.Text = _selectedRecipeRow.TemplateName;
            RecipeStatusTextBlock.Text = _selectedRecipeRow.HasLimit ? LocalizedText.Get("当前模板已配置Recipe判定或背光自动修正项") : LocalizedText.Get("当前模板未配置任何Recipe判定或背光自动修正项");
            if (_selectedRecipeRow.HasLimit)
                RecipeStatusTextBlock.SetResourceReference(TextBlock.ForegroundProperty, "GlobalTextBrush");
            else
                RecipeStatusTextBlock.Foreground = Brushes.OrangeRed;
        }

        private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Escape)
            {
                if (ProjectKBConfig.Instance.SNlocked)
                    ProjectKBConfig.Instance.SNlocked = false;
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _isClosed = true;
            ReplaceRecipeConfigSubscription(ref _observedRecipeConfig, null, RecipeConfig_PropertyChanged);
            _selectedRecipeRow = null;
            base.OnClosed(e);
        }
    }
}
