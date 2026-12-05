using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace ThreeAxisControl
{
    internal sealed class RunLog : IDisposable
    {
        private static readonly Encoding LogEncoding = new UTF8Encoding(false);
        private readonly BlockingCollection<(DateTimeOffset Time, string Message)> entries = new BlockingCollection<(DateTimeOffset, string)>(512);
        private readonly Thread writer;
        private int writeFailed;

        public RunLog(string directory)
        {
            DirectoryPath = directory;
            writer = new Thread(WriteEntries) { IsBackground = true, Name = "ThreeAxisControl Log" };
            writer.Start();
        }

        public string DirectoryPath { get; }
        public bool HasWriteFailure => Volatile.Read(ref writeFailed) != 0;
        public event Action WriteFailed;

        public void Write(string message)
        {
            if (!entries.TryAdd((DateTimeOffset.Now, message)))
                NotifyFailure();
        }

        private void WriteEntries()
        {
            foreach (var entry in entries.GetConsumingEnumerable())
            {
                try
                {
                    Directory.CreateDirectory(DirectoryPath);
                    string name = entry.Time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log";
                    string time = entry.Time.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
                    string message = entry.Message.Replace("\r", "\\r").Replace("\n", "\\n");
                    File.AppendAllText(Path.Combine(DirectoryPath, name), $"{time}  {message}{Environment.NewLine}", LogEncoding);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    NotifyFailure();
                }
            }
        }

        private void NotifyFailure()
        {
            if (Interlocked.Exchange(ref writeFailed, 1) == 0)
                WriteFailed?.Invoke();
        }

        public void Dispose()
        {
            entries.CompleteAdding();
            if (writer.Join(TimeSpan.FromSeconds(2)))
                entries.Dispose();
        }
    }
}
