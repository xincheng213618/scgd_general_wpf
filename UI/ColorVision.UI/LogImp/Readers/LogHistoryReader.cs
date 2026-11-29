using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Text;
using ColorVision.UI.LogImp.Models;

namespace ColorVision.UI.LogImp
{
    public static class LogHistoryReader
    {
        private const int BufferedLineChars = 16 * 1024;
        private const int MinimumBufferedFileSize = 128 * 1024;
        private delegate void LogLineConsumer(ReadOnlySpan<char> text, string? existingString);

        public static string ReadDisplayText(TextReader reader, LogLoadState logLoadState, bool reverse, int maxChars)
        {
            return ReadDisplayText(
                reader,
                logLoadState,
                reverse,
                maxChars,
                DateTime.Today,
                Process.GetCurrentProcess().StartTime);
        }

        public static string ReadDisplayText(
            TextReader reader,
            LogLoadState logLoadState,
            bool reverse,
            int maxChars,
            DateTime today,
            DateTime startupTime)
        {
            var entries = ReadEntryTexts(reader, logLoadState, reverse, maxChars, today, startupTime);
            if (entries.Length == 0)
            {
                return string.Empty;
            }

            return TrimDisplayText(string.Join(Environment.NewLine, entries), reverse, maxChars);
        }

        public static IReadOnlyList<LogEntry> ReadEntries(TextReader reader, LogLoadState logLoadState, bool reverse, int maxChars)
        {
            return ReadEntries(
                reader,
                logLoadState,
                reverse,
                maxChars,
                DateTime.Today,
                Process.GetCurrentProcess().StartTime);
        }

        public static IReadOnlyList<LogEntry> ReadEntries(
            TextReader reader,
            LogLoadState logLoadState,
            bool reverse,
            int maxChars,
            DateTime today,
            DateTime startupTime)
        {
            string[] texts = ReadEntryTexts(reader, logLoadState, reverse, maxChars, today, startupTime);
            if (texts.Length == 0) return Array.Empty<LogEntry>();

            var entries = new LogEntry[texts.Length];
            for (int i = 0; i < entries.Length; i++)
                entries[i] = LogEntryParser.FromText(texts[i]);
            return entries;
        }

        private static string[] ReadEntryTexts(
            TextReader reader,
            LogLoadState logLoadState,
            bool reverse,
            int maxChars,
            DateTime today,
            DateTime startupTime)
        {
            ArgumentNullException.ThrowIfNull(reader);

            if (logLoadState == LogLoadState.None)
            {
                return Array.Empty<string>();
            }

            var matchingEntries = new Queue<string>();
            var totalChars = 0;
            StringBuilder? currentEntry = null;
            string? currentLine = null;

            // The normal history window may skip a large portion of the current file after a restart.
            if (logLoadState == LogLoadState.SinceStartup && reader.GetType() == typeof(StreamReader)
                && ((StreamReader)reader).BaseStream is FileStream { CanSeek: true } file && file.Length >= MinimumBufferedFileSize)
            {
                ReadBufferedLines(reader, ConsumeLine);
            }
            else
            {
                string? line;
                while ((line = reader.ReadLine()) != null)
                    ConsumeLine(line, line);
            }

            if (currentLine != null)
                AddEntry(matchingEntries, ref totalChars, currentEntry?.ToString() ?? currentLine, maxChars);

            if (matchingEntries.Count == 0)
                return Array.Empty<string>();

            var entries = matchingEntries.ToArray();
            if (reverse)
                Array.Reverse(entries);
            return entries;

            void ConsumeLine(ReadOnlySpan<char> line, string? existingString)
            {
                if (LogEntryParser.TryParseLogTimestamp(line, out DateTime logTime))
                {
                    if (currentLine != null)
                    {
                        AddEntry(matchingEntries, ref totalChars, currentEntry?.ToString() ?? currentLine, maxChars);
                        currentEntry = null;
                    }

                    currentLine = ShouldIncludeLogEntry(logLoadState, today, startupTime, logTime)
                        ? existingString ?? line.ToString() : null;
                    return;
                }

                if (currentLine != null)
                {
                    currentEntry ??= new StringBuilder(currentLine);
                    currentEntry.AppendLine();
                    currentEntry.Append(line);
                }
            }
        }

        private static void ReadBufferedLines(TextReader reader, LogLineConsumer consumeLine)
        {
            var partial = new StringBuilder();
            char[] buffer = ArrayPool<char>.Shared.Rent(BufferedLineChars);
            bool skipLineFeed = false;
            try
            {
                int read;
                while ((read = reader.Read(buffer.AsSpan(0, BufferedLineChars))) != 0)
                {
                    ReadOnlySpan<char> remaining = buffer.AsSpan(0, read);
                    if (skipLineFeed && remaining[0] == '\n') remaining = remaining[1..];
                    skipLineFeed = false;
                    while (!remaining.IsEmpty)
                    {
                        int end = remaining.IndexOfAny('\r', '\n');
                        if (end < 0)
                        {
                            partial.Append(remaining);
                            break;
                        }

                        if (partial.Length == 0)
                            consumeLine(remaining[..end], null);
                        else
                        {
                            string line = partial.Append(remaining[..end]).ToString();
                            if (partial.Capacity > 2 * BufferedLineChars) partial = new StringBuilder();
                            else partial.Clear();
                            consumeLine(line, line);
                        }

                        bool carriageReturn = remaining[end] == '\r';
                        remaining = remaining[(end + 1)..];
                        if (carriageReturn)
                        {
                            if (remaining.IsEmpty) skipLineFeed = true;
                            else if (remaining[0] == '\n') remaining = remaining[1..];
                        }
                    }
                }
                if (partial.Length > 0)
                {
                    string line = partial.ToString();
                    consumeLine(line, line);
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buffer, clearArray: true);
            }
        }

        private static void AddEntry(Queue<string> entries, ref int totalChars, string entryText, int maxChars)
        {
            int length = entryText.AsSpan().TrimEnd("\r\n").Length;
            entries.Enqueue(length == entryText.Length ? entryText : entryText[..length]);
            totalChars += length;
            TrimOldEntries(entries, ref totalChars, maxChars);
        }

        private static void TrimOldEntries(Queue<string> entries, ref int totalChars, int maxChars)
        {
            if (!HasMaxCharLimit(maxChars))
            {
                return;
            }

            while (entries.Count > 1 && GetJoinedLength(totalChars, entries.Count) > maxChars)
            {
                totalChars -= entries.Dequeue().Length;
            }
        }

        private static int GetJoinedLength(int totalChars, int entryCount)
        {
            if (entryCount == 0)
            {
                return 0;
            }

            return totalChars + (Environment.NewLine.Length * (entryCount - 1));
        }

        private static string TrimDisplayText(string displayText, bool reverse, int maxChars)
        {
            if (!HasMaxCharLimit(maxChars) || displayText.Length <= maxChars)
            {
                return displayText;
            }

            return reverse ? displayText[..maxChars] : displayText[^maxChars..];
        }

        private static bool HasMaxCharLimit(int maxChars)
        {
            return maxChars > LogConstants.MinMaxCharsForTrimming;
        }

        private static bool ShouldIncludeLogEntry(LogLoadState logLoadState, DateTime today, DateTime startupTime, DateTime logTime)
        {
            if (logLoadState == LogLoadState.AllToday)
            {
                return logTime.Date == today;
            }

            if (logLoadState == LogLoadState.SinceStartup)
            {
                return logTime >= startupTime;
            }

            return true;
        }
    }
}
