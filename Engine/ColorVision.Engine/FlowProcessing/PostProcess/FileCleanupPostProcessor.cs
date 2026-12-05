#pragma warning disable CA1805
using ColorVision.Common.MVVM;
using log4net;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;

namespace ColorVision.Engine.FlowProcessing.PostProcess
{
    /// <summary>
    /// Configuration for file cleanup after flow execution
    /// </summary>
    public class FileCleanupPostProcessorConfig : ViewModelBase
    {
        [Display(Name = "Engine_PG_CleanupFolder", Description = "Engine_PG_CleanupFolderDesc", ResourceType = typeof(Properties.Resources))]
        [PropertyEditorType(typeof(TextSelectFolderPropertiesEditor))]
        public string FolderPath { get => _FolderPath; set { _FolderPath = value; OnPropertyChanged(); } }
        private string _FolderPath = string.Empty;

        [Display(Name = "Engine_PG_FileExtensions", Description = "Engine_PG_FileExtensionsDesc", ResourceType = typeof(Properties.Resources))]
        public string FileExtensions { get => _FileExtensions; set { _FileExtensions = value; OnPropertyChanged(); } }
        private string _FileExtensions = ".tmp,.cache";

        [Display(Name = "Engine_PG_FilePattern", Description = "Engine_PG_FilePatternDesc", ResourceType = typeof(Properties.Resources))]
        public string FilePattern { get => _FilePattern; set { _FilePattern = value; OnPropertyChanged(); } }
        private string _FilePattern = string.Empty;

        [Display(Name = "Engine_PG_IncludeSubfolders", Description = "Engine_PG_IncludeSubfoldersDesc", ResourceType = typeof(Properties.Resources))]
        public bool IncludeSubfolders { get => _IncludeSubfolders; set { _IncludeSubfolders = value; OnPropertyChanged(); } }
        private bool _IncludeSubfolders = false;

        [Display(Name = "Engine_PG_KeepRecentFiles", Description = "Engine_PG_KeepRecentFilesDesc", ResourceType = typeof(Properties.Resources))]
        public int KeepRecentFiles { get => _KeepRecentFiles; set { _KeepRecentFiles = value; OnPropertyChanged(); } }
        private int _KeepRecentFiles = 0;

        [Display(Name = "Engine_PG_DeleteOlderThanDays", Description = "Engine_PG_DeleteOlderThanDaysDesc", ResourceType = typeof(Properties.Resources))]
        public int DeleteOlderThanDays { get => _DeleteOlderThanDays; set { _DeleteOlderThanDays = value; OnPropertyChanged(); } }
        private int _DeleteOlderThanDays = 0;

        [Display(Name = "Engine_PG_Enabled", Description = "Engine_PG_EnabledPostProcessDesc", ResourceType = typeof(Properties.Resources))]
        public bool Enabled { get => _Enabled; set { _Enabled = value; OnPropertyChanged(); } }
        private bool _Enabled = true;

        [Display(Name = "Engine_PG_DeleteEmptyFolders", Description = "Engine_PG_DeleteEmptyFoldersDesc", ResourceType = typeof(Properties.Resources))]
        public bool DeleteEmptyFolders { get => _DeleteEmptyFolders; set { _DeleteEmptyFolders = value; OnPropertyChanged(); } }
        private bool _DeleteEmptyFolders = false;
    }

    [PostProcess("文件清理", "删除流程中产生的临时文件或指定文件")]
    public class FileCleanupPostProcessor : PostProcessorBase<FileCleanupPostProcessorConfig>
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(FileCleanupPostProcessor));
        private static readonly char[] ExtensionSeparators = { ',', ';', ' ' };

        public override bool Process(PostProcessContext ctx)
        {
            if (!Config.Enabled)
            {
                log.Info("FileCleanupPostProcessor 未启用，跳过");
                return true;
            }

            string configuredFolder = Config.FolderPath;
            if (string.IsNullOrWhiteSpace(configuredFolder))
            {
                log.Warn("FileCleanupPostProcessor: 文件夹路径未配置");
                return false;
            }

            try
            {
                string rootFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configuredFolder));
                if (!Directory.Exists(rootFolder))
                {
                    log.Warn($"FileCleanupPostProcessor: 无法访问清理目录 {rootFolder}");
                    return false;
                }
                if ((File.GetAttributes(rootFolder) & FileAttributes.ReparsePoint) != 0)
                {
                    log.Warn($"FileCleanupPostProcessor: 清理目录不能是链接或联接点 {rootFolder}");
                    return false;
                }

                // Parse file extensions
                var extensions = ParseExtensions(Config.FileExtensions);
                
                // Get all files matching the criteria
                var searchOptions = new EnumerationOptions
                {
                    RecurseSubdirectories = Config.IncludeSubfolders,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                    IgnoreInaccessible = false,
                    MatchType = MatchType.Win32
                };
                var pattern = string.IsNullOrWhiteSpace(Config.FilePattern) ? "*.*" : Config.FilePattern;
                
                var allFiles = Directory.GetFiles(rootFolder, pattern, searchOptions);
                
                // Filter by extensions if specified
                var files = extensions.Count > 0
                    ? allFiles.Where(f => extensions.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList()
                    : allFiles.ToList();

                if (files.Count == 0)
                {
                    log.Info($"FileCleanupPostProcessor: 文件夹中没有匹配的文件 {rootFolder}");
                    return true;
                }

                bool succeeded = true;
                DateTime? cutoffDate = Config.DeleteOlderThanDays > 0 ? DateTime.Now.AddDays(-Config.DeleteOlderThanDays) : null;
                var fileInfos = new List<FileInfo>();
                foreach (var file in files)
                {
                    try
                    {
                        var fileInfo = new FileInfo(file);
                        DateTime lastWriteTime = fileInfo.LastWriteTime;
                        if (cutoffDate == null || lastWriteTime < cutoffDate.Value) fileInfos.Add(fileInfo);
                    }
                    catch (Exception ex)
                    {
                        succeeded = false;
                        log.Warn($"读取待清理文件失败: {file}", ex);
                    }
                }
                
                // Sort by last write time
                fileInfos.Sort((a, b) => b.LastWriteTime.CompareTo(a.LastWriteTime));

                if (Config.KeepRecentFiles > 0)
                {
                    // Remove the most recent files from deletion list
                    fileInfos = fileInfos.Skip(Config.KeepRecentFiles).ToList();
                }

                if (fileInfos.Count == 0)
                {
                    log.Info("FileCleanupPostProcessor: 根据保留规则，没有文件需要删除");
                    return succeeded;
                }

                // Delete files
                int deletedCount = 0;
                long deletedSize = 0;
                var foldersToCheck = new HashSet<string>();

                foreach (var fileInfo in fileInfos)
                {
                    try
                    {
                        long fileSize = fileInfo.Length;
                        string? folder = fileInfo.DirectoryName;
                        File.Delete(fileInfo.FullName);
                        deletedSize += fileSize;
                        deletedCount++;
                        log.Debug($"删除文件: {fileInfo.Name} ({fileSize / 1024}KB)");
                        
                        if (Config.DeleteEmptyFolders && !string.IsNullOrEmpty(folder))
                        {
                            foldersToCheck.Add(folder);
                        }
                    }
                    catch (Exception ex)
                    {
                        succeeded = false;
                        log.Warn($"删除文件失败: {fileInfo.FullName}", ex);
                    }
                }

                log.Info($"FileCleanupPostProcessor: 清理完成。删除了 {deletedCount} 个文件，释放了 {deletedSize / (1024 * 1024)}MB");

                // Delete empty folders if requested
                if (Config.DeleteEmptyFolders && foldersToCheck.Count > 0 && !DeleteEmptyFolders(foldersToCheck, rootFolder))
                    succeeded = false;

                return succeeded;
            }
            catch (Exception ex)
            {
                log.Error("FileCleanupPostProcessor 执行失败", ex);
                return false;
            }
        }

        private static bool DeleteEmptyFolders(HashSet<string> foldersToCheck, string rootFolder)
        {
            // Order folders by depth (deepest first) to delete from bottom up
            var sortedFolders = foldersToCheck
                .OrderByDescending(f => f.Split(Path.DirectorySeparatorChar).Length)
                .ToList();

            int deletedFolderCount = 0;
            bool succeeded = true;

            foreach (var folder in sortedFolders)
            {
                try
                {
                    // Don't delete the root folder
                    if (folder.Equals(rootFolder, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // Check if folder is empty
                    if (Directory.Exists(folder) && 
                        !Directory.EnumerateFileSystemEntries(folder).Any())
                    {
                        Directory.Delete(folder);
                        deletedFolderCount++;
                        log.Debug($"删除空文件夹: {folder}");
                    }
                }
                catch (Exception ex)
                {
                    succeeded = false;
                    log.Warn($"删除空文件夹失败: {folder}", ex);
                }
            }

            if (deletedFolderCount > 0)
            {
                log.Info($"FileCleanupPostProcessor: 删除了 {deletedFolderCount} 个空文件夹");
            }
            return succeeded;
        }

        private static HashSet<string> ParseExtensions(string extensionsStr)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            
            if (string.IsNullOrWhiteSpace(extensionsStr))
                return result;

            var parts = extensionsStr.Split(ExtensionSeparators, StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                var ext = part.Trim();
                if (!ext.StartsWith('.'))
                    ext = "." + ext;
                result.Add(ext.ToLowerInvariant());
            }

            return result;
        }
    }
}
