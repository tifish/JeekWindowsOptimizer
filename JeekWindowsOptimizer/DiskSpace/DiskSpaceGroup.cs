using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer;

public partial class DiskSpaceGroup : DisplayGroup
{
    private bool _suppressTargetDriveSync;
    private Action<Action> _batch = change => change();
    private Action<DiskSpaceGroup, DriveOption>? _onTargetDriveUserSelected;

    public DiskSpaceGroup(string nameKey, IEnumerable<DiskSpaceItem> items)
    {
        NameKey = nameKey;
        Items = [.. items];
        Items.CollectionChanged += (_, _) => NotifyItemsChanged();
    }

    public override string NameKey { get; }
    public override string Name => DiskSpaceItemManager.FormatWithSystemDrive(Localizer.Get(NameKey));

    public ObservableCollection<DiskSpaceItem> Items { get; }

    public ObservableCollection<DriveOption> GroupTargetDrives { get; } = [];

    [ObservableProperty]
    public partial DriveOption? SelectedGroupTargetDrive { get; set; }

    public int RelocationItemCount => Items.OfType<DiskSpaceRelocationItem>().Count();

    public bool HasRelocationItems => RelocationItemCount > 0;

    /// <summary>
    ///     Group-level target drive selector only shows when a group has multiple relocation
    ///     items; a single-item group already exposes its own row selector.
    /// </summary>
    public bool ShowGroupTargetDrive => RelocationItemCount > 1 && GroupTargetDrives.Count > 0;

    /// <summary>
    ///     Hide "Select all / Select none" when a group contains at most one selectable item.
    /// </summary>
    public bool ShowGroupSelectionActions =>
        Items.Count(item => item is DiskSpaceCleanupItem or DiskSpaceRelocationItem) > 1;

    public override int ItemCount => Items.Count;

    public void SetTargetDriveSelectedHandler(Action<DiskSpaceGroup, DriveOption>? handler, Action<Action>? batch = null)
    {
        _onTargetDriveUserSelected = handler;
        _batch = batch ?? (change => change());
    }

    /// <summary>
    ///     Rebuilds the group-level target drive selector from available non-system drives
    ///     offered by relocation rows in this group. Never triggers row synchronization on its own.
    /// </summary>
    public void RefreshGroupTargetDrives(string? preferredDriveRoot, bool preferSsd)
    {
        var previous = SelectedGroupTargetDrive?.Root;
        var offered = Items
            .OfType<DiskSpaceRelocationItem>()
            .SelectMany(item => item.TargetDrives)
            .Where(d => !d.IsSameDrive(DiskSpaceItemManager.SystemDriveRoot))
            .GroupBy(d => d.Root, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(d => d.FreeBytes)
            .ToList();

        _suppressTargetDriveSync = true;
        try
        {
            GroupTargetDrives.Clear();
            foreach (var drive in offered)
                GroupTargetDrives.Add(drive);

            SelectedGroupTargetDrive =
                GroupTargetDrives.FirstOrDefault(d =>
                    string.Equals(d.Root, previous, StringComparison.OrdinalIgnoreCase)
                )
                ?? GroupTargetDrives.FirstOrDefault(d =>
                    string.Equals(d.Root, preferredDriveRoot, StringComparison.OrdinalIgnoreCase)
                )
                ?? (preferSsd
                    ? GroupTargetDrives.Where(d => d.IsSsd == true).OrderByDescending(d => d.FreeBytes).FirstOrDefault()
                    : null)
                ?? GroupTargetDrives.FirstOrDefault();
        }
        finally
        {
            _suppressTargetDriveSync = false;
        }

        NotifyItemsChanged();
    }

    // A filtered header applies only to visible items. Mirror its choice without touching hidden rows.
    internal void MirrorTargetDrive(string root)
    {
        _suppressTargetDriveSync = true;
        try
        {
            SelectedGroupTargetDrive = GroupTargetDrives.FirstOrDefault(d =>
                string.Equals(d.Root, root, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _suppressTargetDriveSync = false;
        }
    }

    private void NotifyItemsChanged()
    {
        OnPropertyChanged(nameof(ItemCount));
        OnPropertyChanged(nameof(RelocationItemCount));
        OnPropertyChanged(nameof(HasRelocationItems));
        OnPropertyChanged(nameof(ShowGroupTargetDrive));
        OnPropertyChanged(nameof(ShowGroupSelectionActions));
    }

    partial void OnSelectedGroupTargetDriveChanged(DriveOption? value)
    {
        if (_suppressTargetDriveSync || value is null)
            return;

        _batch(() => ApplyTargetDriveToItems(value.Root));
        _onTargetDriveUserSelected?.Invoke(this, value);
    }

    private void ApplyTargetDriveToItems(string driveRoot)
    {
        foreach (var relocation in Items.OfType<DiskSpaceRelocationItem>())
            relocation.TrySelectTargetDrive(driveRoot);
    }

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(Name));
        if (GroupTargetDrives.Count > 0)
        {
            // DriveOption.Label reads the localizer on access; re-inserting makes the ComboBox refresh its text.
            var selectedRoot = SelectedGroupTargetDrive?.Root;
            var snapshot = GroupTargetDrives.ToList();
            _suppressTargetDriveSync = true;
            try
            {
                GroupTargetDrives.Clear();
                foreach (var drive in snapshot)
                    GroupTargetDrives.Add(drive);
                SelectedGroupTargetDrive = GroupTargetDrives.FirstOrDefault(d =>
                    string.Equals(d.Root, selectedRoot, StringComparison.OrdinalIgnoreCase)
                );
            }
            finally
            {
                _suppressTargetDriveSync = false;
            }
        }
    }
}
