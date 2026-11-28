using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace ColorVision.Engine.FlowProcessing;

internal static class ScriptOutputCapture
{
    internal static async Task<string> ReadCappedAsync(StreamReader reader, int maxChars)
    {
        const int readSize = 4096;
        char[] buffer = ArrayPool<char>.Shared.Rent(readSize);
        try
        {
            StringBuilder? builder = null;
            int read;
            // Both redirected pipes must drain even after their capture limit is reached.
            while ((read = await reader.ReadAsync(buffer, 0, readSize).ConfigureAwait(false)) > 0)
            {
                int remaining = maxChars - (builder?.Length ?? 0);
                if (remaining > 0)
                    (builder ??= new StringBuilder()).Append(buffer, 0, Math.Min(remaining, read));
            }

            return builder?.ToString() ?? string.Empty;
        }
        finally
        {
            // Script output may contain sensitive text.
            ArrayPool<char>.Shared.Return(buffer, clearArray: true);
        }
    }
}
