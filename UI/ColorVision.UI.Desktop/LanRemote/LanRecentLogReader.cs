using System.Buffers;
using System.IO;
using System.Text;

namespace ColorVision.UI.Desktop.LanRemote;

internal static class LanRecentLogReader
{
    private const int TailBytes = 32 * 1024;

    public static IReadOnlyList<string> Read(Stream stream, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        long length = stream.CanSeek && stream.Position == 0 ? stream.Length : 0;
        if (length > TailBytes)
        {
            using var encodingProbe = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
                bufferSize: 128, leaveOpen: true);
            _ = encodingProbe.Peek();
            if (encodingProbe.CurrentEncoding.CodePage == Encoding.UTF8.CodePage
                && TryReadUtf8Tail(stream, length, count) is { } tail)
            {
                return tail;
            }
            stream.Position = 0;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return SelectRecentLines(reader.ReadToEnd(), count);
    }

    private static List<string>? TryReadUtf8Tail(Stream stream, long length, int count)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(TailBytes);
        try
        {
            stream.Position = length - TailBytes;
            Span<byte> bytes = buffer.AsSpan(0, TailBytes);
            if (stream.ReadAtLeast(bytes, TailBytes, throwOnEndOfStream: false) != TailBytes) return null;

            // The probe may start in the middle of a character or line. A UTF-8 LF is always a single byte.
            int firstLineBreak = bytes.IndexOf((byte)'\n');
            if (firstLineBreak < 0) return null;
            List<string> lines = SelectRecentLines(Encoding.UTF8.GetString(bytes[(firstLineBreak + 1)..]), count);
            return lines.Count == count ? lines : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static List<string> SelectRecentLines(ReadOnlySpan<char> text, int count)
    {
        List<string> lines = new(count);
        bool terminatedByLineFeed = false;
        while (!text.IsEmpty && lines.Count < count)
        {
            int separator = text.LastIndexOf('\n');
            ReadOnlySpan<char> line = text[(separator + 1)..];
            if (terminatedByLineFeed && !line.IsEmpty && line[^1] == '\r') line = line[..^1];
            if (!line.IsWhiteSpace()) lines.Add(line.ToString());
            if (separator < 0) break;
            text = text[..separator];
            terminatedByLineFeed = true;
        }
        lines.Reverse();
        return lines;
    }
}
