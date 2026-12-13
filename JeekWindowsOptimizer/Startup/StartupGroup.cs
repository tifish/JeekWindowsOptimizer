using System.Collections.ObjectModel;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Startup;

/// <summary>One collapsible section on the Startup tab: all items of a single kind.</summary>
public class StartupGroup : DisplayGroup
{
    public StartupGroup(StartupItemKind kind, IEnumerable<StartupItem> items)
    {
        Kind = kind;
        NameKey = StartupItem.KindNameKeyOf(kind);
        Items = [.. items];
    }

    public StartupItemKind Kind { get; }

    public override string NameKey { get; }

    public override string Name => Localizer.Get(NameKey);

    public ObservableCollection<StartupItem> Items { get; }

    public override int ItemCount => Items.Count;

    public int PendingCount => Items.Count(item => item.IsPending);

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(Name));
        foreach (var item in Items)
            item.NotifyLanguageChanged();
    }

    public void NotifyCountsChanged()
    {
        OnPropertyChanged(nameof(ItemCount));
        OnPropertyChanged(nameof(PendingCount));
    }
}
