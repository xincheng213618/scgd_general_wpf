#pragma warning disable CA1863
using ColorVision.Common.ThirdPartyApps;
using ColorVision.Themes;
using ColorVision.UI.Authorizations;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.UI.Desktop.ThirdPartyApps
{
    public partial class ThirdPartyAppsWindow : Window
    {
        private static ThirdPartyAppsWindow? _instance;

        public static void ShowInstance()
        {
            if (_instance == null || !_instance.IsLoaded)
            {
                _instance = new ThirdPartyAppsWindow();
                _instance.Owner = Application.Current.GetActiveWindow();
                _instance.Show();
            }
            else
            {
                if (_instance.WindowState == WindowState.Minimized)
                    _instance.WindowState = WindowState.Normal;
                _instance.Activate();
            }
        }

        private readonly ThirdPartyAppManager _appManager = ThirdPartyAppManager.GetInstance();
        private CustomAppsConfig _customConfig = null!;
        private CancellationTokenSource? _loadCancellation;
        private Authorization? _authorization;

        public ThirdPartyAppsWindow()
        {
            InitializeComponent();
            this.ApplyCaption();
        }

        private async void Window_Initialized(object sender, EventArgs e)
        {
            _customConfig = CustomAppsConfig.Instance;
            _authorization = Authorization.Instance;
            if (_authorization != null)
                _authorization.PermissionModeChanged += Authorization_PermissionModeChanged;

            BtnAddApp.ToolTip = Properties.Resources.CustomApp_AddTooltip;
            BtnAddScript.ToolTip = Properties.Resources.CustomApp_AddScriptTooltip;

            await ReloadAllAppsAsync();
        }

        private void UpdateAppList() =>
            AppsListBox.ItemsSource = _appManager.Apps.Where(app => app.IsAuthorized)
                .OrderBy(app => app.Order).ThenBy(app => app.Name).ToList();

        private void AppsListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (AppsListBox.SelectedItem is ThirdPartyAppInfo app)
            {
                app.DoubleClickCommand.Execute(null);
            }
        }

        private void AppsListBox_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is DependencyObject source)
            {
                if (ItemsControl.ContainerFromElement(AppsListBox, source) is ListBoxItem listBoxItem)
                    listBoxItem.IsSelected = true;
            }

            if (AppsListBox.SelectedItem is ThirdPartyAppInfo app)
            {
                ContextMenu contextMenu = new ContextMenu();
                contextMenu.PlacementTarget = AppsListBox;

                MenuItem openItem = new MenuItem { Header = Properties.Resources.Open };
                openItem.Click += (s, args) => app.DoubleClickCommand.Execute(null);
                contextMenu.Items.Add(openItem);

                MenuItem openDirItem = new MenuItem { Header = Properties.Resources.OpenDirectory };
                openDirItem.Click += (s, args) => app.OpenDirectoryCommand.Execute(null);
                openDirItem.IsEnabled = app.OpenDirectoryCommand.CanExecute(null);
                contextMenu.Items.Add(openDirItem);

                if (app.ContextActions.Count > 0)
                {
                    contextMenu.Items.Add(new Separator());

                    foreach (var action in app.ContextActions)
                    {
                        MenuItem actionItem = new MenuItem { Header = action.Header, IsEnabled = action.IsEnabled };
                        actionItem.Click += (s, args) =>
                        {
                            try
                            {
                                action.Invoke();
                                app.RefreshStatus();
                            }
                            catch (Exception ex)
                            {
                                MessageBox.Show(this, ex.Message, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Error);
                            }
                        };
                        contextMenu.Items.Add(actionItem);
                    }
                }

                var customEntry = FindCustomEntry(app);
                if (customEntry != null)
                {
                    contextMenu.Items.Add(new Separator());

                    MenuItem editItem = new MenuItem { Header = Properties.Resources.Edit };
                    editItem.Click += async (s, args) => await EditCustomAppAsync(customEntry, app);
                    contextMenu.Items.Add(editItem);

                    MenuItem deleteItem = new MenuItem { Header = Properties.Resources.Delete };
                    deleteItem.Click += (s, args) => DeleteCustomApp(customEntry, app);
                    contextMenu.Items.Add(deleteItem);
                }

                contextMenu.IsOpen = true;
            }
        }

        private CustomAppEntry? FindCustomEntry(ThirdPartyAppInfo app)
        {
            return _customConfig.Entries.FirstOrDefault(entry =>
                entry.Name == app.Name && MatchesCustomEntry(entry, app));
        }

        private static bool MatchesCustomEntry(CustomAppEntry entry, ThirdPartyAppInfo app)
        {
            switch (entry.AppType)
            {
                case CustomAppType.Executable:
                    return app.LaunchPath == entry.Command;
                case CustomAppType.CmdScript:
                    return app.LaunchPath == "cmd.exe";
                case CustomAppType.PowerShellScript:
                    return app.LaunchPath == "powershell.exe";
                default:
                    return false;
            }
        }

        private async Task EditCustomAppAsync(CustomAppEntry entry, ThirdPartyAppInfo app)
        {
            var dlg = new AddCustomAppWindow(entry) { Owner = this };
            if (dlg.ShowDialog() == true && dlg.Result != null)
            {
                entry.Name = dlg.Result.Name;
                entry.Command = dlg.Result.Command;
                entry.Arguments = dlg.Result.Arguments;
                entry.WorkingDirectory = dlg.Result.WorkingDirectory;
                entry.Group = dlg.Result.Group;
                entry.AppType = dlg.Result.AppType;

                await ReloadAllAppsAsync(forceReload: true);
            }
        }

        private void DeleteCustomApp(CustomAppEntry entry, ThirdPartyAppInfo app)
        {
            string message = string.Format(
                CultureInfo.CurrentUICulture,
                Properties.Resources.CustomApp_ConfirmDelete,
                entry.Name);

            if (MessageBox.Show(message, Properties.Resources.CustomApp_ConfirmDeleteTitle,
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                _customConfig.Entries.Remove(entry);
                _appManager.Apps.Remove(app);
                UpdateAppList();
            }
        }

        private async void BtnAddApp_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new AddCustomAppWindow { Owner = this };
            if (dlg.ShowDialog() == true && dlg.Result != null)
            {
                _customConfig.Entries.Add(dlg.Result);
                await ReloadAllAppsAsync(forceReload: true);
            }
        }

        private async void BtnAddScript_Click(object sender, RoutedEventArgs e)
        {
            var entry = new CustomAppEntry { AppType = CustomAppType.CmdScript };
            var dlg = new AddCustomAppWindow(entry) { Owner = this };
            dlg.Title = Properties.Resources.CustomApp_AddScriptTitle;
            if (dlg.ShowDialog() == true && dlg.Result != null)
            {
                _customConfig.Entries.Add(dlg.Result);
                await ReloadAllAppsAsync(forceReload: true);
            }
        }

        private async Task ReloadAllAppsAsync(bool forceReload = false)
        {
            if (!forceReload && _appManager.IsLoaded)
            {
                UpdateAppList();
                return;
            }

            _loadCancellation?.Cancel();
            var cancellation = new CancellationTokenSource();
            _loadCancellation = cancellation;

            SetLoadingState(true);

            try
            {
                await _appManager.LoadAppsAsync(forceReload: forceReload, cancellationToken: cancellation.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                if (_loadCancellation == cancellation)
                {
                    _loadCancellation = null;
                    SetLoadingState(false);
                    UpdateAppList();
                }

                cancellation.Dispose();
            }
        }

        private void SetLoadingState(bool isLoading)
        {
            BtnAddApp.IsEnabled = !isLoading;
            BtnAddScript.IsEnabled = !isLoading;
            LoadingText.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;

            if (isLoading)
                AppsListBox.ItemsSource = null;
        }

        protected override void OnClosed(EventArgs e)
        {
            if (_authorization != null)
                _authorization.PermissionModeChanged -= Authorization_PermissionModeChanged;
            _authorization = null;
            _loadCancellation?.Cancel();
            _loadCancellation = null;
            base.OnClosed(e);
        }

        private void Authorization_PermissionModeChanged(object? sender, EventArgs e)
        {
            Dispatcher.InvokeAsync(() =>
            {
                if (IsLoaded && _loadCancellation == null)
                    UpdateAppList();
            });
        }
    }
}
