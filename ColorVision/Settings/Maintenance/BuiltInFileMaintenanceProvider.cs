using ColorVision.UI;
using ColorVision.UI.Maintenance;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace ColorVision.Settings.Maintenance;

public sealed class BuiltInFileMaintenanceProvider : IFileMaintenanceProvider
{
    private readonly StorageMaintenanceConfig _config;
    private readonly Func<int, int, int, IEnumerable<MaintenanceFileCleanupRule>> _rulesFactory;
    private readonly Func<string, string>? _protectionNotice;
    private MaintenanceFileCleanupRule[] _rules = [];

    public BuiltInFileMaintenanceProvider() : this(ConfigService.Instance.GetRequiredService<StorageMaintenanceConfig>(),
        StorageMaintenanceCatalog.CreateRules, StorageMaintenanceCatalog.GetProtectionNotice) { }

    internal BuiltInFileMaintenanceProvider(StorageMaintenanceConfig config,
        Func<int, int, int, IEnumerable<MaintenanceFileCleanupRule>> rulesFactory,
        Func<string, string>? protectionNotice = null)
    {
        _config = config;
        _rulesFactory = rulesFactory;
        _protectionNotice = protectionNotice;
    }

    public void PrepareScan() => _rules = _rulesFactory(_config.LogRetentionDays, _config.TemporaryRetentionDays, _config.PackageRetentionDays).ToArray();

    public IEnumerable<FileMaintenanceCategory> GetCategories() => new FileMaintenanceCategory[]
    {
        new Category(this, "logs", MaintenanceText.Logs, MaintenanceText.LogsDescription, 30, true),
        new Category(this, "temp", MaintenanceText.Temporary, MaintenanceText.TemporaryDescription, 7, true),
        new Category(this, "cie-cache", MaintenanceText.Cie, MaintenanceText.CieDescription, null, true),
        new Category(this, "packages", MaintenanceText.Packages, MaintenanceText.PackagesDescription, 30, false),
    };

    private sealed class Category(BuiltInFileMaintenanceProvider owner, string id, string title, string description, int? retention, bool selected) : FileMaintenanceCategory
    {
        public override string Id => id;
        public override string Title => title;
        public override string Description => description;
        public override int? DefaultRetentionDays => retention;
        public override bool DefaultSelected => selected;
        public override IReadOnlyList<string> SourceDirectories => id switch
        {
            "packages" => [Environments.DirPackageCache],
            _ => owner._rules.Where(rule => rule.Id == id).Select(rule => rule.RootPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
        };
        public override string ProtectionNotice => owner._protectionNotice?.Invoke(id) ?? string.Empty;

        public override FileMaintenanceSnapshot Scan(int retentionDays, FileMaintenanceSnapshot? previous, CancellationToken cancellationToken)
            => FileMaintenanceSnapshot.FromFiles(MaintenanceFileCleanup.Scan(owner._rules.Where(rule => rule.Id == id), cancellationToken, previous?.Token as MaintenanceFileCleanupScanResult));

        public override FileMaintenanceCleanupResult Cleanup(FileMaintenanceSnapshot confirmed, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (confirmed.Token is not MaintenanceFileCleanupScanResult files) throw new InvalidOperationException(MaintenanceText.ScanFirst);
            return FileMaintenanceCleanupResult.FromFiles(MaintenanceFileCleanup.Cleanup(files, cancellationToken));
        }
    }
}
