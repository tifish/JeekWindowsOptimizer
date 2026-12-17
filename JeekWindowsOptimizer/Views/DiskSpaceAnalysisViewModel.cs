using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer.Views;

/// <summary>
///     Unified per-drive Space Analysis tab ViewModel hosted inside <see cref="MainWindow" />.
///     Both the system drive (C:) and every non-system drive (D:, E:, removable/RAM drives) use
///     the exact same ViewModel, owning an independent <see cref="DiskTreeIndexService" />,
///     <see cref="DiskTreeFlattener" />, scan cancellation, expansion state, selection, and
///     scroll offset so multiple drives can scan concurrently and switch instantaneously.
/// </summary>
public sealed partial class DiskSpaceAnalysisViewModel : ObservableObject, IDiskTreeCommandHost, IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger<DiskSpaceAnalysisViewModel>();
    private const string SystemDriveTargetSettingKey = "DiskSpaceTreeTargetDrive";
    private const int MaxTopFolderQuickJumps = 5;
    private const long ProgressUiThrottleMs = 150;

    private readonly MainViewModel _mainVm;
    private readonly bool _probe;

    private AnalyzableDriveOption _driveInfo;
    private CancellationTokenSource? _scanCts;
    private Task? _scanTask;
    private Task? _sharedLoadTask;
    private long _scanStartedTick;
    private long _lastProgressUiTick;
    private int _scannedDirs;
    private int _scannedFiles;
    private long _scannedBytes;
    private int? _scanPercent;
    private int _loadVersion;
    private bool _suppressTargetDrivePersist;
    private bool _quickJumpsInitialized;
    private bool _rowsDirty = true;
    private DiskPathGuardContext? _cachedGuardContext;
    private RelocationPathMapperContext? _cachedMapperContext;
    private Dictionary<string, long> _relocatedBytesMap = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<DriveOption>? _syntheticTargetDrives;
    private bool _disposed;

    public string DriveRoot { get; }
    public string DriveLetter { get; }
    public bool IsSystemDrive { get; }
    public AnalyzableDriveOption DriveInfo => _driveInfo;
    public bool SupportsRelocation => !IsUnavailable && _driveInfo.SupportsRelocation;
    public string DriveIconGlyph => _driveInfo.IconGlyph;

    internal DiskTreeIndexService DiskTreeIndex { get; } = new();
    internal DiskTreeFlattener DiskTreeFlattener { get; } = new();

    public FastObservableCollection<DiskTreeRow> DiskTreeRows => DiskTreeFlattener.Rows;
    public FastObservableCollection<DiskTreeQuickJumpItem> DiskTreeQuickJumpItems { get; } = [];
    public FastObservableCollection<DiskTreeBreadcrumbItem> DiskTreeBreadcrumbs { get; } = [];
    public FastObservableCollection<DiskTreeRelocatedEntry> DiskTreeRelocatedEntries { get; } = [];
    public FastObservableCollection<DriveOption> DiskTreeTargetDrives { get; } = [];

    internal double SavedScrollOffsetY { get; set; }
    internal bool HasVisited { get; set; }
    internal bool IsRowsDirty => _rowsDirty;

    internal event Action<int>? ScrollToDiskTreeRowRequested;
    internal event Action<DiskTreeRow>? AskAiForDiskTreeRowRequested;
    internal event Action<string>? JumpToDedicatedMigratorRequested;
    internal event Action<DiskSpaceAnalysisViewModel>? DriveBecameUnavailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabTooltip))]
    public partial bool IsSelectedTab { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SupportsRelocation))]
    [NotifyPropertyChangedFor(nameof(HasDiskTreeTargetDrives))]
    [NotifyPropertyChangedFor(nameof(HasDiskTreeEmptyPlaceholder))]
    [NotifyPropertyChangedFor(nameof(TabState))]
    [NotifyPropertyChangedFor(nameof(IsTabNotScanned))]
    [NotifyPropertyChangedFor(nameof(IsTabScanning))]
    [NotifyPropertyChangedFor(nameof(IsTabScanned))]
    [NotifyPropertyChangedFor(nameof(IsTabUnavailable))]
    [NotifyPropertyChangedFor(nameof(TabStatusText))]
    [NotifyPropertyChangedFor(nameof(TabTooltip))]
    [NotifyPropertyChangedFor(nameof(EmptyPromptText))]
    [NotifyPropertyChangedFor(nameof(ShowStartScanInEmptyPlaceholder))]
    public partial bool IsUnavailable { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DiskTreeScanButtonText))]
    [NotifyPropertyChangedFor(nameof(DiskTreeScanButtonGlyph))]
    [NotifyPropertyChangedFor(nameof(HasDiskTreeEmptyPlaceholder))]
    [NotifyPropertyChangedFor(nameof(TabState))]
    [NotifyPropertyChangedFor(nameof(IsTabNotScanned))]
    [NotifyPropertyChangedFor(nameof(IsTabScanning))]
    [NotifyPropertyChangedFor(nameof(IsTabScanned))]
    [NotifyPropertyChangedFor(nameof(IsTabUnavailable))]
    [NotifyPropertyChangedFor(nameof(TabStatusText))]
    [NotifyPropertyChangedFor(nameof(TabTooltip))]
    public partial bool IsDiskTreeScanning { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiskTreeEmptyPlaceholder))]
    [NotifyPropertyChangedFor(nameof(TabState))]
    [NotifyPropertyChangedFor(nameof(IsTabNotScanned))]
    [NotifyPropertyChangedFor(nameof(IsTabScanning))]
    [NotifyPropertyChangedFor(nameof(IsTabScanned))]
    [NotifyPropertyChangedFor(nameof(IsTabUnavailable))]
    [NotifyPropertyChangedFor(nameof(TabStatusText))]
    [NotifyPropertyChangedFor(nameof(TabTooltip))]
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
    public partial string DriveUsageText { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DriveUsedPercentText))]
    [NotifyPropertyChangedFor(nameof(IsDriveUsageHigh))]
    [NotifyPropertyChangedFor(nameof(IsDriveUsageCritical))]
    public partial double DriveUsedPercent { get; private set; }

    private bool IsSystemPreloadScanning =>
        IsSystemDrive && _mainVm.IsDiskSpaceScanning && !HasDiskTreeData && !IsDiskTreeScanning;

    public DiskTreeDriveTabState TabState =>
        IsUnavailable ? DiskTreeDriveTabState.Unavailable
        : (IsDiskTreeScanning || IsSystemPreloadScanning) ? DiskTreeDriveTabState.Scanning
        : HasDiskTreeData ? DiskTreeDriveTabState.Scanned
        : DiskTreeDriveTabState.NotScanned;

    public bool IsTabNotScanned => TabState == DiskTreeDriveTabState.NotScanned;
    public bool IsTabScanning => TabState == DiskTreeDriveTabState.Scanning;
    public bool IsTabScanned => TabState == DiskTreeDriveTabState.Scanned;
    public bool IsTabUnavailable => TabState == DiskTreeDriveTabState.Unavailable;

    public string TabTitle => _driveInfo.DisplayTitle;
    public string DriveSubtitleText => _driveInfo.SubtitleText;

    public string TabStatusText
    {
        get
        {
            switch (TabState)
            {
                case DiskTreeDriveTabState.Unavailable:
                    return Localizer.Get("DiskTreeTabStatusUnavailable");

                case DiskTreeDriveTabState.Scanning:
                {
                    var label = Localizer.Get("DiskTreeTabStatusScanning");
                    if (IsDiskTreeScanning && _scanPercent is { } pct)
                        return $"{label} · {pct}%";
                    if (IsDiskTreeScanning && _scannedBytes > 0)
                        return $"{label} · {ByteSize.Format(_scannedBytes)}";
                    if (IsDiskTreeScanning && _scannedDirs > 0)
                        return $"{label} · {_scannedDirs:N0}";
                    if (IsDiskTreeScanning && _scannedFiles > 0)
                        return $"{label} · {_scannedFiles:N0}";
                    if (IsDiskTreeScanning && _scanStartedTick > 0)
                    {
                        var sec = (int)((Environment.TickCount64 - _scanStartedTick) / 1000);
                        if (sec >= 1)
                            return $"{label} · {sec}s";
                    }
                    return $"{label}…";
                }

                case DiskTreeDriveTabState.Scanned:
                    return DiskTreeIndex.Root is { } root
                        ? ByteSize.Format(root.SizeBytes)
                        : Localizer.Get("DiskTreeTabStatusScanned");

                default:
                    return Localizer.Get("DiskTreeTabStatusNotScanned");
            }
        }
    }

    public string TabTooltip
    {
        get
        {
            if (IsUnavailable)
                return string.Format(Localizer.Get("DiskTreeDriveRemovedHint"), DriveLetter);

            var summary = _driveInfo.TotalBytes > 0
                ? string.Format(
                    Localizer.Get("DiskTreeDriveUsageSummary"),
                    DriveLetter,
                    ByteSize.Format(_driveInfo.UsedBytes),
                    ByteSize.Format(_driveInfo.TotalBytes),
                    ByteSize.Format(_driveInfo.FreeBytes))
                : DriveRoot;

            var hint = IsSelectedTab
                ? string.Format(Localizer.Get("DiskTreeCurrentDriveTooltip"), DriveLetter)
                : string.Format(Localizer.Get("DiskTreeSwitchDriveTabTooltip"), DriveLetter);

            return $"{summary}\n{DriveSubtitleText} · {TabStatusText}\n{hint}";
        }
    }

    public string DriveUsedPercentText =>
        _driveInfo.TotalBytes > 0
            ? string.Format(Localizer.Get("DiskSpaceUsedPercent"), DriveUsedPercent)
            : "";

    public bool IsDriveUsageHigh => DriveUsedPercent is >= 80 and < 90;
    public bool IsDriveUsageCritical => DriveUsedPercent >= 90;

    public string EmptyPromptText =>
        IsUnavailable
            ? string.Format(Localizer.Get("DiskTreeDriveRemovedHint"), DriveLetter)
            : IsSystemDrive
                ? Localizer.Get("DiskTreeEmptyPrompt")
                : string.Format(Localizer.Get("DiskTreeEmptyPromptDrive"), DriveLetter);

    public string StartScanButtonText =>
        IsSystemDrive
            ? Localizer.Get("DiskTreeStartScan")
            : string.Format(Localizer.Get("DiskTreeStartScanDrive"), DriveLetter);

    public bool ShowStartScanInEmptyPlaceholder => !IsUnavailable;

    public string RestoreButtonText =>
        IsSystemDrive
            ? Localizer.Get("DiskTreeRestoreToSystemDrive")
            : DiskSpaceItemManager.FormatWithDrive(Localizer.Get("DiskTreeRestoreToDrive"), DriveLetter);

    public bool HasDiskTreeTargetDrives => SupportsRelocation && DiskTreeTargetDrives.Count > 0;
    public bool HasDiskTreeRelocatedEntries => DiskTreeRelocatedEntries.Count > 0;
    public bool HasNoDiskTreeRelocatedEntries => DiskTreeRelocatedEntries.Count == 0;
    public int DiskTreeRelocatedCount => DiskTreeRelocatedEntries.Count;
    public bool HasDiskTreeEmptyPlaceholder => IsUnavailable || (!HasDiskTreeData && !IsDiskTreeScanning);

    public string DiskTreeScanButtonText =>
        Localizer.Get(IsDiskTreeScanning ? "DiskTreeCancelScan" : "DiskTreeRescan");

    public string DiskTreeScanButtonGlyph => IsDiskTreeScanning ? "\uE71A" : "\uE72C";

    internal string ScanProgressTitle =>
        IsSystemDrive
            ? Localizer.Get("DiskTreeProgressScanningTitle")
            : string.Format(Localizer.Get("DiskTreeProgressScanningDriveTitle"), DriveLetter);

    internal string ScanProgressStatsText
    {
        get
        {
            var parts = new List<string>(4);
            if (_scanPercent is { } pct)
                parts.Add($"{pct}%");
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
    }

    internal string ScanProgressDetailText =>
        _scannedFiles > 0
            ? string.Format(Localizer.Get("DiskTreeScanProgressDetail"), _scannedDirs, _scannedFiles)
            : Localizer.Get("DiskTreeScanStartingDetail");

    public DiskSpaceAnalysisViewModel(
        MainViewModel mainVm,
        AnalyzableDriveOption initialDrive,
        bool probe = false
    )
    {
        _mainVm = mainVm;
        _driveInfo = initialDrive;
        _probe = probe;

        DriveRoot = initialDrive.Root;
        DriveLetter = initialDrive.BareLetter;
        IsSystemDrive = initialDrive.IsSystemDrive;

        ApplyDriveUsage(initialDrive);
        EnsureQuickJumps();
        RebuildBreadcrumbs(DriveRoot);

        _mainVm.OperationQueue.Changed += OnOperationQueueChanged;
        _mainVm.DiskTreeMutationCompleted += OnAnyDiskTreeMutationCompleted;
    }

    partial void OnHideSmallDiskTreeItemsChanged(bool value)
    {
        _rowsDirty = true;
        if (DiskTreeIndex.HasIndex && (IsSelectedTab || _probe))
            RefreshDiskTreeRows();
    }

    partial void OnSelectedDiskTreeTargetDriveChanged(DriveOption? value)
    {
        if (IsSystemDrive && !_suppressTargetDrivePersist && !_probe && value is not null)
            AppSettingsStore.SetDiskSpaceGroupTargetDrive(SystemDriveTargetSettingKey, value.Root);
    }

    partial void OnSelectedDiskTreeRowChanged(DiskTreeRow? oldValue, DiskTreeRow? newValue)
    {
        if (oldValue is not null)
            oldValue.IsSelected = false;
        if (newValue is not null)
            newValue.IsSelected = true;
        RebuildBreadcrumbs(newValue?.FullPath ?? (DiskTreeIndex.HasIndex ? DiskTreeIndex.RootPath : DriveRoot));
    }

    private static string FormatElapsed(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, (int)seconds));
        return span.Hours > 0 ? $"{span.Hours}:{span.Minutes:D2}:{span.Seconds:D2}" : $"{span.Minutes}:{span.Seconds:D2}";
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

    internal void NotifyTabStateChanged()
    {
        OnPropertyChanged(nameof(TabState));
        OnPropertyChanged(nameof(IsTabNotScanned));
        OnPropertyChanged(nameof(IsTabScanning));
        OnPropertyChanged(nameof(IsTabScanned));
        OnPropertyChanged(nameof(IsTabUnavailable));
        OnPropertyChanged(nameof(TabStatusText));
        OnPropertyChanged(nameof(TabTooltip));
    }

    internal void MarkRowsDirty() => _rowsDirty = true;

    internal void UpdateDriveInfo(AnalyzableDriveOption updated, IReadOnlyList<DriveOption>? allTargetDrives = null)
    {
        if (_disposed)
            return;

        var wasUnavailable = IsUnavailable;
        var changed = !string.Equals(_driveInfo.VolumeLabel, updated.VolumeLabel, StringComparison.Ordinal)
            || _driveInfo.DriveType != updated.DriveType
            || !string.Equals(_driveInfo.DriveFormat, updated.DriveFormat, StringComparison.OrdinalIgnoreCase)
            || _driveInfo.TotalBytes != updated.TotalBytes
            || _driveInfo.FreeBytes != updated.FreeBytes
            || _driveInfo.IsSsd != updated.IsSsd;

        _driveInfo = updated;
        if (wasUnavailable)
            IsUnavailable = false;

        if (changed || wasUnavailable || string.IsNullOrEmpty(DriveUsageText))
            ApplyDriveUsage(updated);

        if (allTargetDrives is not null && _syntheticTargetDrives is null)
            ApplyTargetDrives(allTargetDrives);
    }

    internal void ApplyDriveUsage(AnalyzableDriveOption info)
    {
        DriveUsageText = info.TotalBytes > 0
            ? string.Format(
                Localizer.Get(IsSystemDrive ? "SystemDriveUsage" : "DiskTreeDriveUsageSummary"),
                info.BareLetter,
                ByteSize.Format(info.UsedBytes),
                ByteSize.Format(info.TotalBytes),
                ByteSize.Format(info.FreeBytes))
            : DriveRoot;
        DriveUsedPercent = info.UsedPercent;
        OnPropertyChanged(nameof(TabTitle));
        OnPropertyChanged(nameof(DriveSubtitleText));
        OnPropertyChanged(nameof(SupportsRelocation));
        OnPropertyChanged(nameof(HasDiskTreeTargetDrives));
        OnPropertyChanged(nameof(DriveIconGlyph));
        OnPropertyChanged(nameof(TabTooltip));
    }

    internal void ApplyDriveUsage(DiskSpaceItemManager.DriveUsage? usage)
    {
        if (usage is not { } u)
            return;
        DriveUsageText = string.Format(
            Localizer.Get(IsSystemDrive ? "SystemDriveUsage" : "DiskTreeDriveUsageSummary"),
            u.Letter,
            ByteSize.Format(u.UsedBytes),
            ByteSize.Format(u.TotalBytes),
            ByteSize.Format(u.FreeBytes));
        DriveUsedPercent = u.UsedPercent;
    }

    internal void MarkUnavailable()
    {
        if (_disposed)
            return;

        CancelScan();
        _loadVersion++;
        DiskTreeIndex.Clear();
        if (DiskTreeRows.Count > 0)
            DiskTreeRows.Clear();
        if (DiskTreeRelocatedEntries.Count > 0)
            DiskTreeRelocatedEntries.Clear();
        SelectedDiskTreeRow = null;
        DiskTreeSummaryCaption = "";
        HasDiskTreeData = false;
        _rowsDirty = false;
        IsUnavailable = true;
        OnPropertyChanged(nameof(HasDiskTreeRelocatedEntries));
        OnPropertyChanged(nameof(HasNoDiskTreeRelocatedEntries));
        OnPropertyChanged(nameof(DiskTreeRelocatedCount));
    }

    internal void RefreshTargetDrives(IReadOnlyList<DriveOption>? overrideDrives = null)
    {
        if (overrideDrives is not null)
            _syntheticTargetDrives = overrideDrives;

        if (!SupportsRelocation)
        {
            if (DiskTreeTargetDrives.Count > 0)
                DiskTreeTargetDrives.Clear();
            SelectedDiskTreeTargetDrive = null;
            OnPropertyChanged(nameof(HasDiskTreeTargetDrives));
            return;
        }

        var raw = overrideDrives ?? _syntheticTargetDrives ?? DiskSpaceItemManager.GetTargetDrivesExcluding(DriveRoot);
        ApplyTargetDrives(raw);
    }

    internal void ApplyTargetDrives(IReadOnlyList<DriveOption> allDrives)
    {
        var hadTargets = DiskTreeTargetDrives.Count > 0;
        if (!SupportsRelocation)
        {
            if (DiskTreeTargetDrives.Count > 0)
                DiskTreeTargetDrives.Clear();
            SelectedDiskTreeTargetDrive = null;
            OnPropertyChanged(nameof(HasDiskTreeTargetDrives));
            return;
        }

        var filtered = allDrives
            .Where(d => !string.Equals(d.Root, DriveRoot, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var previousRoot = SelectedDiskTreeTargetDrive?.Root
            ?? (IsSystemDrive && !_probe ? AppSettingsStore.GetDiskSpaceGroupTargetDrive(SystemDriveTargetSettingKey) : null);

        var drivesChanged = !AreTargetDrivesEquivalent(DiskTreeTargetDrives, filtered);

        _suppressTargetDrivePersist = true;
        try
        {
            if (drivesChanged)
                DiskTreeTargetDrives.Replace(filtered);

            DriveOption? chosen = null;
            if (!string.IsNullOrWhiteSpace(previousRoot))
                chosen = DiskTreeTargetDrives.FirstOrDefault(d => string.Equals(d.Root, previousRoot, StringComparison.OrdinalIgnoreCase));
            chosen ??= DiskTreeTargetDrives.FirstOrDefault(d => !string.Equals(d.Root, DiskSpaceItemManager.SystemDriveRoot, StringComparison.OrdinalIgnoreCase) && d.IsSsd == true)
                ?? DiskTreeTargetDrives.FirstOrDefault(d => !string.Equals(d.Root, DiskSpaceItemManager.SystemDriveRoot, StringComparison.OrdinalIgnoreCase))
                ?? DiskTreeTargetDrives.FirstOrDefault();
            if (!ReferenceEquals(SelectedDiskTreeTargetDrive, chosen))
                SelectedDiskTreeTargetDrive = chosen;
        }
        finally
        {
            _suppressTargetDrivePersist = false;
        }

        OnPropertyChanged(nameof(HasDiskTreeTargetDrives));

        var hasTargets = DiskTreeTargetDrives.Count > 0;
        if (hadTargets != hasTargets && DiskTreeIndex.HasIndex)
        {
            _rowsDirty = true;
            if (IsSelectedTab && _mainVm.IsDiskSpaceTreeMode && DiskTreeRows.Count > 0)
            {
                if (_cachedGuardContext is null || _cachedMapperContext is null)
                    _ = RefreshViewAsync();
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

    internal void EnsureQuickJumps()
    {
        if (IsSystemDrive)
        {
            if (_quickJumpsInitialized && DiskTreeQuickJumpItems.Count > 0)
                return;
            _quickJumpsInitialized = true;

            var sysRoot = DriveRoot;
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
            return;
        }

        RebuildQuickJumps();
    }

    internal void RebuildQuickJumps()
    {
        if (IsSystemDrive)
        {
            _quickJumpsInitialized = false;
            EnsureQuickJumps();
            return;
        }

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

    private static string SafeDisplayPath(string? value, string fallback)
    {
        var candidate = string.IsNullOrWhiteSpace(value) ? fallback : value;
        try { return DirectoryJunction.NormalizeDisplayPath(candidate); }
        catch { return fallback; }
    }

    internal void EnsureRowsFreshOnActivate()
    {
        if (!DiskTreeIndex.HasIndex)
            return;

        if (_rowsDirty || DiskTreeRows.Count == 0)
        {
            if (_cachedGuardContext is null || _cachedMapperContext is null)
            {
                _ = RefreshViewAsync();
            }
            else
            {
                using (Mcp.DiskSpaceTreeSwitchProbe.Measure("RefreshDiskTreeRows"))
                    RefreshDiskTreeRows();
                UpdateSummaryCaption();
            }
        }
    }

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

    internal Task ScanDiskTreeAsync(string? rootPath = null, bool forceWin32 = false)
    {
        if (_disposed)
            return Task.CompletedTask;
        if (_scanTask is { IsCompleted: false } running)
            return running;

        _scanTask = ScanDiskTreeCoreAsync(rootPath, forceWin32);
        return _scanTask;
    }

    internal async Task<bool> WaitForScanAsync(TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + Math.Max(0, (long)timeout.TotalMilliseconds);

        while (true)
        {
            var pending = _scanTask is { IsCompleted: false } scanTask
                ? scanTask
                : _sharedLoadTask is { IsCompleted: false } loadTask
                    ? loadTask
                    : null;

            var remainingMs = deadline - Environment.TickCount64;
            if (remainingMs <= 0)
                return pending is null && !IsSystemPreloadScanning;

            if (pending is not null)
            {
                var completed = await Task.WhenAny(pending, Task.Delay((int)Math.Min(remainingMs, int.MaxValue)));
                if (!ReferenceEquals(completed, pending))
                    return false;
                continue;
            }

            if (IsSystemPreloadScanning)
            {
                await Task.Delay((int)Math.Min(remainingMs, 80));
                continue;
            }

            return true;
        }
    }

    internal Task LoadFromSharedMftSnapshotAsync(NtfsVolumeSnapshot snapshot, bool preserveExpansion = false)
    {
        var task = LoadFromSharedMftSnapshotCoreAsync(snapshot, preserveExpansion);
        _sharedLoadTask = task;
        return task;
    }

    private async Task LoadFromSharedMftSnapshotCoreAsync(NtfsVolumeSnapshot snapshot, bool preserveExpansion = false)
    {
        if (_disposed)
            return;

        var version = ++_loadVersion;
        var driveRoot = DriveRoot;
        var hideSmall = HideSmallDiskTreeItems;
        var terms = GetActiveSearchTerms();
        var selectedKey = preserveExpansion ? SelectedDiskTreeRow?.RowKey : null;
        var queueSnap = _mainVm.OperationQueue.SnapshotTreeOperations();
        var targetDrivesSnap = DiskTreeTargetDrives.ToList();
        var supportsRelocation = SupportsRelocation;
        var driveLetter = DriveLetter;

        if (!preserveExpansion)
            DiskTreeFlattener.ResetExpansion(snapshot.VolumeRoot);
        var expansion = DiskTreeFlattener.CaptureExpansionSnapshot();

        var prepared = await Task.Run(() =>
        {
            DiskTreeIndex.LoadFromMftSnapshot(snapshot, computeRelocatedCount: false);
            var summaries = DiskTreeIndex.GetRelocatedDirectories(driveRoot);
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
                targetDrivesSnap,
                supportsRelocation: supportsRelocation,
                driveLetter: driveLetter
            );
            return (entries, bytesMap, guardCtx, mapperCtx, rows);
        });

        if (_disposed || version != _loadVersion)
            return;

        using var _commit = Mcp.DiskSpaceTreeSwitchProbe.Measure("LoadTreeFromSharedSnapshot.CommitUi");
        _cachedGuardContext = prepared.guardCtx;
        _cachedMapperContext = prepared.mapperCtx;
        ApplyRelocatedEntries(prepared.entries, prepared.bytesMap);
        ApplyPreparedDiskTreeRows(prepared.rows, selectedKey);
        UpdateSummaryCaption();
        RebuildBreadcrumbs(SelectedDiskTreeRow?.FullPath ?? DiskTreeIndex.RootPath);
        NotifyTabStateChanged();
    }

    internal async Task RefreshViewAsync(string? selectRowKeyOverride = null)
    {
        if (_disposed || !DiskTreeIndex.HasIndex)
            return;

        var version = ++_loadVersion;
        var driveRoot = DriveRoot;
        var hideSmall = HideSmallDiskTreeItems;
        var terms = GetActiveSearchTerms();
        var targetSelectionKey = selectRowKeyOverride ?? SelectedDiskTreeRow?.RowKey;
        var queueSnap = _mainVm.OperationQueue.SnapshotTreeOperations();
        var targetDrivesSnap = DiskTreeTargetDrives.ToList();
        var expansion = DiskTreeFlattener.CaptureExpansionSnapshot();
        var existingGuard = _cachedGuardContext;
        var existingMapper = _cachedMapperContext;
        var supportsRelocation = SupportsRelocation;
        var driveLetter = DriveLetter;

        var prepared = await Task.Run(() =>
        {
            var summaries = DiskTreeIndex.GetRelocatedDirectories(driveRoot);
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
                targetDrivesSnap,
                supportsRelocation: supportsRelocation,
                driveLetter: driveLetter
            );
            return (entries, bytesMap, guardCtx, mapperCtx, rows);
        });

        if (_disposed || version != _loadVersion)
            return;

        _cachedGuardContext = prepared.guardCtx;
        _cachedMapperContext = prepared.mapperCtx;
        ApplyRelocatedEntries(prepared.entries, prepared.bytesMap);
        ApplyPreparedDiskTreeRows(prepared.rows, targetSelectionKey);
        UpdateSummaryCaption();
        NotifyTabStateChanged();
    }

    private async Task ScanDiskTreeCoreAsync(string? rootPathOverride, bool forceWin32)
    {
        if (_disposed)
            return;

        var targetRoot = string.IsNullOrWhiteSpace(rootPathOverride) ? DriveRoot : rootPathOverride;

        _scanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _scanCts = cts;
        _scanStartedTick = Environment.TickCount64;
        _lastProgressUiTick = 0;
        _scannedDirs = 0;
        _scannedFiles = 0;
        _scannedBytes = 0;
        _scanPercent = null;
        IsDiskTreeScanning = true;
        _mainVm.NotifyDiskTreeScanProgress(this);
        if (IsSelectedTab)
            _mainVm.SetStatus(IsSystemDrive ? "DiskTreeProgressScanningTitle" : "DiskTreeProgressScanningDriveTitle", DriveLetter);

        try
        {
            if (string.IsNullOrWhiteSpace(rootPathOverride) && !_probe)
            {
                var liveDrive = await Task.Run(() => DiskSpaceItemManager.TryGetAnalyzableDrive(DriveRoot), cts.Token);
                if (_disposed || cts.IsCancellationRequested)
                    return;
                if (liveDrive is null)
                {
                    MarkUnavailable();
                    _mainVm.SetStatus("DiskTreeDriveUnavailableStatus", DriveLetter);
                    DriveBecameUnavailable?.Invoke(this);
                    return;
                }
                UpdateDriveInfo(liveDrive);
            }

            var drivesTask = _probe ? Task.CompletedTask : _mainVm.RefreshDiskTreeDrivesAsync();

            var progress = new Progress<DiskTreeScanProgress>(p =>
            {
                if (_disposed)
                    return;
                if (p.ScannedDirectories > 0)
                    _scannedDirs = p.ScannedDirectories;
                if (p.ScannedFiles > 0)
                    _scannedFiles = p.ScannedFiles;
                if (p.TotalBytes > 0)
                    _scannedBytes = p.TotalBytes;
                if (p.Percent is { } pct)
                    _scanPercent = pct;

                var now = Environment.TickCount64;
                if (now - _lastProgressUiTick < ProgressUiThrottleMs)
                    return;
                _lastProgressUiTick = now;
                OnPropertyChanged(nameof(TabStatusText));
                _mainVm.NotifyDiskTreeScanProgress(this);
            });

            var result = await DiskTreeIndex.ScanAsync(targetRoot, forceWin32, progress, cts.Token);
            if (_disposed || cts.IsCancellationRequested)
            {
                if (_disposed)
                    DiskTreeIndex.Clear();
                return;
            }

            if (IsSystemDrive && DiskTreeIndex.CurrentMftSnapshot is { } snap
                && string.Equals(snap.VolumeRoot, DiskSpaceItemManager.SystemDriveRoot, StringComparison.OrdinalIgnoreCase))
            {
                _mainVm.RememberSystemMftSnapshot(snap);
            }

            await drivesTask;
            if (_disposed || cts.IsCancellationRequested)
                return;

            var version = ++_loadVersion;
            var driveRoot = DriveRoot;
            var hideSmall = HideSmallDiskTreeItems;
            var terms = GetActiveSearchTerms();
            var queueSnap = _mainVm.OperationQueue.SnapshotTreeOperations();
            var targetDrivesSnap = DiskTreeTargetDrives.ToList();
            var supportsRelocation = SupportsRelocation;
            var driveLetter = DriveLetter;

            DiskTreeFlattener.ResetExpansion(result.RootPath);
            var expansion = DiskTreeFlattener.CaptureExpansionSnapshot();

            var prepared = await Task.Run(() =>
            {
                var summaries = DiskTreeIndex.GetRelocatedDirectories(driveRoot);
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
                    targetDrivesSnap,
                    supportsRelocation: supportsRelocation,
                    driveLetter: driveLetter
                );
                return (entries, bytesMap, guardCtx, mapperCtx, rows);
            }, cts.Token);

            if (_disposed || cts.IsCancellationRequested || version != _loadVersion)
                return;

            _cachedGuardContext = prepared.guardCtx;
            _cachedMapperContext = prepared.mapperCtx;
            ApplyRelocatedEntries(prepared.entries, prepared.bytesMap);
            if (!IsSystemDrive)
                RebuildQuickJumps();
            ApplyPreparedDiskTreeRows(prepared.rows, targetSelectionKey: null);
            UpdateSummaryCaption();
            RebuildBreadcrumbs(result.RootPath);
            NotifyTabStateChanged();

            if (IsSelectedTab)
            {
                _mainVm.SetStatus("DiskTreeScanFinishedStatus",
                    ByteSize.Format(result.IndexedBytes),
                    result.TotalDirectories,
                    result.TotalFiles);
            }
        }
        catch (OperationCanceledException)
        {
            if (!_disposed && IsSelectedTab)
                _mainVm.SetStatus("DiskTreeScanCancelledStatus");
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Disk tree scan failed for {DriveRoot}");
            if (!_disposed)
            {
                var stillReady = !_probe && await Task.Run(() => DiskSpaceItemManager.TryGetAnalyzableDrive(DriveRoot) is not null);
                if (!_disposed && !_probe && !stillReady)
                {
                    MarkUnavailable();
                    _mainVm.SetStatus("DiskTreeDriveUnavailableStatus", DriveLetter);
                    DriveBecameUnavailable?.Invoke(this);
                }
                else if (!_disposed && IsSelectedTab)
                {
                    _mainVm.SetStatus("DiskTreeScanFailedStatus", ex.Message);
                }
            }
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
                NotifyTabStateChanged();
                _mainVm.NotifyDiskTreeScanProgress(this);
            }
        }
    }

    internal void InvalidateContextCaches()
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
        var summaries = DiskTreeIndex.GetRelocatedDirectories(DriveRoot);
        var (entries, bytesMap) = BuildRelocatedEntries(summaries);
        ApplyRelocatedEntries(entries, bytesMap);
    }

    private void ApplyPreparedDiskTreeRows(List<DiskTreeRow> rows, string? targetSelectionKey)
    {
        _rowsDirty = false;
        HasDiskTreeData = DiskTreeIndex.HasIndex;
        DiskTreeFlattener.ApplyRows(rows);
        RefreshQueueIndicators();

        var matchedSelection = !string.IsNullOrEmpty(targetSelectionKey)
            ? DiskTreeRows.FirstOrDefault(r => string.Equals(r.RowKey, targetSelectionKey, StringComparison.OrdinalIgnoreCase))
            : null;
        SelectedDiskTreeRow = matchedSelection ?? DiskTreeRows.FirstOrDefault();
        _mainVm.NotifyDiskTreeSelectionOrSearchChanged(this);
    }

    private string[]? GetActiveSearchTerms() =>
        _mainVm.IsSearchActive ? _mainVm.GetSearchTermsInternal() : null;

    internal void RefreshDiskTreeRows(string? selectRowKeyOverride = null)
    {
        if (!DiskTreeIndex.HasIndex)
        {
            if (DiskTreeRows.Count > 0)
                DiskTreeRows.Clear();
            _rowsDirty = false;
            HasDiskTreeData = false;
            _mainVm.NotifyDiskTreeSelectionOrSearchChanged(this);
            return;
        }

        _rowsDirty = false;
        HasDiskTreeData = true;
        DiskPathGuardContext guardCtx;
        RelocationPathMapperContext mapperCtx;
        using (Mcp.DiskSpaceTreeSwitchProbe.Measure("GetTreeContexts"))
            (guardCtx, mapperCtx) = GetContexts();
        var terms = GetActiveSearchTerms();
        var targetSelectionKey = selectRowKeyOverride ?? SelectedDiskTreeRow?.RowKey;

        using (Mcp.DiskSpaceTreeSwitchProbe.Measure("DiskTreeFlattener.Rebuild"))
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
        _mainVm.NotifyDiskTreeSelectionOrSearchChanged(this);
    }

    internal void RefreshQueueIndicators()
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

    internal void RebuildBreadcrumbs(string? fullPath) =>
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

        if (_mainVm.IsSearchActive)
            _mainVm.SearchText = "";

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
                dialogOwner: null,
                err => _mainVm.SetStatus("DiskTreeOperationFailedStatus", err));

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
            dialogOwner: null,
            itemKey =>
            {
                JumpToDedicatedMigratorRequested?.Invoke(itemKey);
                return Task.CompletedTask;
            },
            err => _mainVm.SetStatus("DiskTreeOperationFailedStatus", err)
        );
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RescanDiskTreeRow(DiskTreeRow? row)
    {
        if (row is null || !row.CanRescanSubtree || IsDiskTreeScanning || _disposed)
            return;

        _mainVm.SetStatus("DiskTreeRescanningFolder", row.DisplayName);
        try
        {
            await Task.Run(() => DiskTreeIndex.RefreshSubtree(row.FullPath));
            if (_disposed)
                return;
            InvalidateContextCaches();
            var liveDrive = _probe ? null : await Task.Run(() => DiskSpaceItemManager.TryGetAnalyzableDrive(DriveRoot));
            if (_disposed)
                return;
            if (liveDrive is not null)
                UpdateDriveInfo(liveDrive);
            if (!IsSystemDrive)
                RebuildQuickJumps();
            RefreshDiskTreeRelocatedEntries();
            RefreshDiskTreeRows(row.RowKey);
            UpdateSummaryCaption();
            NotifyTabStateChanged();
            _mainVm.SetStatus("DiskTreeRescanFolderFinished", row.DisplayName);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Subtree rescan failed for {row.FullPath}");
            if (!_disposed)
                _mainVm.SetStatus("DiskTreeScanFailedStatus", ex.Message);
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
        if (await DiskTreeExplorerHelper.CopyTextPathAsync(path))
        {
            _mainVm.SetStatus("DiskTreePathCopied", path!);
            return true;
        }
        return false;
    }

    private void OnOperationQueueChanged()
    {
        if (_disposed)
            return;
        RefreshQueueIndicators();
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
                    Log.ZLogWarning(ex, $"Cross-tab subtree refresh failed for {DriveRoot}");
                }
            }

            if (_disposed)
                return;

            if (isOwnIndex || touchesThisDrive)
            {
                if (!IsSystemDrive)
                    RebuildQuickJumps();
                RefreshDiskTreeRelocatedEntries();
                if (DiskTreeIndex.HasIndex)
                {
                    if (IsSelectedTab && _mainVm.IsDiskSpaceTreeMode)
                    {
                        RefreshDiskTreeRows();
                    }
                    else
                    {
                        _rowsDirty = true;
                    }
                    UpdateSummaryCaption();
                    NotifyTabStateChanged();
                }
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Disk tree mutation handler failed for {DriveRoot}");
        }
    }

    internal void NotifyLanguageChanged()
    {
        if (_disposed)
            return;

        ApplyDriveUsage(_driveInfo);
        OnPropertyChanged(nameof(DriveUsedPercentText));
        OnPropertyChanged(nameof(EmptyPromptText));
        OnPropertyChanged(nameof(StartScanButtonText));
        OnPropertyChanged(nameof(RestoreButtonText));
        OnPropertyChanged(nameof(DiskTreeScanButtonText));
        NotifyTabStateChanged();

        if (_quickJumpsInitialized || !IsSystemDrive)
            RebuildQuickJumps();

        if (DiskTreeIndex.HasIndex)
        {
            _rowsDirty = true;
            if (IsSelectedTab && _mainVm.IsDiskSpaceTreeMode)
            {
                RefreshDiskTreeRelocatedEntries();
                RefreshDiskTreeRows();
                UpdateSummaryCaption();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        _mainVm.OperationQueue.Changed -= OnOperationQueueChanged;
        _mainVm.DiskTreeMutationCompleted -= OnAnyDiskTreeMutationCompleted;

        CancelScan();
        _scanCts?.Dispose();
        _scanCts = null;
        DiskTreeIndex.Clear();
        DiskTreeRows.Clear();
        DiskTreeQuickJumpItems.Clear();
        DiskTreeBreadcrumbs.Clear();
        DiskTreeRelocatedEntries.Clear();
        DiskTreeTargetDrives.Clear();
    }
}
