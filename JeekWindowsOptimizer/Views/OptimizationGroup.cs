using System.Collections.ObjectModel;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer;

public class OptimizationGroup : DisplayGroup
{
    public OptimizationGroup(string nameKey, OptimizationItem[] items)
    {
        NameKey = nameKey;
        Items = [.. items];
    }

    public override string NameKey { get; }
    public override string Name => Localizer.Get(NameKey);

    public ObservableCollection<OptimizationItem> Items { get; }

    public override int ItemCount => Items.Count;

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(Name));
    }
}
