using ColorVision.UI.Plugins;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;

namespace ColorVision.Recovery
{
    public enum StartupRecoveryAction
    {
        NormalStart,
        SkipSelectedOnce,
        SkipAllOnce,
        DisableSelectedAndStart,
        RunSetupWizard,
        Exit,
    }

    public sealed record StartupRecoveryPluginSelection(
        string PluginKey,
        string? PluginId,
        string DirectoryName,
        string DirectoryPath,
        bool IsLegacy);

    public sealed record StartupRecoveryResult(
        StartupRecoveryAction Action,
        IReadOnlyList<StartupRecoveryPluginSelection> SelectedPlugins)
    {
        public IReadOnlyList<string> SelectedPluginKeys =>
            SelectedPlugins.Select(item => item.PluginKey).ToArray();

        public static StartupRecoveryResult Exit { get; } =
            new(StartupRecoveryAction.Exit, Array.Empty<StartupRecoveryPluginSelection>());
    }

    public sealed class StartupRecoveryPluginItem : INotifyPropertyChanged
    {
        private bool _isSelected;
        private bool _isRecoveryBusy;
        private string _backupText = DisplayText.Get("无备份");
        public IReadOnlyList<PluginRecoveryBackupInfo> Backups { get; private set; } = [];

        public event PropertyChangedEventHandler? PropertyChanged;

        public required string PluginKey { get; init; }

        public required string? PluginId { get; init; }

        public required string DirectoryName { get; init; }

        public required string DirectoryPath { get; init; }

        public required string DisplayName { get; init; }

        public required string VersionText { get; init; }

        public required bool IsEnabled { get; init; }

        public required DateTime LastWriteTime { get; init; }

        public required bool IsLegacy { get; init; }

        public required bool HasInvalidManifest { get; init; }

        public bool IsBackupOnly { get; init; }

        public required bool IsSuspected { get; set; }

        public string IdText => PluginId ?? DirectoryName;

        public string EnabledText => IsBackupOnly
            ? DisplayText.Get("目录缺失")
            : IsEnabled ? DisplayText.Get("启用") : DisplayText.Get("已禁用");

        public string LastWriteTimeText => LastWriteTime == DateTime.MinValue
            ? DisplayText.Get("未知")
            : LastWriteTime.ToString("yyyy-MM-dd HH:mm");

        public string SourceText => IsBackupOnly
            ? DisplayText.Get("仅备份可恢复")
            : HasInvalidManifest
            ? DisplayText.Get("清单异常")
            : IsLegacy ? DisplayText.Get("旧式目录") : DisplayText.Get("插件清单");

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (IsBackupOnly && value)
                    return;

                if (_isSelected == value)
                    return;

                _isSelected = value;
                OnPropertyChanged();
            }
        }

        public bool CanRestoreBackup => Backup != null && !_isRecoveryBusy;

        public string BackupText
        {
            get => _backupText;
            private set
            {
                if (_backupText == value)
                    return;

                _backupText = value;
                OnPropertyChanged();
            }
        }

        public PluginRecoveryBackupInfo? Backup => Backups.FirstOrDefault();
        public string? BackupHint => Backup == null ? null : DescribeBackup(Backup);

        internal static string DescribeBackup(PluginRecoveryBackupInfo backup)
        {
            string version = string.IsNullOrWhiteSpace(backup.Version) ? "?" : backup.Version;
            string host = string.IsNullOrWhiteSpace(backup.ApplicationVersion) ? "?" : backup.ApplicationVersion;
            string source = backup.FromHealthyStartup ? DisplayText.Get("启动通过") : DisplayText.Get("目录副本");
            return $"{version}  ·  {source}  ·  ColorVision {host}  ·  {backup.CreatedUtc.LocalDateTime:yyyy-MM-dd HH:mm:ss}";
        }

        public StartupRecoveryPluginSelection ToSelection() => new(
            PluginKey,
            PluginId,
            DirectoryName,
            DirectoryPath,
            IsLegacy);

        public void SetBackup(PluginRecoveryBackupInfo? backup) => SetBackups(backup == null ? [] : [backup]);

        public void SetBackups(IReadOnlyList<PluginRecoveryBackupInfo> backups)
        {
            Backups = backups;
            BackupText = backups.Count switch
            {
                0 => DisplayText.Get("无备份"),
                1 => DisplayText.Get("验证并回退"),
                _ => DisplayText.Format($"选择版本 ({backups.Count})")
            };
            OnPropertyChanged(nameof(Backups));
            OnPropertyChanged(nameof(BackupHint));
            OnPropertyChanged(nameof(Backup));
            OnPropertyChanged(nameof(CanRestoreBackup));
        }

        public void SetRecoveryBusy(bool isRecoveryBusy)
        {
            if (_isRecoveryBusy == isRecoveryBusy)
                return;

            _isRecoveryBusy = isRecoveryBusy;
            OnPropertyChanged(nameof(CanRestoreBackup));
        }

        private void OnPropertyChanged([CallerMemberName] string propertyName = "")
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
