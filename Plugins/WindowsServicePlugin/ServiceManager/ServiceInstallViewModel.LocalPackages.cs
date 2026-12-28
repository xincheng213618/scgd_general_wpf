using ColorVision.UI.Desktop.Download;
using ColorVision.UI.Search;
using System.Collections.ObjectModel;
using System.IO;

namespace WindowsServicePlugin.ServiceManager;

public partial class ServiceInstallViewModel
{
    public ObservableCollection<FileInfo> ServicePackages { get; } = [];
    public ObservableCollection<FileInfo> MySqlPackages { get; } = [];

    internal async Task LoadLocalPackagesAsync(CancellationToken token)
    {
        try
        {
            var search = new LocalPackageSearch(SearchConfig.Instance);
            if (!await Task.Run(() => search.CanSearchEverything, token)) return;
            var root = GetDownloadRoot();
            async Task LoadAsync(ObservableCollection<FileInfo> packages, string pattern, Func<string> selectedPath)
            {
                var paths = await search.FindAsync(root, pattern, token).ToListAsync(token);
                token.ThrowIfCancellationRequested();
                if (paths.Count == 0) return;
                // A file dialog or a download may have completed while the index was busy.
                AddPath(packages, selectedPath());
                foreach (var path in paths.OrderByDescending(path => ServiceDatabaseVersionMap.TryParsePackageVersion(path, out var version) ? version : null)
                    .ThenByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                    AddPath(packages, path);
            }

            var service = LoadAsync(ServicePackages, "CVWindowsService*.zip", () => ServicePackagePath);
            if (IsMySqlInstallVisible)
                await Task.WhenAll(service, LoadAsync(MySqlPackages, "mysql*.zip", () => MySqlPackagePath));
            else
                await service;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { log.Warn("本地安装包搜索未完成", ex); }
    }

    private static void AddPath(ObservableCollection<FileInfo> packages, string path)
    {
        if (!string.IsNullOrEmpty(path) && !packages.Any(item => item.FullName.Equals(path, StringComparison.OrdinalIgnoreCase)))
            packages.Add(new FileInfo(path));
    }
}
