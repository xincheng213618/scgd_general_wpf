using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Linq;
using MQTTMessageLib.Sensor;

namespace ColorVision.Engine.Services.Devices.Sensor.Templates
{
    public static class SensorCommandTextFormatter
    {
        /// <summary>Returns the bytes a stored command sends, for use in external debugging tools.</summary>
        public static byte[] GetTemplateRequestBytes(string? storedCommand)
        {
            var command = Local.LocalSensorCommand.FromTemplate(storedCommand);
            return command.Encode(command.Request);
        }

        // Use the same encodings as the service's CmdStringTool, but reject lossy conversions.
        public static string ConvertEncoding(string? text, SensorCmdType source, SensorCmdType target)
        {
            text ??= string.Empty;
            byte[] bytes;
            if (source == SensorCmdType.Hex)
            {
                string hex = text.Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase);
                foreach (char separator in new[] { ' ', '\r', '\n', '\t', '-', ':', ',', ';' })
                    hex = hex.Replace(separator.ToString(), string.Empty);
                bytes = Convert.FromHexString(hex);
            }
            else
            {
                Encoding encoding = GetStrictEncoding(source);
                bytes = encoding.GetBytes(text);
                if (encoding.GetString(bytes) != text) throw new FormatException();
            }

            if (target == SensorCmdType.Hex) return BytesToHex(bytes);
            Encoding targetEncoding = GetStrictEncoding(target);
            string result = targetEncoding.GetString(bytes);
            if (!targetEncoding.GetBytes(result).SequenceEqual(bytes)) throw new FormatException();
            return result;
        }

        private static Encoding GetStrictEncoding(SensorCmdType type)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            Encoding encoding = type switch
            {
                SensorCmdType.Ascii => Encoding.ASCII,
                SensorCmdType.UTF8 => Encoding.UTF8,
                SensorCmdType.GBK => Encoding.GetEncoding("GBK"),
#pragma warning disable SYSLIB0001
                SensorCmdType.UTF7 => Encoding.UTF7,
#pragma warning restore SYSLIB0001
                _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unsupported sensor text encoding.")
            };
            encoding = (Encoding)encoding.Clone();
            encoding.EncoderFallback = EncoderFallback.ExceptionFallback;
            encoding.DecoderFallback = DecoderFallback.ExceptionFallback;
            return encoding;
        }

        private static readonly char[] HexSeparators = { ' ', '\r', '\n', '\t', ',', ';', '-' };
        private static readonly Dictionary<string, byte> ControlNameToByte = new(StringComparer.OrdinalIgnoreCase)
        {
            ["NUL"] = 0x00,
            ["SOH"] = 0x01,
            ["STX"] = 0x02,
            ["STARTOFTEXT"] = 0x02,
            ["ETX"] = 0x03,
            ["ENDOFTEXT"] = 0x03,
            ["EOT"] = 0x04,
            ["ENQ"] = 0x05,
            ["ACK"] = 0x06,
            ["BEL"] = 0x07,
            ["BS"] = 0x08,
            ["HT"] = 0x09,
            ["TAB"] = 0x09,
            ["LF"] = 0x0A,
            ["NL"] = 0x0A,
            ["VT"] = 0x0B,
            ["FORMFEED"] = 0x0C,
            ["CR"] = 0x0D,
            ["SO"] = 0x0E,
            ["SI"] = 0x0F,
            ["DLE"] = 0x10,
            ["DC1"] = 0x11,
            ["DC2"] = 0x12,
            ["DC3"] = 0x13,
            ["DC4"] = 0x14,
            ["NAK"] = 0x15,
            ["SYN"] = 0x16,
            ["ETB"] = 0x17,
            ["CAN"] = 0x18,
            ["EM"] = 0x19,
            ["SUB"] = 0x1A,
            ["ESC"] = 0x1B,
            ["FS"] = 0x1C,
            ["GS"] = 0x1D,
            ["RS"] = 0x1E,
            ["US"] = 0x1F,
            ["DEL"] = 0x7F,
        };

        private static readonly Dictionary<byte, string> ControlByteToName = new()
        {
            [0x00] = "NUL",
            [0x01] = "SOH",
            [0x02] = "STX",
            [0x03] = "ETX",
            [0x04] = "EOT",
            [0x05] = "ENQ",
            [0x06] = "ACK",
            [0x07] = "BEL",
            [0x08] = "BS",
            [0x09] = "TAB",
            [0x0A] = "LF",
            [0x0B] = "VT",
            [0x0C] = "FORMFEED",
            [0x0D] = "CR",
            [0x0E] = "SO",
            [0x0F] = "SI",
            [0x10] = "DLE",
            [0x11] = "DC1",
            [0x12] = "DC2",
            [0x13] = "DC3",
            [0x14] = "DC4",
            [0x15] = "NAK",
            [0x16] = "SYN",
            [0x17] = "ETB",
            [0x18] = "CAN",
            [0x19] = "EM",
            [0x1A] = "SUB",
            [0x1B] = "ESC",
            [0x1C] = "FS",
            [0x1D] = "GS",
            [0x1E] = "RS",
            [0x1F] = "US",
            [0x7F] = "DEL",
        };

        public static string BracketTextToHex(string? text) => EncodeBracketText(text, Encoding.UTF8, editable: false);

        public static string ToEditableEcho(string? text, SensorCmdType type)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            try
            {
                if (type == SensorCmdType.Hex)
                {
                    string hex = text.Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase);
                    byte[] bytes = Convert.FromHexString(string.Concat(hex.Split(HexSeparators, StringSplitOptions.RemoveEmptyEntries)));
                    return FormatEditableBytes(bytes);
                }

                Encoding encoding = GetStrictEncoding(type);
                string echo = FormatEditableText(text, encoding, char.IsControl);
                if (type == SensorCmdType.UTF7)
                {
                    // A control character can share a shifted UTF-7 sequence with its neighbors.
                    byte[] bytes = encoding.GetBytes(text);
                    if (EditableEchoToHex(echo, type) != BytesToHex(bytes))
                        return FormatEditableText(Encoding.Latin1.GetString(bytes), Encoding.Latin1,
                            value => value is < ' ' or > '~' || encoding.GetBytes(value.ToString()) is not [byte direct] || direct != value);
                }
                return echo;
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                // Keep incomplete or malformed input visible while the user edits it.
                return text;
            }
        }

        public static string EditableEchoToHex(string? text, SensorCmdType type) =>
            EncodeBracketText(text, GetStrictEncoding(type == SensorCmdType.Hex ? SensorCmdType.UTF8 : type), editable: true);

        private static string FormatEditableBytes(byte[] bytes) =>
            FormatEditableText(Encoding.Latin1.GetString(bytes), Encoding.Latin1, value => value is < ' ' or > '~');

        private static string FormatEditableText(string text, Encoding encoding, Func<char, bool> needsByteToken)
        {
            var echo = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char value = text[i];
                if (needsByteToken(value))
                {
                    foreach (byte code in encoding.GetBytes(value.ToString()))
                    {
                        string token = ControlByteToName.TryGetValue(code, out string? name) ? name : code.ToString("X2", CultureInfo.InvariantCulture);
                        echo.Append('[').Append(token).Append(']');
                    }
                    continue;
                }

                // Double a literal opening bracket only where the parser could otherwise read a token or an escape.
                if (value == '[' && i + 1 < text.Length &&
                    (text[i + 1] == '[' || needsByteToken(text[i + 1]) || TryReadBracketByte(text, i, editable: true, out _, out _)))
                    echo.Append('[');
                echo.Append(value);
            }
            return echo.ToString();
        }

        private static string EncodeBracketText(string? text, Encoding encoding, bool editable)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            List<byte> bytes = new();
            StringBuilder textBuffer = new();

            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '[')
                {
                    if (editable && i + 1 < text.Length && text[i + 1] == '[')
                    {
                        textBuffer.Append('[');
                        i++;
                        continue;
                    }
                    if (TryReadBracketByte(text, i, editable, out int end, out byte value))
                    {
                        FlushTextBuffer(textBuffer, bytes, encoding);
                        bytes.Add(value);
                        i = end;
                        continue;
                    }
                }

                textBuffer.Append(text[i]);
            }

            FlushTextBuffer(textBuffer, bytes, encoding);
            return BytesToHex(bytes);
        }

        private static bool TryReadBracketByte(string text, int start, bool editable, out int end, out byte value)
        {
            ReadOnlySpan<char> remainder = text.AsSpan(start + 1);
            int length = editable ? remainder.IndexOfAny('[', ']') : remainder.IndexOf(']');
            end = start + 1 + length;
            value = 0;
            return length > 0 && remainder[length] == ']' && TryParseBracketByte(remainder[..length].ToString(), out value);
        }

        public static bool TryHexToBracketText(string? hexText, out string bracketText)
        {
            return TryHexToBracketText(hexText, useControlNames: false, out bracketText);
        }

        public static bool TryHexToBracketText(string? hexText, bool useControlNames, out string bracketText)
        {
            bracketText = string.Empty;
            if (!TryParseHexText(hexText, out List<byte> bytes))
            {
                return false;
            }

            StringBuilder builder = new();
            foreach (byte value in bytes)
            {
                if (value >= 0x20 && value <= 0x7E)
                {
                    builder.Append((char)value);
                }
                else
                {
                    string token = useControlNames && ControlByteToName.TryGetValue(value, out string? name)
                        ? name
                        : value.ToString("X2", CultureInfo.InvariantCulture);
                    builder.Append('[').Append(token).Append(']');
                }
            }

            bracketText = builder.ToString();
            return true;
        }

        public static string ToBracketTextOrOriginal(string? hexText, bool useControlNames = false)
        {
            return TryHexToBracketText(hexText, useControlNames, out string bracketText) ? bracketText : hexText ?? string.Empty;
        }

        // Diagnostic display only: preserve decoded text and expose otherwise invisible controls.
        public static string ToReadableText(string? text, bool isHex = false)
        {
            if (isHex) return ToBracketTextOrOriginal(text, useControlNames: true);
            StringBuilder builder = new();
            foreach (char value in text ?? string.Empty)
            {
                if (!char.IsControl(value)) builder.Append(value);
                else
                {
                    string token = value <= byte.MaxValue && ControlByteToName.TryGetValue((byte)value, out string? name)
                        ? name
                        : ((int)value).ToString("X2", CultureInfo.InvariantCulture);
                    builder.Append('[').Append(token).Append(']');
                }
            }
            return builder.ToString();
        }

        public static string NormalizeHex(string? hexText)
        {
            return TryParseHexText(hexText, out List<byte> bytes) ? BytesToHex(bytes) : hexText?.Trim() ?? string.Empty;
        }

        private static void FlushTextBuffer(StringBuilder textBuffer, List<byte> bytes, Encoding encoding)
        {
            if (textBuffer.Length == 0)
            {
                return;
            }

            bytes.AddRange(encoding.GetBytes(textBuffer.ToString()));
            textBuffer.Clear();
        }

        private static bool TryParseHexText(string? hexText, out List<byte> bytes)
        {
            bytes = new List<byte>();
            if (string.IsNullOrWhiteSpace(hexText))
            {
                return true;
            }

            string normalized = hexText.Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase);
            string[] tokens = normalized.Split(HexSeparators, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                return true;
            }

            foreach (string token in tokens)
            {
                if (token.Length <= 2)
                {
                    if (!TryParseHexByte(token, out byte value))
                    {
                        return false;
                    }

                    bytes.Add(value);
                    continue;
                }

                if (token.Length % 2 != 0)
                {
                    return false;
                }

                for (int i = 0; i < token.Length; i += 2)
                {
                    if (!TryParseHexByte(token.Substring(i, 2), out byte value))
                    {
                        return false;
                    }

                    bytes.Add(value);
                }
            }

            return true;
        }

        private static bool TryParseHexByte(string token, out byte value)
        {
            value = 0;
            return token.Length is 1 or 2 && byte.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryParseBracketByte(string token, out byte value)
        {
            string normalized = NormalizeControlToken(token);
            if (normalized.StartsWith("0X", StringComparison.OrdinalIgnoreCase))
            {
                normalized = normalized[2..];
            }

            return TryParseHexByte(normalized, out value) || ControlNameToByte.TryGetValue(normalized, out value);
        }

        private static string NormalizeControlToken(string token)
        {
            return token.Trim().Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal);
        }

        private static string BytesToHex(IEnumerable<byte> bytes)
        {
            StringBuilder builder = new();
            foreach (byte value in bytes)
            {
                if (builder.Length > 0)
                {
                    builder.Append(' ');
                }

                builder.Append(value.ToString("X2", CultureInfo.InvariantCulture));
            }

            return builder.ToString();
        }
    }
}
