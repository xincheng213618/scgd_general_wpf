using ColorVision.Settings.Maintenance;
using ColorVision.UI.Maintenance;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class StorageMaintenanceTests
{
    [Fact]
    public async Task DiscoveredCategoriesUseTheirOwnScanAndCleanupAndPrepareFailureInvalidatesOldResults()
    {
        using Sandbox sandbox = new();
        var provider = new FixtureFileProvider(Path.GetDirectoryName(sandbox.Files["logs"])!);
        StorageMaintenanceViewModel model = new(new StorageMaintenanceConfig(), [provider]);
        Assert.Equal("fixture.files", Assert.Single(model.Items).Id);
        await model.ScanAsync();
        StorageCleanupItem item = Assert.Single(model.Items);
        Assert.True(item.CanClean);
        Assert.True(item.HasRetention);
        await model.ScanAsync();
        Assert.Equal(1, item.Snapshot!.ReusedFileCount);

        provider.FailPrepare = true;
        await model.ScanAsync();
        Assert.False(item.CanClean);
        Assert.Equal(MaintenanceText.ScanFailed, model.Status);
        Assert.Contains("fixture-prepare-error", Assert.Single(model.Issues));
        await model.CleanupAsync([item]);
        Assert.True(File.Exists(sandbox.Files["logs"]));

        provider.FailPrepare = false;
        await model.ScanAsync();
        await model.CleanupAsync([item]);
        Assert.False(File.Exists(sandbox.Files["logs"]));
        Assert.True(File.Exists(sandbox.Files["packages"]));
    }

    [Fact]
    public async Task FileManagerPreviewsWithoutChangingSelectionAndSearchDoesNotNarrowTheProposal()
    {
        using Sandbox sandbox = new();
        string match = sandbox.CreateOldFile("logs", "matched.dat");
        var model = sandbox.CreateModel();
        var logs = Item(model, "logs");
        var packages = Item(model, "packages");
        packages.IsSelected = true;
        await WithPage(model, async page =>
        {
            Assert.Same(logs, page.CategoriesList.SelectedItem);
            Assert.Equal(2, page.FileGrid.Items.Count);
            Assert.False(packages.IsSelected);

            var selected = model.IncludedItems.ToArray();
            string summary = model.Summary;
            page.FileSearch.Text = "matched.dat";
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Equal(match, Assert.Single(page.FileGrid.Items.Cast<FileMaintenanceEntry>()).FullPath);
            Assert.Equal(2, logs.Files.Count);
            Assert.Equal(summary, model.Summary);
            Assert.False(page.CleanCategoryButton.IsEnabled);
            Assert.False(page.CleanSelectedButton.IsEnabled);

            page.FocusCategory(packages);
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Empty(page.FileSearch.Text);
            Assert.True(page.CleanCategoryButton.IsEnabled);
            Assert.True(page.CleanSelectedButton.IsEnabled);
            Assert.Equal(selected, model.IncludedItems);
            Assert.Equal(packages.RetentionDays, page.RetentionPicker.SelectedItem);

            var confirm = new CleanupConfirmationWindow(selected);
            try
            {
                Assert.Equal(selected.Length, confirm.ConfirmedCategories.Items.Count);
                Assert.True(confirm.CancelButton.IsDefault);
                Assert.True(confirm.CancelButton.IsCancel);
                Assert.False(confirm.DeleteButton.IsDefault);
                Assert.Contains(summary, confirm.SummaryText.Text);
            }
            finally { confirm.Close(); }
            Assert.All(sandbox.Files.Values, path => Assert.True(File.Exists(path)));
        });
    }

    [Fact]
    public async Task EmptyCategoriesStayOutOfTheBatchAndTheFirstManifestIsVisibleOnOpen()
    {
        using Sandbox sandbox = new();
        string cache = Path.Combine(sandbox.Root, "CieCache");
        foreach (string name in new[] { "Cie1931xy_v2_light.png", "Cie1976uv_v2_light.png" })
        {
            string file = sandbox.CreateOldFile("CieCache", name);
            using (var stream = File.OpenWrite(file)) stream.SetLength(107628);
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
        }
        StorageMaintenanceConfig config = new();
        var provider = new BuiltInFileMaintenanceProvider(config, (_, _, _) => [new("cie-cache", cache, "*.png", RetentionDays: 0)]);
        StorageMaintenanceViewModel model = new(config, [provider]);
        await WithPage(model, async page =>
        {
            Assert.Same(Item(model, "cie-cache"), page.CategoriesList.SelectedItem);
            Assert.Equal("cie-cache", Assert.Single(model.IncludedItems).Id);
            Assert.Equal(string.Format(MaintenanceText.Selection, 1, 2), model.SelectionText);
            page.FocusCategory(Item(model, "temp"));
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.False(page.CleanCategoryButton.IsEnabled);
            Assert.True(page.CleanSelectedButton.IsEnabled);
            Assert.Equal($"{210.21:0.##} KB", model.Summary);
        });
    }

    [Fact]
    public async Task LegacyRetentionOptionsShowTheActualDaysUsedToBuildTheRules()
    {
        using Sandbox sandbox = new();
        StorageMaintenanceViewModel model = sandbox.CreateModel(new() { LogRetentionDays = 365, TemporaryRetentionDays = 3 });
        File.SetLastWriteTimeUtc(sandbox.Files["logs"], DateTime.UtcNow.AddDays(-100));
        File.SetLastWriteTimeUtc(sandbox.Files["temp"], DateTime.UtcNow.AddDays(-10));
        await model.ScanAsync();
        var logs = Item(model, "logs");
        var temp = Item(model, "temp");
        Assert.Equal((365, 3, 30), sandbox.LastRetention);
        Assert.Equal(sandbox.LastRetention.Item1, logs.RetentionDays);
        Assert.Contains(365, logs.RetentionOptions);
        Assert.False(logs.CanClean);
        Assert.Equal(sandbox.LastRetention.Item2, temp.RetentionDays);
        Assert.Contains(3, temp.RetentionOptions);
        Assert.True(temp.CanClean);
    }

    [Fact]
    public async Task CancellingASecondScanCannotLeaveOldUnvisitedRowsExecutable()
    {
        using Sandbox sandbox = new();
        var fixture = sandbox.CreateFixture();
        StorageMaintenanceViewModel model = sandbox.CreateModel(extra: fixture);
        // Complete the log scan before cancellation, leaving the remaining categories unvisited.
        model.Items.Move(model.Items.IndexOf(Item(model, fixture.Category.Id)), 1);
        await model.ScanAsync();
        Assert.True(Item(model, "cie-cache").CanClean);
        fixture.Category.ScanOverride = () => throw new OperationCanceledException();

        await model.ScanAsync();

        Assert.Equal(MaintenanceText.ScanCancelled, model.Status);
        Assert.True(Item(model, "logs").CanClean);
        Assert.False(Item(model, fixture.Category.Id).CanClean);
        Assert.False(Item(model, "cie-cache").CanClean);
        Assert.False(Item(model, "packages").CanClean);
        Assert.NotNull(Item(model, "cie-cache").PreviousSnapshot);
        await model.CleanupAsync([Item(model, "cie-cache")]);
        Assert.True(File.Exists(sandbox.Files["cie-cache"]));
    }

    [Fact]
    public async Task EmptyCategoryWithReportedBytesDoesNotInflateTheConfirmedTotal()
    {
        using Sandbox sandbox = new();
        var fixture = sandbox.CreateFixture();
        fixture.Category.ScanOverride = () => new(8192, 0, new object(), [], []);
        StorageMaintenanceViewModel model = sandbox.CreateModel(extra: fixture);
        await model.ScanAsync();
        Assert.False(Item(model, fixture.Category.Id).IsIncluded);
        Assert.Equal(StorageCleanupItem.FormatBytes(model.Items.Where(item => item.Id is "logs" or "temp" or "cie-cache").Sum(item => item.Bytes)), model.Summary);
        Assert.Equal(string.Format(MaintenanceText.Selection, 3, 3), model.SelectionText);
    }

    [Fact]
    public async Task SkippedLinksAreDetailsAndDoNotTurnASuccessfulScanIntoAFailure()
    {
        using Sandbox sandbox = new();
        string link = Path.Combine(sandbox.Root, "temp", "link.dat");
        try { File.CreateSymbolicLink(link, sandbox.Files["logs"]); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return; }
        StorageMaintenanceViewModel model = sandbox.CreateModel();

        await model.ScanAsync();

        Assert.Equal(MaintenanceText.ScanNotes, model.Status);
        Assert.Contains(link, Assert.Single(model.Issues));
        Assert.Equal(1, Item(model, "temp").Count);
        Assert.DoesNotContain(link, model.Status);
        Assert.True(model.CanCleanSelected);
    }

    private sealed class FixtureFileProvider(string root) : IFileMaintenanceProvider
    {
        public bool FailPrepare { get; set; }
        public FixtureFileCategory Category { get; } = new(root);
        public void PrepareScan() { if (FailPrepare) throw new IOException("fixture-prepare-error"); }
        public IEnumerable<FileMaintenanceCategory> GetCategories() => [Category];
    }

    private sealed class FixtureFileCategory(string root) : FileMaintenanceCategory
    {
        public override string Id => "fixture.files";
        public override string Title => "Fixture files";
        public override string Description => "Isolated provider";
        public override int? DefaultRetentionDays => 7;
        public override bool DefaultSelected => true;
        public override IReadOnlyList<string> SourceDirectories => [root];
        public Func<FileMaintenanceSnapshot>? ScanOverride { get; set; }
        public Func<FileMaintenanceSnapshot, FileMaintenanceCleanupResult>? CleanupOverride { get; set; }
        public override FileMaintenanceSnapshot Scan(int retentionDays, FileMaintenanceSnapshot? previous, CancellationToken cancellationToken) =>
            ScanOverride?.Invoke() ?? FileMaintenanceSnapshot.FromFiles(MaintenanceFileCleanup.Scan([new(Id, root, "*.dat", RetentionDays: retentionDays)], cancellationToken, previous?.Token as MaintenanceFileCleanupScanResult));
        public override FileMaintenanceCleanupResult Cleanup(FileMaintenanceSnapshot confirmed, CancellationToken cancellationToken) =>
            CleanupOverride?.Invoke(confirmed) ?? FileMaintenanceCleanupResult.FromFiles(MaintenanceFileCleanup.Cleanup((MaintenanceFileCleanupScanResult)confirmed.Token, cancellationToken));
    }

    [Fact]
    public async Task DefaultsSelectSafeCategoriesAndRequireAScanBeforeAnyCleanup()
    {
        using Sandbox sandbox = new();
        StorageMaintenanceViewModel model = sandbox.CreateModel();

        Assert.Equal(["logs", "temp", "cie-cache"], model.Items.Where(item => item.IsSelected).Select(item => item.Id));
        Assert.Equal(model.Items.Select(item => item.Id), new BuiltInStorageUsageProvider().GetStorageCategories().Select(category => category.ManagementCategoryId));
        Assert.False(Item(model, "packages").IsSelected);
        Assert.Equal(30, Item(model, "logs").RetentionDays);
        Assert.Equal(7, Item(model, "temp").RetentionDays);
        Assert.Equal(30, Item(model, "packages").RetentionDays);
        Assert.All(model.Items, item => { Assert.False(item.IsScanned); Assert.False(item.CanClean); });
        Assert.False(model.CanCleanSelected);
        Assert.Equal(0, sandbox.RuleFactoryCalls);

        await model.CleanupAsync([Item(model, "logs"), Item(model, "cie-cache")]);

        Assert.All(sandbox.Files.Values, path => Assert.True(File.Exists(path)));
        Assert.Equal(MaintenanceText.ScanFirst, model.Status);
    }

    [Fact]
    public async Task ScanUsesOnlyInjectedRootsAndCapturesTheRequestedRetention()
    {
        using Sandbox sandbox = new();
        StorageMaintenanceConfig config = new() { LogRetentionDays = 90, TemporaryRetentionDays = 14, PackageRetentionDays = 180 };
        StorageMaintenanceViewModel model = sandbox.CreateModel(config);

        await model.ScanAsync();

        Assert.Equal((90, 14, 180), sandbox.LastRetention);
        Assert.Equal(1, sandbox.RuleFactoryCalls);
        Assert.All(model.Items, item => { Assert.True(item.IsScanned); Assert.True(item.CanClean); });
        Assert.All(model.Items.SelectMany(item => item.Files),
            file => Assert.StartsWith(sandbox.Root + Path.DirectorySeparatorChar, file.FullPath, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(MaintenanceText.ScanComplete, model.Status);
        Assert.False(model.IsBusy);
        Assert.Empty(model.Issues);
        Assert.All(sandbox.Files.Values, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task ChangingRetentionInvalidatesTheOldProposalAndUpdatesOnlyItsSetting()
    {
        using Sandbox sandbox = new();
        StorageMaintenanceConfig config = new();
        StorageMaintenanceViewModel model = sandbox.CreateModel(config);
        await model.ScanAsync();
        foreach (StorageCleanupItem item in model.Items)
            item.IsSelected = item.Id == "logs";
        StorageCleanupItem logs = Item(model, "logs");
        Assert.True(model.CanCleanSelected);

        logs.RetentionDays = 90;

        Assert.Equal(90, config.LogRetentionDays);
        Assert.Equal(7, config.TemporaryRetentionDays);
        Assert.False(logs.IsScanned);
        Assert.Null(logs.FileScan);
        Assert.Equal(0, logs.Count);
        Assert.Equal(0, logs.Bytes);
        Assert.False(model.CanCleanSelected);
        await model.CleanupAsync([logs]);
        Assert.True(File.Exists(sandbox.Files["logs"]));
        Assert.True(Item(model, "temp").IsScanned);

        logs.RetentionDays = -1;
        Assert.Equal(90, logs.RetentionDays);

        logs.RetentionDays = 0;
        Assert.Equal(0, config.LogRetentionDays);
        Assert.False(logs.HasRetentionPeriod);
        Assert.False(logs.CanClean);
        await model.ScanAsync();
        Assert.True(logs.CanClean);
        Assert.Equal(0, sandbox.LastRetention.Item1);
        Assert.Equal(0, new StorageCleanupItem("logs", "Logs", "", 0, false).RetentionDays);
    }

    [Fact]
    public async Task PerItemCleanupTouchesOnlyTheConfirmedRowAndRequiresAnotherScan()
    {
        using Sandbox sandbox = new();
        StorageMaintenanceViewModel model = sandbox.CreateModel();
        await model.ScanAsync();
        StorageCleanupItem temporary = Item(model, "temp");
        long expectedBytes = temporary.Bytes;

        await model.CleanupAsync([temporary]);

        Assert.False(File.Exists(sandbox.Files["temp"]));
        Assert.All(sandbox.Files.Where(pair => pair.Key != "temp"), pair => Assert.True(File.Exists(pair.Value)));
        Assert.False(temporary.CanClean);
        Assert.Null(temporary.FileScan);
        Assert.True(Item(model, "logs").CanClean);
        Assert.Equal(string.Format(MaintenanceText.Result, StorageCleanupItem.FormatBytes(expectedBytes), 1, 0, 0), model.Status);
        Assert.Equal(model.Status, temporary.LastResult);
        Assert.Contains(MaintenanceText.ScanFirst, temporary.EmptyMessage);
    }

    [Fact]
    public async Task SelectedCleanupPreservesPackagesAndFilesCreatedAfterConfirmation()
    {
        using Sandbox sandbox = new();
        StorageMaintenanceViewModel model = sandbox.CreateModel();
        await model.ScanAsync();
        StorageCleanupItem[] confirmed = model.Items.Where(item => item.IsSelected && item.CanClean).ToArray();
        string laterFile = sandbox.CreateOldFile("logs", "after-scan.dat");

        await model.CleanupAsync(confirmed);

        Assert.False(File.Exists(sandbox.Files["logs"]));
        Assert.False(File.Exists(sandbox.Files["temp"]));
        Assert.False(File.Exists(sandbox.Files["cie-cache"]));
        Assert.True(File.Exists(sandbox.Files["packages"]));
        Assert.True(File.Exists(laterFile));
        Assert.All(confirmed, item => Assert.False(item.IsScanned));
        Assert.True(Item(model, "packages").IsScanned);
        Assert.False(model.CanCleanSelected);
    }

    [Fact]
    public async Task AForeignOrInvalidatedConfirmedRowRejectsTheWholeBatch()
    {
        using Sandbox sandbox = new();
        StorageMaintenanceViewModel model = sandbox.CreateModel();
        StorageMaintenanceViewModel other = sandbox.CreateModel();
        await model.ScanAsync();
        await other.ScanAsync();

        await model.CleanupAsync([Item(model, "logs"), Item(other, "temp")]);
        Assert.All(sandbox.Files.Values, path => Assert.True(File.Exists(path)));

        Item(model, "temp").RetentionDays = 14;
        await model.CleanupAsync([Item(model, "logs"), Item(model, "temp")]);
        Assert.All(sandbox.Files.Values, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task CancellingAnInFlightScanReportsCancellationAndNeverDeletes()
    {
        using Sandbox sandbox = new();
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        var fixture = sandbox.CreateFixture();
        fixture.Category.ScanOverride = () =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The fake scan was not released.");
            return new(100, 1, new object(), [], []);
        };
        StorageMaintenanceViewModel model = sandbox.CreateModel(extra: fixture);
        Task scan = model.ScanAsync();
        try
        {
            Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(5))));
            Assert.True(model.IsBusy);
            Assert.False(model.CanCleanSelected);
            model.Cancel();
        }
        finally { release.Set(); }
        await scan.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(MaintenanceText.ScanCancelled, model.Status);
        Assert.False(model.IsBusy);
        Assert.All(sandbox.Files.Values, path => Assert.True(File.Exists(path)));
        Assert.False(Item(model, fixture.Category.Id).CanClean);
    }

    [Fact]
    public async Task CancellingCleanupStopsBeforeTheNextConfirmedCategory()
    {
        using Sandbox sandbox = new();
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        var fixture = sandbox.CreateFixture();
        fixture.Category.CleanupOverride = snapshot =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The fake cleanup was not released.");
            return new(snapshot.Bytes, snapshot.Count, 0, 0, []);
        };
        StorageMaintenanceViewModel model = sandbox.CreateModel(extra: fixture);
        await model.ScanAsync();
        Task cleanup = model.CleanupAsync([Item(model, fixture.Category.Id), Item(model, "logs")]);
        try
        {
            Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(5))));
            model.Cancel();
        }
        finally { release.Set(); }
        await cleanup.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains(MaintenanceText.Cancelled, model.Status);
        Assert.False(model.IsBusy);
        Assert.True(Item(model, "logs").IsScanned);
        Assert.All(sandbox.Files.Values, path => Assert.True(File.Exists(path)));
        Assert.False(Item(model, fixture.Category.Id).IsScanned);
    }

    [Fact]
    public async Task RuleFactoryFailureIsVisibleAndLeavesNoDeletableRows()
    {
        using Sandbox sandbox = new();
        StorageMaintenanceConfig config = new();
        var provider = new BuiltInFileMaintenanceProvider(config, (_, _, _) => throw new IOException("isolated-rule-error"));
        StorageMaintenanceViewModel model = new(config, [provider]);

        await model.ScanAsync();

        Assert.Equal(MaintenanceText.ScanFailed, model.Status);
        Assert.Contains("isolated-rule-error", Assert.Single(model.Issues));
        Assert.True(model.HasIssues);
        Assert.False(model.IsBusy);
        Assert.False(model.CanCleanSelected);
        Assert.All(model.Items, item => Assert.False(item.CanClean));
        Assert.All(sandbox.Files.Values, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task CategoryScanFailureKeepsItsRowUnavailableAndExposesDetails()
    {
        using Sandbox sandbox = new();
        var fixture = sandbox.CreateFixture();
        fixture.Category.ScanOverride = () => throw new IOException("isolated-scan-error");
        StorageMaintenanceViewModel model = sandbox.CreateModel(extra: fixture);

        await model.ScanAsync();

        Assert.False(Item(model, fixture.Category.Id).CanClean);
        Assert.True(Item(model, "logs").CanClean);
        Assert.True(model.HasIssues);
        Assert.Contains(model.Issues, issue => issue.Contains("isolated-scan-error", StringComparison.Ordinal));
        Assert.Equal(MaintenanceText.ScanPartial, model.Status);
        Assert.False(model.IsBusy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CategoryCleanupFailuresAreReportedWithoutPretendingFilesWereDeleted(bool throwException)
    {
        using Sandbox sandbox = new();
        var fixture = sandbox.CreateFixture();
        fixture.Category.CleanupOverride = _ => throwException
            ? throw new IOException("isolated-cleanup-error")
            : new FileMaintenanceCleanupResult(0, 0, 0, 1, ["isolated-cleanup-error"]);
        StorageMaintenanceViewModel model = sandbox.CreateModel(extra: fixture);
        await model.ScanAsync();

        await model.CleanupAsync([Item(model, fixture.Category.Id)]);

        Assert.True(model.HasIssues);
        Assert.Contains("isolated-cleanup-error", Assert.Single(model.Issues));
        Assert.Equal(string.Format(MaintenanceText.Result, StorageCleanupItem.FormatBytes(0), 0, 0, 1), model.Status);
        Assert.False(Item(model, fixture.Category.Id).CanClean);
        Assert.All(sandbox.Files.Values, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task ConcurrentMaintenanceModelsDoNotStartAnotherScanWhileOneIsActive()
    {
        using Sandbox sandbox = new();
        using Sandbox secondSandbox = new();
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        var fixture = sandbox.CreateFixture();
        fixture.Category.ScanOverride = () =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("The fake scan was not released.");
            return new(100, 1, new object(), [], []);
        };
        StorageMaintenanceViewModel first = sandbox.CreateModel(extra: fixture);
        StorageMaintenanceViewModel second = secondSandbox.CreateModel();
        Task scan = first.ScanAsync();
        try
        {
            Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(5))));
            await second.ScanAsync();
            Assert.Equal(0, secondSandbox.RuleFactoryCalls);
            Assert.False(second.IsBusy);
        }
        finally { release.Set(); }
        await scan.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static StorageCleanupItem Item(StorageMaintenanceViewModel model, string id) => model.Items.Single(item => item.Id == id);

    private static Task WithPage(StorageMaintenanceViewModel model, Func<FileManagementControl, Task> check) =>
        WpfTestHost.Invoke(async () =>
        {
            var styles = new ResourceDictionary();
            foreach (string name in new[] { "Button", "SettingsComboBox" })
                styles.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri($"/ColorVision.Themes;component/Themes/Controls/{name}.xaml", UriKind.Relative) });
            Application.Current.Resources.MergedDictionaries.Add(styles);
            try
            {
                var window = new FileManagementWindow(model);
                try
                {
                    window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                    await window.ScanTask.WaitAsync(TimeSpan.FromSeconds(10));
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    await check((FileManagementControl)window.FileContent.Content);
                }
                finally { window.Close(); }
            }
            finally { Application.Current.Resources.MergedDictionaries.Remove(styles); }
        });

    private sealed class Sandbox : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"ColorVisionStorageMaintenanceTests-{Guid.NewGuid():N}");
        public Dictionary<string, string> Files { get; } = [];
        public int RuleFactoryCalls { get; private set; }
        public (int, int, int) LastRetention { get; private set; }

        public Sandbox()
        {
            Directory.CreateDirectory(Root);
            foreach (string id in new[] { "logs", "temp", "cie-cache", "packages" }) Files[id] = CreateOldFile(id, "old.dat");
        }

        public string CreateOldFile(string id, string name)
        {
            string directory = Path.Combine(Root, id);
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, name);
            File.WriteAllText(path, "Isolated maintenance fixture. " + id);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-400));
            return path;
        }

        public FixtureFileProvider CreateFixture()
        {
            Files["fixture.files"] = CreateOldFile("fixture.files", "old.dat");
            return new(Path.GetDirectoryName(Files["fixture.files"])!);
        }

        public StorageMaintenanceViewModel CreateModel(StorageMaintenanceConfig? config = null, IFileMaintenanceProvider? extra = null)
        {
            config ??= new();
            var provider = new BuiltInFileMaintenanceProvider(config, (logs, temp, packages) =>
            {
                RuleFactoryCalls++;
                LastRetention = (logs, temp, packages);
                return new MaintenanceFileCleanupRule[]
                {
                    new("logs", Path.Combine(Root, "logs"), "*.dat", RetentionDays: logs),
                    new("temp", Path.Combine(Root, "temp"), "*.dat", RetentionDays: temp),
                    new("cie-cache", Path.Combine(Root, "cie-cache"), "*.dat", RetentionDays: 0),
                    new("packages", Path.Combine(Root, "packages"), "*.dat", RetentionDays: packages)
                };
            });
            return new StorageMaintenanceViewModel(config, extra == null ? [provider] : [extra, provider]);
        }

        public void Dispose()
        {
            string fullPath = Path.GetFullPath(Root);
            string temporaryRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(temporaryRoot, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(fullPath).StartsWith("ColorVisionStorageMaintenanceTests-", StringComparison.Ordinal))
                throw new InvalidOperationException("Refusing to delete a directory outside the isolated maintenance test scope.");
            if (Directory.Exists(fullPath)) Directory.Delete(fullPath, recursive: true);
        }
    }
}
