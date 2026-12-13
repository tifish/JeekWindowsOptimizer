using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Startup;

/// <summary>One collapsible section on the Startup tab: all items of a single kind.</summary>
public partial class StartupGroup : ObservableObject
{
    public StartupGroup(StartupItemKind kind, IEnumerable<StartupItem> items)
    {
        Kind = kind;
        NameKey = StartupItem.KindNameKeyOf(kind);
        Items = [.. items];
        IsExpanded = true;
    }

    public StartupItemKind Kind { get; }

    public string NameKey { get; }

    public string Name => Localizer.Get(NameKey);

    public ObservableCollection<StartupItem> Items { get; }

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    [ObservableProperty]
    public partial bool IsFirstGroup { get; set; }

    internal event Action<StartupGroup>? ExpandedChanged;

    partial void OnIsExpandedChanged(bool value) => ExpandedChanged?.Invoke(this);

    public int ItemCount => Items.Count;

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
