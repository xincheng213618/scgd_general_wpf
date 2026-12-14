using ColorVision.Themes;
using Microsoft.Win32;
using System.ComponentModel;
using System.Windows;

namespace ColorVision.UI.Search
{
    public partial class SearchSettingsWindow : Window
    {
        public SearchSettingsWindow()
        {
            InitializeComponent();
            SearchEngineComboBox.ItemsSource = Enum.GetValues<SearchEngine>();
            DataContext = SearchConfig.Instance;
            this.ApplyCaption();
        }

        private void BrowseEverything_Click(object sender, RoutedEventArgs e)
        {
            var config = (SearchConfig)DataContext;
            var (directory, fileName) = PathSelectionHelper.GetFileDialogStart(config.EverythingPath, null);
            var dialog = new OpenFileDialog
            {
                Title = Properties.Resources.EverythingPath,
                Filter = "Everything.exe|Everything.exe|*.exe|*.exe",
                InitialDirectory = directory ?? string.Empty,
                FileName = fileName ?? "Everything.exe"
            };
            if (dialog.ShowDialog(this) == true) config.EverythingPath = dialog.FileName;
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
