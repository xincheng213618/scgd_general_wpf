using ColorVision.Themes;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace ColorVision.Settings.Maintenance;

public partial class CleanupConfirmationWindow : Window
{
    public CleanupConfirmationWindow(IReadOnlyList<StorageCleanupItem> items)
    {
        InitializeComponent();
        Title = MaintenanceText.Get("ConfirmTitle");
        DeleteButton.Content = MaintenanceText.Get("ConfirmDelete");
        DeleteButton.IsEnabled = items.Count > 0 && items.All(item => item.CanClean);
        ConfirmedCategories.ItemsSource = items.Select(item => new { item.Title, item.SizeText }).ToArray();
        SummaryText.Text = string.Format(MaintenanceText.ConfirmClean, items.Sum(item => (long)item.Count),
            StorageCleanupItem.FormatBytes(items.Sum(item => item.Bytes)));
        this.ApplyCaption();
    }

    private void Delete_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
