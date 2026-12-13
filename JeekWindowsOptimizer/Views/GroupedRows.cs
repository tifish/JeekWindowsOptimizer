using CommunityToolkit.Mvvm.ComponentModel;
using JeekTools;

namespace JeekWindowsOptimizer;

public abstract partial class DisplayGroup : ObservableObject
{
    public abstract string NameKey { get; }
    public abstract string Name { get; }
    public abstract int ItemCount { get; }

    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;

    [ObservableProperty]
    public partial bool IsFirstGroup { get; set; }

    internal event Action<DisplayGroup>? ExpandedChanged;

    partial void OnIsExpandedChanged(bool value) => ExpandedChanged?.Invoke(this);
}

public sealed record ToolPairRow(ToolItem Left, ToolItem? Right);

internal sealed class GroupedRows<T>(Func<T, IEnumerable<object>> children) where T : DisplayGroup
{
    private readonly Dictionary<string, bool> _expanded = new(StringComparer.Ordinal);
    private readonly List<T> _owners = [];
    private bool _batch;

    public FastObservableCollection<T> Groups { get; } = [];
    public FastObservableCollection<object> Rows { get; } = [];
    public T? OwnerAt(int index) => (uint)index < _owners.Count ? _owners[index] : null;

    public void Replace(IEnumerable<T> groups, bool restoreExpansion = true)
    {
        foreach (var group in Groups)
            group.ExpandedChanged -= OnExpanded;

        Groups.Replace(groups);
        for (var i = 0; i < Groups.Count; i++)
        {
            var group = Groups[i];
            group.IsFirstGroup = i == 0;
            if (restoreExpansion)
                group.IsExpanded = _expanded.GetValueOrDefault(group.NameKey, true);
            group.ExpandedChanged += OnExpanded;
        }
        Rebuild();
    }

    private void OnExpanded(DisplayGroup group)
    {
        _expanded[group.NameKey] = group.IsExpanded;
        if (!_batch)
            Rebuild();
    }

    public void SetExpanded(bool expanded)
    {
        if (Groups.All(group => group.IsExpanded == expanded)) return;
        _batch = true;
        try
        {
            foreach (var group in Groups)
                group.IsExpanded = expanded;
        }
        finally
        {
            _batch = false;
            Rebuild();
        }
    }

    private void Rebuild()
    {
        var rows = new List<object>(Rows.Count);
        _owners.Clear();
        foreach (var group in Groups)
        {
            rows.Add(group);
            if (group.IsExpanded)
                rows.AddRange(children(group));
            while (_owners.Count < rows.Count)
                _owners.Add(group);
        }
        // Discovery can finish without changing the visible rows. Keep measured containers then.
        if (!Rows.SequenceEqual(rows, ReferenceEqualityComparer.Instance))
            Rows.Replace(rows);
    }
}
