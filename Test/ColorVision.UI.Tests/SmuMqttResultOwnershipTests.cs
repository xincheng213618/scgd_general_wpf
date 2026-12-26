using ColorVision.Engine.Services.Devices.SMU;
using ColorVision.Engine.Services.Devices.SMU.Views;
using ColorVision.Themes;
using System.Threading.Channels;
using System.Windows;

namespace ColorVision.UI.Tests;

public sealed class SmuMqttResultOwnershipTests
{
    internal static void ObserveResults(DeviceSMU owner, ChannelWriter<ViewResultSMU> results)
    {
        var resources = Application.Current.Resources.MergedDictionaries;
        var theme = ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase)
            .Select(uri => new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) }).ToArray();
        foreach (var dictionary in theme) resources.Add(dictionary);
        try
        {
            owner.ViewRegistration.IsVisible = true;
            owner.View.ViewResults.CollectionChanged += (_, args) =>
            {
                if (args.NewItems?[0] is ViewResultSMU result) results.TryWrite(result);
            };
        }
        finally
        {
            foreach (var dictionary in theme) resources.Remove(dictionary);
        }
    }
}
