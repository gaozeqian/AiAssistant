using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace AiAssistant.Desktop.Collections;

/// <summary>
/// <see cref="ObservableCollection{T}"/> that can replace its whole content with a single Reset
/// notification. A <c>Clear()</c> + per-item <c>Add()</c> loop raises one CollectionChanged per item,
/// and Avalonia's ItemsControl re-runs layout for each of them: switching dates with 200 rows meant
/// 200 layout passes. Reset is the right notification for "the list was replaced".
/// </summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    /// <summary>Replaces every item and raises exactly one Reset notification.</summary>
    public void ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(item);
        }

        RaiseReset();
    }

    private void RaiseReset()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
