using System.Globalization;
using System.Reflection;
using System.Resources;

namespace cvColorVision.Properties
{
    internal static class Resources
    {
        internal static ResourceManager ResourceManager { get; } = new("cvColorVision.Properties.Resources", Assembly.GetExecutingAssembly());

        internal static string GetString(string key)
        {
            return ResourceManager.GetString(key, CultureInfo.CurrentUICulture) ?? key;
        }
    }
}
