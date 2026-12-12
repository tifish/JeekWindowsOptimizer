using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer;

public sealed class PnpmStoreCleanupItem : DiskSpaceCleanupItem
{
    public override string GroupNameKey => DeveloperCacheCleanupItem.DeveloperGroup;
    public override string NameKey => "PnpmStoreCleanupName";
    public override string DescriptionKey => "PnpmStoreCleanupDescription";
    protected override bool DefaultChecked => true;

    // Whole store size; prune keeps everything a project still references.
    public override bool IsReclaimableUpperBound => true;
    public string? StorePath { get; private set; }
    private readonly IPnpmStore _store;
    private bool _discovered;
    protected override bool IsDiscoveredAfterScan => _discovered;
    public PnpmStoreCleanupItem() : this(new PnpmStore()) { }
    internal PnpmStoreCleanupItem(IPnpmStore store)
    {
        _store = store;
        SetAvailable(false);
    }

    protected override async Task<long> ScanCore(CancellationToken cancellationToken)
    {
        StorePath = await _store.GetPathAsync(cancellationToken);
        _discovered = StorePath is not null && DiskSpaceItemManager.IsOnSystemDrive(StorePath) && Directory.Exists(StorePath);
        if (StorePath is null || !DiskSpaceItemManager.IsOnSystemDrive(StorePath)) return 0;
        return PnpmStore.ValidateAndMeasureStore(StorePath, cancellationToken);
    }

    protected override Task<long> MeasureRemainingCore(CancellationToken cancellationToken)
    {
        if (StorePath is null || !DiskSpaceItemManager.IsOnSystemDrive(StorePath))
            return Task.FromResult(0L);
        return Task.FromResult(FixedDirectoryCleanupItem.Measure(StorePath, cancellationToken));
    }

    protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        if (StorePath is null || !DiskSpaceItemManager.IsOnSystemDrive(StorePath)) return true;
        // _store.PruneAsync validates the store right before invoking pnpm prune; avoid walking twice.
        await _store.PruneAsync(StorePath, cancellationToken);
        // Referenced packages remaining after a successful prune are expected.
        return true;
    }

    protected override string BuildStatusText()
    {
        var status = base.BuildStatusText();
        if (status.Length > 0) return status;
        return State == DiskSpaceItemState.Scanned ? StorePath ?? Localizer.Get("PnpmNotInstalled") : "";
    }
}
