using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace ColorVision.Common.Utilities
{
    public static class SensitivePropertyNames
    {
        private static readonly Regex SensitiveNameRegex = new(
            "(password|passwd|pwd|secret|token|authorization|bearer|api[_-]?key|access[_-]?key|private[_-]?key|appsecret|servicetoken|license|lincense|serial[_-]?(number|no)|密码|口令|密钥|令牌|许可证|授权码|序列号|设备序号)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        public static bool IsSensitive(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;

            var normalized = string.Concat(name.Where(character => !char.IsWhiteSpace(character) && character is not ('_' or '-' or '.')));
            return string.Equals(normalized, "sn", StringComparison.OrdinalIgnoreCase) || SensitiveNameRegex.IsMatch(normalized);
        }
    }
}
