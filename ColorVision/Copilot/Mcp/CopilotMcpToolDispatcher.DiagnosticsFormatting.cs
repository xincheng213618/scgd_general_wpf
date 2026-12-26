using System;
using System.Text;

namespace ColorVision.Copilot.Mcp
{
    internal sealed partial class CopilotMcpToolDispatcher
    {
        private static void AppendDiagnosticSection(StringBuilder builder, string title, string content)
        {
            builder.AppendLine();
            builder.AppendLine("## " + title);
            builder.AppendLine(string.IsNullOrWhiteSpace(content) ? "(empty)" : content.Trim());
        }

        private static string RedactForDiagnostics(string text)
        {
            return CopilotMcpAuditLogger.RedactText(RedactForDisplay(text));
        }

        private static string TruncateWithLimit(string text, int maxChars)
        {
            if (text.Length <= maxChars)
                return text;

            var suffix = $"{Environment.NewLine}...<diagnostic bundle truncated to max_chars={maxChars}>";
            if (suffix.Length >= maxChars)
                return text[..maxChars];

            return text[..(maxChars - suffix.Length)] + suffix;
        }
    }
}
