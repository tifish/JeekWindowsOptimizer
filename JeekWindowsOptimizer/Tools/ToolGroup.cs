using System.Collections.ObjectModel;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer;

public class ToolGroup : DisplayGroup
{
    public ToolGroup(string nameKey, ToolItem[] items)
    {
        NameKey = nameKey;
        Items = [.. items];
    }

    public override string NameKey { get; }
    public override string Name => Localizer.Get(NameKey);

    public ObservableCollection<ToolItem> Items { get; }

    public override int ItemCount => Items.Count;

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(Name));
    }
}
