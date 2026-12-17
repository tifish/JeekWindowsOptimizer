using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer.Views;

/// <summary>
///     Independent Space Analysis ViewModel for a non-system drive window (e.g. D:, E:, removable drives).
///     Owns its own <see cref="DiskTreeIndexService" />, <see cref="DiskTreeFlattener" />, scan cancellation,
///     search filter, selection, and status bar so multiple drive windows operate independently without
///     interfering with the main window's system-drive analysis.
/// </summary>
internal sealed partial class DiskSpaceAnalysisViewModel : ObservableObject, IDiskTreeCommandHost, IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger<DiskSpaceAnalysisViewModel>();
    private static readonly char[] SearchTermSeparators = [' ', '\t', '\r', '\n'];
    private const int MaxTopFolderQuickJumps = 5;

    private readonly MainViewModel _mainVm;
    private readonly Func<Window?> _getOwnerWindow;
    private readonly bool _probe;

    private AnalyzableDriveOption _driveInfo;
    private CancellationTokenSource? _scanCts;
    private Task? _scanTask;
    private long _scanStartedTick;
    private int _scannedDirs;
    private int _scannedFiles;
    private long _scannedBytes;
    private DiskPathGuardContext? _cachedGuardContext;
    private RelocationPathMapperContext? _cachedMapperContext;
    private Dictionary<string, long> _relocatedBytesMap = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<DriveOption>? _syntheticTargetDrives;
    private DiskSpaceItem? _trackedQueueItem;
    private bool _disposed;

    public string DriveRoot { get; }
    public string DriveLetter { get; }
    public bool SupportsRelocation => _driveInfo.SupportsRelocation;
    public string DriveIconGlyph => _driveInfo.IconGlyph;

    internal DiskTreeIndexService DiskTreeIndex { get; } = new();
    internal DiskTreeFlattener DiskTreeFlattener { get; } = new();

    public FastObservableCollection<DiskTreeRow> DiskTreeRows => DiskTreeFlattener.Rows;
    public FastObservableCollection<DiskTreeQuickJumpItem> DiskTreeQuickJumpItems { get; } = [];
    public FastObservableCollection<DiskTreeBreadcrumbItem> DiskTreeBreadcrumbs { get; } = [];
    public FastObservableCollection<DiskTreeRelocatedEntry> DiskTreeRelocatedEntries { get; } = [];
    public FastObservableCollection<DriveOption> DiskTreeTargetDrives { get; } = [];
    public FastObservableCollection<AnalyzableDriveOption> AnalyzableDrives { get; } = [];

    internal event Action<int>? ScrollToDiskTreeRowRequested;
    internal event Action<DiskTreeRow>? AskAiForDiskTreeRowRequested;
    internal event Action<string>? OpenDriveRequested;
    internal event Action<string>? JumpToDedicatedMigratorRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DiskTreeScanButtonText))]
    [NotifyPropertyChangedFor(nameof(DiskTreeScanButtonGlyph))]
    [NotifyPropertyChangedFor(nameof(HasDiskTreeEmptyPlaceholder))]
    [NotifyPropertyChangedFor(nameof(IsProgressVisible))]
    [NotifyPropertyChangedFor(nameof(ProgressTitle))]
    [NotifyPropertyChangedFor(nameof(ProgressStatsText))]
    [NotifyPropertyChangedFor(nameof(ProgressDetailText))]
    [NotifyPropertyChangedFor(nameof(HasDeterminateProgress))]
    [NotifyPropertyChangedFor(nameof(ProgressPercent))]
    [NotifyPropertyChangedFor(nameof(IsProgressIndeterminate))]
    public partial bool IsDiskTreeScanning { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiskTreeEmptyPlaceholder))]
    [NotifyPropertyChangedFor(nameof(IsNoSearchResultsVisible))]
    public partial bool HasDiskTreeData { get; private set; }

    [ObservableProperty]
    public partial bool HideSmallDiskTreeItems { get; set; }

    [ObservableProperty]
    public partial DriveOption? SelectedDiskTreeTargetDrive { get; set; }

    [ObservableProperty]
    public partial DiskTreeRow? SelectedDiskTreeRow { get; set; }

    [ObservableProperty]
    public partial string DiskTreeSummaryCaption { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchActive))]
    [NotifyPropertyChangedFor(nameof(IsNoSearchResultsVisible))]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    public partial string StatusText { get; private set; } = "";

    [ObservableProperty]
    public partial string DriveUsageText { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DriveUsedPercentText))]
    [NotifyPropertyChangedFor(nameof(IsDriveUsageHigh))]
    [NotifyPropertyChangedFor(nameof(IsDriveUsageCritical))]
    public partial double DriveUsedPercent { get; private set; }

    public string WindowTitle =>
        string.Format(Localizer.Get("DiskTreeDriveWindowTitle"), DriveLetter);

    public string DriveSubtitleText => _driveInfo.SubtitleText;

    public string DriveUsedPercentText =>
        string.Format(Localizer.Get("DiskSpaceUsedPercent"), DriveUsedPercent);

    public bool IsDriveUsageHigh => DriveUsedPercent is >= 80 and < 90;
    public bool IsDriveUsageCritical => DriveUsedPercent >= 90;

    public string EmptyPromptText =>
        string.Format(Localizer.Get("DiskTreeEmptyPromptDrive"), DriveLetter);

    public string StartScanButtonText =>
        string.Format(Localizer.Get("DiskTreeStartScanDrive"), DriveLetter);

    public string SearchPlaceholderText =>
        string.Format(Localizer.Get("DiskTreeSearchPlaceholder"), DriveLetter);

    public string RestoreButtonText =>
        DiskSpaceItemManager.FormatWithDrive(Localizer.Get("DiskTreeRestoreToDrive"), DriveLetter);

    public bool IsSearchActive => !string.IsNullOrWhiteSpace(SearchText);
    public bool IsNoSearchResultsVisible => HasDiskTreeData && DiskTreeRows.Count == 0 && IsSearchActive;
    public bool HasDiskTreeTargetDrives => SupportsRelocation && DiskTreeTargetDrives.Count > 0;
    public bool HasDiskTreeRelocatedEntries => DiskTreeRelocatedEntries.Count > 0;
    public bool HasNoDiskTreeRelocatedEntries => DiskTreeRelocatedEntries.Count == 0;
    public int DiskTreeRelocatedCount => DiskTreeRelocatedEntries.Count;
    public bool HasDiskTreeEmptyPlaceholder => !HasDiskTreeData && !IsDiskTreeScanning;

    public string DiskTreeScanButtonText =>
        Localizer.Get(IsDiskTreeScanning ? "DiskTreeCancelScan" : "DiskTreeRescan");

    public string DiskTreeScanButtonGlyph => IsDiskTreeScanning ? "\uE71A" : "\uE72C";

    private DiskTreeOperationItem? ActiveDriveOperation =>
        _mainVm.OperationQueue.IsRunning
        && _mainVm.OperationQueue.CurrentItem is DiskTreeOperationItem op
        && IsPathOnThisDrive(op.SourcePath, op.TargetPath)
            ? op
            : null;

    public bool IsProgressVisible => IsDiskTreeScanning || ActiveDriveOperation is not null;

    public string ProgressTitle
    {
        get
        {
            if (IsDiskTreeScanning)
                return string.Format(Localizer.Get("DiskTreeProgressScanningDriveTitle"), DriveLetter);
            if (ActiveDriveOperation is { } op)
            {
                var leaf = Path.GetFileName(op.SourcePath);
                if (string.IsNullOrEmpty(leaf))
                    leaf = op.SourcePath;
                return op.Action switch
                {
                    DiskPathAction.Relocate => string.Format(Localizer.Get("DiskSpaceProgressMovingTitle"), leaf),
                    DiskPathAction.Restore => string.Format(Localizer.Get("DiskSpaceProgressRestoringTitle"), leaf),
                    _ => string.Format(Localizer.Get("DiskTreeProgressDeletingTitle"), leaf),
                };
            }
            return "";
        }
    }

    public string ProgressStatsText
    {
        get
        {
            if (IsDiskTreeScanning)
            {
                var parts = new List<string>(3);
                if (_scannedBytes > 0)
                    parts.Add(ByteSize.Format(_scannedBytes));
                if (_scannedDirs > 0)
                    parts.Add(string.Format(Localizer.Get("DiskTreeScanDirsStat"), _scannedDirs));
                if (_scanStartedTick > 0)
                {
                    var elapsed = (Environment.TickCount64 - _scanStartedTick) / 1000.0;
                    if (elapsed >= 1)
                        parts.Add(FormatElapsed(elapsed));
                }
                return string.Join(" · ", parts);
            }
            if (ActiveDriveOperation is { HasDeterminateProgress: true } op)
                return $"{op.ProgressPercent:0}%";
            return "";
        }
    }

    public string ProgressDetailText
    {
        get
        {
            if (IsDiskTreeScanning)
            {
                return _scannedFiles > 0
                    ? string.Format(Localizer.Get("DiskTreeScanProgressDetail"), _scannedDirs, _scannedFiles)
                    : Localizer.Get("DiskTreeScanStartingDetail");
            }
            if (ActiveDriveOperation is { } op)
                return op.ProgressText;
            return "";
        }
    }

    public bool HasDeterminateProgress =>
        !IsDiskTreeScanning && ActiveDriveOperation is { HasDeterminateProgress: true };

    public double ProgressPercent =>
        HasDeterminateProgress && ActiveDriveOperation is { } op
            ? Math.Clamp(op.ProgressPercent, 0, 100)
            : 0;

    public bool IsProgressIndeterminate => IsProgressVisible && !HasDeterminateProgress;

    public DiskSpaceAnalysisViewModel(
        MainViewModel mainVm,
        AnalyzableDriveOption initialDrive,
        Func<Window?> getOwnerWindow,
        bool probe = false
    )
    {
        _mainVm = mainVm;
        _driveInfo = initialDrive;
        _getOwnerWindow = getOwnerWindow;
        _probe = probe;

        DriveRoot = initialDrive.Root;
        DriveLetter = initialDrive.BareLetter;

        RefreshDriveUsage(initialDrive);
        RefreshAnalyzableDrivesFromMain();
        RefreshTargetDrives();
        RebuildQuickJumps();
        RebuildBreadcrumbs(DriveRoot);

        _mainVm.OperationQueue.Changed += OnOperationQueueChanged;
        _mainVm.DiskTreeMutationCompleted += OnAnyDiskTreeMutationCompleted;
        _mainVm.AnalyzableDrivesChanged += OnAnalyzableDrivesChanged;
        Localizer.LanguageChanged += OnLanguageChanged;
    }

    partial void OnHideSmallDiskTreeItemsChanged(bool value)
    {
        if (DiskTreeIndex.HasIndex)
            RefreshDiskTreeRows();
    }

    partial void OnSearchTextChanged(string value)
    {
        if (DiskTreeIndex.HasIndex)
            RefreshDiskTreeRows();
    }

    partial void OnSelectedDiskTreeRowChanged(DiskTreeRow? oldValue, DiskTreeRow? newValue)
    {
        if (oldValue is not null)
            oldValue.IsSelected = false;
        if (newValue is not null)
            newValue.IsSelected = true;
        RebuildBreadcrumbs(newValue?.FullPath ?? (DiskTreeIndex.HasIndex ? DiskTreeIndex.RootPath : DriveRoot));
    }

    private bool IsPathOnThisDrive(string? path1, string? path2 = null)
    {
        return IsSinglePathOnDrive(path1) || IsSinglePathOnDrive(path2);

        bool IsSinglePathOnDrive(string? p)
        {
            if (string.IsNullOrWhiteSpace(p))
                return false;
            var root = RelocationPathMapper.NormalizeDriveRoot(Path.GetPathRoot(p));
            return string.Equals(root, DriveRoot, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string FormatElapsed(double seconds)
    {
        if (seconds < 60)
            return $"{(int)seconds}s";
        var mins = (int)(seconds / 60);
        var secs = (int)(seconds % 60);
        return $"{mins}m {secs:D2}s";
    }

    internal void RefreshDriveUsage(AnalyzableDriveOption? knownDrive = null)
    {
        var info = knownDrive ?? DiskSpaceItemManager.TryGetAnalyzableDrive(DriveRoot);
        if (info is not null)
        {
            _driveInfo = info;
            DriveUsageText = info.TotalBytes > 0
                ? string.Format(
                    Localizer.Get("DiskTreeDriveUsageSummary"),
                    info.BareLetter,
                    ByteSize.Format(info.UsedBytes),
                    ByteSize.Format(info.TotalBytes),
                    ByteSize.Format(info.FreeBytes))
                : DriveRoot;
            DriveUsedPercent = info.UsedPercent;
            OnPropertyChanged(nameof(DriveSubtitleText));
            OnPropertyChanged(nameof(SupportsRelocation));
            OnPropertyChanged(nameof(HasDiskTreeTargetDrives));
            OnPropertyChanged(nameof(DriveIconGlyph));
            return;
        }

        if (DiskSpaceItemManager.TryGetDriveUsage(DriveRoot) is { } usage)
        {
            DriveUsageText = string.Format(
                Localizer.Get("DiskTreeDriveUsageSummary"),
                usage.Letter,
                ByteSize.Format(usage.UsedBytes),
                ByteSize.Format(usage.TotalBytes),
                ByteSize.Format(usage.FreeBytes));
            DriveUsedPercent = usage.UsedPercent;
        }
    }

    internal void RefreshTargetDrives(IReadOnlyList<DriveOption>? overrideDrives = null)
    {
        if (overrideDrives is not null)
            _syntheticTargetDrives = overrideDrives;

        if (!SupportsRelocation)
        {
            DiskTreeTargetDrives.Clear();
            SelectedDiskTreeTargetDrive = null;
            OnPropertyChanged(nameof(HasDiskTreeTargetDrives));
            return;
        }

        var raw = overrideDrives ?? _syntheticTargetDrives ?? DiskSpaceItemManager.GetTargetDrivesExcluding(DriveRoot);
        ApplyTargetDrives(raw);
    }

    private void ApplyTargetDrives(IReadOnlyList<DriveOption> raw)
    {
        if (!SupportsRelocation)
        {
            DiskTreeTargetDrives.Clear();
            SelectedDiskTreeTargetDrive = null;
            OnPropertyChanged(nameof(HasDiskTreeTargetDrives));
            return;
        }

        var filtered = raw
            .Where(d => !string.Equals(d.Root, DriveRoot, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var previousRoot = SelectedDiskTreeTargetDrive?.Root;
        DiskTreeTargetDrives.Replace(filtered);

        DriveOption? chosen = null;
        if (!string.IsNullOrWhiteSpace(previousRoot))
            chosen = filtered.FirstOrDefault(d => string.Equals(d.Root, previousRoot, StringComparison.OrdinalIgnoreCase));
        chosen ??= filtered.FirstOrDefault(d => !string.Equals(d.Root, DiskSpaceItemManager.SystemDriveRoot, StringComparison.OrdinalIgnoreCase) && d.IsSsd == true)
            ?? filtered.FirstOrDefault(d => !string.Equals(d.Root, DiskSpaceItemManager.SystemDriveRoot, StringComparison.OrdinalIgnoreCase))
            ?? filtered.FirstOrDefault();
        SelectedDiskTreeTargetDrive = chosen;
        OnPropertyChanged(nameof(HasDiskTreeTargetDrives));
    }

    internal void RefreshAnalyzableDrivesFromMain()
    {
        if (_disposed)
            return;
        AnalyzableDrives.Replace(_mainVm.SnapshotAnalyzableDrivesForWindow(DriveRoot));
    }

    internal void RebuildQuickJumps()
    {
        var items = new List<DiskTreeQuickJumpItem>
        {
            new("", DriveRoot, DriveIconGlyph),
        };

        if (DiskTreeIndex.HasIndex && DiskTreeIndex.Root is { } root)
        {
            var topDirs = DiskTreeIndex.GetChildren(root.FullPath, includeDirectFiles: false)
                .Where(n => n.IsDirectory && n.SizeBytes > 0)
                .Take(MaxTopFolderQuickJumps);
            foreach (var dir in topDirs)
            {
                var glyph = dir.IsRelocatedJunction ? "\uE71B" : "\uE8B7";
                items.Add(new DiskTreeQuickJumpItem("", dir.FullPath, glyph));
            }
        }

        DiskTreeQuickJumpItems.Replace(items);
    }

    [RelayCommand]
    private void RefreshAnalyzableDrives() => _mainVm.RefreshAnalyzableDrivesCore();

    [RelayCommand]
    private void OpenAnalyzableDrive(string? driveRoot)
    {
        var normalized = RelocationPathMapper.NormalizeDriveRoot(driveRoot);
        if (string.IsNullOrEmpty(normalized))
            return;

        if (string.Equals(normalized, DriveRoot, StringComparison.OrdinalIgnoreCase))
        {
            if (DiskTreeIndex.HasIndex)
                NavigateToDiskTreePathCore(DiskTreeIndex.RootPath, expandTarget: true);
            else if (!IsDiskTreeScanning && !_probe)
                _ = ScanDiskTreeAsync();
            return;
        }

        OpenDriveRequested?.Invoke(normalized);
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = "";

    [RelayCommand]
    private Task ScanOrCancelDiskTree()
    {
        if (IsDiskTreeScanning)
        {
            CancelScan();
            return Task.CompletedTask;
        }
        return ScanDiskTreeAsync();
    }

    internal void CancelScan()
    {
        try { _scanCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal Task ScanDiskTreeAsync(bool forceWin32 = false)
    {
        if (_disposed)
            return Task.CompletedTask;
        if (_scanTask is { IsCompleted: false } running)
            return running;

        _scanTask = ScanDiskTreeCoreAsync(forceWin32);
        return _scanTask;
    }

    internal async Task<bool> WaitForScanAsync(TimeSpan timeout)
    {
        var task = _scanTask;
        if (task is null || task.IsCompleted)
            return true;

        var completed = await Task.WhenAny(task, Task.Delay(timeout));
        return ReferenceEquals(completed, task);
    }

    private async Task ScanDiskTreeCoreAsync(bool forceWin32)
    {
        if (_disposed)
            return;

        var liveDrive = await Task.Run(() => DiskSpaceItemManager.TryGetAnalyzableDrive(DriveRoot));
        if (_disposed)
            return;
        if (liveDrive is null && !_probe)
        {
            StatusText = string.Format(Localizer.Get("DiskTreeDriveUnavailableStatus"), DriveLetter);
            return;
        }

        RefreshDriveUsage(liveDrive);
        if (SupportsRelocation && _syntheticTargetDrives is null)
        {
            var targets = await Task.Run(() => DiskSpaceItemManager.GetTargetDrivesExcluding(DriveRoot));
            if (_disposed)
                return;
            ApplyTargetDrives(targets);
        }
        else
        {
            RefreshTargetDrives();
        }

        _scanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _scanCts = cts;
        _scanStartedTick = Environment.TickCount64;
        _scannedDirs = 0;
        _scannedFiles = 0;
        _scannedBytes = 0;
        IsDiskTreeScanning = true;
        NotifyProgressChanged();
        StatusText = string.Format(Localizer.Get("DiskTreeProgressScanningDriveTitle"), DriveLetter);

        try
        {
            var progress = new Progress<DiskTreeScanProgress>(p =>
            {
                if (_disposed)
                    return;
                _scannedDirs = p.ScannedDirectories;
                _scannedFiles = p.ScannedFiles;
                _scannedBytes = p.TotalBytes;
                NotifyProgressChanged();
            });

            var result = await DiskTreeIndex.ScanAsync(DriveRoot, forceWin32, progress, cts.Token);
            if (_disposed || cts.IsCancellationRequested)
            {
                if (_disposed)
                    DiskTreeIndex.Clear();
                return;
            }

            var hideSmall = HideSmallDiskTreeItems;
            var terms = IsSearchActive
                ? SearchText.Split(SearchTermSeparators, StringSplitOptions.RemoveEmptyEntries)
                : null;
            var queueSnap = _mainVm.OperationQueue.SnapshotTreeOperations();
            var targetDrivesSnap = DiskTreeTargetDrives.ToList();
            var supportsRelocation = SupportsRelocation;
            var driveLetter = DriveLetter;

            DiskTreeFlattener.ResetExpansion(result.RootPath);
            var expansion = DiskTreeFlattener.CaptureExpansionSnapshot();

            var prepared = await Task.Run(() =>
            {
                var summaries = DiskTreeIndex.GetRelocatedDirectories(DriveRoot);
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
                    targetDrivesSnap,
                    supportsRelocation: supportsRelocation,
                    driveLetter: driveLetter
                );
                return (entries, bytesMap, guardCtx, mapperCtx, rows);
            }, cts.Token);

            if (_disposed || cts.IsCancellationRequested)
                return;

            _cachedGuardContext = prepared.guardCtx;
            _cachedMapperContext = prepared.mapperCtx;
            _relocatedBytesMap = prepared.bytesMap;
            DiskTreeRelocatedEntries.Replace(prepared.entries);
            OnPropertyChanged(nameof(HasDiskTreeRelocatedEntries));
            OnPropertyChanged(nameof(HasNoDiskTreeRelocatedEntries));
            OnPropertyChanged(nameof(DiskTreeRelocatedCount));

            HasDiskTreeData = DiskTreeIndex.HasIndex;
            RebuildQuickJumps();
            DiskTreeFlattener.ApplyRows(prepared.rows);
            RefreshQueueIndicators();
            SelectedDiskTreeRow = DiskTreeRows.FirstOrDefault();
            OnPropertyChanged(nameof(IsNoSearchResultsVisible));
            UpdateSummaryCaption();
            RebuildBreadcrumbs(result.RootPath);

            StatusText = string.Format(
                Localizer.Get("DiskTreeScanFinishedStatus"),
                ByteSize.Format(result.IndexedBytes),
                result.TotalDirectories,
                result.TotalFiles);
        }
        catch (OperationCanceledException)
        {
            if (!_disposed)
                StatusText = Localizer.Get("DiskTreeScanCancelledStatus");
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Disk tree scan failed for {DriveRoot}");
            if (!_disposed)
                StatusText = string.Format(Localizer.Get("DiskTreeScanFailedStatus"), ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_scanCts, cts))
                _scanCts = null;
            cts.Dispose();
            _scanStartedTick = 0;
            if (!_disposed)
            {
                IsDiskTreeScanning = false;
                HasDiskTreeData = DiskTreeIndex.HasIndex;
                NotifyProgressChanged();
            }
        }
    }

    private void InvalidateContextCaches()
    {
        _cachedGuardContext = null;
        _cachedMapperContext = null;
    }

    private (DiskPathGuardContext Guard, RelocationPathMapperContext Mapper) GetContexts()
    {
        _cachedGuardContext ??= DiskPathGuardContext.CreateLive();
        _cachedMapperContext ??= RelocationPathMapperContext.CreateLive();
        return (_cachedGuardContext, _cachedMapperContext);
    }

    internal void RefreshDiskTreeRelocatedEntries()
    {
        var summaries = DiskTreeIndex.GetRelocatedDirectories(DriveRoot);
        var entries = summaries
            .Where(s => s.LinkExists || s.IsManaged)
            .Select(s => new DiskTreeRelocatedEntry(s))
            .ToList();

        _relocatedBytesMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in summaries)
        {
            if (s.LastKnownBytes > 0)
                _relocatedBytesMap[s.SourcePath] = s.LastKnownBytes;
        }

        DiskTreeRelocatedEntries.Replace(entries);
        OnPropertyChanged(nameof(HasDiskTreeRelocatedEntries));
        OnPropertyChanged(nameof(HasNoDiskTreeRelocatedEntries));
        OnPropertyChanged(nameof(DiskTreeRelocatedCount));
    }

    internal void RefreshDiskTreeRows(string? selectRowKeyOverride = null)
    {
        if (!DiskTreeIndex.HasIndex)
        {
            if (DiskTreeRows.Count > 0)
                DiskTreeRows.Clear();
            HasDiskTreeData = false;
            OnPropertyChanged(nameof(IsNoSearchResultsVisible));
            return;
        }

        HasDiskTreeData = true;
        var (guardCtx, mapperCtx) = GetContexts();
        var terms = IsSearchActive
            ? SearchText.Split(SearchTermSeparators, StringSplitOptions.RemoveEmptyEntries)
            : null;
        var targetSelectionKey = selectRowKeyOverride ?? SelectedDiskTreeRow?.RowKey;

        DiskTreeFlattener.Rebuild(
            DiskTreeIndex,
            _mainVm.OperationQueue,
            guardCtx,
            mapperCtx,
            HideSmallDiskTreeItems,
            terms,
            targetSelectionKey,
            _relocatedBytesMap,
            DiskTreeTargetDrives,
            supportsRelocation: SupportsRelocation,
            driveLetter: DriveLetter
        );

        var matchedSelection = !string.IsNullOrEmpty(targetSelectionKey)
            ? DiskTreeRows.FirstOrDefault(r => string.Equals(r.RowKey, targetSelectionKey, StringComparison.OrdinalIgnoreCase))
            : null;
        SelectedDiskTreeRow = matchedSelection ?? DiskTreeRows.FirstOrDefault();
        OnPropertyChanged(nameof(IsNoSearchResultsVisible));
    }

    private void RefreshQueueIndicators()
    {
        if (DiskTreeRows.Count == 0)
            return;
        foreach (var row in DiskTreeRows)
        {
            if (row.IsBucketRow)
                continue;
            var (isRunning, isQueued) = _mainVm.OperationQueue.GetTreeOperationState(row.FullPath);
            row.IsRunningInQueue = isRunning;
            row.IsQueuedInQueue = isQueued;
        }
    }

    internal void UpdateSummaryCaption()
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

    private void RebuildBreadcrumbs(string? fullPath) =>
        DiskTreeBreadcrumbs.Replace(DiskTreeBreadcrumbsBuilder.Build(fullPath, DriveRoot));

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
            if (_disposed)
                return;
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
        if (!string.IsNullOrWhiteSpace(path))
            NavigateToDiskTreePathCore(path, expandTarget: true);
    }

    internal bool NavigateToDiskTreePathCore(string path, bool expandTarget = true)
    {
        if (!DiskTreeIndex.HasIndex)
            return false;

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

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RelocateDiskTreeRow(DiskTreeRow? row) =>
        row is null || !row.CanRelocate
            ? Task.CompletedTask
            : ShowRelocateOrRestoreDialogAsync(row.FullPath, DiskPathAction.Relocate);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RetargetDiskTreeRow(DiskTreeRow? row) =>
        row is null || !row.CanRetarget
            ? Task.CompletedTask
            : ShowRelocateOrRestoreDialogAsync(row.FullPath, DiskPathAction.Relocate);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RestoreDiskTreeRow(DiskTreeRow? row) =>
        row is null || !row.CanRestore
            ? Task.CompletedTask
            : ShowRelocateOrRestoreDialogAsync(row.FullPath, DiskPathAction.Restore);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RestoreRelocatedEntry(DiskTreeRelocatedEntry? entry) =>
        entry is null || !entry.CanRestore
            ? Task.CompletedTask
            : ShowRelocateOrRestoreDialogAsync(entry.SourcePath, DiskPathAction.Restore);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task DeleteDiskTreeRow(DiskTreeRow? row) =>
        row is null || !row.CanDelete
            ? Task.CompletedTask
            : _mainVm.ShowDeleteDialogForTreeAsync(
                row,
                DiskTreeIndex,
                _getOwnerWindow(),
                err => StatusText = string.Format(Localizer.Get("DiskTreeOperationFailedStatus"), err));

    private Task ShowRelocateOrRestoreDialogAsync(string path, DiskPathAction action)
    {
        RefreshTargetDrives();
        return _mainVm.ShowRelocateOrRestoreDialogForTreeAsync(
            path,
            action,
            DiskTreeIndex,
            DriveRoot,
            DiskTreeTargetDrives.ToList(),
            SelectedDiskTreeTargetDrive?.Root,
            _getOwnerWindow(),
            itemKey =>
            {
                JumpToDedicatedMigratorRequested?.Invoke(itemKey);
                return Task.CompletedTask;
            },
            err => StatusText = string.Format(Localizer.Get("DiskTreeOperationFailedStatus"), err)
        );
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RescanDiskTreeRow(DiskTreeRow? row)
    {
        if (row is null || !row.CanRescanSubtree || IsDiskTreeScanning || _disposed)
            return;

        StatusText = string.Format(Localizer.Get("DiskTreeRescanningFolder"), row.DisplayName);
        try
        {
            await Task.Run(() => DiskTreeIndex.RefreshSubtree(row.FullPath));
            if (_disposed)
                return;
            InvalidateContextCaches();
            RefreshDriveUsage();
            RebuildQuickJumps();
            RefreshDiskTreeRelocatedEntries();
            RefreshDiskTreeRows(row.RowKey);
            UpdateSummaryCaption();
            StatusText = string.Format(Localizer.Get("DiskTreeRescanFolderFinished"), row.DisplayName);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Subtree rescan failed for {row.FullPath}");
            if (!_disposed)
                StatusText = string.Format(Localizer.Get("DiskTreeScanFailedStatus"), ex.Message);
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
    private Task JumpToDedicatedDiskTreeRow(DiskTreeRow? row)
    {
        if (row is not null && row.HasDedicatedMigrator && !string.IsNullOrWhiteSpace(row.DedicatedItemNameKey))
            JumpToDedicatedMigratorRequested?.Invoke(row.DedicatedItemNameKey);
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void OpenDiskTreePathInExplorer(DiskTreeRow? row)
    {
        if (row is not null && !string.IsNullOrWhiteSpace(row.FullPath))
            DiskTreeExplorerHelper.OpenPathInExplorer(row.FullPath, selectItem: row.IsFileRow);
    }

    [RelayCommand]
    private void OpenDiskTreeTargetInExplorer(DiskTreeRow? row)
    {
        if (row is not null && row.HasRelocatedTarget)
            DiskTreeExplorerHelper.OpenPathInExplorer(row.ReparseTarget, selectItem: false);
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
        if (entry is not null && !string.IsNullOrWhiteSpace(entry.SourcePath))
            NavigateToDiskTreePathCore(entry.SourcePath, expandTarget: false);
    }

    [RelayCommand]
    private void OpenRelocatedEntryTargetInExplorer(DiskTreeRelocatedEntry? entry)
    {
        if (entry is not null && !string.IsNullOrWhiteSpace(entry.TargetPath))
            DiskTreeExplorerHelper.OpenPathInExplorer(entry.TargetPath, selectItem: false);
    }

    [RelayCommand]
    private void OpenRelocatedEntrySourceInExplorer(DiskTreeRelocatedEntry? entry)
    {
        if (entry is not null && !string.IsNullOrWhiteSpace(entry.SourcePath))
            DiskTreeExplorerHelper.OpenPathInExplorer(entry.SourcePath, selectItem: false);
    }

    [RelayCommand]
    private Task CopyRelocatedEntryTargetPath(DiskTreeRelocatedEntry? entry) =>
        entry is null ? Task.CompletedTask : CopyTextPathAsync(entry.TargetPath);

    [RelayCommand]
    private void AskAiForDiskTreeRow(DiskTreeRow? row)
    {
        if (row is not null)
            AskAiForDiskTreeRowRequested?.Invoke(row);
    }

    internal async Task<bool> CopyTextPathAsync(string? path)
    {
        if (await DiskTreeExplorerHelper.CopyTextPathAsync(path, _getOwnerWindow()))
        {
            StatusText = string.Format(Localizer.Get("DiskTreePathCopied"), path);
            return true;
        }
        return false;
    }

    private void OnOperationQueueChanged()
    {
        if (_disposed)
            return;
        UpdateTrackedQueueItem(_mainVm.OperationQueue.CurrentItem);
        RefreshQueueIndicators();
        NotifyProgressChanged();
    }

    private void UpdateTrackedQueueItem(DiskSpaceItem? item)
    {
        if (ReferenceEquals(_trackedQueueItem, item))
            return;
        if (_trackedQueueItem is not null)
            _trackedQueueItem.PropertyChanged -= OnTrackedQueueItemPropertyChanged;
        _trackedQueueItem = item;
        if (_trackedQueueItem is not null)
            _trackedQueueItem.PropertyChanged += OnTrackedQueueItemPropertyChanged;
    }

    private void OnTrackedQueueItemPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_disposed)
            return;
        if (e.PropertyName is nameof(DiskTreeOperationItem.ProgressText)
            or nameof(DiskTreeOperationItem.ProgressPercent)
            or nameof(DiskTreeOperationItem.HasDeterminateProgress))
        {
            NotifyProgressChanged();
        }
    }

    private void NotifyProgressChanged()
    {
        OnPropertyChanged(nameof(IsProgressVisible));
        OnPropertyChanged(nameof(ProgressTitle));
        OnPropertyChanged(nameof(ProgressStatsText));
        OnPropertyChanged(nameof(ProgressDetailText));
        OnPropertyChanged(nameof(HasDeterminateProgress));
        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(IsProgressIndeterminate));
    }

    private async void OnAnyDiskTreeMutationCompleted(
        MainViewModel.DiskTreeActionOutcome? outcome,
        DiskTreeIndexService mutatedIndex
    )
    {
        try
        {
            if (_disposed)
                return;

            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(() => OnAnyDiskTreeMutationCompleted(outcome, mutatedIndex));
                return;
            }

            InvalidateContextCaches();
            RefreshDriveUsage();
            RefreshTargetDrives();

            var isOwnIndex = ReferenceEquals(mutatedIndex, DiskTreeIndex);
            var touchesThisDrive = outcome is { Succeeded: true } && IsPathOnThisDrive(outcome.SourcePath, outcome.TargetPath);

            if (!isOwnIndex && touchesThisDrive && DiskTreeIndex.HasIndex && outcome is { Succeeded: true })
            {
                try
                {
                    if (IsPathOnThisDrive(outcome.TargetPath) && !string.IsNullOrWhiteSpace(outcome.TargetPath))
                        await Task.Run(() => DiskTreeIndex.RefreshSubtree(outcome.TargetPath));
                    if (IsPathOnThisDrive(outcome.SourcePath) && !string.IsNullOrWhiteSpace(outcome.SourcePath))
                        await Task.Run(() => DiskTreeIndex.RefreshSubtree(outcome.SourcePath));
                }
                catch (Exception ex)
                {
                    Log.ZLogWarning(ex, $"Cross-window subtree refresh failed for {DriveRoot}");
                }
            }

            if (_disposed)
                return;

            if (isOwnIndex || touchesThisDrive)
            {
                RebuildQuickJumps();
                RefreshDiskTreeRelocatedEntries();
                if (DiskTreeIndex.HasIndex)
                {
                    RefreshDiskTreeRows();
                    UpdateSummaryCaption();
                }
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Disk tree mutation handler failed for {DriveRoot}");
        }
    }

    private void OnAnalyzableDrivesChanged()
    {
        if (_disposed)
            return;
        if (Dispatcher.UIThread.CheckAccess())
            RefreshAnalyzableDrivesFromMain();
        else
            Dispatcher.UIThread.Post(RefreshAnalyzableDrivesFromMain);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnLanguageChanged(sender, e));
            return;
        }

        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(DriveSubtitleText));
        OnPropertyChanged(nameof(DriveUsedPercentText));
        OnPropertyChanged(nameof(EmptyPromptText));
        OnPropertyChanged(nameof(StartScanButtonText));
        OnPropertyChanged(nameof(SearchPlaceholderText));
        OnPropertyChanged(nameof(RestoreButtonText));
        OnPropertyChanged(nameof(DiskTreeScanButtonText));
        RefreshDriveUsage();
        RefreshTargetDrives();
        RefreshAnalyzableDrivesFromMain();
        NotifyProgressChanged();
        if (DiskTreeIndex.HasIndex)
        {
            RefreshDiskTreeRelocatedEntries();
            RefreshDiskTreeRows();
            UpdateSummaryCaption();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        UpdateTrackedQueueItem(null);
        _mainVm.OperationQueue.Changed -= OnOperationQueueChanged;
        _mainVm.DiskTreeMutationCompleted -= OnAnyDiskTreeMutationCompleted;
        _mainVm.AnalyzableDrivesChanged -= OnAnalyzableDrivesChanged;
        Localizer.LanguageChanged -= OnLanguageChanged;

        CancelScan();
        if (_scanCts is { } cts)
        {
            _scanCts = null;
            try { cts.Dispose(); } catch { }
        }

        DiskTreeIndex.Clear();
        DiskTreeRows.Clear();
        DiskTreeQuickJumpItems.Clear();
        DiskTreeBreadcrumbs.Clear();
        DiskTreeRelocatedEntries.Clear();
        DiskTreeTargetDrives.Clear();
        AnalyzableDrives.Clear();
    }
}
