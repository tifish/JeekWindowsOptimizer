using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JeekTools;
using JeekWindowsOptimizer.Views;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
///     Space Analysis sub-view inside the Disk Space tab: WinDirStat-style virtualized
///     directory tree, shared $MFT snapshot reuse, quick jumps, relocated directory inventory,
///     and Fluent 2 relocate / restore / permanent-delete workflows.
/// </summary>
public partial class MainViewModel : IDiskTreeCommandHost
{
    private const string DiskTreeTargetDriveSettingKey = "DiskSpaceTreeTargetDrive";

    string IDiskTreeCommandHost.DriveLetter => DiskSpaceItemManager.SystemDriveLetter;

    internal readonly DiskTreeFlattener DiskTreeFlattener = new();
    public FastObservableCollection<DiskTreeRow> DiskTreeRows => DiskTreeFlattener.Rows;
    public FastObservableCollection<DiskTreeQuickJumpItem> DiskTreeQuickJumpItems { get; } = [];
    public FastObservableCollection<DiskTreeBreadcrumbItem> DiskTreeBreadcrumbs { get; } = [];
    public FastObservableCollection<DiskTreeRelocatedEntry> DiskTreeRelocatedEntries { get; } = [];
    public FastObservableCollection<DriveOption> DiskTreeTargetDrives { get; } = [];
    public FastObservableCollection<AnalyzableDriveOption> AnalyzableDrives { get; } = [];

    private readonly HashSet<string> _openAnalysisDriveRoots = new(StringComparer.OrdinalIgnoreCase);

    internal event Action<int>? ScrollToDiskTreeRowRequested;
    internal event Action<DiskSpaceItem>? ScrollToDiskSpaceItemRequested;
    internal event Action<DiskTreeRow>? AskAiForDiskTreeRowRequested;
    internal event Action<string>? OpenDiskSpaceAnalysisDriveRequested;
    internal event Action<DiskTreeActionOutcome?, DiskTreeIndexService>? DiskTreeMutationCompleted;
    internal event Action? AnalyzableDrivesChanged;

    private NtfsVolumeSnapshot? _lastSystemMftSnapshot;
    private CancellationTokenSource? _diskTreeScanCts;
    private Task? _diskTreeScanTask;
    private long _diskTreeScanStartedTick;
    private int _diskTreeScannedDirs;
    private int _diskTreeScannedFiles;
    private long _diskTreeScannedBytes;
    private bool _diskTreeQuickJumpsInitialized;
    private bool _suppressTreeTargetDrivePersist;
    private bool _diskTreeRowsDirty = true;
    private int _diskTreeLoadVersion;
    private int _diskTreeDrivesRefreshVersion;
    private DiskPathGuardContext? _cachedTreeGuardContext;
    private RelocationPathMapperContext? _cachedTreeMapperContext;
    private Dictionary<string, long> _relocatedBytesMap = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<DriveOption>? _syntheticTreeTargetDrives;
    private DiskSpaceItem? _highlightedDiskSpaceItem;
    private int _highlightVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceCleanupMode))]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceTreeMode))]
    [NotifyPropertyChangedFor(nameof(IsNoSearchResultsVisible))]
    public partial DiskSpaceSubViewMode DiskSpaceSubView { get; set; } = DiskSpaceSubViewMode.Cleanup;

    public bool IsDiskSpaceCleanupMode => DiskSpaceSubView == DiskSpaceSubViewMode.Cleanup;
    public bool IsDiskSpaceTreeMode => DiskSpaceSubView == DiskSpaceSubViewMode.Tree;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceActive))]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceProgressVisible))]
    [NotifyPropertyChangedFor(nameof(IsAnyOperationActive))]
    [NotifyPropertyChangedFor(nameof(CanScanDiskSpace))]
    [NotifyPropertyChangedFor(nameof(DiskTreeScanButtonText))]
    [NotifyPropertyChangedFor(nameof(DiskTreeScanButtonGlyph))]
    [NotifyPropertyChangedFor(nameof(HasDiskTreeEmptyPlaceholder))]
    [NotifyCanExecuteChangedFor(nameof(ScanDiskSpaceCommand))]
    public partial bool IsDiskTreeScanning { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiskTreeEmptyPlaceholder))]
    public partial bool HasDiskTreeData { get; private set; }

    [ObservableProperty]
    public partial bool HideSmallDiskTreeItems { get; set; }

    [ObservableProperty]
    public partial DriveOption? SelectedDiskTreeTargetDrive { get; set; }

    [ObservableProperty]
    public partial DiskTreeRow? SelectedDiskTreeRow { get; set; }

    [ObservableProperty]
    public partial string DiskTreeSummaryCaption { get; set; } = "";

    public bool HasDiskTreeTargetDrives => DiskTreeTargetDrives.Count > 0;
    public bool HasDiskTreeRelocatedEntries => DiskTreeRelocatedEntries.Count > 0;
    public bool HasNoDiskTreeRelocatedEntries => DiskTreeRelocatedEntries.Count == 0;
    public int DiskTreeRelocatedCount => DiskTreeRelocatedEntries.Count;
    public bool HasDiskTreeEmptyPlaceholder => !HasDiskTreeData && !IsDiskTreeScanning;

    public string DiskTreeScanButtonText =>
        Localizer.Get(IsDiskTreeScanning ? "DiskTreeCancelScan" : "DiskTreeRescan");

    public string DiskTreeScanButtonGlyph => IsDiskTreeScanning ? "\uE71A" : "\uE72C";

    internal string DiskTreeScanProgressStatsText
    {
        get
        {
            var parts = new List<string>(3);
            if (_diskTreeScannedBytes > 0)
                parts.Add(ByteSize.Format(_diskTreeScannedBytes));
            if (_diskTreeScannedDirs > 0)
                parts.Add(string.Format(Localizer.Get("DiskTreeScanDirsStat"), _diskTreeScannedDirs));
            if (_diskTreeScanStartedTick > 0)
            {
                var elapsed = (Environment.TickCount64 - _diskTreeScanStartedTick) / 1000.0;
                if (elapsed >= 1)
                    parts.Add(FormatProgressElapsed(elapsed));
            }
            return string.Join(" · ", parts);
        }
    }

    internal string DiskTreeScanProgressDetailText =>
        _diskTreeScannedFiles > 0
            ? string.Format(Localizer.Get("DiskTreeScanProgressDetail"), _diskTreeScannedDirs, _diskTreeScannedFiles)
            : Localizer.Get("DiskTreeScanStartingDetail");

    partial void OnDiskSpaceSubViewChanged(DiskSpaceSubViewMode value)
    {
        if (value == DiskSpaceSubViewMode.Tree)
            EnsureDiskTreeReadyOnSwitch();
        else if (_diskSpaceGroupsDirty)
            RefreshDisplayedDiskSpaceGroups();
    }

    partial void OnHideSmallDiskTreeItemsChanged(bool value)
    {
        _diskTreeRowsDirty = true;
        if (DiskTreeIndex.HasIndex && IsDiskSpaceTreeMode)
            RefreshDiskTreeRows();
    }

    partial void OnSelectedDiskTreeTargetDriveChanged(DriveOption? value)
    {
        if (!_suppressTreeTargetDrivePersist && !_probe && value is not null)
            AppSettingsStore.SetDiskSpaceGroupTargetDrive(DiskTreeTargetDriveSettingKey, value.Root);
    }

    partial void OnSelectedDiskTreeRowChanged(DiskTreeRow? oldValue, DiskTreeRow? newValue)
    {
        if (oldValue is not null)
            oldValue.IsSelected = false;
        if (newValue is not null)
            newValue.IsSelected = true;
        RebuildDiskTreeBreadcrumbs(newValue?.FullPath ?? DiskTreeIndex.RootPath);
    }

    [RelayCommand]
    private void SelectDiskSpaceCleanupMode() => DiskSpaceSubView = DiskSpaceSubViewMode.Cleanup;

    [RelayCommand]
    private void SelectDiskSpaceTreeMode() => DiskSpaceSubView = DiskSpaceSubViewMode.Tree;

    internal Task OnSystemMftSnapshotCapturedAsync(NtfsVolumeSnapshot snapshot)
    {
        _lastSystemMftSnapshot = snapshot;
        if (IsDiskSpaceTreeMode && !IsDiskTreeScanning && !DiskTreeIndex.HasIndex)
            return LoadTreeFromSharedSnapshotAsync(snapshot);

        if (IsDiskSpaceTreeMode && !IsDiskTreeScanning
            && string.Equals(DiskTreeIndex.RootPath, snapshot.VolumeRoot, StringComparison.OrdinalIgnoreCase))
            return LoadTreeFromSharedSnapshotAsync(snapshot, preserveExpansion: true);

        return Task.CompletedTask;
    }

    private void EnsureDiskTreeReadyOnSwitch()
    {
        using var _total = Mcp.DiskSpaceTreeSwitchProbe.Measure("EnsureDiskTreeReadyOnSwitch");
        using (Mcp.DiskSpaceTreeSwitchProbe.Measure("EnsureDiskTreeQuickJumps"))
            EnsureDiskTreeQuickJumps();

        if (!_probe)
            _ = RefreshDiskTreeDrivesAsync();

        if (DiskTreeIndex.HasIndex)
        {
            if (_diskTreeRowsDirty || DiskTreeRows.Count == 0)
            {
                if (_cachedTreeGuardContext is null || _cachedTreeMapperContext is null)
                {
                    _ = RefreshDiskTreeViewAsync();
                }
                else
                {
                    using (Mcp.DiskSpaceTreeSwitchProbe.Measure("RefreshDiskTreeRows"))
                        RefreshDiskTreeRows();
                    UpdateDiskTreeSummaryCaption();
                }
            }
            return;
        }

        if (_lastSystemMftSnapshot is { } snapshot)
        {
            _ = LoadTreeFromSharedSnapshotAsync(snapshot);
            return;
        }

        if (!_probe && !SuppressTabScan && !IsDiskTreeScanning && !IsDiskSpaceScanning)
            _ = ScanDiskTreeAsync();
    }

    private async Task LoadTreeFromSharedSnapshotAsync(NtfsVolumeSnapshot snapshot, bool preserveExpansion = false)
    {
        var version = ++_diskTreeLoadVersion;
        var sysRoot = DiskSpaceItemManager.SystemDriveRoot;
        var hideSmall = HideSmallDiskTreeItems;
        var terms = IsSearchActive ? GetSearchTerms() : null;
        var selectedKey = preserveExpansion ? SelectedDiskTreeRow?.RowKey : null;
        var queueSnap = OperationQueue.SnapshotTreeOperations();
        var targetDrivesSnap = DiskTreeTargetDrives.ToList();

        if (!preserveExpansion)
            DiskTreeFlattener.ResetExpansion(snapshot.VolumeRoot);
        var expansion = DiskTreeFlattener.CaptureExpansionSnapshot();

        var prepared = await Task.Run(() =>
        {
            DiskTreeIndex.LoadFromMftSnapshot(snapshot, computeRelocatedCount: false);
            var summaries = DiskTreeIndex.GetRelocatedDirectories(sysRoot);
            var (entries, bytesMap) = BuildRelocatedEntries(summaries);
            var guardCtx = DiskPathGuardContext.CreateLive();
            var mapperCtx = RelocationPathMapperContext.CreateLive();
            var rows = DiskTreeFlattener.BuildRows(
                expansion,
                DiskTreeIndex,
                queueSnap,
                guardCtx,
                mapperCtx,
                hideSmall,
                terms,
                selectedKey,
                bytesMap,
                targetDrivesSnap
            );
            return (entries, bytesMap, guardCtx, mapperCtx, rows);
        });

        if (version != _diskTreeLoadVersion)
            return;

        using var _commit = Mcp.DiskSpaceTreeSwitchProbe.Measure("LoadTreeFromSharedSnapshot.CommitUi");
        _cachedTreeGuardContext = prepared.guardCtx;
        _cachedTreeMapperContext = prepared.mapperCtx;
        ApplyRelocatedEntries(prepared.entries, prepared.bytesMap);
        ApplyPreparedDiskTreeRows(prepared.rows, selectedKey);
        UpdateDiskTreeSummaryCaption();
        RebuildDiskTreeBreadcrumbs(SelectedDiskTreeRow?.FullPath ?? DiskTreeIndex.RootPath);
    }

    private async Task RefreshDiskTreeViewAsync(string? selectRowKeyOverride = null)
    {
        if (!DiskTreeIndex.HasIndex)
            return;

        var version = ++_diskTreeLoadVersion;
        var sysRoot = DiskSpaceItemManager.SystemDriveRoot;
        var hideSmall = HideSmallDiskTreeItems;
        var terms = IsSearchActive ? GetSearchTerms() : null;
        var targetSelectionKey = selectRowKeyOverride ?? SelectedDiskTreeRow?.RowKey;
        var queueSnap = OperationQueue.SnapshotTreeOperations();
        var targetDrivesSnap = DiskTreeTargetDrives.ToList();
        var expansion = DiskTreeFlattener.CaptureExpansionSnapshot();
        var existingGuard = _cachedTreeGuardContext;
        var existingMapper = _cachedTreeMapperContext;

        var prepared = await Task.Run(() =>
        {
            var summaries = DiskTreeIndex.GetRelocatedDirectories(sysRoot);
            var (entries, bytesMap) = BuildRelocatedEntries(summaries);
            var guardCtx = existingGuard ?? DiskPathGuardContext.CreateLive();
            var mapperCtx = existingMapper ?? RelocationPathMapperContext.CreateLive();
            var rows = DiskTreeFlattener.BuildRows(
                expansion,
                DiskTreeIndex,
                queueSnap,
                guardCtx,
                mapperCtx,
                hideSmall,
                terms,
                targetSelectionKey,
                bytesMap,
                targetDrivesSnap
            );
            return (entries, bytesMap, guardCtx, mapperCtx, rows);
        });

        if (version != _diskTreeLoadVersion)
            return;

        _cachedTreeGuardContext = prepared.guardCtx;
        _cachedTreeMapperContext = prepared.mapperCtx;
        ApplyRelocatedEntries(prepared.entries, prepared.bytesMap);
        ApplyPreparedDiskTreeRows(prepared.rows, targetSelectionKey);
        UpdateDiskTreeSummaryCaption();
    }

    internal void EnsureDiskTreeQuickJumps()
    {
        if (_diskTreeQuickJumpsInitialized && DiskTreeQuickJumpItems.Count > 0)
            return;
        _diskTreeQuickJumpsInitialized = true;

        var sysRoot = DiskSpaceItemManager.SystemDriveRoot;
        var userProfile = SafeDisplayPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Path.Join(sysRoot, "Users"));
        var appData = SafeDisplayPath(Path.Join(userProfile, "AppData"), Path.Join(userProfile, "AppData"));
        var programData = SafeDisplayPath(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Path.Join(sysRoot, "ProgramData"));
        var programFiles = SafeDisplayPath(
            Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Path.Join(sysRoot, "Program Files")
        );

        DiskTreeQuickJumpItems.Replace(
        [
            new DiskTreeQuickJumpItem("", sysRoot, "\uEDA2"),
            new DiskTreeQuickJumpItem("DiskTreeQuickJumpUser", userProfile, "\uE77B"),
            new DiskTreeQuickJumpItem("DiskTreeQuickJumpAppData", appData, "\uE8B7"),
            new DiskTreeQuickJumpItem("DiskTreeQuickJumpProgramData", programData, "\uE8F1"),
            new DiskTreeQuickJumpItem("DiskTreeQuickJumpProgramFiles", programFiles, "\uE74C"),
        ]);
    }

    private static string SafeDisplayPath(string? value, string fallback)
    {
        var candidate = string.IsNullOrWhiteSpace(value) ? fallback : value;
        try { return DirectoryJunction.NormalizeDisplayPath(candidate); }
        catch { return fallback; }
    }

    [RelayCommand]
    private Task RefreshAnalyzableDrives() => RefreshDiskTreeDrivesAsync();

    internal async Task RefreshDiskTreeDrivesAsync()
    {
        var version = ++_diskTreeDrivesRefreshVersion;
        var drives = await Task.Run(DiskSpaceItemManager.GetAnalyzableDrives);
        if (version != _diskTreeDrivesRefreshVersion)
            return;

        ApplyAnalyzableDrivesSnapshot(drives);
        if (_syntheticTreeTargetDrives is null)
            ApplyDiskTreeTargetDrivesSnapshot(DiskSpaceItemManager.ToTargetDrives(drives));
    }

    internal void RefreshAnalyzableDrivesCore()
    {
        var drives = DiskSpaceItemManager.GetAnalyzableDrives();
        ApplyAnalyzableDrivesSnapshot(drives);
    }

    internal void ApplyAnalyzableDrivesSnapshot(List<AnalyzableDriveOption> drives)
    {
        var sysRoot = DiskSpaceItemManager.SystemDriveRoot;
        foreach (var d in drives)
        {
            d.IsCurrentDrive = string.Equals(d.Root, sysRoot, StringComparison.OrdinalIgnoreCase);
            d.IsWindowOpen = !d.IsSystemDrive && _openAnalysisDriveRoots.Contains(d.Root);
        }

        if (!AreAnalyzableDrivesEquivalent(AnalyzableDrives, drives))
            AnalyzableDrives.Replace(drives);
        AnalyzableDrivesChanged?.Invoke();
    }

    private static bool AreAnalyzableDrivesEquivalent(
        IReadOnlyList<AnalyzableDriveOption> existing,
        IReadOnlyList<AnalyzableDriveOption> updated
    )
    {
        if (existing.Count != updated.Count)
            return false;
        for (var i = 0; i < existing.Count; i++)
        {
            var a = existing[i];
            var b = updated[i];
            if (!string.Equals(a.Root, b.Root, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(a.VolumeLabel, b.VolumeLabel, StringComparison.Ordinal)
                || a.DriveType != b.DriveType
                || !string.Equals(a.DriveFormat, b.DriveFormat, StringComparison.OrdinalIgnoreCase)
                || a.TotalBytes != b.TotalBytes
                || a.FreeBytes != b.FreeBytes
                || a.IsSystemDrive != b.IsSystemDrive
                || a.IsSsd != b.IsSsd
                || a.IsCurrentDrive != b.IsCurrentDrive
                || a.IsWindowOpen != b.IsWindowOpen)
            {
                return false;
            }
        }
        return true;
    }

    internal void SetOpenAnalysisWindowDrives(IEnumerable<string> openRoots)
    {
        _openAnalysisDriveRoots.Clear();
        foreach (var r in openRoots)
        {
            if (RelocationPathMapper.NormalizeDriveRoot(r) is { } normalized)
                _openAnalysisDriveRoots.Add(normalized);
        }

        foreach (var d in AnalyzableDrives)
            d.IsWindowOpen = !d.IsSystemDrive && _openAnalysisDriveRoots.Contains(d.Root);

        AnalyzableDrivesChanged?.Invoke();
    }

    internal List<AnalyzableDriveOption> SnapshotAnalyzableDrivesForWindow(string currentDriveRoot)
    {
        if (AnalyzableDrives.Count == 0)
            RefreshAnalyzableDrivesCore();
        return AnalyzableDrives
            .Select(d => d.CloneForWindow(currentDriveRoot, _openAnalysisDriveRoots))
            .ToList();
    }

    [RelayCommand]
    private void OpenAnalyzableDrive(string? driveRoot)
    {
        var normalized = RelocationPathMapper.NormalizeDriveRoot(driveRoot);
        if (string.IsNullOrEmpty(normalized))
            return;

        if (string.Equals(normalized, DiskSpaceItemManager.SystemDriveRoot, StringComparison.OrdinalIgnoreCase))
        {
            SelectedTabIndex = DiskSpaceTabIndex;
            DiskSpaceSubView = DiskSpaceSubViewMode.Tree;
            if (DiskTreeIndex.HasIndex)
                NavigateToDiskTreePathCore(DiskTreeIndex.RootPath, expandTarget: true);
            else if (!_probe && !SuppressTabScan && !IsDiskTreeScanning && !IsDiskSpaceScanning)
                _ = ScanDiskTreeAsync();
            return;
        }

        OpenDiskSpaceAnalysisDriveRequested?.Invoke(normalized);
    }

    internal void RefreshDiskTreeTargetDrives(IReadOnlyList<DriveOption>? overrideDrives = null)
    {
        if (overrideDrives is not null)
            _syntheticTreeTargetDrives = overrideDrives;
        var allDrives = overrideDrives ?? _syntheticTreeTargetDrives ?? DiskSpaceItemManager.GetTargetDrives();
        ApplyDiskTreeTargetDrivesSnapshot(allDrives);
    }

    internal void ApplyDiskTreeTargetDrivesSnapshot(IReadOnlyList<DriveOption> allDrives)
    {
        var hadTargets = DiskTreeTargetDrives.Count > 0;
        var nonSystem = allDrives
            .Where(d => !string.Equals(d.Root, DiskSpaceItemManager.SystemDriveRoot, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var previousRoot = SelectedDiskTreeTargetDrive?.Root
            ?? (_probe ? null : AppSettingsStore.GetDiskSpaceGroupTargetDrive(DiskTreeTargetDriveSettingKey));

        var drivesChanged = !AreTargetDrivesEquivalent(DiskTreeTargetDrives, nonSystem);

        _suppressTreeTargetDrivePersist = true;
        try
        {
            if (drivesChanged)
                DiskTreeTargetDrives.Replace(nonSystem);
            DriveOption? chosen = null;
            if (!string.IsNullOrWhiteSpace(previousRoot))
                chosen = DiskTreeTargetDrives.FirstOrDefault(d => string.Equals(d.Root, previousRoot, StringComparison.OrdinalIgnoreCase));
            chosen ??= DiskTreeTargetDrives.FirstOrDefault(d => d.IsSsd == true) ?? DiskTreeTargetDrives.FirstOrDefault();
            if (!ReferenceEquals(SelectedDiskTreeTargetDrive, chosen))
                SelectedDiskTreeTargetDrive = chosen;
        }
        finally
        {
            _suppressTreeTargetDrivePersist = false;
        }

        OnPropertyChanged(nameof(HasDiskTreeTargetDrives));

        var hasTargets = DiskTreeTargetDrives.Count > 0;
        if (hadTargets != hasTargets && DiskTreeIndex.HasIndex)
        {
            _diskTreeRowsDirty = true;
            if (IsDiskSpaceTreeMode && DiskTreeRows.Count > 0)
            {
                if (_cachedTreeGuardContext is null || _cachedTreeMapperContext is null)
                    _ = RefreshDiskTreeViewAsync();
                else
                    RefreshDiskTreeRows();
            }
        }
    }

    private static bool AreTargetDrivesEquivalent(
        IReadOnlyList<DriveOption> existing,
        IReadOnlyList<DriveOption> updated
    )
    {
        if (existing.Count != updated.Count)
            return false;
        for (var i = 0; i < existing.Count; i++)
        {
            var a = existing[i];
            var b = updated[i];
            if (!string.Equals(a.Root, b.Root, StringComparison.OrdinalIgnoreCase)
                || a.FreeBytes != b.FreeBytes
                || a.IsSsd != b.IsSsd)
            {
                return false;
            }
        }
        return true;
    }

    [RelayCommand]
    private Task ScanOrCancelDiskTree()
    {
        if (IsDiskTreeScanning)
        {
            _diskTreeScanCts?.Cancel();
            return Task.CompletedTask;
        }
        return ScanDiskTreeAsync();
    }

    internal Task ScanDiskTreeAsync(string? rootPath = null, bool forceWin32 = false)
    {
        if (_diskTreeScanTask is { IsCompleted: false } running)
            return running;

        _diskTreeScanTask = ScanDiskTreeCoreAsync(rootPath, forceWin32);
        return _diskTreeScanTask;
    }

    private async Task ScanDiskTreeCoreAsync(string? rootPath, bool forceWin32)
    {
        EnsureDiskTreeQuickJumps();
        var drivesTask = _probe ? Task.CompletedTask : RefreshDiskTreeDrivesAsync();

        _diskTreeScanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _diskTreeScanCts = cts;
        _diskTreeScanStartedTick = Environment.TickCount64;
        _diskTreeScannedDirs = 0;
        _diskTreeScannedFiles = 0;
        _diskTreeScannedBytes = 0;
        IsDiskTreeScanning = true;
        NotifyDiskSpaceProgressChangedImmediate();
        SetStatus("DiskTreeProgressScanningTitle");

        try
        {
            var progress = new Progress<DiskTreeScanProgress>(p =>
            {
                _diskTreeScannedDirs = p.ScannedDirectories;
                _diskTreeScannedFiles = p.ScannedFiles;
                _diskTreeScannedBytes = p.TotalBytes;
                NotifyDiskSpaceProgressChangedImmediate();
            });

            var usageTask = Task.Run(DiskSpaceItemManager.GetSystemDriveUsage);
            var result = await DiskTreeIndex.ScanAsync(rootPath, forceWin32, progress, cts.Token);
            if (DiskTreeIndex.CurrentMftSnapshot is { } snap
                && string.Equals(snap.VolumeRoot, DiskSpaceItemManager.SystemDriveRoot, StringComparison.OrdinalIgnoreCase))
            {
                _lastSystemMftSnapshot = snap;
            }

            await drivesTask;
            ApplySystemDriveUsage(await usageTask);

            var version = ++_diskTreeLoadVersion;
            var sysRoot = DiskSpaceItemManager.SystemDriveRoot;
            var hideSmall = HideSmallDiskTreeItems;
            var terms = IsSearchActive ? GetSearchTerms() : null;
            var queueSnap = OperationQueue.SnapshotTreeOperations();
            var targetDrivesSnap = DiskTreeTargetDrives.ToList();

            DiskTreeFlattener.ResetExpansion(result.RootPath);
            var expansion = DiskTreeFlattener.CaptureExpansionSnapshot();

            var prepared = await Task.Run(() =>
            {
                var summaries = DiskTreeIndex.GetRelocatedDirectories(sysRoot);
                var (entries, bytesMap) = BuildRelocatedEntries(summaries);
                var guardCtx = DiskPathGuardContext.CreateLive();
                var mapperCtx = RelocationPathMapperContext.CreateLive();
                var rows = DiskTreeFlattener.BuildRows(
                    expansion,
                    DiskTreeIndex,
                    queueSnap,
                    guardCtx,
                    mapperCtx,
                    hideSmall,
                    terms,
                    selectedRowKey: null,
                    bytesMap,
                    targetDrivesSnap
                );
                return (entries, bytesMap, guardCtx, mapperCtx, rows);
            }, cts.Token);

            if (version == _diskTreeLoadVersion)
            {
                _cachedTreeGuardContext = prepared.guardCtx;
                _cachedTreeMapperContext = prepared.mapperCtx;
                ApplyRelocatedEntries(prepared.entries, prepared.bytesMap);
                ApplyPreparedDiskTreeRows(prepared.rows, targetSelectionKey: null);
                UpdateDiskTreeSummaryCaption();
                RebuildDiskTreeBreadcrumbs(result.RootPath);
            }

            SetStatus("DiskTreeScanFinishedStatus",
                ByteSize.Format(result.IndexedBytes),
                result.TotalDirectories,
                result.TotalFiles);
        }
        catch (OperationCanceledException)
        {
            SetStatus("DiskTreeScanCancelledStatus");
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Disk tree scan failed");
            SetStatus("DiskTreeScanFailedStatus", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_diskTreeScanCts, cts))
                _diskTreeScanCts = null;
            cts.Dispose();
            _diskTreeScanStartedTick = 0;
            IsDiskTreeScanning = false;
            HasDiskTreeData = DiskTreeIndex.HasIndex;
            NotifyDiskSpaceProgressChangedImmediate();
        }
    }

    private void InvalidateTreeContextCaches()
    {
        _cachedTreeGuardContext = null;
        _cachedTreeMapperContext = null;
    }

    private (DiskPathGuardContext Guard, RelocationPathMapperContext Mapper) GetTreeContexts()
    {
        _cachedTreeGuardContext ??= DiskPathGuardContext.CreateLive();
        _cachedTreeMapperContext ??= RelocationPathMapperContext.CreateLive();
        return (_cachedTreeGuardContext, _cachedTreeMapperContext);
    }

    private static (List<DiskTreeRelocatedEntry> Entries, Dictionary<string, long> BytesMap) BuildRelocatedEntries(
        List<RelocatedDirectorySummary> summaries
    )
    {
        var entries = summaries
            .Where(s => s.LinkExists || s.IsManaged)
            .Select(s => new DiskTreeRelocatedEntry(s))
            .ToList();

        var bytesMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in summaries)
        {
            if (s.LastKnownBytes > 0)
                bytesMap[s.SourcePath] = s.LastKnownBytes;
        }
        return (entries, bytesMap);
    }

    private void ApplyRelocatedEntries(List<DiskTreeRelocatedEntry> entries, Dictionary<string, long> bytesMap)
    {
        _relocatedBytesMap = bytesMap;
        if (!AreRelocatedEntriesEquivalent(DiskTreeRelocatedEntries, entries))
            DiskTreeRelocatedEntries.Replace(entries);
        OnPropertyChanged(nameof(HasDiskTreeRelocatedEntries));
        OnPropertyChanged(nameof(HasNoDiskTreeRelocatedEntries));
        OnPropertyChanged(nameof(DiskTreeRelocatedCount));
    }

    private static bool AreRelocatedEntriesEquivalent(
        IReadOnlyList<DiskTreeRelocatedEntry> existing,
        IReadOnlyList<DiskTreeRelocatedEntry> updated
    )
    {
        if (existing.Count != updated.Count)
            return false;
        for (var i = 0; i < existing.Count; i++)
        {
            var a = existing[i];
            var b = updated[i];
            if (!string.Equals(a.SourcePath, b.SourcePath, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(a.TargetPath, b.TargetPath, StringComparison.OrdinalIgnoreCase)
                || a.LastKnownBytes != b.LastKnownBytes
                || a.LinkExists != b.LinkExists
                || a.TargetExists != b.TargetExists
                || a.IsManaged != b.IsManaged)
            {
                return false;
            }
        }
        return true;
    }

    internal void RefreshDiskTreeRelocatedEntries()
    {
        var summaries = DiskTreeIndex.GetRelocatedDirectories(DiskSpaceItemManager.SystemDriveRoot);
        var (entries, bytesMap) = BuildRelocatedEntries(summaries);
        ApplyRelocatedEntries(entries, bytesMap);
    }

    private void ApplyPreparedDiskTreeRows(List<DiskTreeRow> rows, string? targetSelectionKey)
    {
        _diskTreeRowsDirty = false;
        HasDiskTreeData = DiskTreeIndex.HasIndex;
        DiskTreeFlattener.ApplyRows(rows);
        RefreshDiskTreeQueueIndicators();

        var matchedSelection = !string.IsNullOrEmpty(targetSelectionKey)
            ? DiskTreeRows.FirstOrDefault(r => string.Equals(r.RowKey, targetSelectionKey, StringComparison.OrdinalIgnoreCase))
            : null;
        SelectedDiskTreeRow = matchedSelection ?? DiskTreeRows.FirstOrDefault();
        OnPropertyChanged(nameof(IsNoSearchResultsVisible));
    }

    internal void RefreshDiskTreeRows(string? selectRowKeyOverride = null)
    {
        if (!DiskTreeIndex.HasIndex)
        {
            if (DiskTreeRows.Count > 0)
                DiskTreeRows.Clear();
            _diskTreeRowsDirty = false;
            HasDiskTreeData = false;
            OnPropertyChanged(nameof(IsNoSearchResultsVisible));
            return;
        }

        _diskTreeRowsDirty = false;
        HasDiskTreeData = true;
        DiskPathGuardContext guardCtx;
        RelocationPathMapperContext mapperCtx;
        using (Mcp.DiskSpaceTreeSwitchProbe.Measure("GetTreeContexts"))
            (guardCtx, mapperCtx) = GetTreeContexts();
        var terms = IsSearchActive ? GetSearchTerms() : null;
        var targetSelectionKey = selectRowKeyOverride ?? SelectedDiskTreeRow?.RowKey;

        using (Mcp.DiskSpaceTreeSwitchProbe.Measure("DiskTreeFlattener.Rebuild"))
            DiskTreeFlattener.Rebuild(
                DiskTreeIndex,
                OperationQueue,
                guardCtx,
                mapperCtx,
                HideSmallDiskTreeItems,
                terms,
                targetSelectionKey,
                _relocatedBytesMap,
                DiskTreeTargetDrives
            );

        var matchedSelection = !string.IsNullOrEmpty(targetSelectionKey)
            ? DiskTreeRows.FirstOrDefault(r => string.Equals(r.RowKey, targetSelectionKey, StringComparison.OrdinalIgnoreCase))
            : null;
        SelectedDiskTreeRow = matchedSelection ?? DiskTreeRows.FirstOrDefault();
        OnPropertyChanged(nameof(IsNoSearchResultsVisible));
    }

    private void RefreshDiskTreeQueueIndicators()
    {
        if (DiskTreeRows.Count == 0)
            return;
        foreach (var row in DiskTreeRows)
        {
            if (row.IsBucketRow)
                continue;
            var (isRunning, isQueued) = OperationQueue.GetTreeOperationState(row.FullPath);
            row.IsRunningInQueue = isRunning;
            row.IsQueuedInQueue = isQueued;
        }
    }

    private void UpdateDiskTreeSummaryCaption()
    {
        if (!DiskTreeIndex.HasIndex || DiskTreeIndex.Root is not { } root)
        {
            DiskTreeSummaryCaption = "";
            return;
        }

        var engineText = DiskTreeIndex.Engine == DiskTreeScanEngine.NtfsMft
            ? Localizer.Get("DiskTreeEngineMft")
            : Localizer.Get("DiskTreeEngineWin32");
        var elapsedSec = DiskTreeIndex.LastScanMilliseconds / 1000.0;
        var elapsedText = elapsedSec < 1.0
            ? $"{DiskTreeIndex.LastScanMilliseconds} ms"
            : $"{elapsedSec:0.0} s";

        DiskTreeSummaryCaption = string.Format(
            Localizer.Get("DiskTreeSummaryCaption"),
            engineText,
            ByteSize.Format(root.SizeBytes),
            root.SubtreeDirCount,
            root.SubtreeFileCount,
            elapsedText
        );
    }

    private void RebuildDiskTreeBreadcrumbs(string? fullPath)
    {
        DiskTreeBreadcrumbs.Replace(
            DiskTreeBreadcrumbsBuilder.Build(fullPath, DiskSpaceItemManager.SystemDriveRoot));
    }

    [RelayCommand]
    private void SelectDiskTreeRow(DiskTreeRow? row)
    {
        if (row is not null)
            SelectedDiskTreeRow = row;
    }

    [RelayCommand]
    private Task ToggleDiskTreeRow(DiskTreeRow? row) =>
        row is null ? Task.CompletedTask : ToggleDiskTreeRowAsync(row);

    internal async Task ToggleDiskTreeRowAsync(DiskTreeRow row)
    {
        if (!row.CanExpand)
            return;

        SelectedDiskTreeRow = row;

        if (row.Kind == DiskTreeRowKind.DirectFilesBucket)
        {
            var expanding = !DiskTreeFlattener.IsBucketExpanded(row.FullPath);
            if (expanding && !DiskTreeIndex.IsDirectFilesLoaded(row.Node))
            {
                row.IsLoadingChildren = true;
                try
                {
                    await Task.Run(() => DiskTreeIndex.GetChildren(row.FullPath, includeDirectFiles: true));
                }
                finally
                {
                    row.IsLoadingChildren = false;
                }
            }
            DiskTreeFlattener.SetBucketExpanded(row.FullPath, expanding);
            RefreshDiskTreeRows(row.RowKey);
            return;
        }

        var nextExpanded = !DiskTreeFlattener.IsDirExpanded(row.FullPath);
        DiskTreeFlattener.SetDirExpanded(row.FullPath, nextExpanded);
        RefreshDiskTreeRows(row.RowKey);
    }

    [RelayCommand]
    private void CollapseAllDiskTree()
    {
        if (!DiskTreeIndex.HasIndex)
            return;
        DiskTreeFlattener.CollapseAll(DiskTreeIndex.RootPath);
        RefreshDiskTreeRows(DiskTreeIndex.RootPath);
        ScrollToDiskTreeRowRequested?.Invoke(0);
    }

    [RelayCommand]
    private void NavigateToDiskTreePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        NavigateToDiskTreePathCore(path, expandTarget: true);
    }

    internal bool NavigateToDiskTreePathCore(string path, bool expandTarget = true)
    {
        if (!DiskTreeIndex.HasIndex)
            return false;

        // Clear active search so the full ancestor path is navigable.
        if (IsSearchActive)
            SearchText = "";

        var node = DiskTreeIndex.FindNode(path);
        if (node is null)
            return false;

        DiskTreeFlattener.ExpandAncestorChain(node, expandSelf: expandTarget && !node.IsReparsePoint);
        RefreshDiskTreeRows(node.FullPath);

        var idx = IndexOfDiskTreeRow(node.FullPath);
        if (idx >= 0)
        {
            SelectedDiskTreeRow = DiskTreeRows[idx];
            ScrollToDiskTreeRowRequested?.Invoke(idx);
            return true;
        }
        return false;
    }

    internal int IndexOfDiskTreeRow(string rowKey)
    {
        for (var i = 0; i < DiskTreeRows.Count; i++)
        {
            if (string.Equals(DiskTreeRows[i].RowKey, rowKey, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    internal async Task<bool> HandleDiskTreeKeyNavigationAsync(string key)
    {
        if (DiskTreeRows.Count == 0)
            return false;

        var currentIndex = SelectedDiskTreeRow is not null ? IndexOfDiskTreeRow(SelectedDiskTreeRow.RowKey) : -1;
        switch (key)
        {
            case "Down":
            {
                var next = currentIndex < 0 ? 0 : Math.Min(DiskTreeRows.Count - 1, currentIndex + 1);
                SelectedDiskTreeRow = DiskTreeRows[next];
                ScrollToDiskTreeRowRequested?.Invoke(next);
                return true;
            }
            case "Up":
            {
                var prev = currentIndex <= 0 ? 0 : currentIndex - 1;
                SelectedDiskTreeRow = DiskTreeRows[prev];
                ScrollToDiskTreeRowRequested?.Invoke(prev);
                return true;
            }
            case "Right":
            {
                if (currentIndex < 0)
                    return false;
                var row = DiskTreeRows[currentIndex];
                if (row.CanExpand && !row.IsExpanded)
                {
                    await ToggleDiskTreeRowAsync(row);
                    return true;
                }
                if (row.IsExpanded && currentIndex + 1 < DiskTreeRows.Count && DiskTreeRows[currentIndex + 1].Depth > row.Depth)
                {
                    SelectedDiskTreeRow = DiskTreeRows[currentIndex + 1];
                    ScrollToDiskTreeRowRequested?.Invoke(currentIndex + 1);
                    return true;
                }
                return false;
            }
            case "Left":
            {
                if (currentIndex < 0)
                    return false;
                var row = DiskTreeRows[currentIndex];
                if (row.CanExpand && row.IsExpanded)
                {
                    await ToggleDiskTreeRowAsync(row);
                    return true;
                }
                if (!string.IsNullOrEmpty(row.ParentRowKey))
                {
                    var parentIdx = IndexOfDiskTreeRow(row.ParentRowKey);
                    if (parentIdx >= 0)
                    {
                        SelectedDiskTreeRow = DiskTreeRows[parentIdx];
                        ScrollToDiskTreeRowRequested?.Invoke(parentIdx);
                        return true;
                    }
                }
                return false;
            }
            case "Enter" or "Space":
            {
                if (currentIndex < 0)
                    return false;
                var row = DiskTreeRows[currentIndex];
                if (row.CanExpand)
                {
                    await ToggleDiskTreeRowAsync(row);
                    return true;
                }
                return false;
            }
            default:
                return false;
        }
    }

    // ---------- Interactive Actions (Relocate / Retarget / Restore / Delete / More Menu) ----------

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RelocateDiskTreeRow(DiskTreeRow? row) =>
        row is null || !row.CanRelocate ? Task.CompletedTask : ShowRelocateOrRestoreDialogAsync(row.FullPath, DiskPathAction.Relocate);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RetargetDiskTreeRow(DiskTreeRow? row) =>
        row is null || !row.CanRetarget ? Task.CompletedTask : ShowRelocateOrRestoreDialogAsync(row.FullPath, DiskPathAction.Relocate);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RestoreDiskTreeRow(DiskTreeRow? row) =>
        row is null || !row.CanRestore ? Task.CompletedTask : ShowRelocateOrRestoreDialogAsync(row.FullPath, DiskPathAction.Restore);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RestoreRelocatedEntry(DiskTreeRelocatedEntry? entry) =>
        entry is null || !entry.CanRestore ? Task.CompletedTask : ShowRelocateOrRestoreDialogAsync(entry.SourcePath, DiskPathAction.Restore);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task DeleteDiskTreeRow(DiskTreeRow? row) =>
        row is null || !row.CanDelete ? Task.CompletedTask : ShowDeleteDialogAsync(row);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RescanDiskTreeRow(DiskTreeRow? row)
    {
        if (row is null || !row.CanRescanSubtree || IsDiskTreeScanning)
            return;

        SetStatus("DiskTreeRescanningFolder", row.DisplayName);
        try
        {
            await Task.Run(() => DiskTreeIndex.RefreshSubtree(row.FullPath));
            InvalidateTreeContextCaches();
            RefreshSystemDriveUsage();
            RefreshDiskTreeRelocatedEntries();
            RefreshDiskTreeRows(row.RowKey);
            UpdateDiskTreeSummaryCaption();
            SetStatus("DiskTreeRescanFolderFinished", row.DisplayName);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Subtree rescan failed for {row.FullPath}");
            SetStatus("DiskTreeScanFailedStatus", ex.Message);
        }
    }

    [RelayCommand]
    private void JumpToParentDiskTreeRow(DiskTreeRow? row)
    {
        if (row is not null)
            JumpToParentDiskTreeRowCore(row);
    }

    internal bool JumpToParentDiskTreeRowCore(DiskTreeRow row)
    {
        if (row.IsRoot)
            return false;

        var targetKey = row.IsFileRow
            ? (row.Node.Parent?.FullPath ?? row.ParentRowKey)
            : row.ParentRowKey;

        if (string.IsNullOrEmpty(targetKey))
            return false;

        var parentIdx = IndexOfDiskTreeRow(targetKey);
        if (parentIdx >= 0)
        {
            SelectedDiskTreeRow = DiskTreeRows[parentIdx];
            ScrollToDiskTreeRowRequested?.Invoke(parentIdx);
            return true;
        }

        return NavigateToDiskTreePathCore(targetKey, expandTarget: false);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task JumpToDedicatedDiskTreeRow(DiskTreeRow? row) =>
        row is null || !row.HasDedicatedMigrator || string.IsNullOrWhiteSpace(row.DedicatedItemNameKey)
            ? Task.CompletedTask
            : JumpToDedicatedMigratorAsync(row.DedicatedItemNameKey);

    [RelayCommand]
    private void OpenDiskTreePathInExplorer(DiskTreeRow? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.FullPath))
            return;

        OpenPathInExplorer(row.FullPath, selectItem: row.IsFileRow);
    }

    [RelayCommand]
    private void OpenDiskTreeTargetInExplorer(DiskTreeRow? row)
    {
        if (row is null || !row.HasRelocatedTarget)
            return;

        OpenPathInExplorer(row.ReparseTarget, selectItem: false);
    }

    [RelayCommand]
    private Task CopyDiskTreePath(DiskTreeRow? row) =>
        row is null ? Task.CompletedTask : CopyTextPathAsync(row.FullPath);

    [RelayCommand]
    private Task CopyDiskTreeTargetPath(DiskTreeRow? row) =>
        row is null || !row.HasRelocatedTarget ? Task.CompletedTask : CopyTextPathAsync(row.ReparseTarget);

    [RelayCommand]
    private void LocateRelocatedEntryInTree(DiskTreeRelocatedEntry? entry)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.SourcePath))
            return;

        NavigateToDiskTreePathCore(entry.SourcePath, expandTarget: false);
    }

    [RelayCommand]
    private void OpenRelocatedEntryTargetInExplorer(DiskTreeRelocatedEntry? entry)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.TargetPath))
            return;

        OpenPathInExplorer(entry.TargetPath, selectItem: false);
    }

    [RelayCommand]
    private void OpenRelocatedEntrySourceInExplorer(DiskTreeRelocatedEntry? entry)
    {
        if (entry is null || string.IsNullOrWhiteSpace(entry.SourcePath))
            return;

        OpenPathInExplorer(entry.SourcePath, selectItem: false);
    }

    [RelayCommand]
    private Task CopyRelocatedEntryTargetPath(DiskTreeRelocatedEntry? entry) =>
        entry is null ? Task.CompletedTask : CopyTextPathAsync(entry.TargetPath);

    internal static string BuildExplorerArguments(string path, bool selectItem) =>
        DiskTreeExplorerHelper.BuildExplorerArguments(path, selectItem);

    private static void OpenPathInExplorer(string? path, bool selectItem) =>
        DiskTreeExplorerHelper.OpenPathInExplorer(path, selectItem);

    private async Task CopyTextPathAsync(string? path)
    {
        if (await DiskTreeExplorerHelper.CopyTextPathAsync(path))
            SetStatus("DiskTreePathCopied", path!);
    }

    [RelayCommand]
    private void AskAiForDiskTreeRow(DiskTreeRow? row)
    {
        if (row is not null)
            AskAiForDiskTreeRowRequested?.Invoke(row);
    }

    private Task ShowRelocateOrRestoreDialogAsync(string path, DiskPathAction action)
    {
        RefreshDiskTreeTargetDrives();
        return ShowRelocateOrRestoreDialogForTreeAsync(
            path,
            action,
            DiskTreeIndex,
            DiskSpaceItemManager.SystemDriveRoot,
            DiskTreeTargetDrives.ToList(),
            SelectedDiskTreeTargetDrive?.Root,
            dialogOwner: null,
            onJumpToDedicated: JumpToDedicatedMigratorAsync,
            reportError: err => SetStatus("DiskTreeOperationFailedStatus", err)
        );
    }

    internal async Task ShowRelocateOrRestoreDialogForTreeAsync(
        string path,
        DiskPathAction action,
        DiskTreeIndexService treeIndex,
        string sourceDriveRoot,
        IReadOnlyList<DriveOption> availableDrives,
        string? preferredTargetDriveRoot,
        Window? dialogOwner,
        Func<string, Task> onJumpToDedicated,
        Action<string> reportError
    )
    {
        var sourceRoot = RelocationPathMapper.NormalizeDriveRoot(Path.GetPathRoot(path)) ?? sourceDriveRoot;
        var initialDrive = action == DiskPathAction.Restore
            ? sourceRoot
            : preferredTargetDriveRoot ?? availableDrives.FirstOrDefault()?.Root;

        DiskTreeOperationPlan plan;
        List<DriveOption> selectableDrives;
        using (BeginTemporaryStatus("DiskTreePlanningOperation"))
        {
            plan = await Task.Run(() =>
                DirectoryJunctionRelocator.Plan(
                    path,
                    action,
                    initialDrive,
                    JunctionDeleteMode.Unspecified,
                    checkLocks: true,
                    treeIndex: treeIndex.HasIndex ? treeIndex : null
                )
            );

            // If retargeting a relocated junction, filter out the drive it currently resides on.
            selectableDrives = plan.IsSourceJunction && !string.IsNullOrWhiteSpace(plan.CurrentJunctionTarget)
                ? availableDrives.Where(d => !d.IsSameDrive(plan.CurrentJunctionTarget)).ToList()
                : availableDrives.ToList();

            if (action == DiskPathAction.Relocate && plan.IsSourceJunction && selectableDrives.Count > 0
                && (string.IsNullOrWhiteSpace(initialDrive) || !selectableDrives.Any(d => string.Equals(d.Root, initialDrive, StringComparison.OrdinalIgnoreCase))))
            {
                initialDrive = selectableDrives[0].Root;
                plan = await Task.Run(() =>
                    DirectoryJunctionRelocator.Plan(
                        path,
                        action,
                        initialDrive,
                        JunctionDeleteMode.Unspecified,
                        checkLocks: true,
                        treeIndex: treeIndex.HasIndex ? treeIndex : null
                    )
                );
            }
        }

        var dialogVm = new DiskTreeRelocateConfirmViewModel(
            plan,
            selectableDrives,
            driveRoot => DirectoryJunctionRelocator.Plan(
                path,
                action,
                driveRoot,
                JunctionDeleteMode.Unspecified,
                checkLocks: false,
                treeIndex: treeIndex.HasIndex ? treeIndex : null
            )
        );

        var dialog = new DiskTreeRelocateConfirmWindow(dialogVm);
        var result = await ShowTreeConfirmDialogAsync<DiskTreeRelocateDialogResult>(dialog, dialogOwner);
        if (result == DiskTreeRelocateDialogResult.JumpToDedicated
            && !string.IsNullOrWhiteSpace(dialogVm.DedicatedItemNameKey))
        {
            await onJumpToDedicated(dialogVm.DedicatedItemNameKey);
            return;
        }

        if (result != DiskTreeRelocateDialogResult.Confirmed)
            return;

        var chosenDrive = action == DiskPathAction.Restore
            ? sourceRoot
            : dialogVm.SelectedDrive?.Root ?? initialDrive;

        var outcome = await ExecuteDiskTreeActionAsync(
            path,
            action,
            targetDrive: chosenDrive,
            confirmHighRisk: true,
            allowJunctionForDedicated: dialogVm.AllowJunctionFallbackChecked,
            targetTreeIndex: treeIndex,
            showCompletionNotice: true
        );

        if (!outcome.Succeeded && !outcome.Cancelled && !string.IsNullOrWhiteSpace(outcome.Error))
            reportError(outcome.Error);
    }

    private Task ShowDeleteDialogAsync(DiskTreeRow row) =>
        ShowDeleteDialogForTreeAsync(
            row,
            DiskTreeIndex,
            dialogOwner: null,
            reportError: err => SetStatus("DiskTreeOperationFailedStatus", err)
        );

    internal async Task ShowDeleteDialogForTreeAsync(
        DiskTreeRow row,
        DiskTreeIndexService treeIndex,
        Window? dialogOwner,
        Action<string> reportError
    )
    {
        DiskTreeOperationPlan plan;
        long targetBytes = row.RelocatedKnownBytes ?? 0;
        using (BeginTemporaryStatus("DiskTreePlanningOperation"))
        {
            var initialMode = row.IsRelocatedJunction ? JunctionDeleteMode.LinkOnly : JunctionDeleteMode.Unspecified;
            plan = await Task.Run(() =>
                DirectoryJunctionRelocator.Plan(
                    row.FullPath,
                    DiskPathAction.Delete,
                    targetDrive: null,
                    deleteMode: initialMode,
                    checkLocks: true,
                    treeIndex: treeIndex.HasIndex ? treeIndex : null
                )
            );

            if (plan.IsSourceJunction && targetBytes <= 0 && !string.IsNullOrWhiteSpace(plan.CurrentJunctionTarget))
            {
                var linkAndTargetPlan = await Task.Run(() =>
                    DirectoryJunctionRelocator.Plan(
                        row.FullPath,
                        DiskPathAction.Delete,
                        targetDrive: null,
                        deleteMode: JunctionDeleteMode.LinkAndTarget,
                        checkLocks: false,
                        treeIndex: null
                    )
                );
                targetBytes = linkAndTargetPlan.RequiredBytes;
            }
        }

        var dialogVm = new DiskTreeDeleteConfirmViewModel(
            plan,
            isDirectory: row.IsDirectoryRow,
            fileCount: row.FileCount,
            dirCount: row.DirCount,
            junctionTargetBytes: targetBytes
        );

        var dialog = new DiskTreeDeleteConfirmWindow(dialogVm);
        var confirmed = await ShowTreeConfirmDialogAsync<bool>(dialog, dialogOwner);
        if (!confirmed)
            return;

        var mode = plan.IsSourceJunction ? dialogVm.SelectedJunctionDeleteMode : JunctionDeleteMode.Unspecified;
        var outcome = await ExecuteDiskTreeActionAsync(
            row.FullPath,
            DiskPathAction.Delete,
            junctionDeleteMode: mode,
            confirmHighRisk: true,
            targetTreeIndex: treeIndex
        );

        if (!outcome.Succeeded && !outcome.Cancelled && !string.IsNullOrWhiteSpace(outcome.Error))
            reportError(outcome.Error);
    }

    private static async Task<TResult> ShowTreeConfirmDialogAsync<TResult>(Window dialog, Window? preferredOwner = null)
    {
        var owner = preferredOwner
            ?? (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
                ?.MainWindow;
        if (owner is { IsVisible: true })
            return await dialog.ShowDialog<TResult>(owner);

        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.Topmost = true;
        var closed = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Closed += (_, _) =>
        {
            if (dialog is DiskTreeRelocateConfirmWindow reloc && default(TResult) is DiskTreeRelocateDialogResult)
                closed.TrySetResult((TResult)(object)reloc.Result);
            else if (dialog is DiskTreeDeleteConfirmWindow del && default(TResult) is bool)
                closed.TrySetResult((TResult)(object)del.Confirmed);
            else
                closed.TrySetResult(default!);
        };
        dialog.Show();
        return await closed.Task;
    }

    internal async Task JumpToDedicatedMigratorAsync(string itemNameKey)
    {
        EnsureDiskSpaceItems();
        if (IsSearchActive)
            SearchText = "";
        SelectedTabIndex = DiskSpaceTabIndex;
        DiskSpaceSubView = DiskSpaceSubViewMode.Cleanup;

        var item = AllRegisteredDiskSpaceItems.FirstOrDefault(i =>
            string.Equals(i.NameKey, itemNameKey, StringComparison.OrdinalIgnoreCase));
        if (item is null && !_probe && !DiskSpaceScannedOnce && !IsDiskSpaceBusy)
        {
            await ScanDiskSpaceAsync();
            item = AllRegisteredDiskSpaceItems.FirstOrDefault(i =>
                string.Equals(i.NameKey, itemNameKey, StringComparison.OrdinalIgnoreCase));
        }

        if (item is not null)
        {
            var backingGroup = AllDiskSpaceGroups.FirstOrDefault(g => g.Items.Contains(item));
            if (backingGroup is not null)
                backingGroup.IsExpanded = true;
            var displayedGroup = DiskSpaceGroups.FirstOrDefault(g => g.Items.Contains(item));
            if (displayedGroup is not null)
                displayedGroup.IsExpanded = true;

            HighlightDiskSpaceItem(item);
            ScrollToDiskSpaceItemRequested?.Invoke(item);
        }
    }

    internal void HighlightDiskSpaceItem(DiskSpaceItem item)
    {
        if (_highlightedDiskSpaceItem is not null && !ReferenceEquals(_highlightedDiskSpaceItem, item))
            _highlightedDiskSpaceItem.IsLocatedHighlight = false;
        _highlightedDiskSpaceItem = item;
        item.IsLocatedHighlight = true;
        var version = ++_highlightVersion;
        _ = ClearDiskSpaceItemHighlightLaterAsync(item, version);
    }

    internal void ClearDiskSpaceItemHighlight()
    {
        _highlightVersion++;
        if (_highlightedDiskSpaceItem is not null)
        {
            _highlightedDiskSpaceItem.IsLocatedHighlight = false;
            _highlightedDiskSpaceItem = null;
        }
    }

    private async Task ClearDiskSpaceItemHighlightLaterAsync(DiskSpaceItem item, int version)
    {
        await Task.Delay(2500);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (version != _highlightVersion)
                return;
            item.IsLocatedHighlight = false;
            if (ReferenceEquals(_highlightedDiskSpaceItem, item))
                _highlightedDiskSpaceItem = null;
        });
    }

    private async Task OnDiskTreeMutationCompletedAsync(DiskTreeActionOutcome? outcome, DiskTreeIndexService mutatedIndex)
    {
        InvalidateTreeContextCaches();
        RefreshSystemDriveUsage();
        RefreshAnalyzableDrivesCore();
        RefreshDiskTreeTargetDrives();

        var isMainTree = ReferenceEquals(mutatedIndex, DiskTreeIndex);
        var touchesSystemDrive = outcome is { Succeeded: true }
            && (DiskSpaceItemManager.IsOnSystemDrive(outcome.SourcePath)
                || DiskSpaceItemManager.IsOnSystemDrive(outcome.TargetPath));

        if (!isMainTree && touchesSystemDrive && DiskTreeIndex.HasIndex && outcome is { Succeeded: true })
        {
            if (DiskSpaceItemManager.IsOnSystemDrive(outcome.TargetPath) && !string.IsNullOrWhiteSpace(outcome.TargetPath))
                await Task.Run(() => DiskTreeIndex.RefreshSubtree(outcome.TargetPath));
            if (DiskSpaceItemManager.IsOnSystemDrive(outcome.SourcePath) && !string.IsNullOrWhiteSpace(outcome.SourcePath))
                await Task.Run(() => DiskTreeIndex.RefreshSubtree(outcome.SourcePath));
        }

        if (isMainTree || touchesSystemDrive)
        {
            RefreshDiskTreeRelocatedEntries();
            if (DiskTreeIndex.HasIndex)
            {
                RefreshDiskTreeRows();
                UpdateDiskTreeSummaryCaption();
            }
        }

        RefreshDiskSpaceGroupTargetDrives();
        UpdateDiskSpaceSummary();
        DiskTreeMutationCompleted?.Invoke(outcome, mutatedIndex);

        // Refresh any matching relocation item in the Cleanup & Migration view asynchronously
        // so both sub-views stay consistent without rescanning the entire drive.
        if (outcome is { Succeeded: true })
            _ = RefreshAffectedDiskSpaceItemsAsync(outcome.SourcePath);
    }

    private async Task RefreshAffectedDiskSpaceItemsAsync(string mutatedPath)
    {
        if (string.IsNullOrWhiteSpace(mutatedPath))
            return;

        foreach (var reloc in AllRegisteredDiskSpaceItems.OfType<DiskSpaceRelocationItem>().ToList())
        {
            if (reloc.IsBusy)
                continue;
            if (DiskSpaceOperationQueue.PathsOverlap(mutatedPath, reloc.CurrentLocation)
                || DiskSpaceOperationQueue.PathsOverlap(mutatedPath, reloc.DefaultLocationText))
            {
                await reloc.RefreshAsync();
            }
        }
    }

    private void NotifyDiskTreeLanguageChanged()
    {
        OnPropertyChanged(nameof(DiskTreeScanButtonText));
        if (AnalyzableDrives.Count > 0)
            _ = RefreshDiskTreeDrivesAsync();
        // Rebuild quick jumps & rows so localized labels refresh cleanly.
        if (_diskTreeQuickJumpsInitialized)
        {
            _diskTreeQuickJumpsInitialized = false;
            EnsureDiskTreeQuickJumps();
        }
        if (DiskTreeIndex.HasIndex)
        {
            _diskTreeRowsDirty = true;
            if (IsDiskSpaceTreeMode)
            {
                RefreshDiskTreeRelocatedEntries();
                RefreshDiskTreeRows();
                UpdateDiskTreeSummaryCaption();
            }
        }
    }
}
