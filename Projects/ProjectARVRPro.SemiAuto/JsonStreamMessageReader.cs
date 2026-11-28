using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace ProjectARVRPro.SemiAuto
{
    internal sealed class JsonStreamMessageReader
    {
        private const int BufferSize = 8192;
        private readonly Stream _stream;
        private readonly byte[] _buffer = new byte[BufferSize];
        private readonly char[] _charBuffer = new char[Encoding.UTF8.GetMaxCharCount(BufferSize)];
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
        private StringBuilder _message;
        private int _charOffset;
        private int _charCount;
        private int _depth;
        private bool _inString;
        private bool _escaped;

        public JsonStreamMessageReader(Stream stream)
        {
            _stream = stream;
        }

        public async Task<string> ReadMessageAsync()
        {
            bool reachedEnd = false;
            while (true)
            {
                string json = ExtractJsonObject();
                if (json != null)
                    return json;

                if (reachedEnd)
                {
                    if (_depth != 0)
                        throw new EndOfStreamException("Connection closed before the complete ARVR JSON object was received.");
                    return null;
                }

                int bytesRead = await _stream.ReadAsync(_buffer, 0, _buffer.Length).ConfigureAwait(false);
                reachedEnd = bytesRead == 0;
                _charOffset = 0;
                _charCount = _decoder.GetChars(_buffer, 0, bytesRead, _charBuffer, 0, reachedEnd);
            }
        }

        private string ExtractJsonObject()
        {
            int start = _depth > 0 ? _charOffset : -1;
            // Scan each decoded character once and preserve following objects in the current buffer.
            while (_charOffset < _charCount)
            {
                char current = _charBuffer[_charOffset++];
                if (_depth == 0)
                {
                    if (char.IsWhiteSpace(current))
                        continue;
                    if (current != '{')
                        throw new InvalidDataException("Unexpected character before JSON object: " + current);

                    start = _charOffset - 1;
                    _depth = 1;
                    continue;
                }

                if (_inString)
                {
                    if (_escaped)
                        _escaped = false;
                    else if (current == '\\')
                        _escaped = true;
                    else if (current == '"')
                        _inString = false;
                    continue;
                }

                if (current == '"')
                    _inString = true;
                else if (current == '{')
                    _depth++;
                else if (current == '}')
                {
                    _depth--;
                    if (_depth == 0)
                    {
                        if (_message == null)
                            return new string(_charBuffer, start, _charOffset - start);

                        _message.Append(_charBuffer, start, _charOffset - start);
                        string json = _message.ToString();
                        _message = null;
                        return json;
                    }
                }
            }

            if (start >= 0 && _charOffset > start)
            {
                _message ??= new StringBuilder();
                _message.Append(_charBuffer, start, _charOffset - start);
            }
            return null;
        }

        public async Task<string> ReadMessageAsync(TimeSpan timeout)
        {
            if (timeout <= TimeSpan.Zero)
                return await ReadMessageAsync().ConfigureAwait(false);

            Task<string> readTask = ReadMessageAsync();
            Task completedTask = await Task.WhenAny(readTask, Task.Delay(timeout)).ConfigureAwait(false);
            if (completedTask == readTask)
                return await readTask.ConfigureAwait(false);

            _ = readTask.ContinueWith(task => { var ignored = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            try
            {
                _stream.Dispose();
            }
            catch
            {
            }

            throw new TimeoutException("No complete JSON message received in " + timeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + " seconds.");
        }
    }
}
