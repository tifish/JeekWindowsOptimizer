using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using MsBox.Avalonia.Enums;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
///     Disk Space tab: scan-then-clean reclaimable items plus move-to-other-drive
///     items. Items are created on first visit and scanned once automatically.
/// </summary>
public partial class MainViewModel
{
    public List<DiskSpaceGroup> AllDiskSpaceGroups { get; } = [];
    internal readonly GroupedRows<DiskSpaceGroup> DiskRows = new(group => group.Items);
    public FastObservableCollection<DiskSpaceGroup> DiskSpaceGroups => DiskRows.Groups;
    public FastObservableCollection<object> DiskSpaceDisplayRows => DiskRows.Rows;
    internal event Action? DiskRowsRefreshing;
    internal event Action? DiskRowsRefreshed;
    public FastObservableCollection<GroupNavItem> DiskSpaceGroupNavItems { get; } = [];

    private string? _selectedDiskSpaceNavKey;
    private bool _diskSpaceItemsCreated;
    private bool _isConfirmingBatchCleanup;
    private DiskSpaceItem? _trackedQueueItem;
    private bool _diskSpaceScanIndexingMft;
    private int _diskSpaceScanCompleted;
    private int _diskSpaceScanTotal;
    private long _diskSpaceScanStartedTick;
    internal bool DiskSpaceScannedOnce { get; set; }
    private readonly Dictionary<string, bool> _pendingCleanupSelections = new(StringComparer.Ordinal);

    public void SaveDiskSpaceCleanupSelectionsIfChanged()
    {
        if (_pendingCleanupSelections.Count == 0) return;
        AppSettingsStore.Roaming.DiskSpaceCleanupSelections ??= new(StringComparer.Ordinal);
        foreach (var (key, value) in _pendingCleanupSelections)
            AppSettingsStore.Roaming.DiskSpaceCleanupSelections[key] = value;
        AppSettingsStore.SaveRoaming();
        _pendingCleanupSelections.Clear();
    }
    public DiskSpaceOperationQueue OperationQueue { get; } = new();

    [ObservableProperty]
    public partial GroupNavItem? SelectedDiskSpaceGroupNavItem { get; set; }

    [ObservableProperty]
    public partial string DiskSpaceTabHeader { get; set; } = DiskSpaceTabTitle;

    private static string DiskSpaceTabTitle =>
        DiskSpaceItemManager.FormatWithSystemDrive(Localizer.Get("DiskSpace"));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceActive))]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceProgressVisible))]
    [NotifyPropertyChangedFor(nameof(IsAnyOperationActive))]
    [NotifyPropertyChangedFor(nameof(CanScanDiskSpace))]
    [NotifyPropertyChangedFor(nameof(CanCleanDiskSpace))]
    [NotifyPropertyChangedFor(nameof(CanCleanCheckedDiskSpace))]
    [NotifyPropertyChangedFor(nameof(CanQueueDiskSpace))]
    [NotifyCanExecuteChangedFor(nameof(CleanDiskSpaceItemCommand))]
    [NotifyCanExecuteChangedFor(nameof(ScanDiskSpaceCommand))]
    [NotifyCanExecuteChangedFor(nameof(CleanCheckedDiskSpaceItemsCommand))]
    [NotifyCanExecuteChangedFor(nameof(TogglePauseDiskSpaceCleanupCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelDiskSpaceCleanupCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveCheckedDiskSpaceItemsCommand))]
    public partial bool IsDiskSpaceBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceActive))]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceProgressVisible))]
    [NotifyPropertyChangedFor(nameof(IsAnyOperationActive))]
    [NotifyPropertyChangedFor(nameof(CanScanDiskSpace))]
    [NotifyCanExecuteChangedFor(nameof(ScanDiskSpaceCommand))]
    public partial bool IsDiskSpaceScanning { get; private set; }

    public bool IsDiskSpaceActive => IsDiskSpaceBusy || IsDiskSpaceScanning;
    public bool IsDiskSpaceCleaning => _isConfirmingBatchCleanup || OperationQueue.HasCleanupWork;
    public bool IsDiskSpacePaused => OperationQueue.IsPaused;
    public bool HasDeterminateDiskSpaceProgress =>
        (IsDiskSpaceScanning && !_diskSpaceScanIndexingMft && _diskSpaceScanTotal > 0)
        || (
            !IsDiskSpaceScanning
            && OperationQueue.IsRunning
            && (
                OperationQueue.TotalSessionCount > 1
                || OperationQueue.CurrentItem is DiskSpaceCleanupItem { HasDeterminateProgress: true }
                || OperationQueue.CurrentItem is DiskSpaceRelocationItem { HasDeterminateProgress: true }
            )
        );
    public bool IsDiskSpaceProgressIndeterminate => !HasDeterminateDiskSpaceProgress;
    public double DiskSpaceProgressPercent
    {
        get
        {
            if (!HasDeterminateDiskSpaceProgress)
                return 0;
            if (IsDiskSpaceScanning)
                return Math.Clamp(_diskSpaceScanCompleted * 100.0 / Math.Max(1, _diskSpaceScanTotal), 0, 100);
            var total = Math.Max(1, OperationQueue.TotalSessionCount);
            var currentFraction = OperationQueue.CurrentItem switch
            {
                DiskSpaceCleanupItem { HasDeterminateProgress: true } cleanup => Math.Clamp(cleanup.ProgressPercent / 100.0, 0, 1),
                DiskSpaceRelocationItem { HasDeterminateProgress: true } relocation => Math.Clamp(relocation.ProgressPercent / 100.0, 0, 1),
                _ => 0d,
            };
            return Math.Clamp((OperationQueue.FinishedSessionCount + currentFraction) * 100.0 / total, 0, 100);
        }
    }
    public string DiskSpaceProgressPercentText =>
        HasDeterminateDiskSpaceProgress ? $"{(int)Math.Round(DiskSpaceProgressPercent)}%" : "";
    public bool HasDiskSpaceProgressPercentText => DiskSpaceProgressPercentText.Length > 0;
    public bool IsDiskSpaceProgressVisible =>
        IsDiskSpaceScanning || (IsDiskSpaceBusy && (HasDeterminateDiskSpaceProgress || !IsDiskSpacePaused));

    public string DiskSpaceProgressTitle
    {
        get
        {
            if (IsDiskSpaceScanning)
                return Localizer.Get("DiskSpaceProgressScanningTitle");
            if (!OperationQueue.IsRunning)
                return "";

            var current = OperationQueue.CurrentItem;
            if (OperationQueue.IsCancelling)
                return string.Format(Localizer.Get("DiskSpaceStoppingOperation"), current?.Name ?? Localizer.Get("DiskSpaceQueuedButton"));
            if (OperationQueue.IsPaused)
                return current is not null
                    ? string.Format(Localizer.Get("DiskSpaceProgressPausedTitle"), current.Name)
                    : Localizer.Get("DiskSpaceProgressPausedIdleTitle");
            if (current is DiskSpaceRelocationItem relocation)
            {
                if (relocation.ActiveTargetPath.Length > 0)
                    return string.Format(
                        Localizer.Get(relocation.IsRestoring ? "DiskSpaceProgressRestoringToTitle" : "DiskSpaceProgressMovingToTitle"),
                        relocation.Name,
                        relocation.ActiveTargetPath
                    );
                return string.Format(
                    Localizer.Get(relocation.IsRestoring ? "DiskSpaceRestoringItem" : "DiskSpaceMovingItem"),
                    relocation.Name
                );
            }
            if (current is not null)
                return string.Format(Localizer.Get("DiskSpaceProgressCleaningTitle"), current.Name);
            return Localizer.Get("DiskSpaceQueuedButton");
        }
    }

    public string DiskSpaceProgressQueueBadge
    {
        get
        {
            if (IsDiskSpaceScanning && _diskSpaceScanTotal > 0)
                return $"{_diskSpaceScanCompleted} / {_diskSpaceScanTotal}";
            if (OperationQueue.IsRunning && OperationQueue.TotalSessionCount > 1)
            {
                var currentIndex = Math.Min(OperationQueue.TotalSessionCount, OperationQueue.FinishedSessionCount + (OperationQueue.CurrentItem is not null ? 1 : 0));
                return $"{currentIndex} / {OperationQueue.TotalSessionCount}";
            }
            return "";
        }
    }
    public bool HasDiskSpaceProgressQueueBadge => DiskSpaceProgressQueueBadge.Length > 0;

    public string DiskSpaceProgressStatsText
    {
        get
        {
            var parts = new List<string>(4);
            if (IsDiskSpaceScanning)
            {
                if (_diskSpaceScanStartedTick > 0)
                {
                    var elapsed = (Environment.TickCount64 - _diskSpaceScanStartedTick) / 1000.0;
                    if (elapsed >= 1)
                        parts.Add(FormatProgressElapsed(elapsed));
                }
                return string.Join(" · ", parts);
            }

            if (!OperationQueue.IsRunning)
                return "";

            var current = OperationQueue.CurrentItem;
            if (current is DiskSpaceCleanupItem cleanup)
            {
                if (cleanup.LastProgressSnapshot is { } snap)
                {
                    var liveFreed = OperationQueue.FreedBytes + (snap.Phase == CleanupPhase.Cleaning ? Math.Max(0, snap.ProcessedBytes) : 0);
                    if (liveFreed > 0)
                        parts.Add(string.Format(Localizer.Get("DiskSpaceProgressFreedStat"), ByteSize.Format(liveFreed)));
                    if (snap.FilesProcessed > 0)
                        parts.Add(string.Format(Localizer.Get("DiskSpaceProgressFilesStat"), snap.FilesProcessed));
                    if (snap is { Phase: CleanupPhase.Cleaning, ProcessedBytes: > 0, ActiveElapsedSeconds: >= 1 })
                    {
                        var speed = (long)(snap.ProcessedBytes / snap.ActiveElapsedSeconds);
                        if (speed > 0)
                            parts.Add(string.Format(Localizer.Get("DiskSpaceProgressSpeedStat"), ByteSize.Format(speed)));
                    }
                    if (snap.ActiveElapsedSeconds >= 1)
                        parts.Add(FormatProgressElapsed(snap.ActiveElapsedSeconds));
                }
                else if (OperationQueue.FreedBytes > 0)
                {
                    parts.Add(string.Format(Localizer.Get("DiskSpaceProgressFreedStat"), ByteSize.Format(OperationQueue.FreedBytes)));
                }
            }
            else if (current is DiskSpaceRelocationItem relocation)
            {
                if (OperationQueue.FreedBytes > 0)
                    parts.Add(string.Format(Localizer.Get("DiskSpaceProgressFreedStat"), ByteSize.Format(OperationQueue.FreedBytes)));
                var elapsed = relocation.ActiveElapsedSeconds;
                if (relocation.LiveTransferredBytes > 0 && elapsed >= 1)
                {
                    var speed = (long)(relocation.LiveTransferredBytes / elapsed);
                    if (speed > 0)
                        parts.Add(string.Format(Localizer.Get("DiskSpaceProgressSpeedStat"), ByteSize.Format(speed)));
                }
                if (elapsed >= 1)
                    parts.Add(FormatProgressElapsed(elapsed));
            }
            else if (OperationQueue.FreedBytes > 0)
            {
                parts.Add(string.Format(Localizer.Get("DiskSpaceProgressFreedStat"), ByteSize.Format(OperationQueue.FreedBytes)));
            }

            return string.Join(" · ", parts);
        }
    }
    public bool HasDiskSpaceProgressStatsText => DiskSpaceProgressStatsText.Length > 0;

    public string DiskSpaceProgressDetail
    {
        get
        {
            if (IsDiskSpaceScanning)
            {
                if (_diskSpaceScanIndexingMft)
                    return Localizer.Get("DiskSpaceScanIndexingMft");
                if (_diskSpaceScanTotal > 0)
                    return string.Format(Localizer.Get("DiskSpaceScanItemsProgress"), _diskSpaceScanCompleted, _diskSpaceScanTotal);
                return Localizer.Get("DiskSpaceScanningAll");
            }

            if (!OperationQueue.IsRunning)
                return "";

            var parts = new List<string>(2);
            if (OperationQueue.IsCancelling)
            {
                parts.Add(Localizer.Get("DiskSpaceProgressStoppingDetail"));
            }
            else
            {
                var itemProgress = OperationQueue.CurrentItem switch
                {
                    DiskSpaceCleanupItem { ProgressText.Length: > 0 } cleanup => cleanup.ProgressText,
                    DiskSpaceRelocationItem { ProgressText.Length: > 0 } relocation => relocation.ProgressText,
                    DiskSpaceCleanupItem => Localizer.Get("DiskSpaceCleaning"),
                    DiskSpaceRelocationItem => Localizer.Get("DiskSpaceMoving"),
                    _ => "",
                };
                if (itemProgress.Length > 0)
                    parts.Add(itemProgress);
            }

            if (OperationQueue.PendingCount > 0)
                parts.Add(string.Format(Localizer.Get("DiskSpaceProgressPendingSuffix"), OperationQueue.PendingCount));

            return string.Join(" · ", parts);
        }
    }
    public bool HasDiskSpaceProgressDetail => DiskSpaceProgressDetail.Length > 0;

    private static string FormatProgressElapsed(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, (int)seconds));
        return span.Hours > 0 ? $"{span.Hours}:{span.Minutes:D2}:{span.Seconds:D2}" : $"{span.Minutes}:{span.Seconds:D2}";
    }

    public bool CanPauseOrResumeDiskSpaceCleanup => OperationQueue.CanPause || OperationQueue.CanResume;
    public bool CanCancelDiskSpaceCleanup => OperationQueue.CanCancelCleanup;
    public string PauseResumeDiskSpaceCleanupText =>
        Localizer.Get(IsDiskSpacePaused ? "DiskSpaceResumeCleanup" : "DiskSpacePauseCleanup");
    public string PauseResumeDiskSpaceCleanupGlyph => IsDiskSpacePaused ? "\uE768" : "\uE769";

    [ObservableProperty]
    public partial string DiskSpaceSummaryText { get; set; } = "";

    [ObservableProperty]
    public partial string SystemDriveUsageText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSystemDriveUsageHigh))]
    [NotifyPropertyChangedFor(nameof(IsSystemDriveUsageCritical))]
    public partial double SystemDriveUsedPercent { get; set; }

    public bool IsSystemDriveUsageHigh => SystemDriveUsedPercent is >= 80 and < 90;
    public bool IsSystemDriveUsageCritical => SystemDriveUsedPercent >= 90;

    public bool IsDiskSpaceTabSelected => SelectedTabIndex == DiskSpaceTabIndex;

    public bool CanScanDiskSpace => !IsDiskSpaceActive;

    public bool CanCleanDiskSpace => CanCleanCheckedDiskSpace;

    public bool CanCleanCheckedDiskSpace => !IsDiskSpaceCleaning
        && (!IsDiskSpaceBusy || OperationQueue.IsRunning)
        && DiskSpaceCleanupItems.Any(item => item.IsChecked && CanCleanDiskSpaceItem(item));

    public bool CanQueueDiskSpace => (!IsDiskSpaceBusy || OperationQueue.IsRunning)
        && DiskSpaceCleanupItems.Any(CanCleanDiskSpaceItem);

    private bool CanCleanDiskSpaceItem(DiskSpaceCleanupItem? item) => item is not null
        && (!IsDiskSpaceBusy || OperationQueue.IsRunning) && item.ReclaimableBytes > 0 && OperationQueue.CanEnqueue(item);

    public bool CanQueueMoves => (!IsDiskSpaceBusy || OperationQueue.IsRunning)
        && DiskSpaceRelocationItems.Any(CanMoveDiskSpaceItem);

    private bool CanMoveDiskSpaceItem(DiskSpaceRelocationItem? item) => item is not null
        && (!IsDiskSpaceBusy || OperationQueue.IsRunning) && item.CanMove && OperationQueue.CanEnqueue(item);

    private bool CanRestoreDiskSpaceItem(DiskSpaceRelocationItem? item) => item is not null
        && (!IsDiskSpaceBusy || OperationQueue.IsRunning) && item.CanRestoreDefault && OperationQueue.CanEnqueue(item);

    public IEnumerable<DiskSpaceItem> AllRegisteredDiskSpaceItems =>
        AllDiskSpaceGroups.SelectMany(group => group.Items);

    public IEnumerable<DiskSpaceItem> DiskSpaceItems =>
        AllRegisteredDiskSpaceItems.Where(item => item.IsAvailable);

    public IEnumerable<DiskSpaceCleanupItem> DiskSpaceCleanupItems =>
        DiskSpaceItems.OfType<DiskSpaceCleanupItem>();

    public IEnumerable<DiskSpaceRelocationItem> DiskSpaceRelocationItems =>
        DiskSpaceItems.OfType<DiskSpaceRelocationItem>();

    partial void OnSelectedDiskSpaceGroupNavItemChanged(GroupNavItem? value)
    {
        if (_suppressGroupNavSelection)
            return;

        _selectedDiskSpaceNavKey = value?.NameKey;
        if (_syncingNavFromScroll)
            return;

        if (value?.DiskSpaceGroup is not { } group)
            return;

        group.IsExpanded = true;
        ScrollToGroupRequested?.Invoke(this, group);
    }

    /// <summary>Builds the items (idempotent) so MCP probes can inspect them before the tab is shown.</summary>
    public void EnsureDiskSpaceItems()
    {
        if (_diskSpaceItemsCreated)
            return;
        _diskSpaceItemsCreated = true;
        OperationQueue.Changed += OnOperationQueueChanged;

        foreach (var item in DiskSpaceItemManager.CreateItems())
            AddDiskSpaceItem(item);

        RefreshSystemDriveUsage();
        UpdateDiskSpaceSummary();
        RefreshDisplayedDiskSpaceGroups();
    }

    private void DetachDiskSpaceHandlers()
    {
        if (_diskSpaceItemsCreated)
            OperationQueue.Changed -= OnOperationQueueChanged;
        UpdateTrackedQueueItem(null);
    }

    internal void AddDiskSpaceItem(DiskSpaceItem item, bool insertBeforeDeveloperCaches = false)
    {
        if (!_probe && item is DiskSpaceCleanupItem cleanupItem
            && AppSettingsStore.Roaming.DiskSpaceCleanupSelections?.TryGetValue(item.NameKey, out var saved) == true)
            cleanupItem.SetCheckedExplicitly(saved);
        var group = AllDiskSpaceGroups.FirstOrDefault(g => g.NameKey == item.GroupNameKey);
        if (group is null)
        {
            group = new DiskSpaceGroup(item.GroupNameKey, [item]);
            group.SetTargetDriveSelectedHandler(OnDiskSpaceGroupTargetDriveSelected, BatchDiskSpaceChanges);
            AllDiskSpaceGroups.Add(group);
        }
        else if (insertBeforeDeveloperCaches)
        {
            var insertIndex = 0;
            while (insertIndex < group.Items.Count && group.Items[insertIndex] is not DeveloperCacheRelocationItem)
                insertIndex++;
            group.Items.Insert(insertIndex, item);
        }
        else
            group.Items.Add(item);

        item.PropertyChanged += (_, args) =>
        {
            // A choice the scan derives on its own is recomputed next run; only remember
            // what the user decided.
            if (item is DiskSpaceCleanupItem cleanup && args.PropertyName == nameof(DiskSpaceCleanupItem.IsChecked)
                && cleanup.HasExplicitCheckedChoice)
                _pendingCleanupSelections[item.NameKey] = cleanup.IsChecked;
            if (item is DiskSpaceRelocationItem && args.PropertyName == nameof(DiskSpaceItem.State)
                && item.State == DiskSpaceItemState.Done)
                RefreshDiskSpaceGroupTargetDrives();
            if (args.PropertyName == nameof(DiskSpaceItem.IsAvailable))
            {
                if (!IsDiskSpaceScanning)
                    RefreshDisplayedDiskSpaceGroups();
                UpdateDiskSpaceSummary();
                return;
            }
            if (args.PropertyName is nameof(DiskSpaceCleanupItem.IsChecked)
                or nameof(DiskSpaceItem.State) or nameof(DiskSpaceItem.SizeBytes)
                or nameof(DiskSpaceItem.QueuePosition) or nameof(DiskSpaceRelocationItem.SelectedTargetDrive))
                UpdateDiskSpaceSummary();
        };
    }

    private void OnDiskSpaceTabSelected()
    {
        EnsureDiskSpaceItems();
        if (!DiskSpaceScannedOnce && !IsDiskSpaceBusy)
            _ = ScanDiskSpaceAsync();
    }

    [RelayCommand(CanExecute = nameof(CanScanDiskSpace))]
    private Task ScanDiskSpace()
    {
        return ScanDiskSpaceAsync();
    }

    private Task? _diskSpaceScanTask;

    /// <summary>Starts a scan, or returns the one already running so callers can await it.</summary>
    public Task ScanDiskSpaceAsync()
    {
        EnsureDiskSpaceItems();
        if (_diskSpaceScanTask is { IsCompleted: false } running)
            return running;
        if (IsDiskSpaceBusy)
            return Task.CompletedTask;

        _diskSpaceScanTask = ScanDiskSpaceCoreAsync();
        return _diskSpaceScanTask;
    }

    private async Task ScanDiskSpaceCoreAsync()
    {
        _diskSpaceScanStartedTick = Environment.TickCount64;
        _diskSpaceScanIndexingMft = true;
        _diskSpaceScanCompleted = 0;
        _diskSpaceScanTotal = 0;
        IsDiskSpaceScanning = true;
        DiskSpaceScannedOnce = true;
        NotifyDiskSpaceProgressChanged();
        StatusMessage = Localizer.Get("DiskSpaceScanningAll");
        try
        {
            RefreshSystemDriveUsage();

            var distributions = await Task.Run(WslStorage.Discover);
            var discovered = distributions
                .Where(d => !d.Name.Equals("docker-desktop", StringComparison.OrdinalIgnoreCase))
                .Select(d => new WslRelocationItem(d)).ToList();
            var keys = discovered.Select(item => item.NameKey).ToHashSet(StringComparer.Ordinal);
            foreach (var group in AllDiskSpaceGroups)
                foreach (var stale in group.Items.OfType<WslRelocationItem>().Where(item => !item.IsBusy && !keys.Contains(item.NameKey)).ToList())
                    group.Items.Remove(stale);
            foreach (var item in discovered)
                if (!AllRegisteredDiskSpaceItems.Any(existing => existing.NameKey == item.NameKey))
                    AddDiskSpaceItem(item, insertBeforeDeveloperCaches: true);

            var hasDockerDisk = await Task.Run(() => DockerDiskStorage.Discover() is not null);
            var existingDocker = AllRegisteredDiskSpaceItems.OfType<DockerRelocationItem>().FirstOrDefault();
            if (hasDockerDisk && existingDocker is null)
                AddDiskSpaceItem(new DockerRelocationItem(), insertBeforeDeveloperCaches: true);
            else if (!hasDockerDisk && existingDocker is { IsBusy: false })
            {
                foreach (var group in AllDiskSpaceGroups)
                    group.Items.Remove(existingDocker);
            }

            var devRelocDiscovered = await Task.Run(DeveloperCacheRelocationStorage.Discover);
            var devRelocKeys = devRelocDiscovered.Select(item => item.NameKey).ToHashSet(StringComparer.Ordinal);
            foreach (var group in AllDiskSpaceGroups)
                foreach (var stale in group.Items.OfType<DeveloperCacheRelocationItem>().Where(item => !item.IsBusy && !devRelocKeys.Contains(item.NameKey)).ToList())
                    group.Items.Remove(stale);
            foreach (var item in devRelocDiscovered)
                if (!AllRegisteredDiskSpaceItems.Any(existing => existing.NameKey == item.NameKey))
                    AddDiskSpaceItem(item);

            AllDiskSpaceGroups.RemoveAll(group => group.Items.Count == 0);
            RefreshDisplayedDiskSpaceGroups();

            var drives = await Task.Run(DiskSpaceItemManager.GetTargetDrives);
            BatchDiskSpaceChanges(() =>
            {
                foreach (var item in AllRegisteredDiskSpaceItems.OfType<DiskSpaceRelocationItem>())
                {
                    item.SetTargetDrives(
                        drives,
                        AppSettingsStore.GetDiskSpaceGroupTargetDrive(item.GroupNameKey),
                        PreferSsdForGroup(item.GroupNameKey)
                    );
                }
            });
            RefreshDiskSpaceGroupTargetDrives();

            // One sequential NTFS $MFT pass indexes every directory on the system drive (and lazily
            // any relocation drive) so all Disk Space items read sizes in microseconds.
            using var mftScope = NtfsMftScanner.BeginScanScope();
            await Task.Run(() => mftScope.PreloadVolume(DiskSpaceItemManager.SystemDriveRoot));

            var itemsToScan = AllRegisteredDiskSpaceItems.ToList();
            _diskSpaceScanIndexingMft = false;
            _diskSpaceScanTotal = itemsToScan.Count;
            _diskSpaceScanCompleted = 0;
            NotifyDiskSpaceProgressChanged();

            // Items are independent and some take a while, so run them together.
            await Task.WhenAll(itemsToScan.Select(async item =>
            {
                try
                {
                    await item.RefreshAsync();
                }
                finally
                {
                    _diskSpaceScanCompleted++;
                    NotifyDiskSpaceProgressChanged();
                }
            }));
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Disk space scan failed");
        }
        finally
        {
            _diskSpaceScanIndexingMft = false;
            _diskSpaceScanCompleted = 0;
            _diskSpaceScanTotal = 0;
            _diskSpaceScanStartedTick = 0;
            IsDiskSpaceScanning = false;
            RefreshDisplayedDiskSpaceGroups();
            RefreshDiskSpaceGroupTargetDrives();
            UpdateDiskSpaceSummary();
            if (!IsDiskSpaceBusy)
            {
                var scanned = DiskSpaceCleanupItems.ToList();
                StatusMessage = string.Format(
                    ReclaimableTemplate("DiskSpaceScanFinished", scanned),
                    ReclaimableSize(scanned)
                );
            }
        }
    }

    /// <summary>
    ///     Items whose size is only an upper bound (shadow storage keeps the newest snapshot, a
    ///     pnpm prune keeps referenced packages) must not turn a sum into a promise.
    /// </summary>
    private static bool HasUpperBoundReclaimable(IReadOnlyCollection<DiskSpaceCleanupItem> items) =>
        items.Any(item => item.IsReclaimableUpperBound && item.ReclaimableBytes > 0);

    private static string ReclaimableSize(IReadOnlyCollection<DiskSpaceCleanupItem> items) =>
        ByteSize.Format(items.Sum(item => item.ReclaimableBytes));

    /// <summary>Sizes a total on its own, as a maximum when an upper-bound item takes part.</summary>
    private static string FormatReclaimable(IReadOnlyCollection<DiskSpaceCleanupItem> items) =>
        HasUpperBoundReclaimable(items)
            ? string.Format(Localizer.Get("DiskSpaceUpToSize"), ReclaimableSize(items))
            : ReclaimableSize(items);

    /// <summary>Picks the plain or the "up to" wording of a sentence that states a total.</summary>
    private static string ReclaimableTemplate(string key, IReadOnlyCollection<DiskSpaceCleanupItem> items) =>
        Localizer.Get(HasUpperBoundReclaimable(items) ? key + "UpTo" : key);

    private List<DiskSpaceRelocationItem> CheckedRelocationItems =>
        DiskSpaceRelocationItems.Where(item => item.IsChecked && item.CanMove).ToList();

    private long CheckedRelocationBytes => CheckedRelocationItems.Sum(item => item.SizeBytes ?? 0);

    [RelayCommand(CanExecute = nameof(CanCleanCheckedDiskSpace))]
    private async Task CleanCheckedDiskSpaceItems()
    {
        if (_isConfirmingBatchCleanup || OperationQueue.HasCleanupWork)
            return;
        _isConfirmingBatchCleanup = true;
        UpdateDiskSpaceSummary();
        try
        {
            await CleanDiskSpaceItemsAsync(
                DiskSpaceCleanupItems.Where(item => item.IsChecked).ToList(),
                confirm: true,
                onConfirmedOrCancelled: () =>
                {
                    _isConfirmingBatchCleanup = false;
                    UpdateDiskSpaceSummary();
                }
            );
        }
        finally
        {
            if (_isConfirmingBatchCleanup)
            {
                _isConfirmingBatchCleanup = false;
                UpdateDiskSpaceSummary();
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanPauseOrResumeDiskSpaceCleanup))]
    private void TogglePauseDiskSpaceCleanup()
    {
        if (OperationQueue.IsPaused)
            OperationQueue.Resume();
        else
            OperationQueue.Pause();
    }

    [RelayCommand(CanExecute = nameof(CanCancelDiskSpaceCleanup))]
    private void CancelDiskSpaceCleanup()
    {
        OperationQueue.CancelCleanup();
    }

    public bool ShouldConfirmExit(
        out string title,
        out string message,
        out string confirmButton,
        out string stayButton
    )
    {
        if (!OperationQueue.IsRunning)
        {
            title = "";
            message = "";
            confirmButton = "";
            stayButton = "";
            return false;
        }

        title = Localizer.Get("DiskSpaceExitConfirmTitle");
        if (OperationQueue.HasCleanupWork)
        {
            confirmButton = Localizer.Get("DiskSpaceExitStopAndClose");
            stayButton = Localizer.Get("DiskSpaceExitKeepCleaning");
            if (OperationQueue.IsPaused)
            {
                var remaining = (OperationQueue.CurrentItem is DiskSpaceCleanupItem ? 1 : 0) + OperationQueue.PendingCount;
                message = string.Format(Localizer.Get("DiskSpaceExitPausedConfirmMessage"), remaining);
            }
            else
            {
                var currentName = OperationQueue.CurrentItem?.Name ?? Localizer.Get("DiskSpaceQueuedButton");
                message = string.Format(Localizer.Get("DiskSpaceExitCleaningConfirmMessage"), currentName);
            }
            return true;
        }

        confirmButton = Localizer.Get("DiskSpaceExitAnyway");
        stayButton = Localizer.Get("DiskSpaceExitStay");
        var activeName = OperationQueue.CurrentItem?.Name ?? Localizer.Get("DiskSpaceQueuedButton");
        message = string.Format(Localizer.Get("DiskSpaceExitOperationConfirmMessage"), activeName);
        return true;
    }

    public async Task PrepareExitDuringDiskSpaceOperationAsync()
    {
        if (!OperationQueue.HasCleanupWork)
            return;
        OperationQueue.CancelCleanup();
        await OperationQueue.WaitForIdleAsync(TimeSpan.FromSeconds(3));
    }

    [RelayCommand(CanExecute = nameof(CanCleanDiskSpaceItem), AllowConcurrentExecutions = true)]
    private Task CleanDiskSpaceItem(DiskSpaceCleanupItem? item) => item is null
        ? Task.CompletedTask : CleanDiskSpaceItemsAsync([item], confirm: true);

    /// <summary>Confirm once, enqueue in request order, and await only this request's items.</summary>
    public Task<long> CleanDiskSpaceItemsAsync(
        IReadOnlyList<DiskSpaceCleanupItem> items,
        bool confirm
    ) => CleanDiskSpaceItemsAsync(items, confirm, onConfirmedOrCancelled: null);

    private async Task<long> CleanDiskSpaceItemsAsync(
        IReadOnlyList<DiskSpaceCleanupItem> items,
        bool confirm,
        Action? onConfirmedOrCancelled
    )
    {
        EnsureDiskSpaceItems();
        if (IsDiskSpaceBusy && !OperationQueue.IsRunning)
            return 0;

        var targets = items.Distinct().Where(CanCleanDiskSpaceItem).ToList();
        if (targets.Count == 0)
        {
            if (!OperationQueue.IsRunning)
                StatusMessage = Localizer.Get("DiskSpaceNothingToClean");
            return 0;
        }

        if (confirm)
        {
            var result = await ShowMessageDialogAsync(
                Localizer.Get("DiskSpaceCleanConfirmTitle"),
                string.Format(ReclaimableTemplate("DiskSpaceCleanConfirmMessage", targets), targets.Count,
                    ReclaimableSize(targets))
                    + "\n\n" + string.Join("\n", targets.Select(item => item.GroupNameKey == DeveloperCacheCleanupItem.DeveloperGroup ? item.Name + "\n" + item.Description : item.Name)),
                ButtonEnum.YesNo,
                MsBox.Avalonia.Enums.Icon.Question
            );
            if (result != ButtonResult.Yes)
            {
                onConfirmedOrCancelled?.Invoke();
                return 0;
            }
        }

        // Another confirmation or a relocation may have completed while the dialog was open.
        if (IsDiskSpaceBusy && !OperationQueue.IsRunning)
        {
            onConfirmedOrCancelled?.Invoke();
            return 0;
        }
        var completions = new List<Task<DiskSpaceOperationResult>>();
        foreach (var item in targets)
            if (CanCleanDiskSpaceItem(item) && OperationQueue.Enqueue(item, async token =>
                {
                    var freed = await item.CleanAsync(token, OperationQueue.PauseGate);
                    return new DiskSpaceOperationResult(
                        item.State == DiskSpaceItemState.Done,
                        freed,
                        Cancelled: item.WasCancelled
                    );
                }) is { } completion)
                completions.Add(completion);
        onConfirmedOrCancelled?.Invoke();
        var results = await Task.WhenAll(completions);
        return results.Sum(result => result.FreedBytes);
    }

    private async void OnOperationQueueChanged()
    {
        UpdateTrackedQueueItem(OperationQueue.CurrentItem);
        IsDiskSpaceBusy = OperationQueue.IsRunning;
        UpdateOperationQueueStatusMessage();
        UpdateDiskSpaceSummary();
        if (!OperationQueue.IsRunning && OperationQueue.RequiresReboot)
        {
            try { await OptimizationItem.PromptReboot(); }
            catch (Exception ex) { Log.ZLogError(ex, $"Failed to show reboot prompt"); }
        }
    }

    private void UpdateTrackedQueueItem(DiskSpaceItem? current)
    {
        if (ReferenceEquals(_trackedQueueItem, current))
            return;
        if (_trackedQueueItem is not null)
            _trackedQueueItem.PropertyChanged -= OnTrackedQueueItemPropertyChanged;
        _trackedQueueItem = current;
        if (_trackedQueueItem is not null)
            _trackedQueueItem.PropertyChanged += OnTrackedQueueItemPropertyChanged;
    }

    private void OnTrackedQueueItemPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DiskSpaceCleanupItem.ProgressPercent)
            or nameof(DiskSpaceCleanupItem.HasDeterminateProgress)
            or nameof(DiskSpaceCleanupItem.ProgressText)
            or nameof(DiskSpaceItem.IsPaused))
        {
            UpdateOperationQueueStatusMessage();
            NotifyDiskSpaceProgressChanged();
        }
    }

    private void UpdateOperationQueueStatusMessage()
    {
        if (OperationQueue.IsRunning)
        {
            if (OperationQueue.IsCancelling)
            {
                var itemName = OperationQueue.CurrentItem?.Name ?? Localizer.Get("DiskSpaceQueuedButton");
                StatusMessage = string.Format(Localizer.Get("DiskSpaceStoppingOperation"), itemName);
            }
            else if (OperationQueue.IsPaused)
            {
                if (OperationQueue.CurrentItem is DiskSpaceCleanupItem { HasDeterminateProgress: true } pausedCleanup)
                    StatusMessage = string.Format(Localizer.Get("DiskSpaceOperationQueuePausedItemProgress"),
                        pausedCleanup.Name, (int)Math.Round(pausedCleanup.ProgressPercent), OperationQueue.PendingCount);
                else if (OperationQueue.CurrentItem is { } pausedItem)
                    StatusMessage = string.Format(Localizer.Get("DiskSpaceOperationQueuePausedItem"),
                        pausedItem.Name, OperationQueue.PendingCount);
                else
                    StatusMessage = string.Format(Localizer.Get("DiskSpaceOperationQueuePaused"),
                        OperationQueue.PendingCount);
            }
            else
            {
                var progress = OperationQueue.CurrentItem switch
                {
                    DiskSpaceCleanupItem { ProgressText.Length: > 0 } cleanup => cleanup.ProgressText,
                    DiskSpaceRelocationItem { ProgressText.Length: > 0 } relocation => relocation.ProgressText,
                    _ => null,
                };
                var itemName = OperationQueue.CurrentItem?.Name ?? Localizer.Get("DiskSpaceQueuedButton");
                StatusMessage = progress is not null
                    ? string.Format(Localizer.Get("DiskSpaceOperationQueueRunningProgress"),
                        itemName, progress, OperationQueue.PendingCount)
                    : string.Format(Localizer.Get("DiskSpaceOperationQueueRunning"),
                        itemName, OperationQueue.PendingCount);
            }
        }
        else
        {
            RefreshSystemDriveUsage();
            StatusMessage = OperationQueue.WasCancelled
                ? string.Format(Localizer.Get("DiskSpaceOperationQueueCancelled"),
                    OperationQueue.CompletedCount - OperationQueue.FailedCount,
                    OperationQueue.CancelledCount,
                    ByteSize.Format(OperationQueue.FreedBytes))
                : string.Format(Localizer.Get("DiskSpaceOperationQueueCompleted"),
                    OperationQueue.CompletedCount - OperationQueue.FailedCount,
                    OperationQueue.FailedCount,
                    ByteSize.Format(OperationQueue.FreedBytes));
        }
    }

    private void NotifyDiskSpaceProgressChanged()
    {
        OnPropertyChanged(nameof(HasDeterminateDiskSpaceProgress));
        OnPropertyChanged(nameof(IsDiskSpaceProgressIndeterminate));
        OnPropertyChanged(nameof(DiskSpaceProgressPercent));
        OnPropertyChanged(nameof(DiskSpaceProgressPercentText));
        OnPropertyChanged(nameof(HasDiskSpaceProgressPercentText));
        OnPropertyChanged(nameof(IsDiskSpaceProgressVisible));
        OnPropertyChanged(nameof(DiskSpaceProgressTitle));
        OnPropertyChanged(nameof(DiskSpaceProgressQueueBadge));
        OnPropertyChanged(nameof(HasDiskSpaceProgressQueueBadge));
        OnPropertyChanged(nameof(DiskSpaceProgressStatsText));
        OnPropertyChanged(nameof(HasDiskSpaceProgressStatsText));
        OnPropertyChanged(nameof(DiskSpaceProgressDetail));
        OnPropertyChanged(nameof(HasDiskSpaceProgressDetail));
    }

    [RelayCommand(CanExecute = nameof(CanMoveDiskSpaceItem), AllowConcurrentExecutions = true)]
    private Task MoveDiskSpaceItem(DiskSpaceRelocationItem? item)
    {
        return item is null
            ? Task.CompletedTask
            : MoveDiskSpaceItemAsync(item, item.SelectedTargetDrive, confirm: true);
    }

    public async Task<bool> MoveDiskSpaceItemAsync(
        DiskSpaceRelocationItem item,
        DriveOption? drive,
        bool confirm
    )
    {
        if (drive is null || !CanMoveDiskSpaceItem(item))
            return false;

        var target = item.GetTargetPath(drive);
        if (confirm)
        {
            var message = string.Format(
                Localizer.Get("DiskSpaceMoveConfirmMessage"),
                item.Name,
                item.CurrentLocation,
                target,
                item.SizeText
            );
            if (item.MoveNotice.Length > 0)
                message += "\n\n" + item.MoveNotice;
            if (item.TargetHasContent(drive))
                message += "\n" + Localizer.Get("DiskSpaceMoveTargetExistsNote");

            var result = await ShowMessageDialogAsync(
                Localizer.Get("DiskSpaceMoveConfirmTitle"),
                message,
                ButtonEnum.YesNo,
                MsBox.Avalonia.Enums.Icon.Question
            );
            if (result != ButtonResult.Yes)
                return false;
        }

        var (succeeded, _) = await RunRelocationBatchAsync([(item, drive)]);
        return succeeded == 1;
    }

    [RelayCommand(CanExecute = nameof(CanQueueMoves), AllowConcurrentExecutions = true)]
    private Task MoveCheckedDiskSpaceItems()
    {
        return MoveCheckedDiskSpaceItemsAsync(confirm: true);
    }

    /// <summary>
    ///     Moves every checked relocation item to its own selected drive, user folders
    ///     first and the paging file last so the reboot prompt comes once at the end.
    ///     Refuses up front when a target drive lacks room for everything headed there.
    /// </summary>
    public async Task<(int Succeeded, int Failed)> MoveCheckedDiskSpaceItemsAsync(bool confirm)
    {
        EnsureDiskSpaceItems();
        if (IsDiskSpaceBusy && !OperationQueue.IsRunning)
            return (0, 0);

        var moves = CheckedRelocationItems
            .Where(item => item.SelectedTargetDrive is not null)
            .OrderBy(item => item.RequiresReboot ? 1 : 0)
            .Select(item => (Item: item, Drive: item.SelectedTargetDrive!))
            .ToList();

        if (moves.Count == 0)
        {
            StatusMessage = Localizer.Get("DiskSpaceNoItemsCheckedToMove");
            return (0, 0);
        }

        // Free-space check per target drive, against a fresh reading rather than the
        // number captured at scan time.
        foreach (var group in moves.GroupBy(m => m.Drive.Root, StringComparer.OrdinalIgnoreCase))
        {
            var needed = group.Sum(m => m.Item.SizeBytes ?? 0);
            long available;
            try
            {
                available = new DriveInfo(group.Key).AvailableFreeSpace;
            }
            catch
            {
                available = group.First().Drive.FreeBytes;
            }

            if (needed > available)
            {
                var text = string.Format(
                    Localizer.Get("DiskSpaceBatchMoveInsufficientSpace"),
                    group.First().Drive.Letter,
                    ByteSize.Format(needed),
                    ByteSize.Format(available)
                );
                StatusMessage = text;
                if (confirm)
                    await ShowMessageDialogAsync(
                        Localizer.Get("DiskSpaceBatchMoveConfirmTitle"),
                        text,
                        ButtonEnum.Ok,
                        MsBox.Avalonia.Enums.Icon.Warning
                    );
                return (0, 0);
            }
        }

        if (confirm)
        {
            var lines = string.Join(
                "\n",
                moves.Select(m =>
                    string.Format(
                        Localizer.Get("DiskSpaceBatchMoveLine"),
                        m.Item.Name,
                        m.Item.CurrentLocation,
                        m.Item.GetTargetPath(m.Drive),
                        m.Item.SizeText
                    )
                )
            );
            var message = string.Format(
                Localizer.Get("DiskSpaceBatchMoveConfirmMessage"),
                moves.Count,
                ByteSize.Format(moves.Sum(m => m.Item.SizeBytes ?? 0)),
                lines
            );
            if (moves.Any(m => m.Item.TargetHasContent(m.Drive)))
                message += "\n" + Localizer.Get("DiskSpaceMoveTargetExistsNote");
            var notices = string.Join("\n", moves.Select(m => m.Item.MoveNotice).Where(n => n.Length > 0).Distinct());
            if (notices.Length > 0)
                message += "\n\n" + notices;

            var result = await ShowMessageDialogAsync(
                Localizer.Get("DiskSpaceBatchMoveConfirmTitle"),
                message,
                ButtonEnum.YesNo,
                MsBox.Avalonia.Enums.Icon.Question
            );
            if (result != ButtonResult.Yes)
                return (0, 0);
        }

        return await RunRelocationBatchAsync(moves);
    }

    internal async Task<(int Succeeded, int Failed)> RunRelocationBatchAsync(
        IReadOnlyList<(DiskSpaceRelocationItem Item, DriveOption Drive)> moves
    )
    {
        EnsureDiskSpaceItems();
        if (IsDiskSpaceBusy && !OperationQueue.IsRunning)
            return (0, 0);
        var completions = new List<Task<DiskSpaceOperationResult>>();
        foreach (var (item, drive) in moves)
        {
            if (!CanMoveDiskSpaceItem(item))
                continue;
            var source = item.CurrentLocation;
            if (OperationQueue.Enqueue(item, () => ExecuteQueuedMoveAsync(item, drive, source)) is { } completion)
                completions.Add(completion);
        }
        var results = await Task.WhenAll(completions);
        return (results.Count(result => result.Succeeded), results.Count(result => !result.Succeeded));
    }

    private static async Task<DiskSpaceOperationResult> ExecuteQueuedMoveAsync(
        DiskSpaceRelocationItem item, DriveOption? drive, string expectedSource)
    {
        await item.RefreshAsync();
        if (item.State != DiskSpaceItemState.Scanned)
            return new(false);
        if (!string.Equals(item.CurrentLocation, expectedSource, StringComparison.OrdinalIgnoreCase))
        {
            item.ReportOperationFailure(Localizer.Get("DiskSpaceQueuedSourceChanged"));
            return new(false);
        }
        if (drive is not null)
        {
            var check = await item.CheckAsync(drive);
            if (!check.Succeeded)
            {
                item.ReportOperationFailure(check.Error ?? Localizer.Get("DiskSpaceQueuedTargetUnavailable"));
                return new(false);
            }
        }
        var targetRoot = drive?.Root ?? (Path.IsPathFullyQualified(item.DefaultLocationText)
            ? Path.GetPathRoot(item.DefaultLocationText) : null);
        if (targetRoot is not null)
        {
            // Read at execution time; preceding moves may have consumed the free space.
            var available = new DriveInfo(targetRoot).AvailableFreeSpace;
            if (item.SizeBytes is { } needed && needed > available)
            {
                item.ReportOperationFailure(string.Format(Localizer.Get("DiskSpaceBatchMoveInsufficientSpace"),
                    targetRoot.TrimEnd('\\'), ByteSize.Format(needed), ByteSize.Format(available)));
                return new(false);
            }
        }
        var ok = drive is null ? await item.RestoreDefaultAsync() : await item.MoveAsync(drive);
        return new(ok, RequiresReboot: ok && item.RequiresReboot);
    }

    [RelayCommand(CanExecute = nameof(CanRestoreDiskSpaceItem), AllowConcurrentExecutions = true)]
    private Task RestoreDiskSpaceItemDefault(DiskSpaceRelocationItem? item) => item is null
        ? Task.CompletedTask : RestoreDiskSpaceItemDefaultAsync(item, confirm: true);

    public async Task<bool> RestoreDiskSpaceItemDefaultAsync(DiskSpaceRelocationItem item, bool confirm)
    {
        EnsureDiskSpaceItems();
        if (!CanRestoreDiskSpaceItem(item))
            return false;
        if (confirm)
        {
            var message = string.Format(Localizer.Get("DiskSpaceRestoreDefaultConfirmMessage"),
                item.Name, item.CurrentLocation, item.DefaultLocationText, item.SizeText);
            if (item.MoveNotice.Length > 0)
                message += "\n\n" + item.MoveNotice;
            var result = await ShowMessageDialogAsync(
                Localizer.Get("DiskSpaceRestoreDefaultConfirmTitle"),
                message,
                ButtonEnum.YesNo, MsBox.Avalonia.Enums.Icon.Question);
            if (result != ButtonResult.Yes)
                return false;
        }
        if (!CanRestoreDiskSpaceItem(item))
            return false;
        var source = item.CurrentLocation;
        var completion = OperationQueue.Enqueue(item, () => ExecuteQueuedMoveAsync(item, null, source));
        return completion is not null && (await completion).Succeeded;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SetHibernationMode(string mode)
    {
        EnsureDiskSpaceItems();
        var item = DiskSpaceItems.OfType<HibernationDiskSpaceItem>().Single();
        if (!OperationQueue.CanEnqueue(item) || (IsDiskSpaceBusy && !OperationQueue.IsRunning)) return;
        HibernationDiskSpaceItem.Commands(mode);
        var result = await ShowMessageDialogAsync(Localizer.Get("HibernationDiskSpaceName"),
            Localizer.Get("HibernationConfirm" + mode), ButtonEnum.YesNo, MsBox.Avalonia.Enums.Icon.Question);
        if (result != ButtonResult.Yes || (IsDiskSpaceBusy && !OperationQueue.IsRunning)) return;
        if (OperationQueue.Enqueue(item, () => item.SetModeAsync(mode)) is { } completion)
            await completion;
    }

    private void RefreshSystemDriveUsage()
    {
        if (DiskSpaceItemManager.GetSystemDriveUsage() is not { } usage)
        {
            SystemDriveUsageText = "";
            SystemDriveUsedPercent = 0;
            return;
        }

        SystemDriveUsageText = string.Format(
            Localizer.Get("SystemDriveUsage"),
            usage.Letter,
            ByteSize.Format(usage.UsedBytes),
            ByteSize.Format(usage.TotalBytes),
            ByteSize.Format(usage.FreeBytes)
        );
        SystemDriveUsedPercent = usage.UsedPercent;
    }

    internal void NotifyDiskSpaceTestSummaryRefresh() => UpdateDiskSpaceSummary();

    private int _summaryBatchDepth;
    private bool _summaryDirty;

    private void BatchDiskSpaceChanges(Action change)
    {
        _summaryBatchDepth++;
        try
        {
            change();
        }
        finally
        {
            if (--_summaryBatchDepth == 0 && _summaryDirty)
            {
                _summaryDirty = false;
                UpdateDiskSpaceSummary();
            }
        }
    }

    private void UpdateDiskSpaceSummary()
    {
        if (_summaryBatchDepth > 0)
        {
            _summaryDirty = true;
            return;
        }

        // The reclaimable total lives in the summary card; the header stays short so the tab row fits on one line.
        DiskSpaceTabHeader = DiskSpaceTabTitle;
        if (!DiskSpaceScannedOnce)
        {
            DiskSpaceSummaryText = Localizer.Get("DiskSpaceNotScanned");
        }
        else
        {
            var items = DiskSpaceCleanupItems.ToList();
            var summary = string.Format(
                ReclaimableTemplate("DiskSpaceReclaimableSummary", items),
                ReclaimableSize(items),
                FormatReclaimable(items.Where(item => item.IsChecked).ToList())
            );
            var moveBytes = CheckedRelocationBytes;
            if (moveBytes > 0)
                summary += "  " + string.Format(Localizer.Get("DiskSpaceMoveSummary"), ByteSize.Format(moveBytes));
            if (IsDiskSpaceScanning)
                summary += "  " + Localizer.Get("DiskSpaceScanInProgressHint");
            DiskSpaceSummaryText = summary;
        }

        OnPropertyChanged(nameof(IsDiskSpaceCleaning));
        OnPropertyChanged(nameof(IsDiskSpacePaused));
        NotifyDiskSpaceProgressChanged();
        OnPropertyChanged(nameof(CanPauseOrResumeDiskSpaceCleanup));
        OnPropertyChanged(nameof(CanCancelDiskSpaceCleanup));
        OnPropertyChanged(nameof(PauseResumeDiskSpaceCleanupText));
        OnPropertyChanged(nameof(PauseResumeDiskSpaceCleanupGlyph));
        OnPropertyChanged(nameof(CanCleanDiskSpace));
        OnPropertyChanged(nameof(CanCleanCheckedDiskSpace));
        OnPropertyChanged(nameof(CanQueueDiskSpace));
        OnPropertyChanged(nameof(CanQueueMoves));
        MoveDiskSpaceItemCommand.NotifyCanExecuteChanged();
        RestoreDiskSpaceItemDefaultCommand.NotifyCanExecuteChanged();
        CleanDiskSpaceItemCommand.NotifyCanExecuteChanged();
        CleanCheckedDiskSpaceItemsCommand.NotifyCanExecuteChanged();
        TogglePauseDiskSpaceCleanupCommand.NotifyCanExecuteChanged();
        CancelDiskSpaceCleanupCommand.NotifyCanExecuteChanged();
        MoveCheckedDiskSpaceItemsCommand.NotifyCanExecuteChanged();
    }

    private void RefreshDisplayedDiskSpaceGroups()
    {
        var terms = IsSearchActive ? GetSearchTerms() : null;
        var list = new List<DiskSpaceGroup>(AllDiskSpaceGroups.Count);
        foreach (var group in AllDiskSpaceGroups)
        {
            if (terms is null && group.Items.All(item => item.IsAvailable))
            {
                if (group.Items.Count > 0)
                    list.Add(group);
                continue;
            }

            var items = group.Items
                .Where(item => item.IsAvailable
                    && (terms is null || MatchesSearch(terms, group.Name, item.Name, item.Description)))
                .ToArray();
            if (items.Length == 0)
                continue;

            var filtered = new DiskSpaceGroup(group.NameKey, items);
            filtered.SetTargetDriveSelectedHandler(OnDiskSpaceGroupTargetDriveSelected, BatchDiskSpaceChanges);
            filtered.RefreshGroupTargetDrives(
                group.SelectedGroupTargetDrive?.Root ?? AppSettingsStore.GetDiskSpaceGroupTargetDrive(group.NameKey),
                PreferSsdForGroup(group.NameKey)
            );
            list.Add(filtered);
        }

        DiskRowsRefreshing?.Invoke();
        DiskRows.Replace(list);

        var navItems = list.Select(GroupNavItem.FromDiskSpaceGroup).ToList();
        WithoutGroupNavSelection(() =>
        {
            DiskSpaceGroupNavItems.Replace(navItems);
            SelectedDiskSpaceGroupNavItem = ResolveNavSelection(navItems, _selectedDiskSpaceNavKey);
        });
        DiskRowsRefreshed?.Invoke();

        OnPropertyChanged(nameof(IsNoSearchResultsVisible));
    }

    // All relocation groups prefer the largest free SSD when no per-group drive is saved yet.
    private static bool PreferSsdForGroup(string groupNameKey) => true;

    private void OnDiskSpaceGroupTargetDriveSelected(DiskSpaceGroup sourceGroup, DriveOption drive)
    {
        if (!_probe)
            AppSettingsStore.SetDiskSpaceGroupTargetDrive(sourceGroup.NameKey, drive.Root);
        var master = AllDiskSpaceGroups.FirstOrDefault(g => g.NameKey == sourceGroup.NameKey);
        if (master is not null && !ReferenceEquals(master, sourceGroup))
            master.MirrorTargetDrive(drive.Root);
    }

    private void RefreshDiskSpaceGroupTargetDrives()
    {
        foreach (var group in AllDiskSpaceGroups)
            group.RefreshGroupTargetDrives(
                AppSettingsStore.GetDiskSpaceGroupTargetDrive(group.NameKey),
                PreferSsdForGroup(group.NameKey)
            );
        foreach (var group in DiskSpaceGroups)
        {
            if (AllDiskSpaceGroups.Contains(group))
                continue;
            group.RefreshGroupTargetDrives(
                AppSettingsStore.GetDiskSpaceGroupTargetDrive(group.NameKey),
                PreferSsdForGroup(group.NameKey)
            );
        }
    }

    [RelayCommand]
    private void SelectAllDiskSpaceGroup(DiskSpaceGroup? group) => SetDiskSpaceGroupChecked(group, true);

    [RelayCommand]
    private void SelectNoneDiskSpaceGroup(DiskSpaceGroup? group) => SetDiskSpaceGroupChecked(group, false);

    private void SetDiskSpaceGroupChecked(DiskSpaceGroup? group, bool selected)
    {
        if (group is null) return;
        BatchDiskSpaceChanges(() =>
        {
            // The displayed group contains only search matches. Mirror each row's checkbox rules.
            foreach (var item in group.Items)
            {
                if (item.IsBusy) continue;
                if (item is DiskSpaceCleanupItem cleanup)
                {
                    // Remember the choice even for rows already in that state: the click is the
                    // user's decision, and it changes no property to react to.
                    cleanup.SetCheckedExplicitly(selected);
                    _pendingCleanupSelections[item.NameKey] = selected;
                }
                else if (item is DiskSpaceRelocationItem relocation && (!selected || relocation.CanCheck))
                    relocation.IsChecked = selected;
            }
        });
    }

    private void NotifyDiskSpaceLanguageChanged()
    {
        foreach (var group in AllDiskSpaceGroups)
        {
            group.NotifyLanguageChanged();
            foreach (var item in group.Items)
                item.NotifyLanguageChanged();
        }
        foreach (var group in DiskSpaceGroups)
        {
            if (!AllDiskSpaceGroups.Contains(group))
                group.NotifyLanguageChanged();
        }

        RefreshSystemDriveUsage();
        UpdateDiskSpaceSummary();
        NotifyDiskSpaceProgressChanged();
        OnPropertyChanged(nameof(SelectedTabTitle));
        foreach (var nav in DiskSpaceGroupNavItems)
            nav.NotifyDisplayChanged();
    }
}
