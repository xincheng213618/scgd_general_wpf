using Spectrum.Models;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Spectrum.Data;

internal sealed class SpectrumHistoryCollection : ObservableCollection<ViewResultSpectrum>
{
    // Replace one completed query as a unit. Live inserts and per-row deletion keep their usual notifications.
    internal void Replace(IReadOnlyList<ViewResultSpectrum> rows)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var row in rows) Items.Add(row);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
