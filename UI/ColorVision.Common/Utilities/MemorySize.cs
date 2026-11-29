using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;

namespace ColorVision.Common.Utilities
{
    public class MemorySize
    {
        private static readonly EnumerationOptions DirectoryLengthOptions = new()
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
        };

        //所给路径中所对应的文件大小
        public static long FileSize(string filePath)
        {
            //定义一个FileInfo对象，是指与filePath所指向的文件相关联，以获取其大小
            FileInfo fileInfo = new(filePath);
            return fileInfo.Length;
        }

        /// <summary>
        /// 获取指定路径的大小
        /// </summary>
        /// <param name="dirPath">路径</param>
        /// <returns></returns>
        public static long GetDirectoryLength(string dirPath) => GetDirectoryLength(dirPath, null);

        /// <summary>
        /// 获取指定路径的大小
        /// </summary>
        /// <param name="dirPath">路径</param>
        /// <returns></returns>
        public static long GetDirectoryLength(string dirPath, string? removename)
        {
            if (!Directory.Exists(dirPath))
                return FileSize(dirPath);

            var entries = new FileSystemEnumerable<(string? Directory, long Length)>(
                dirPath,
                static (ref FileSystemEntry entry) => entry.IsDirectory ? (entry.ToFullPath(), 0L) : (null, entry.Length),
                DirectoryLengthOptions);
            long totalLength = 0;
            List<string>? subdirectories = null;
            foreach (var (directory, length) in entries)
            {
                if (directory is null)
                    totalLength += length;
                else if (removename is null || !Path.GetFileName(directory.AsSpan()).Equals(removename.AsSpan(), StringComparison.Ordinal))
                    (subdirectories ??= new List<string>()).Add(directory);
            }

            // Close this directory's enumeration before descending into any of its children.
            if (subdirectories is not null)
            {
                foreach (string directory in subdirectories)
                    totalLength += GetDirectoryLength(directory, removename);
            }

            return totalLength;
        }
        public static bool TryParseMemorySize(string input, out long memorySize)
        {
            input = input.Trim().ToUpperInvariant();
            memorySize = 0;

            if (string.IsNullOrEmpty(input))
            {
                return false;
            }

            var units = new Dictionary<string, long>
            {
            { "PB", 1024L * 1024 * 1024 * 1024 * 1024 },
            { "P", 1024L * 1024 * 1024 * 1024 * 1024 },
            { "TB", 1024L * 1024 * 1024 * 1024 },
            { "T", 1024L * 1024* 1024  * 1024},
            { "GB", 1024L * 1024 * 1024 },
            { "G", 1024L * 1024* 1024 },
            { "MB", 1024L * 1024 },
            { "M", 1024L * 1024 }, // Adding "M" for MB
            { "KB", 1024L },
            { "K", 1024L * 1024 },
            { "B", 1L }
            };

            foreach (var unit in units)
            {
                if (input.EndsWith(unit.Key, StringComparison.CurrentCulture))
                {
                    if (double.TryParse(input.AsSpan(0, input.Length - unit.Key.Length), out double value))
                    {
                        memorySize = (long)(value * unit.Value);
                        return true;
                    }
                }
            }
            return long.TryParse(input, out memorySize); // Try to parse as bytes if no unit is found
        }

        public static string MemorySizeText(long memorySize)
        {
            // Define unit sizes for better readability and maintainability
            const long KB = 1024;
            const long MB = KB * 1024;
            const long GB = MB * 1024;
            const long TB = GB * 1024;
            const long PB = TB * 1024;

            // Tuple array to hold unit values and their corresponding names
            var units = new[] {
                Tuple.Create(PB, "PB"),
                Tuple.Create(TB, "TB"),
                Tuple.Create(GB, "GB"),
                Tuple.Create(MB, "MB"),
                Tuple.Create(KB, "kB"),
                Tuple.Create(1L, "Byte")
            };

            foreach (var unit in units)
            {
                if (memorySize >= unit.Item1)
                {
                    double value = (double)memorySize / unit.Item1;
                    // Check if we need to format the value to one decimal place
                    if (memorySize < unit.Item1 * 10)
                    {
                        return $"{value:F1} {unit.Item2}";
                    }
                    return $"{(long)Math.Round(value)} {unit.Item2}";
                }
            }
            return "0 Byte"; // In case memorySize is 0
        }
    }
}

