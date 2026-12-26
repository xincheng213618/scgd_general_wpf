using ColorVision.Settings.Maintenance;
using ColorVision.UI.Maintenance;
using System.IO;

namespace ColorVision.UI.Tests;

public sealed class StorageMaintenanceTests
{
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

    private static StorageCleanupItem Item(StorageMaintenanceViewModel model, string id) => model.Items.Single(item => item.Id == id);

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
