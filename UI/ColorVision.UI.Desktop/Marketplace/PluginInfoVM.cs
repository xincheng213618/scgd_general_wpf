#pragma warning disable CS8604
#pragma warning disable CA1822,CA1863
using ColorVision.Common.MVVM;
using ColorVision.Common.Utilities;
using ColorVision.UI.Desktop.Properties;
using ColorVision.UI.Marketplace;
using ColorVision.UI.Plugins;
using log4net;
using System.IO;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ColorVision.UI.Desktop.Marketplace
{
    public class PluginInfoVM:ViewModelBase
    {  
        private static readonly ILog log = LogManager.GetLogger(typeof(PluginInfoVM));
        private readonly MarketplacePackageDownloadService _packageDownloadService = MarketplacePackageDownloadService.GetInstance();

        public ContextMenu ContextMenu { get; set; }
        public string? PackageName { get; set; }
        public string Description { get; set; }

        public string? Name { get; set; }

        public ImageSource? Icon { get; set; }

        public Version? AssemblyVersion { get; set; }
        public DateTime? AssemblyBuildDate { get; set; }
        public string? AssemblyName { get; set; }
        public string? AssemblyPath { get; set; }
        public string? AssemblyCulture { get; set; }
        public string? AssemblyPublicKeyToken { get; set; }

        public string HeaderMetaText => string.Join("  ·  ", new[]
        {
            PackageName,
            AssemblyVersion?.ToString(),
            AssemblyBuildDate?.ToString("yyyy/MM/dd HH:mm:ss"),
        }.Where(item => !string.IsNullOrWhiteSpace(item))!);

        public string? HeaderRightPrimary => PluginInfo?.Manifest?.DllName;
        public string HeaderRightSecondary => string.Empty;

        public string InstalledBadgeText => string.IsNullOrWhiteSpace(AssemblyVersion?.ToString())
            ? Resources.Installed
            : string.Format(Resources.MarketplaceInstalledVersionFormat, AssemblyVersion);
        public Visibility InstalledBadgeVisibility => Visibility.Visible;
        public Visibility UpdateBadgeVisibility => HasUpdate ? Visibility.Visible : Visibility.Collapsed;
        public string UpdateBadgeText => HasUpdate && LastVersion != null
            ? string.Format(Resources.MarketplaceUpdateVersionFormat, LastVersion)
            : string.Empty;

        public Visibility OpenLocalPathVisibility => Visibility.Visible;
        public Visibility ExtractPluginVisibility => Visibility.Visible;
        public Visibility InstallVisibility => Visibility.Collapsed;
        public Visibility PrimaryActionVisibility => HasUpdate ? Visibility.Visible : Visibility.Collapsed;
        public Visibility DownloadLatestVisibility => Visibility.Collapsed;
        public Visibility OpenProjectUrlVisibility => Visibility.Collapsed;
        public string PrimaryActionText => Resources.Update;

        public bool IsBusy { get => _isBusy; private set { _isBusy = value; OnPropertyChanged(); RaiseUpdateCommandCanExecuteChanged(); } }
        private bool _isBusy;

        public PluginInfo PluginInfo { get; set; }


        public Version? LastVersion
        {
            get => _LastVersion;
            set
            {
                _LastVersion = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasUpdate));
                OnPropertyChanged(nameof(UpdateBadgeVisibility));
                OnPropertyChanged(nameof(UpdateBadgeText));
                OnPropertyChanged(nameof(PrimaryActionVisibility));
                RaiseUpdateCommandCanExecuteChanged();
            }
        }
        private Version? _LastVersion;

        public bool HasUpdate => LastVersion != null && AssemblyVersion != null && LastVersion > AssemblyVersion;

        public RelayCommand DeleteCommand { get; set; }
        public ICommand UpdateCommand { get; set; }
        public RelayCommand OpenLocalPathCommand { get; set; }
        public RelayCommand ExtractPluginCommand { get; set; }
        public ICommand? DownloadCommand => null;
        public ICommand? InstallCommand => null;
        public ICommand? OpenProjectUrlCommand => null;

        public PluginInfoVM(PluginInfo pluginInfo, bool skipIndividualCheck = false)
        {
            PluginInfo = pluginInfo;
            Name = Resources.ResourceManager.GetString($"MarketplacePluginName_{pluginInfo.Manifest.Id}", CultureInfo.CurrentUICulture) ?? pluginInfo.Name;
            Description = Resources.ResourceManager.GetString($"MarketplacePluginDescription_{pluginInfo.Manifest.Id}", CultureInfo.CurrentUICulture) ?? pluginInfo.Description;
            PackageName = pluginInfo.Manifest.Id;
            AssemblyVersion = GetInstalledVersion(pluginInfo);
            AssemblyBuildDate = pluginInfo.Assembly == null ? null : pluginInfo.AssemblyBuildDate;

            // Icon is now lazy-loaded from PluginInfo, with fallback to default
            Icon = pluginInfo.Icon ?? MarketplaceClient.GetDefaultPluginIcon();

            DeleteCommand = new RelayCommand(a => Delete());
            UpdateCommand = new AsyncRelayCommand(_ => UpdateAsync(), _ => !IsBusy && HasUpdate, logger: log);
            OpenLocalPathCommand = new RelayCommand(a => OpenLocalPath());
            ExtractPluginCommand = new RelayCommand(a => ExtractPlugin());
            ContextMenu = new ContextMenu();

            if (PluginInfo.Enabled && !skipIndividualCheck)
            {
                _ = RunInitialVersionCheckAsync();
            }

            ContextMenu = new ContextMenu();
            ContextMenu.Items.Add(new MenuItem() { Header = Resources.Delete, Command = ApplicationCommands.Delete });
            ContextMenu.Items.Add(new MenuItem() { Header = Resources.Update, Command = UpdateCommand });
            ContextMenu.Items.Add(new MenuItem() { Header = Resources.MarketplaceOpenLocalPath, Command = OpenLocalPathCommand });
            ContextMenu.Items.Add(new MenuItem() { Header = Resources.ExtractPlugin, Command = ExtractPluginCommand });



        }

        private static Version? GetInstalledVersion(PluginInfo plugin)
        {
            // Both packagers publish the entry DLL's FileVersion. Only trust the current load, not saved assembly metadata.
            if (plugin.Assembly is { } assembly)
            {
                if (Version.TryParse(assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version, out var fileVersion))
                    return fileVersion;
                if (assembly.GetName().Version is { } assemblyVersion)
                    return assemblyVersion;
            }

            return Version.TryParse(plugin.Manifest.Version, out var declared) ? declared : null;
        }

        private void RaiseUpdateCommandCanExecuteChanged()
        {
            if (UpdateCommand is AsyncRelayCommand command)
            {
                command.RaiseCanExecuteChanged();
            }
        }

        private async Task RunInitialVersionCheckAsync()
        {
            try
            {
                await CheckVersionAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                log.Debug($"Initial version check canceled for {PackageName}.");
            }
            catch (Exception ex)
            {
                log.Error($"Initial version check failed for {PackageName}.", ex);
            }
        }

        /// <summary>
        /// Set version from an external batch check result (avoids redundant individual API calls).
        /// </summary>
        public void SetVersionFromBatchCheck(string? versionString)
        {
            LastVersion = Version.TryParse(versionString, out Version? version) ? version : null;
        }


        public void OpenLocalPath()
        {
            string localPath = PluginInfo.PluginDirectory;
            log.Info($"OpenLocalPath:{localPath}");
            PlatformHelper.OpenFolder(localPath);
        }

        public void ExtractPlugin()
        {
            // Use FolderBrowserDialog to select output folder
            using var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = Resources.SelectExtractFolder,
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true
            };

            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                string outputFolder = dialog.SelectedPath;

                // Check if the folder is empty or create new subfolder with plugin name
                if (Directory.Exists(outputFolder) && Directory.GetFileSystemEntries(outputFolder).Length > 0)
                {
                    // Folder is not empty, create a subfolder with plugin name
                    outputFolder = Path.Combine(outputFolder, PackageName ?? Name ?? "Plugin");
                }

                bool success = PluginExtractor.ExtractPlugin(PluginInfo, outputFolder);

                if (success)
                {
                    MessageBox.Show(
                        string.Format(Resources.PluginExtractSuccess, outputFolder),
                        Resources.ExtractPlugin,
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);

                    // Open the output folder
                    PlatformHelper.OpenFolder(outputFolder);
                }
                else
                {
                    MessageBox.Show(
                        Resources.PluginExtractFailed,
                        Resources.ExtractPlugin,
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
            }
        }

        public async Task CheckVersionAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? version = string.IsNullOrWhiteSpace(PackageName)
                    ? null
                    : await _packageDownloadService.ResolveLatestVersionAsync(PackageName, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(version))
                {
                    LastVersion = new Version(version.Trim());
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                log.Debug($"CheckVersion failed for {PackageName}: {ex.Message}");
            }
        }


        public async Task UpdateAsync(CancellationToken cancellationToken = default)
        {
            if (!HasUpdate || LastVersion == null) return;
            if (IsBusy) return;

            if (MessageBox.Show(Application.Current.GetActiveWindow(), Properties.Resources.ConfirmUpdate, Name, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            IsBusy = true;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                Version? hostVersion = PluginUpdateCompatibility.GetCurrentHostVersion();
                if (hostVersion == null)
                {
                    log.Warn($"Plugin update skipped because the current ColorVision version could not be resolved: {PackageName}");
                    return;
                }

                MarketplacePluginDetail? detail = await MarketplaceClient.GetInstance().GetPluginUpdateMetadataAsync(PackageName!, cancellationToken: cancellationToken);
                MarketplacePluginVersionInfo? candidate = PluginUpdateCompatibility.SelectLatestCompatibleVersion(AssemblyVersion, detail, hostVersion);
                if (candidate == null)
                {
                    log.Info($"Plugin update skipped because no compatible version is available: {PackageName}; Host={hostVersion}");
                    return;
                }

                await _packageDownloadService.InstallPackageAsync(new MarketplacePackageRequest
                {
                    PluginId = PackageName!,
                    Version = candidate.Version,
                    InstalledVersion = AssemblyVersion,
                    SourceUrl = detail?.UpdateSourceUrl,
                    ExpectedHash = candidate.FileHash,
                }, cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException)
            {
                log.Info($"Plugin update canceled for {PackageName}.");
            }
            catch (Exception ex)
            {
                log.Error($"Plugin update failed for {PackageName}.", ex);
            }
            finally
            {
                IsBusy = false;
            }
        }


        public void Delete()
        {
            if (MessageBox.Show(Application.Current.GetActiveWindow(), string.Format(Properties.Resources.ConfirmDeletePlugin, Name),"ColorVision", MessageBoxButton.YesNo) == MessageBoxResult.No) return;

            PluginUpdater.DeletePlugin(PackageName);
        }
    }
}
