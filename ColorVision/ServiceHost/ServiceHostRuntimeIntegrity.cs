using ColorVision.UI.ServiceHost;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace ColorVision.ServiceHost
{
    public sealed class ServiceHostRuntimeIntegrity
    {
        public static ServiceHostRuntimeIntegrity Unavailable { get; } = new();

        public bool CanEvaluate { get; init; }

        internal Version? PackageVersion { get; init; }

        internal Version? InstalledVersion { get; init; }

        internal bool UsesNewerInstalledVersion => PackageVersion != null && InstalledVersion > PackageVersion;

        public IReadOnlyList<string> ExpectedFiles { get; init; } = Array.Empty<string>();

        public IReadOnlyList<string> MissingPackageFiles { get; init; } = Array.Empty<string>();

        public IReadOnlyList<string> MissingInstalledFiles { get; init; } = Array.Empty<string>();

        public IReadOnlyList<string> MismatchedInstalledFiles { get; init; } = Array.Empty<string>();

        public bool IsPackageComplete => CanEvaluate && MissingPackageFiles.Count == 0;

        public bool IsInstalledComplete => CanEvaluate
            && MissingInstalledFiles.Count == 0
            && MismatchedInstalledFiles.Count == 0;

        public int InstalledIssueCount => MissingInstalledFiles.Count + MismatchedInstalledFiles.Count;
    }

    internal static class ServiceHostRuntimeIntegrityChecker
    {
        private static readonly string[] CoreFiles =
        [
            "ColorVisionServiceHost.exe",
            "ColorVisionServiceHost.dll",
            "ColorVisionServiceHost.deps.json",
            "ColorVisionServiceHost.runtimeconfig.json",
        ];

        internal static ServiceHostRuntimeIntegrity Inspect(string packageDirectory, string installedDirectory)
        {
            Version? installedVersion = ServiceHostProtocol.GetExecutableVersion(Path.Combine(installedDirectory, ServiceHostProtocol.ExecutableName));
            if (string.IsNullOrWhiteSpace(packageDirectory) || !Directory.Exists(packageDirectory))
                return new ServiceHostRuntimeIntegrity { InstalledVersion = installedVersion };

            Version? packageVersion = ServiceHostProtocol.GetExecutableVersion(Path.Combine(packageDirectory, ServiceHostProtocol.ExecutableName));
            bool installedIsNewer = packageVersion != null && installedVersion > packageVersion;

            HashSet<string> packageFiles = new(CoreFiles, StringComparer.OrdinalIgnoreCase);
            foreach (string packageFile in Directory.EnumerateFiles(packageDirectory, "*", SearchOption.AllDirectories))
            {
                string relativePath = Path.GetRelativePath(packageDirectory, packageFile);
                if (!string.Equals(Path.GetExtension(relativePath), ".pdb", StringComparison.OrdinalIgnoreCase))
                    packageFiles.Add(NormalizeRelativePath(relativePath));
            }

            packageFiles.UnionWith(ReadDependencyAssets(ReadTargets(packageDirectory)));
            string[] missingPackageFiles = packageFiles
                .Where(path => !File.Exists(CombineUnderRoot(packageDirectory, path)))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();

            // An older desktop package is not a content manifest for a newer machine-wide service.
            HashSet<string> expectedFiles = packageFiles;
            List<string> mismatchedInstalledFiles = [];
            if (installedIsNewer)
            {
                expectedFiles = new(CoreFiles, StringComparer.OrdinalIgnoreCase);
                expectedFiles.UnionWith(packageFiles.Where(path => path.StartsWith(@"Tasks\", StringComparison.OrdinalIgnoreCase)));
                JObject? targets = ReadTargets(installedDirectory);
                expectedFiles.UnionWith(ReadDependencyAssets(targets));
                string assembly = Path.Combine(installedDirectory, "ColorVisionServiceHost.dll");
                if (File.Exists(assembly) && ServiceHostProtocol.GetExecutableVersion(assembly) != installedVersion)
                    mismatchedInstalledFiles.Add("ColorVisionServiceHost.dll");
                if (File.Exists(Path.Combine(installedDirectory, "ColorVisionServiceHost.deps.json"))
                    && targets?.Values().OfType<JObject>().Any(target =>
                        target[$"ColorVisionServiceHost/{installedVersion}"]?["runtime"]?["ColorVisionServiceHost.dll"] != null) != true)
                    mismatchedInstalledFiles.Add("ColorVisionServiceHost.deps.json");
            }

            string[] orderedExpectedFiles = expectedFiles.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
            List<string> missingInstalledFiles = [];
            foreach (string relativePath in orderedExpectedFiles)
            {
                string installedFile = CombineUnderRoot(installedDirectory, relativePath);
                if (!File.Exists(installedFile))
                    missingInstalledFiles.Add(relativePath);
                else if (!installedIsNewer && !missingPackageFiles.Contains(relativePath, StringComparer.OrdinalIgnoreCase)
                    && !FilesMatch(CombineUnderRoot(packageDirectory, relativePath), installedFile))
                    mismatchedInstalledFiles.Add(relativePath);
            }

            return new ServiceHostRuntimeIntegrity
            {
                CanEvaluate = true,
                PackageVersion = packageVersion,
                InstalledVersion = installedVersion,
                ExpectedFiles = orderedExpectedFiles,
                MissingPackageFiles = missingPackageFiles,
                MissingInstalledFiles = missingInstalledFiles,
                MismatchedInstalledFiles = mismatchedInstalledFiles,
            };
        }

        private static JObject? ReadTargets(string directory)
        {
            string dependencyFile = Path.Combine(directory, "ColorVisionServiceHost.deps.json");
            if (!File.Exists(dependencyFile))
                return null;

            try
            {
                return JObject.Parse(File.ReadAllText(dependencyFile))["targets"] as JObject;
            }
            catch
            {
                return null;
            }
        }

        private static IEnumerable<string> ReadDependencyAssets(JObject? targets)
        {
            if (targets == null)
                yield break;

            foreach (JObject target in targets.Properties().Select(property => property.Value).OfType<JObject>())
            {
                foreach (JObject library in target.Properties().Select(property => property.Value).OfType<JObject>())
                {
                    if (library["runtime"] is JObject runtimeAssets)
                    {
                        foreach (JProperty asset in runtimeAssets.Properties())
                            yield return NormalizeRelativePath(Path.GetFileName(asset.Name));
                    }

                    if (library["runtimeTargets"] is JObject runtimeTargets)
                    {
                        foreach (JProperty asset in runtimeTargets.Properties())
                            yield return NormalizeRelativePath(asset.Name);
                    }

                    if (library["native"] is JObject nativeAssets)
                    {
                        foreach (JProperty asset in nativeAssets.Properties())
                            yield return NormalizeRelativePath(Path.GetFileName(asset.Name));
                    }
                }
            }
        }

        private static string NormalizeRelativePath(string path)
        {
            return path.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        }

        private static string CombineUnderRoot(string rootDirectory, string relativePath)
        {
            string normalizedRoot = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string combinedPath = Path.GetFullPath(Path.Combine(normalizedRoot, relativePath));
            if (!combinedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Runtime dependency path escapes its root directory: {relativePath}");
            return combinedPath;
        }

        private static bool FilesMatch(string packagePath, string installedPath)
        {
            try
            {
                FileInfo packageFile = new(packagePath);
                FileInfo installedFile = new(installedPath);
                if (packageFile.Length != installedFile.Length)
                    return false;

                using FileStream packageStream = new(packagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using FileStream installedStream = new(installedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return SHA256.HashData(packageStream).SequenceEqual(SHA256.HashData(installedStream));
            }
            catch
            {
                return false;
            }
        }
    }
}
