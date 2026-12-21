using ColorVision.Common.MVVM;
using ColorVision.ImageEditor;
using ColorVision.UI;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Engine.Services.Devices.Algorithm;

internal sealed record SubmittedTemplates(string Algorithm, string DeviceCode, string Main, string? Secondary);

[ConfigSection("ServiceAlgorithms")]
internal sealed class DisplayAlgorithmPreferences : ViewModelBase
{
    internal static DisplayAlgorithmPreferences Current => ImageViewPreferences.GetGlobal<DisplayAlgorithmPreferences>();

    // Most recent first. The first matching entry also identifies the last service for this algorithm.
    private SubmittedTemplates[] _selections = [];
    public SubmittedTemplates[] Selections
    {
        get => _selections;
        set => SetProperty(ref _selections, value ?? []);
    }

    internal DeviceAlgorithm? PreferredDevice(string algorithm, List<DeviceAlgorithm> devices)
    {
        string? last = Selections.FirstOrDefault(item => item.Algorithm == algorithm)?.DeviceCode;
        if (last == null) return devices.Count == 1 ? devices[0] : null;

        var matches = devices.Where(device => device.Code == last).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal void Remember(SubmittedTemplates submitted)
    {
        if (Selections.FirstOrDefault(item => item.Algorithm == submitted.Algorithm) == submitted) return;
        Selections = [submitted, .. Selections.Where(item => item.Algorithm != submitted.Algorithm || item.DeviceCode != submitted.DeviceCode)];
    }
}
