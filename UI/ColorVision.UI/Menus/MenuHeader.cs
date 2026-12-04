using System.Globalization;
using System.Windows.Controls;
using System.Windows.Input;

namespace ColorVision.UI.Menus;

internal sealed class MenuHeader : TextBlock
{
    private readonly string originalHeader;

    private MenuHeader(string originalHeader, string label, string accessKey)
    {
        this.originalHeader = originalHeader;
        Text = label;
        // Register on the header element so WPF still resolves and scopes the key through its MenuItem.
        AccessKeyManager.Register(accessKey, this);
    }

    public override string ToString() => originalHeader;

    internal static object? WithHiddenAccessKey(string? header)
    {
        if (header is null) return null;

        for (int index = header.IndexOf('_'); index >= 0 && index + 1 < header.Length; index = header.IndexOf('_', index + 2))
        {
            if (header[index + 1] == '_') continue;

            string accessKey = StringInfo.GetNextTextElement(header, index + 1);
            bool hasParenthesizedSuffix = index > 0 && header[index - 1] == '('
                && header.EndsWith(')') && index + accessKey.Length == header.Length - 2;
            string label = hasParenthesizedSuffix ? header[..(index - 1)].TrimEnd() : header.Remove(index, 1);
            return new MenuHeader(header, label.Replace("__", "_", StringComparison.Ordinal), accessKey);
        }

        return header;
    }
}
