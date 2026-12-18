using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JeekTools;
using JeekWindowsOptimizer.Views;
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
    internal event Action<DiskSpaceItem?>? DiskOperationStarting;
    internal event Action? DiskOperationAborted;
    public FastObservableCollection<GroupNavItem> DiskSpaceGroupNavItems { get; } = [];

    internal sealed record CompletedDeveloperRelocation(
        string Kind,
        string DisplayName,
        string GroupNameKey,
        string? EnvVarName,
        string TargetPath,
        bool IsRestore,
        bool CompatJunctionCreated
    );

    private string? _selectedDiskSpaceNavKey;
    private bool _diskSpaceItemsCreated;
    private bool _isConfirmingBatchCleanup;
    private bool _wasOperationQueueRunning;
    private DiskSpaceItem? _trackedQueueItem;
    private readonly List<CompletedDeveloperRelocation> _completedDeveloperRelocations = [];
    private bool _diskSpaceScanIndexingMft;
    private int _diskSpaceScanCompleted;
    private int _diskSpaceScanTotal;
    private long _diskSpaceScanStartedTick;
    private bool _diskSpaceGroupsDirty;
    private bool _scanSummaryFlushPending;
    private bool _scanProgressFlushPending;
    private Avalonia.Threading.DispatcherTimer? _scanUiFlushTimer;
    internal bool DiskSpaceScannedOnce { get; private set; }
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

    partial void OnIsDiskSpaceScanningChanged(bool value)
    {
        _systemDriveTab?.NotifyTabStateChanged();
    }

    public bool IsDiskSpaceActive => IsDiskSpaceBusy || IsDiskSpaceScanning || IsAnyDiskTreeScanning;
    public bool IsDiskSpaceCleaning => _isConfirmingBatchCleanup || OperationQueue.HasCleanupWork;
    public bool IsDiskSpacePaused => OperationQueue.IsPaused;
    public bool HasDeterminateDiskSpaceProgress =>
        (!IsDiskTreeScanning && IsDiskSpaceScanning && !_diskSpaceScanIndexingMft && _diskSpaceScanTotal > 0)
        || (
            !IsDiskSpaceScanning
            && !IsDiskTreeScanning
            && OperationQueue.IsRunning
            && (
                OperationQueue.TotalSessionCount > 1
                || OperationQueue.CurrentItem is DiskSpaceCleanupItem { HasDeterminateProgress: true }
                || OperationQueue.CurrentItem is DiskSpaceRelocationItem { HasDeterminateProgress: true }
                || OperationQueue.CurrentItem is DiskTreeOperationItem { HasDeterminateProgress: true }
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
                DiskTreeOperationItem { HasDeterminateProgress: true } treeOp => Math.Clamp(treeOp.ProgressPercent / 100.0, 0, 1),
                _ => 0d,
            };
            return Math.Clamp((OperationQueue.FinishedSessionCount + currentFraction) * 100.0 / total, 0, 100);
        }
    }
    public string DiskSpaceProgressPercentText =>
        HasDeterminateDiskSpaceProgress ? $"{(int)Math.Round(DiskSpaceProgressPercent)}%" : "";
    public bool HasDiskSpaceProgressPercentText => DiskSpaceProgressPercentText.Length > 0;
    public bool IsDiskSpaceProgressVisible =>
        IsDiskSpaceScanning || IsDiskTreeScanning || (IsDiskSpaceBusy && (HasDeterminateDiskSpaceProgress || !IsDiskSpacePaused));

    public string DiskSpaceProgressTitle
    {
        get
        {
            if (IsDiskTreeScanning)
                return DiskTreeScanProgressTitle;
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
            if (current is DiskTreeOperationItem treeOp)
            {
                var leaf = Path.GetFileName(treeOp.SourcePath);
                if (string.IsNullOrEmpty(leaf))
                    leaf = treeOp.SourcePath;
                return treeOp.Action switch
                {
                    DiskPathAction.Relocate => treeOp.TargetPath is not null
                        ? string.Format(Localizer.Get("DiskSpaceProgressMovingToTitle"), leaf, treeOp.TargetPath)
                        : string.Format(Localizer.Get("DiskSpaceMovingItem"), leaf),
                    DiskPathAction.Restore => string.Format(Localizer.Get("DiskSpaceRestoringItem"), leaf),
                    _ => string.Format(Localizer.Get("DiskTreeProgressDeletingTitle"), leaf),
                };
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
            if (IsDiskTreeScanning)
                return DiskTreeScanProgressStatsText;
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
            if (IsDiskTreeScanning)
                return DiskTreeScanProgressDetailText;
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
                    DiskTreeOperationItem { ProgressText.Length: > 0 } treeOp => treeOp.ProgressText,
                    DiskSpaceCleanupItem => Localizer.Get("DiskSpaceCleaning"),
                    DiskSpaceRelocationItem => Localizer.Get("DiskSpaceMoving"),
                    DiskTreeOperationItem => Localizer.Get("DiskSpaceMoving"),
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
        using var _total = Mcp.DiskSpaceTreeSwitchProbe.Measure("EnsureDiskSpaceItems");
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
        StopScanUiFlushTimer();
        if (_diskSpaceItemsCreated)
            OperationQueue.Changed -= OnOperationQueueChanged;
        UpdateTrackedQueueItem(null);
    }

    private void ScheduleScanUiFlush(bool summary, bool progress)
    {
        if (summary)
            _scanSummaryFlushPending = true;
        if (progress)
            _scanProgressFlushPending = true;

        _scanUiFlushTimer ??= new Avalonia.Threading.DispatcherTimer(
            TimeSpan.FromMilliseconds(120),
            Avalonia.Threading.DispatcherPriority.Background,
            (_, _) => FlushCoalescedScanUi()
        );
        if (!_scanUiFlushTimer.IsEnabled)
            _scanUiFlushTimer.Start();
    }

    private void StopScanUiFlushTimer()
    {
        if (_scanUiFlushTimer is not null)
        {
            _scanUiFlushTimer.Stop();
            _scanUiFlushTimer = null;
        }
        _scanSummaryFlushPending = false;
        _scanProgressFlushPending = false;
    }

    private void FlushCoalescedScanUi()
    {
        _scanUiFlushTimer?.Stop();
        var flushSummary = _scanSummaryFlushPending;
        var flushProgress = _scanProgressFlushPending;
        _scanSummaryFlushPending = false;
        _scanProgressFlushPending = false;

        if (flushSummary)
            UpdateDiskSpaceSummaryImmediate();
        else if (flushProgress)
            NotifyDiskSpaceProgressChangedImmediate();
    }

    private static int GetDiskSpaceGroupOrder(string groupNameKey) => groupNameKey switch
    {
        "DiskSpaceCleanup" => 0,
        DeveloperCacheCleanupItem.DeveloperGroup => 1,
        DiskSpaceRelocationItem.UserFolderRelocationGroup => 2,
        DiskSpaceRelocationItem.SystemRelocationGroup => 3,
        DiskSpaceRelocationItem.DeveloperRelocationGroup => 4,
        DiskSpaceRelocationItem.GameEngineRelocationGroup => 5,
        _ => int.MaxValue,
    };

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
            var order = GetDiskSpaceGroupOrder(item.GroupNameKey);
            var groupInsertIndex = 0;
            while (groupInsertIndex < AllDiskSpaceGroups.Count
                && GetDiskSpaceGroupOrder(AllDiskSpaceGroups[groupInsertIndex].NameKey) <= order)
                groupInsertIndex++;
            AllDiskSpaceGroups.Insert(groupInsertIndex, group);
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
        if (!SuppressTabScan && !DiskSpaceScannedOnce && !IsDiskSpaceBusy)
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
        SetStatus("DiskSpaceScanningAll");
        try
        {
            var usageTask = Task.Run(DiskSpaceItemManager.GetSystemDriveUsage);

            var distributions = await Task.Run(WslStorage.Discover);
            ApplySystemDriveUsage(await usageTask);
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
            if (IsDiskSpaceCleanupMode)
                RefreshDisplayedDiskSpaceGroups();
            else
                _diskSpaceGroupsDirty = true;

            // Enumerate drives once on a background thread and share the snapshot with both
            // Cleanup/Relocation items and the Space Analysis drive/target selectors.
            var analyzableDrives = await Task.Run(DiskSpaceItemManager.GetAnalyzableDrives);
            var drives = DiskSpaceItemManager.ToTargetDrives(analyzableDrives);
            ApplyAnalyzableDrivesSnapshot(analyzableDrives);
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
            var preloadedSnapshot = await Task.Run(() => mftScope.PreloadVolume(DiskSpaceItemManager.SystemDriveRoot));
            if (preloadedSnapshot is not null)
            {
                await OnSystemMftSnapshotCapturedAsync(preloadedSnapshot);
                if (IsDiskSpaceTreeMode && !_probe)
                {
                    // Let the newly populated Space Analysis rows paint before kicking off the 70+
                    // hidden Cleanup/Relocation item refreshes so the two do not contend on the UI thread.
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                        static () => { },
                        Avalonia.Threading.DispatcherPriority.Background
                    );
                }
            }

            var itemsToScan = AllRegisteredDiskSpaceItems.ToList();
            _diskSpaceScanIndexingMft = false;
            _diskSpaceScanTotal = itemsToScan.Count;
            _diskSpaceScanCompleted = 0;
            NotifyDiskSpaceProgressChangedImmediate();

            // Items are independent and some take a while, so run them together.
            // Batch the kickoff so setting State=Scanning on every item does not trigger N summary/CanExecute
            // rebuilds on the UI thread; per-item completions are coalesced on a low-priority timer.
            Task[] refreshTasks = [];
            using (Mcp.DiskSpaceTreeSwitchProbe.Measure("DiskSpace.KickoffItemsRefresh", $"count={itemsToScan.Count}"))
            {
                BatchDiskSpaceChanges(() =>
                {
                    refreshTasks = itemsToScan.Select(async item =>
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
                    }).ToArray();
                });
            }
            await Task.WhenAll(refreshTasks);
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Disk space scan failed");
        }
        finally
        {
            StopScanUiFlushTimer();
            _diskSpaceScanIndexingMft = false;
            _diskSpaceScanCompleted = 0;
            _diskSpaceScanTotal = 0;
            _diskSpaceScanStartedTick = 0;
            IsDiskSpaceScanning = false;
            using (Mcp.DiskSpaceTreeSwitchProbe.Measure("DiskSpace.ScanFinallyUi"))
            {
                RefreshDisplayedDiskSpaceGroups();
                RefreshDiskSpaceGroupTargetDrives();
                UpdateDiskSpaceSummaryImmediate();
            }
            if (!IsDiskSpaceBusy)
            {
                var scanned = DiskSpaceCleanupItems.ToList();
                SetStatus(HasUpperBoundReclaimable(scanned) ? "DiskSpaceScanFinishedUpTo" : "DiskSpaceScanFinished",
                    ReclaimableSize(scanned));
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
                SetStatus("DiskSpaceNothingToClean");
            return 0;
        }

        DiskOperationStarting?.Invoke(targets.Count == 1 ? targets[0] : null);

        if (confirm)
        {
            var confirmed = await ShowDiskSpaceCleanConfirmDialogAsync(targets);
            if (!confirmed)
            {
                DiskOperationAborted?.Invoke();
                onConfirmedOrCancelled?.Invoke();
                return 0;
            }
        }

        // Another confirmation or a relocation may have completed while the dialog was open.
        if (IsDiskSpaceBusy && !OperationQueue.IsRunning)
        {
            DiskOperationAborted?.Invoke();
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
        if (completions.Count == 0)
            DiskOperationAborted?.Invoke();
        onConfirmedOrCancelled?.Invoke();
        var results = await Task.WhenAll(completions);
        return results.Sum(result => result.FreedBytes);
    }

    private static async Task<bool> ShowDiskSpaceMoveConfirmDialogAsync(
        DiskSpaceMoveConfirmViewModel viewModel)
    {
        var owner =
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
                ?.MainWindow;
        var dialog = new DiskSpaceMoveConfirmWindow(viewModel);
        if (owner is { IsVisible: true })
            return await dialog.ShowDialog<bool>(owner);

        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.Topmost = true;
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Closed += (_, _) => closed.TrySetResult(dialog.Confirmed);
        dialog.Show();
        return await closed.Task;
    }

    private static async Task<bool> ShowDiskSpaceCleanConfirmDialogAsync(
        IReadOnlyList<DiskSpaceCleanupItem> targets)
    {
        var owner =
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
                ?.MainWindow;
        var dialog = new DiskSpaceCleanConfirmWindow(new DiskSpaceCleanConfirmViewModel(targets));
        if (owner is { IsVisible: true })
            return await dialog.ShowDialog<bool>(owner);

        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.Topmost = true;
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Closed += (_, _) => closed.TrySetResult(dialog.Confirmed);
        dialog.Show();
        return await closed.Task;
    }

    private async void OnOperationQueueChanged()
    {
        var wasRunning = _wasOperationQueueRunning;
        _wasOperationQueueRunning = OperationQueue.IsRunning;

        UpdateTrackedQueueItem(OperationQueue.CurrentItem);
        IsDiskSpaceBusy = OperationQueue.IsRunning;
        UpdateOperationQueueStatusMessage();
        UpdateDiskSpaceSummary();

        if (wasRunning && !OperationQueue.IsRunning)
        {
            var completedDevMoves = _completedDeveloperRelocations.Count > 0
                ? _completedDeveloperRelocations.ToArray()
                : [];
            _completedDeveloperRelocations.Clear();
            var failedCount = OperationQueue.FailedCount;
            var requiresReboot = OperationQueue.RequiresReboot;

            if (completedDevMoves.Length > 0 && !_probe
                && BuildPostRelocationNotice(completedDevMoves, failedCount) is { } notice)
            {
                try
                {
                    await ShowMessageDialogAsync(
                        notice.Title,
                        notice.Message,
                        ButtonEnum.Ok,
                        MsBox.Avalonia.Enums.Icon.Info
                    );
                }
                catch (Exception ex)
                {
                    Log.ZLogError(ex, $"Failed to show post-relocation completion notice");
                }
            }

            if (requiresReboot)
            {
                try { await OptimizationItem.PromptReboot(); }
                catch (Exception ex) { Log.ZLogError(ex, $"Failed to show reboot prompt"); }
            }
        }
    }

    internal static (string Title, string Message)? BuildPostRelocationNotice(
        IReadOnlyList<CompletedDeveloperRelocation> entries,
        int failedCount
    )
    {
        if (entries.Count == 0)
            return null;

        var allRestores = entries.All(e => e.IsRestore);
        var title = Localizer.Get(allRestores
            ? "DiskSpaceRelocationRestoreCompleteTitle"
            : "DiskSpaceRelocationCompleteTitle");

        var lines = new List<string>
        {
            Localizer.Get(allRestores
                ? "DiskSpaceRelocationRestoreCompleteHeader"
                : "DiskSpaceRelocationCompleteHeader"),
        };

        foreach (var entry in entries)
        {
            var envSuffix = !string.IsNullOrWhiteSpace(entry.EnvVarName)
                ? $" ({entry.EnvVarName})"
                : "";
            lines.Add($"• {entry.DisplayName}{envSuffix} → {entry.TargetPath}");
        }

        if (entries.Any(e => !e.IsRestore && e.CompatJunctionCreated))
        {
            lines.Add("");
            lines.Add(Localizer.Get("DiskSpaceRelocationCompatJunctionNote"));
        }

        var hasGameEngine = entries.Any(e => e.GroupNameKey == DiskSpaceRelocationItem.GameEngineRelocationGroup);
        var hasDevEnvVar = entries.Any(e =>
            e.GroupNameKey != DiskSpaceRelocationItem.GameEngineRelocationGroup
            && !string.IsNullOrWhiteSpace(e.EnvVarName));
        var hasMavenOnly = !hasDevEnvVar && entries.Any(e => e.Kind == "Maven");
        var hasJunctionOnly = !hasGameEngine && !hasDevEnvVar && !hasMavenOnly
            && entries.Any(e => DeveloperCacheRelocationStorage.GetSpec(e.Kind).JunctionOnly);

        if (hasGameEngine && hasDevEnvVar)
        {
            lines.Add("");
            lines.Add(Localizer.Get("DiskSpaceRelocationRestartCombinedHint"));
        }
        else if (hasGameEngine)
        {
            lines.Add("");
            lines.Add(Localizer.Get("DiskSpaceRelocationRestartGameEngineHint"));
        }
        else if (hasDevEnvVar)
        {
            lines.Add("");
            lines.Add(Localizer.Get("DiskSpaceRelocationRestartDeveloperHint"));
        }

        if (hasMavenOnly)
        {
            lines.Add("");
            lines.Add(Localizer.Get("DiskSpaceRelocationRestartMavenHint"));
        }
        else if (hasJunctionOnly)
        {
            lines.Add("");
            lines.Add(Localizer.Get("DiskSpaceRelocationRestartJunctionOnlyHint"));
        }

        if (failedCount > 0)
        {
            lines.Add("");
            lines.Add(string.Format(Localizer.Get("DiskSpaceRelocationPartialFailureNote"), failedCount));
        }

        return (title, string.Join("\n", lines));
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
        if (!OperationQueue.IsRunning)
        {
            RefreshSystemDriveUsage();
            var cancelled = OperationQueue.WasCancelled;
            SetStatus(cancelled ? "DiskSpaceOperationQueueCancelled" : "DiskSpaceOperationQueueCompleted",
                OperationQueue.CompletedCount - OperationQueue.FailedCount,
                cancelled ? OperationQueue.CancelledCount : OperationQueue.FailedCount,
                ByteSize.Format(OperationQueue.FreedBytes));
            return;
        }

        var item = OperationQueue.CurrentItem;
        var pending = OperationQueue.PendingCount;
        string ItemName() => item?.Name ?? Localizer.Get("DiskSpaceQueuedButton");
        if (OperationQueue.IsCancelling)
            SetStatus(() => string.Format(Localizer.Get("DiskSpaceStoppingOperation"), ItemName()));
        else if (OperationQueue.IsPaused)
        {
            if (item is DiskSpaceCleanupItem { HasDeterminateProgress: true } cleanup)
            {
                var percent = (int)Math.Round(cleanup.ProgressPercent);
                SetStatus(() => string.Format(Localizer.Get("DiskSpaceOperationQueuePausedItemProgress"),
                    cleanup.Name, percent, pending));
            }
            else if (item is not null)
                SetStatus(() => string.Format(Localizer.Get("DiskSpaceOperationQueuePausedItem"), item.Name, pending));
            else
                SetStatus("DiskSpaceOperationQueuePaused", pending);
        }
        else
        {
            SetStatus(() =>
            {
                var progress = item switch
                {
                    DiskSpaceCleanupItem cleanup => cleanup.ProgressText,
                    DiskSpaceRelocationItem relocation => relocation.ProgressText,
                    DiskTreeOperationItem treeOp => treeOp.ProgressText,
                    _ => null,
                };
                return string.IsNullOrEmpty(progress)
                    ? string.Format(Localizer.Get("DiskSpaceOperationQueueRunning"), ItemName(), pending)
                    : string.Format(Localizer.Get("DiskSpaceOperationQueueRunningProgress"), ItemName(), progress, pending);
            });
        }
    }

    private void NotifyDiskSpaceProgressChanged()
    {
        if (IsDiskSpaceScanning && !_probe)
        {
            ScheduleScanUiFlush(summary: false, progress: true);
            return;
        }
        NotifyDiskSpaceProgressChangedImmediate();
    }

    private void NotifyDiskSpaceProgressChangedImmediate()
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

    public Task<bool> MoveDiskSpaceItemAsync(
        DiskSpaceRelocationItem item,
        DriveOption? drive,
        bool confirm
    ) => MoveDiskSpaceItemAsync(item, drive, confirm, showCompletionNotice: confirm && !_probe, refreshDiskTree: true);

    private async Task<bool> MoveDiskSpaceItemAsync(
        DiskSpaceRelocationItem item,
        DriveOption? drive,
        bool confirm,
        bool showCompletionNotice,
        bool refreshDiskTree,
        bool locksAlreadyChecked = false
    )
    {
        if (drive is null || !CanMoveDiskSpaceItem(item))
            return false;

        DiskOperationStarting?.Invoke(item);

        if (confirm)
        {
            var confirmed = await ShowDiskSpaceMoveConfirmDialogAsync(
                new DiskSpaceMoveConfirmViewModel([(item, drive)]));
            if (!confirmed)
            {
                DiskOperationAborted?.Invoke();
                return false;
            }
        }

        if (!locksAlreadyChecked && (confirm || item is DeveloperCacheRelocationItem))
        {
            var lockOutcome = await EnsureDirectoriesUnlockedBeforeMigrationAsync(
                CollectMigrationLockDirectories(item, isRestore: false));
            if (lockOutcome == DirectoryLockCheckOutcome.Cancelled)
            {
                DiskOperationAborted?.Invoke();
                return false;
            }
        }

        var (succeeded, _) = await RunRelocationBatchAsync([(item, drive)], showCompletionNotice, refreshDiskTree);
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
            SetStatus("DiskSpaceNoItemsCheckedToMove");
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
                var drive = group.First().Drive.Letter;
                var requiredSize = ByteSize.Format(needed);
                var availableSize = ByteSize.Format(available);
                string Message() => string.Format(Localizer.Get("DiskSpaceBatchMoveInsufficientSpace"),
                    drive, requiredSize, availableSize);
                SetStatus(Message);
                if (confirm)
                    await ShowMessageDialogAsync(
                        Localizer.Get("DiskSpaceBatchMoveConfirmTitle"),
                        Message(),
                        ButtonEnum.Ok,
                        MsBox.Avalonia.Enums.Icon.Warning
                    );
                return (0, 0);
            }
        }

        DiskOperationStarting?.Invoke(null);

        if (confirm)
        {
            var confirmed = await ShowDiskSpaceMoveConfirmDialogAsync(
                new DiskSpaceMoveConfirmViewModel(moves));
            if (!confirmed)
            {
                DiskOperationAborted?.Invoke();
                return (0, 0);
            }
        }

        var lockDirs = moves
            .Where(m => confirm || m.Item is DeveloperCacheRelocationItem)
            .SelectMany(m => CollectMigrationLockDirectories(m.Item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (await EnsureDirectoriesUnlockedBeforeMigrationAsync(lockDirs) == DirectoryLockCheckOutcome.Cancelled)
        {
            DiskOperationAborted?.Invoke();
            return (0, 0);
        }

        return await RunRelocationBatchAsync(moves, showCompletionNotice: confirm && !_probe, refreshDiskTree: true);
    }

    internal Task<(int Succeeded, int Failed)> RunRelocationBatchAsync(
        IReadOnlyList<(DiskSpaceRelocationItem Item, DriveOption Drive)> moves
    ) => RunRelocationBatchAsync(moves, showCompletionNotice: false, refreshDiskTree: true);

    internal async Task<(int Succeeded, int Failed)> RunRelocationBatchAsync(
        IReadOnlyList<(DiskSpaceRelocationItem Item, DriveOption Drive)> moves,
        bool showCompletionNotice,
        bool refreshDiskTree = true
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
            if (OperationQueue.Enqueue(item, () => ExecuteQueuedMoveAsync(item, drive, source, showCompletionNotice, refreshDiskTree)) is { } completion)
                completions.Add(completion);
        }
        if (completions.Count == 0)
            DiskOperationAborted?.Invoke();
        var results = await Task.WhenAll(completions);
        return (results.Count(result => result.Succeeded), results.Count(result => !result.Succeeded));
    }

    private async Task<DiskSpaceOperationResult> ExecuteQueuedMoveAsync(
        DiskSpaceRelocationItem item,
        DriveOption? drive,
        string expectedSource,
        bool showCompletionNotice,
        bool refreshDiskTree
    )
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
        if (ok && item is DeveloperCacheRelocationItem devItem)
        {
            if (showCompletionNotice)
            {
                _completedDeveloperRelocations.Add(new CompletedDeveloperRelocation(
                    devItem.Kind,
                    devItem.Name,
                    devItem.GroupNameKey,
                    devItem.EnvVarName,
                    devItem.CurrentLocation,
                    IsRestore: drive is null,
                    CompatJunctionCreated: drive is not null && devItem.LastMoveCreatedCompatJunction
                ));
            }

            var sysTab = _systemDriveTab;
            if (refreshDiskTree && sysTab is not null && sysTab.DiskTreeIndex.HasIndex
                && DiskSpaceItemManager.IsOnSystemDrive(devItem.DefaultLocationText))
            {
                var mutationKind = drive is null
                    ? DiskTreeMutationKind.Restored
                    : DeveloperCacheRelocationStorage.PathsEqual(expectedSource, devItem.DefaultLocationText)
                        ? DiskTreeMutationKind.Relocated
                        : DiskTreeMutationKind.Retargeted;
                await Task.Run(() => sysTab.DiskTreeIndex.RefreshAfterMutation(devItem.DefaultLocationText, mutationKind));
                sysTab.InvalidateContextCaches();
                sysTab.RefreshDiskTreeRelocatedEntries();
                sysTab.RefreshDiskTreeRows();
                sysTab.UpdateSummaryCaption();
                sysTab.NotifyTabStateChanged();
            }
        }
        return new(ok, RequiresReboot: ok && item.RequiresReboot);
    }

    [RelayCommand(CanExecute = nameof(CanRestoreDiskSpaceItem), AllowConcurrentExecutions = true)]
    private Task RestoreDiskSpaceItemDefault(DiskSpaceRelocationItem? item) => item is null
        ? Task.CompletedTask : RestoreDiskSpaceItemDefaultAsync(item, confirm: true);

    public Task<bool> RestoreDiskSpaceItemDefaultAsync(DiskSpaceRelocationItem item, bool confirm) =>
        RestoreDiskSpaceItemDefaultAsync(item, confirm, showCompletionNotice: confirm && !_probe, refreshDiskTree: true);

    private async Task<bool> RestoreDiskSpaceItemDefaultAsync(
        DiskSpaceRelocationItem item,
        bool confirm,
        bool showCompletionNotice,
        bool refreshDiskTree,
        bool locksAlreadyChecked = false
    )
    {
        EnsureDiskSpaceItems();
        if (!CanRestoreDiskSpaceItem(item))
            return false;

        DiskOperationStarting?.Invoke(item);

        if (confirm)
        {
            var confirmed = await ShowDiskSpaceMoveConfirmDialogAsync(
                DiskSpaceMoveConfirmViewModel.ForRestore(item));
            if (!confirmed)
            {
                DiskOperationAborted?.Invoke();
                return false;
            }
        }

        if (!locksAlreadyChecked && (confirm || item is DeveloperCacheRelocationItem))
        {
            var lockOutcome = await EnsureDirectoriesUnlockedBeforeMigrationAsync(
                CollectMigrationLockDirectories(item, isRestore: true));
            if (lockOutcome == DirectoryLockCheckOutcome.Cancelled)
            {
                DiskOperationAborted?.Invoke();
                return false;
            }
        }
        if (!CanRestoreDiskSpaceItem(item))
        {
            DiskOperationAborted?.Invoke();
            return false;
        }
        var source = item.CurrentLocation;
        var completion = OperationQueue.Enqueue(item, () => ExecuteQueuedMoveAsync(item, null, source, showCompletionNotice, refreshDiskTree));
        if (completion is null)
        {
            DiskOperationAborted?.Invoke();
            return false;
        }
        return (await completion).Succeeded;
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SetHibernationMode(string mode)
    {
        EnsureDiskSpaceItems();
        var item = DiskSpaceItems.OfType<HibernationDiskSpaceItem>().Single();
        if (!OperationQueue.CanEnqueue(item) || (IsDiskSpaceBusy && !OperationQueue.IsRunning)) return;
        HibernationDiskSpaceItem.Commands(mode);
        DiskOperationStarting?.Invoke(item);
        var result = await ShowMessageDialogAsync(Localizer.Get("HibernationDiskSpaceName"),
            Localizer.Get("HibernationConfirm" + mode), ButtonEnum.YesNo, MsBox.Avalonia.Enums.Icon.Question);
        if (result != ButtonResult.Yes || (IsDiskSpaceBusy && !OperationQueue.IsRunning))
        {
            DiskOperationAborted?.Invoke();
            return;
        }
        if (OperationQueue.Enqueue(item, () => item.SetModeAsync(mode)) is { } completion)
            await completion;
        else
            DiskOperationAborted?.Invoke();
    }

    private void RefreshSystemDriveUsage() =>
        ApplySystemDriveUsage(DiskSpaceItemManager.GetSystemDriveUsage());

    private void ApplySystemDriveUsage(DiskSpaceItemManager.DriveUsage? usage)
    {
        if (usage is not { } u)
        {
            SystemDriveUsageText = "";
            SystemDriveUsedPercent = 0;
            return;
        }

        SystemDriveUsageText = string.Format(
            Localizer.Get("SystemDriveUsage"),
            u.Letter,
            ByteSize.Format(u.UsedBytes),
            ByteSize.Format(u.TotalBytes),
            ByteSize.Format(u.FreeBytes)
        );
        SystemDriveUsedPercent = u.UsedPercent;
        _systemDriveTab?.ApplyDriveUsage(u);
        NotifyDiskSpaceHeroChanged();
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
        if (IsDiskSpaceScanning && !_probe)
        {
            ScheduleScanUiFlush(summary: true, progress: true);
            return;
        }
        UpdateDiskSpaceSummaryImmediate();
    }

    private void UpdateDiskSpaceSummaryImmediate()
    {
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
        NotifyDiskSpaceProgressChangedImmediate();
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
        NotifyDiskSpaceHeroChanged();
    }

    internal void RefreshDisplayedDiskSpaceGroups()
    {
        _diskSpaceGroupsDirty = false;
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

    internal sealed record DiskTreeActionOutcome(
        bool Succeeded,
        bool Cancelled,
        string Action,
        string SourcePath,
        string? TargetPath,
        long FreedBytes,
        long TransferredBytes,
        int LeftoverCount,
        string? Error
    );

    internal async Task<DiskTreeActionOutcome> ExecuteDiskTreeActionAsync(
        string path,
        DiskPathAction action,
        string? targetDrive = null,
        JunctionDeleteMode junctionDeleteMode = JunctionDeleteMode.Unspecified,
        bool confirmHighRisk = false,
        bool allowJunctionForDedicated = false,
        DiskTreeIndexService? targetTreeIndex = null,
        bool showCompletionNotice = false,
        DirectoryLockCheckOutcome? preLockCheck = null
    )
    {
        EnsureDiskSpaceItems();
        if (IsDiskSpaceBusy && !OperationQueue.IsRunning)
            return new(false, false, action.ToString(), path, null, 0, 0, 0, "Disk space subsystem is currently busy.");

        var activeIndex = targetTreeIndex ?? TryGetDriveTabForPath(path)?.DiskTreeIndex ?? DiskTreeIndex;
        var plan = await Task.Run(() =>
            DirectoryJunctionRelocator.Plan(
                path,
                action,
                targetDrive,
                junctionDeleteMode,
                checkLocks: true,
                treeIndex: activeIndex.HasIndex ? activeIndex : null
            )
        );

        if (plan.Guard.IsBlocked)
        {
            return new(false, false, action.ToString(), plan.SourcePath, plan.ResolvedTargetPath, 0, 0, 0,
                $"Blocked by Tier 0 safety guard ({plan.Guard.ReasonCode}): {string.Join(" ", plan.Guard.Reasons)}");
        }

        if (plan.Guard.RequiresHighRiskConfirm && !confirmHighRisk)
        {
            return new(false, false, action.ToString(), plan.SourcePath, plan.ResolvedTargetPath, 0, 0, 0,
                $"Tier 1 high-risk confirmation required ({plan.Guard.ReasonCode}): {string.Join(" ", plan.Guard.Reasons)}");
        }

        if (!plan.CanProceed)
        {
            return new(false, false, action.ToString(), plan.SourcePath, plan.ResolvedTargetPath, 0, 0, 0,
                string.Join(" ", plan.ValidationErrors));
        }

        if (plan.Route.Route == RelocationRouteKind.UserFolderShellRedirect
            && action is DiskPathAction.Relocate or DiskPathAction.Restore
            && plan.Route.DedicatedItemNameKey is { } userFolderKey)
        {
            var userItem = AllRegisteredDiskSpaceItems
                .OfType<UserFolderRelocationItem>()
                .FirstOrDefault(i => string.Equals(i.NameKey, userFolderKey, StringComparison.OrdinalIgnoreCase));
            if (userItem is null)
                return new(false, false, action.ToString(), plan.SourcePath, plan.ResolvedTargetPath, 0, 0, 0,
                    $"Matching user folder relocation item not found: {userFolderKey}");

            if (userItem.State == DiskSpaceItemState.NotScanned || !userItem.HasCurrentLocation)
                await userItem.RefreshAsync();

            var driveRoot = action == DiskPathAction.Restore
                ? DiskSpaceItemManager.SystemDriveRoot
                : RelocationPathMapper.NormalizeDriveRoot(targetDrive);
            if (driveRoot is null)
                return new(false, false, action.ToString(), plan.SourcePath, plan.ResolvedTargetPath, 0, 0, 0, "Invalid target drive.");

            var isRestoringToSystemDrive = action == DiskPathAction.Restore
                || string.Equals(driveRoot, DiskSpaceItemManager.SystemDriveRoot, StringComparison.OrdinalIgnoreCase);

            var userTargetPath = isRestoringToSystemDrive
                ? userItem.DefaultLocation
                : plan.ResolvedTargetPath;
            var userLockedPaths = new List<string> { plan.SourcePath };
            if (!string.IsNullOrWhiteSpace(userTargetPath))
                userLockedPaths.Add(userTargetPath);
            if (OperationQueue.HasPathConflict(userLockedPaths, out var userConflict))
            {
                return new(false, false, action.ToString(), plan.SourcePath, userTargetPath, 0, 0, 0,
                    $"Path conflict with an active or queued operation covering '{userConflict}'.");
            }

            if (isRestoringToSystemDrive)
            {
                if (userItem.IsAtDefaultLocation)
                    return new(false, false, "Restore", plan.SourcePath, userItem.DefaultLocation, 0, 0, 0,
                        $"User folder is already at its default location: {userItem.DefaultLocation}");

                var restoredOk = await RestoreDiskSpaceItemDefaultAsync(userItem, confirm: false);
                if (restoredOk && activeIndex.HasIndex)
                    await Task.Run(() => activeIndex.RefreshAfterMutation(userItem.DefaultLocation, DiskTreeMutationKind.Restored));
                var restoredOutcome = new DiskTreeActionOutcome(restoredOk, false, "Restore", plan.SourcePath, userItem.DefaultLocation, 0, userItem.SizeBytes ?? 0, 0,
                    restoredOk ? null : (string.IsNullOrWhiteSpace(userItem.ErrorMessage) ? "User folder restore failed." : userItem.ErrorMessage));
                await OnDiskTreeMutationCompletedAsync(restoredOutcome, activeIndex);
                return restoredOutcome;
            }

            var drive = DiskSpaceItemManager.GetTargetDrives()
                .FirstOrDefault(d => string.Equals(d.Root, driveRoot, StringComparison.OrdinalIgnoreCase));
            if (drive is null)
                return new(false, false, action.ToString(), plan.SourcePath, plan.ResolvedTargetPath, 0, 0, 0, $"Unavailable NTFS target drive: {driveRoot}");

            if (!userItem.HasTargetDrives)
                userItem.SetTargetDrives(DiskSpaceItemManager.GetTargetDrives());

            var ok = await MoveDiskSpaceItemAsync(userItem, drive, confirm: false);
            if (ok && activeIndex.HasIndex)
                await Task.Run(() => activeIndex.RefreshAfterMutation(plan.SourcePath, DiskTreeMutationKind.Deleted));
            var moveOutcome = new DiskTreeActionOutcome(ok, false, action.ToString(), plan.SourcePath, userItem.GetTargetPath(drive), 0, userItem.SizeBytes ?? 0, 0,
                ok ? null : (string.IsNullOrWhiteSpace(userItem.ErrorMessage) ? "User folder move failed." : userItem.ErrorMessage));
            await OnDiskTreeMutationCompletedAsync(moveOutcome, activeIndex);
            return moveOutcome;
        }

        // Route Restore / Retarget on a dedicated developer/game-engine cache compatibility junction
        // through the matching DeveloperCacheRelocationItem so environment variables / Maven config
        // stay synchronized with the junction instead of going out of sync.
        if (plan.Route.Route == RelocationRouteKind.DedicatedDeveloperCache
            && plan.IsSourceJunction
            && action is DiskPathAction.Restore or DiskPathAction.Relocate
            && plan.Route.DedicatedKind is { } devKind
            && new DeveloperCacheRelocationStorage().IsExactCompatJunction(devKind, plan.SourcePath, plan.CurrentJunctionTarget))
        {
            var devItem = AllRegisteredDiskSpaceItems
                .OfType<DeveloperCacheRelocationItem>()
                .FirstOrDefault(i => string.Equals(i.Kind, devKind, StringComparison.Ordinal));
            if (devItem is null)
            {
                devItem = new DeveloperCacheRelocationItem(devKind);
                AddDiskSpaceItem(devItem);
            }

            if (devItem.State == DiskSpaceItemState.NotScanned || !devItem.HasCurrentLocation)
                await devItem.RefreshAsync();

            var devLockedPaths = new List<string> { plan.SourcePath };
            if (!string.IsNullOrWhiteSpace(devItem.CurrentLocation))
                devLockedPaths.Add(devItem.CurrentLocation);
            if (!string.IsNullOrWhiteSpace(plan.ResolvedTargetPath))
                devLockedPaths.Add(plan.ResolvedTargetPath);
            if (OperationQueue.HasPathConflict(devLockedPaths, out var devConflict))
            {
                return new(false, false, action.ToString(), plan.SourcePath, plan.ResolvedTargetPath, 0, 0, 0,
                    $"Path conflict with an active or queued operation covering '{devConflict}'.");
            }

            if (action == DiskPathAction.Restore)
            {
                var restoredOk = await RestoreDiskSpaceItemDefaultAsync(
                    devItem,
                    confirm: false,
                    showCompletionNotice: showCompletionNotice && !_probe,
                    refreshDiskTree: false,
                    locksAlreadyChecked: preLockCheck.HasValue
                );
                if (restoredOk && activeIndex.HasIndex)
                    await Task.Run(() => activeIndex.RefreshAfterMutation(plan.SourcePath, DiskTreeMutationKind.Restored));
                var restoredOutcome = new DiskTreeActionOutcome(restoredOk, false, "Restore", plan.SourcePath, devItem.DefaultLocationText, 0, devItem.SizeBytes ?? 0, 0,
                    restoredOk ? null : (string.IsNullOrWhiteSpace(devItem.ErrorMessage) ? "Developer cache restore failed." : devItem.ErrorMessage));
                await OnDiskTreeMutationCompletedAsync(restoredOutcome, activeIndex);
                return restoredOutcome;
            }

            var driveRoot = RelocationPathMapper.NormalizeDriveRoot(targetDrive);
            if (driveRoot is null)
                return new(false, false, "Retarget", plan.SourcePath, plan.ResolvedTargetPath, 0, 0, 0, "Invalid target drive.");

            var drive = DiskSpaceItemManager.GetTargetDrives()
                .FirstOrDefault(d => string.Equals(d.Root, driveRoot, StringComparison.OrdinalIgnoreCase));
            if (drive is null)
                return new(false, false, "Retarget", plan.SourcePath, plan.ResolvedTargetPath, 0, 0, 0, $"Unavailable NTFS target drive: {driveRoot}");

            if (!devItem.HasTargetDrives)
                devItem.SetTargetDrives(DiskSpaceItemManager.GetTargetDrives());

            var retargetOk = await MoveDiskSpaceItemAsync(
                devItem,
                drive,
                confirm: false,
                showCompletionNotice: showCompletionNotice && !_probe,
                refreshDiskTree: false,
                locksAlreadyChecked: preLockCheck.HasValue
            );
            if (retargetOk && activeIndex.HasIndex)
                await Task.Run(() => activeIndex.RefreshAfterMutation(plan.SourcePath, DiskTreeMutationKind.Retargeted));
            var retargetOutcome = new DiskTreeActionOutcome(retargetOk, false, "Retarget", plan.SourcePath, devItem.CurrentLocation, 0, devItem.SizeBytes ?? 0, 0,
                retargetOk ? null : (string.IsNullOrWhiteSpace(devItem.ErrorMessage) ? "Developer cache retarget failed." : devItem.ErrorMessage));
            await OnDiskTreeMutationCompletedAsync(retargetOutcome, activeIndex);
            return retargetOutcome;
        }

        if (action == DiskPathAction.Relocate)
        {
            if (plan.Route.Route is RelocationRouteKind.DedicatedDocker or RelocationRouteKind.DedicatedDeveloperCache
                && !allowJunctionForDedicated)
            {
                return new(false, false, action.ToString(), plan.SourcePath, plan.ResolvedTargetPath, 0, 0, 0,
                    $"Path matches dedicated migrator '{plan.Route.DedicatedItemNameKey}' ({plan.Route.Route}). Set allow_junction_for_dedicated=true to confirm Junction relocation.");
            }
        }

        var lockedPaths = new List<string> { plan.SourcePath };
        if (!string.IsNullOrWhiteSpace(plan.ResolvedTargetPath))
            lockedPaths.Add(plan.ResolvedTargetPath);
        if (!string.IsNullOrWhiteSpace(plan.CurrentJunctionTarget))
            lockedPaths.Add(plan.CurrentJunctionTarget);

        if (OperationQueue.HasPathConflict(lockedPaths, out var conflict))
        {
            return new(false, false, action.ToString(), plan.SourcePath, plan.ResolvedTargetPath, 0, 0, 0,
                $"Path conflict with an active or queued operation covering '{conflict}'.");
        }

        var skipPreLockCheck = preLockCheck == DirectoryLockCheckOutcome.ProceedIgnoringLocks;
        var opItem = new DiskTreeOperationItem(plan.Action, plan.SourcePath, plan.ResolvedTargetPath);
        DiskTreeActionOutcome? outcome = null;

        var completion = OperationQueue.Enqueue(opItem, lockedPaths, async ct =>
        {
            opItem.MarkWorking();
            using var pauseScope = PauseGate.Enter(OperationQueue.PauseGate);

            if (action == DiskPathAction.Relocate)
            {
                var progress = new Progress<DirectoryRelocationProgress>(p =>
                    opItem.ReportProgress($"{p.Phase}: {ByteSize.Format(p.CopiedBytes)} / {ByteSize.Format(p.TotalBytes)}", p.Percent));
                var relocOptions = skipPreLockCheck ? new DirectoryRelocationOptions { SkipPreLockCheck = true } : null;
                var res = plan.IsSourceJunction
                    ? await DirectoryJunctionRelocator.RetargetAsync(plan.SourcePath, plan.ResolvedTargetPath!, progress, ct, relocOptions)
                    : await DirectoryJunctionRelocator.RelocateAsync(plan.SourcePath, plan.ResolvedTargetPath!, progress, ct, relocOptions);
                if (res.Succeeded && activeIndex.HasIndex)
                {
                    var kind = plan.IsSourceJunction ? DiskTreeMutationKind.Retargeted : DiskTreeMutationKind.Relocated;
                    await Task.Run(() => activeIndex.RefreshAfterMutation(plan.SourcePath, kind));
                }
                opItem.MarkFinished(res.Succeeded, res.Cancelled, res.Error);
                outcome = new(res.Succeeded, res.Cancelled, plan.IsSourceJunction ? "Retarget" : "Relocate",
                    res.SourceAnchor, res.TargetPath, 0, res.TransferredBytes, res.LeftoverCount, res.Error);
                return new DiskSpaceOperationResult(res.Succeeded, 0, Cancelled: res.Cancelled);
            }

            if (action == DiskPathAction.Restore)
            {
                var progress = new Progress<DirectoryRelocationProgress>(p =>
                    opItem.ReportProgress($"{p.Phase}: {ByteSize.Format(p.CopiedBytes)} / {ByteSize.Format(p.TotalBytes)}", p.Percent));
                var relocOptions = skipPreLockCheck ? new DirectoryRelocationOptions { SkipPreLockCheck = true } : null;
                var res = await DirectoryJunctionRelocator.RestoreAsync(plan.SourcePath, progress, ct, relocOptions);
                if (res.Succeeded && activeIndex.HasIndex)
                    await Task.Run(() => activeIndex.RefreshAfterMutation(plan.SourcePath, DiskTreeMutationKind.Restored));
                opItem.MarkFinished(res.Succeeded, res.Cancelled, res.Error);
                outcome = new(res.Succeeded, res.Cancelled, "Restore",
                    res.SourceAnchor, res.TargetPath, 0, res.TransferredBytes, res.LeftoverCount, res.Error);
                return new DiskSpaceOperationResult(res.Succeeded, 0, Cancelled: res.Cancelled);
            }

            var delRes = await DiskTreeDeleter.DeleteAsync(plan.SourcePath, junctionDeleteMode, ct);
            if (delRes.Succeeded && activeIndex.HasIndex)
                await Task.Run(() => activeIndex.RefreshAfterMutation(plan.SourcePath, DiskTreeMutationKind.Deleted));
            opItem.MarkFinished(delRes.Succeeded, delRes.Cancelled, delRes.Error);
            outcome = new(delRes.Succeeded, delRes.Cancelled, plan.Action.ToString(),
                delRes.Path, plan.CurrentJunctionTarget, delRes.FreedBytes + delRes.TargetFreedBytes, 0, delRes.LeftoverCount, delRes.Error);
            return new DiskSpaceOperationResult(delRes.Succeeded, delRes.FreedBytes, Cancelled: delRes.Cancelled);
        });

        if (completion is null)
        {
            return new(false, false, action.ToString(), plan.SourcePath, plan.ResolvedTargetPath, 0, 0, 0,
                "Could not enqueue operation due to an active path conflict.");
        }

        await completion;
        await OnDiskTreeMutationCompletedAsync(outcome, activeIndex);
        return outcome ?? new(false, false, action.ToString(), plan.SourcePath, plan.ResolvedTargetPath, 0, 0, 0, "Operation ended without a result.");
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
        NotifyDiskTreeLanguageChanged();
        OnPropertyChanged(nameof(SelectedTabTitle));
        foreach (var nav in DiskSpaceGroupNavItems)
            nav.NotifyDisplayChanged();
    }
}
