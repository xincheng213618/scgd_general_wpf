#pragma warning disable CA1822,CA1826,CA1859,CA1861
using ColorVision.UI;
using System;
using System.Linq;
using System.Text;

namespace ColorVision.Copilot.Mcp
{
    internal sealed partial class CopilotMcpToolDispatcher
    {
        private static string FormatLiveContext(CopilotLiveContext liveContext)
        {
            var builder = new StringBuilder();
            builder.AppendLine("ColorVision live context");
            builder.AppendLine($"Source id: {EmptyLabel(liveContext.SourceId)}");
            builder.AppendLine($"Title: {EmptyLabel(liveContext.Title)}");
            builder.AppendLine($"Summary: {EmptyLabel(liveContext.Summary)}");
            builder.AppendLine($"Snapshot items: {liveContext.SnapshotItems.Count}");

            foreach (var item in liveContext.SnapshotItems)
            {
                builder.AppendLine();
                builder.AppendLine($"## {EmptyLabel(item.Title)}");
                if (!string.IsNullOrWhiteSpace(item.Summary))
                    builder.AppendLine($"Summary: {item.Summary}");
                if (!string.IsNullOrWhiteSpace(item.Content))
                    builder.AppendLine(RedactForDisplay(item.Content.Trim()));
            }

            return builder.ToString().TrimEnd();
        }

        private static string RedactForDisplay(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            var sensitiveTerms = SensitiveDisplayTerms;
            var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index];
                if (!sensitiveTerms.Any(term => line.Contains(term, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var separatorIndex = line.IndexOf(':');
                if (separatorIndex < 0)
                    separatorIndex = line.IndexOf('=');

                lines[index] = separatorIndex >= 0
                    ? line[..(separatorIndex + 1)] + " <redacted>"
                    : "<redacted>";
            }

            return string.Join(Environment.NewLine, lines);
        }

        private static readonly string[] SensitiveDisplayTerms =
        {
            "password",
            "passwd",
            "pwd",
            "secret",
            "token",
            "api_key",
            "apikey",
            "access_key",
            "private_key",
            "authorization",
            "bearer",
        };

        private static CopilotMcpToolCallResult ToMcpResult(CopilotCapabilityResult result, string errorCode, bool contentOnly = false)
        {
            if (result.PartialResultMessage == null || !result.Success && !string.IsNullOrWhiteSpace(result.PartialResultMessage))
                return CopilotMcpToolCallResult.Fail(CopilotMcpToolResultContract.InvalidOutputFailureCode,
                    "The application capability returned invalid partial-result metadata.", CopilotToolFailureKind.Internal);
            var text = string.Join(Environment.NewLine, new[]
            {
                result.Summary,
                result.Content,
            }.Where(value => !string.IsNullOrWhiteSpace(value)));

            if (result.Success)
                return CopilotMcpToolCallResult.Ok(contentOnly ? result.Content : text, result.PartialResultMessage);

            return CopilotMcpToolCallResult.Fail(
                errorCode,
                string.IsNullOrWhiteSpace(result.ErrorMessage) ? text : result.ErrorMessage,
                result.FailureKind);
        }
    }
}
