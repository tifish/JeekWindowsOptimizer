using System.ComponentModel;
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
///     Space Analysis sub-view inside the Disk Space tab: unified in-window drive tabs
///     where the system drive (C:) and every non-system drive (D:, E:, removable/RAM drives)
///     each own an independent <see cref="DiskSpaceAnalysisViewModel" /> with parallel scanning,
///     preserved expansion/selection/scroll state, shared $MFT reuse for C:, and Fluent 2
///     relocate / restore / permanent-delete workflows.
/// </summary>
public partial class MainViewModel : IDiskTreeCommandHost
{
    public FastObservableCollection<DiskSpaceAnalysisViewModel> DiskTreeDriveTabs { get; } = [];

    private DiskSpaceAnalysisViewModel? _systemDriveTab;
    private DiskSpaceAnalysisViewModel? _subscribedActiveDrive;
    private NtfsVolumeSnapshot? _lastSystemMftSnapshot;
    private int _diskTreeDrivesRefreshVersion;
    private DiskSpaceItem? _highlightedDiskSpaceItem;
    private int _highlightVersion;

    internal event Action<int>? ScrollToDiskTreeRowRequested;
    internal event Action<DiskSpaceAnalysisViewModel>? SavingDiskTreeScrollOffset;
    internal event Action<DiskSpaceAnalysisViewModel>? RestoringDiskTreeScrollOffset;
    internal event Action<DiskSpaceItem>? ScrollToDiskSpaceItemRequested;
    internal event Action<DiskTreeRow>? AskAiForDiskTreeRowRequested;
    internal event Action<DiskTreeActionOutcome?, DiskTreeIndexService>? DiskTreeMutationCompleted;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceCleanupMode))]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceTreeMode))]
    [NotifyPropertyChangedFor(nameof(IsNoSearchResultsVisible))]
    [NotifyPropertyChangedFor(nameof(DiskSpaceHeroTitle))]
    [NotifyPropertyChangedFor(nameof(DiskSpaceHeroSubtitle))]
    [NotifyPropertyChangedFor(nameof(DiskSpaceHeroBadgeText))]
    [NotifyPropertyChangedFor(nameof(HasDiskSpaceHeroBadge))]
    [NotifyPropertyChangedFor(nameof(DiskSpaceHeroUsedPercent))]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceHeroUsageHigh))]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceHeroUsageCritical))]
    public partial DiskSpaceSubViewMode DiskSpaceSubView { get; set; } = DiskSpaceSubViewMode.Cleanup;

    public bool IsDiskSpaceCleanupMode => DiskSpaceSubView == DiskSpaceSubViewMode.Cleanup;
    public bool IsDiskSpaceTreeMode => DiskSpaceSubView == DiskSpaceSubViewMode.Tree;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDiskTreeScanning))]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceActive))]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceProgressVisible))]
    [NotifyPropertyChangedFor(nameof(IsAnyOperationActive))]
    [NotifyPropertyChangedFor(nameof(CanScanDiskSpace))]
    [NotifyPropertyChangedFor(nameof(HasDiskTreeData))]
    [NotifyPropertyChangedFor(nameof(HasDiskTreeEmptyPlaceholder))]
    [NotifyPropertyChangedFor(nameof(HideSmallDiskTreeItems))]
    [NotifyPropertyChangedFor(nameof(SelectedDiskTreeTargetDrive))]
    [NotifyPropertyChangedFor(nameof(SelectedDiskTreeRow))]
    [NotifyPropertyChangedFor(nameof(DiskTreeSummaryCaption))]
    [NotifyPropertyChangedFor(nameof(HasDiskTreeTargetDrives))]
    [NotifyPropertyChangedFor(nameof(HasDiskTreeRelocatedEntries))]
    [NotifyPropertyChangedFor(nameof(HasNoDiskTreeRelocatedEntries))]
    [NotifyPropertyChangedFor(nameof(DiskTreeRelocatedCount))]
    [NotifyPropertyChangedFor(nameof(DiskTreeScanButtonText))]
    [NotifyPropertyChangedFor(nameof(DiskTreeScanButtonGlyph))]
    [NotifyPropertyChangedFor(nameof(IsNoSearchResultsVisible))]
    [NotifyPropertyChangedFor(nameof(DiskSpaceHeroTitle))]
    [NotifyPropertyChangedFor(nameof(DiskSpaceHeroSubtitle))]
    [NotifyPropertyChangedFor(nameof(DiskSpaceHeroBadgeText))]
    [NotifyPropertyChangedFor(nameof(HasDiskSpaceHeroBadge))]
    [NotifyPropertyChangedFor(nameof(DiskSpaceHeroUsedPercent))]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceHeroUsageHigh))]
    [NotifyPropertyChangedFor(nameof(IsDiskSpaceHeroUsageCritical))]
    public partial DiskSpaceAnalysisViewModel? ActiveDiskTreeDrive { get; set; }

    internal DiskSpaceAnalysisViewModel SystemDriveTab => EnsureSystemDriveTab();
    internal DiskSpaceAnalysisViewModel ActiveOrSystemDriveTab => ActiveDiskTreeDrive ?? EnsureSystemDriveTab();

    // Delegated properties for compatibility with probes, MCP tools, and IDiskTreeCommandHost.
    string IDiskTreeCommandHost.DriveLetter => ActiveOrSystemDriveTab.DriveLetter;
    internal DiskTreeIndexService DiskTreeIndex => ActiveOrSystemDriveTab.DiskTreeIndex;
    internal DiskTreeFlattener DiskTreeFlattener => ActiveOrSystemDriveTab.DiskTreeFlattener;
    public FastObservableCollection<DiskTreeRow> DiskTreeRows => ActiveOrSystemDriveTab.DiskTreeRows;
    public FastObservableCollection<DiskTreeQuickJumpItem> DiskTreeQuickJumpItems => ActiveOrSystemDriveTab.DiskTreeQuickJumpItems;
    public FastObservableCollection<DiskTreeBreadcrumbItem> DiskTreeBreadcrumbs => ActiveOrSystemDriveTab.DiskTreeBreadcrumbs;
    public FastObservableCollection<DiskTreeRelocatedEntry> DiskTreeRelocatedEntries => ActiveOrSystemDriveTab.DiskTreeRelocatedEntries;
    public FastObservableCollection<DriveOption> DiskTreeTargetDrives => ActiveOrSystemDriveTab.DiskTreeTargetDrives;

    public bool IsDiskTreeScanning => ActiveDiskTreeDrive?.IsDiskTreeScanning ?? false;
    public bool IsAnyDiskTreeScanning => DiskTreeDriveTabs.Any(t => t.IsDiskTreeScanning);
    public bool HasDiskTreeData => ActiveDiskTreeDrive?.HasDiskTreeData ?? false;
    public bool HasDiskTreeTargetDrives => ActiveDiskTreeDrive?.HasDiskTreeTargetDrives ?? false;
    public bool HasDiskTreeRelocatedEntries => ActiveDiskTreeDrive?.HasDiskTreeRelocatedEntries ?? false;
    public bool HasNoDiskTreeRelocatedEntries => ActiveDiskTreeDrive?.HasNoDiskTreeRelocatedEntries ?? true;
    public int DiskTreeRelocatedCount => ActiveDiskTreeDrive?.DiskTreeRelocatedCount ?? 0;
    public bool HasDiskTreeEmptyPlaceholder => ActiveDiskTreeDrive?.HasDiskTreeEmptyPlaceholder ?? true;
    public string DiskTreeSummaryCaption => ActiveDiskTreeDrive?.DiskTreeSummaryCaption ?? "";
    public string DiskTreeScanButtonText => ActiveOrSystemDriveTab.DiskTreeScanButtonText;
    public string DiskTreeScanButtonGlyph => ActiveOrSystemDriveTab.DiskTreeScanButtonGlyph;

    public bool HideSmallDiskTreeItems
    {
        get => ActiveOrSystemDriveTab.HideSmallDiskTreeItems;
        set
        {
            if (ActiveOrSystemDriveTab.HideSmallDiskTreeItems != value)
                ActiveOrSystemDriveTab.HideSmallDiskTreeItems = value;
        }
    }

    public DriveOption? SelectedDiskTreeTargetDrive
    {
        get => ActiveOrSystemDriveTab.SelectedDiskTreeTargetDrive;
        set
        {
            if (!ReferenceEquals(ActiveOrSystemDriveTab.SelectedDiskTreeTargetDrive, value))
                ActiveOrSystemDriveTab.SelectedDiskTreeTargetDrive = value;
        }
    }

    public DiskTreeRow? SelectedDiskTreeRow
    {
        get => ActiveOrSystemDriveTab.SelectedDiskTreeRow;
        set
        {
            if (!ReferenceEquals(ActiveOrSystemDriveTab.SelectedDiskTreeRow, value))
                ActiveOrSystemDriveTab.SelectedDiskTreeRow = value;
        }
    }

    // Unified Hero Card properties for the Disk Space tab (Cleanup shows C: + reclaimable; Tree shows active drive).
    public string DiskSpaceHeroTitle =>
        IsDiskSpaceTreeMode && ActiveDiskTreeDrive is { DriveUsageText.Length: > 0 } active
            ? active.DriveUsageText
            : SystemDriveUsageText;

    public string DiskSpaceHeroSubtitle =>
        IsDiskSpaceTreeMode && ActiveDiskTreeDrive is { DriveSubtitleText.Length: > 0 } active
            ? active.DriveSubtitleText
            : SelectedTabDescription;

    public string DiskSpaceHeroBadgeText =>
        IsDiskSpaceTreeMode
            ? (ActiveDiskTreeDrive?.DriveUsedPercentText ?? "")
            : DiskSpaceSummaryText;

    public bool HasDiskSpaceHeroBadge => DiskSpaceHeroBadgeText.Length > 0;

    public double DiskSpaceHeroUsedPercent =>
        IsDiskSpaceTreeMode && ActiveDiskTreeDrive is { DriveInfo.TotalBytes: > 0 } active
            ? active.DriveUsedPercent
            : SystemDriveUsedPercent;

    public bool IsDiskSpaceHeroUsageHigh => DiskSpaceHeroUsedPercent is >= 80 and < 90;
    public bool IsDiskSpaceHeroUsageCritical => DiskSpaceHeroUsedPercent >= 90;

    internal string DiskTreeScanProgressTitle =>
        ActiveDiskTreeDrive?.ScanProgressTitle ?? Localizer.Get("DiskTreeProgressScanningTitle");

    internal string DiskTreeScanProgressStatsText =>
        ActiveDiskTreeDrive?.ScanProgressStatsText ?? "";

    internal string DiskTreeScanProgressDetailText =>
        ActiveDiskTreeDrive?.ScanProgressDetailText ?? "";

    private DiskSpaceAnalysisViewModel EnsureSystemDriveTab()
    {
        if (_systemDriveTab is not null)
            return _systemDriveTab;

        var sysTab = CreateDriveTab(AnalyzableDriveOption.CreateSystemPlaceholder());
        _systemDriveTab = sysTab;
        if (!DiskTreeDriveTabs.Contains(sysTab))
            DiskTreeDriveTabs.Insert(0, sysTab);
        if (ActiveDiskTreeDrive is null)
            ActiveDiskTreeDrive = sysTab;
        return sysTab;
    }

    private DiskSpaceAnalysisViewModel CreateDriveTab(AnalyzableDriveOption driveInfo)
    {
        var tab = new DiskSpaceAnalysisViewModel(this, driveInfo, probe: _probe);
        tab.ScrollToDiskTreeRowRequested += idx =>
        {
            if (ReferenceEquals(ActiveDiskTreeDrive, tab))
                ScrollToDiskTreeRowRequested?.Invoke(idx);
        };
        tab.AskAiForDiskTreeRowRequested += row => AskAiForDiskTreeRowRequested?.Invoke(row);
        tab.JumpToDedicatedMigratorRequested += key => _ = JumpToDedicatedMigratorAsync(key);
        tab.DriveBecameUnavailable += OnDriveTabBecameUnavailable;
        return tab;
    }

    private void OnDriveTabBecameUnavailable(DiskSpaceAnalysisViewModel tab)
    {
        if (!_probe)
            _ = RefreshDiskTreeDrivesAsync();
    }

    partial void OnActiveDiskTreeDriveChanging(DiskSpaceAnalysisViewModel? oldValue, DiskSpaceAnalysisViewModel? newValue)
    {
        if (oldValue is not null && !ReferenceEquals(oldValue, newValue))
            SavingDiskTreeScrollOffset?.Invoke(oldValue);
    }

    partial void OnActiveDiskTreeDriveChanged(DiskSpaceAnalysisViewModel? oldValue, DiskSpaceAnalysisViewModel? newValue)
    {
        if (_subscribedActiveDrive is not null)
        {
            _subscribedActiveDrive.PropertyChanged -= OnActiveDrivePropertyChanged;
            _subscribedActiveDrive.IsSelectedTab = false;
            _subscribedActiveDrive = null;
        }

        if (newValue is not null)
        {
            _subscribedActiveDrive = newValue;
            newValue.IsSelectedTab = true;
            newValue.PropertyChanged += OnActiveDrivePropertyChanged;
            RestoringDiskTreeScrollOffset?.Invoke(newValue);
        }

        NotifyDiskSpaceProgressChangedImmediate();
    }

    private void OnActiveDrivePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, ActiveDiskTreeDrive))
            return;

        switch (e.PropertyName)
        {
            case nameof(DiskSpaceAnalysisViewModel.IsDiskTreeScanning):
                OnPropertyChanged(nameof(IsDiskTreeScanning));
                OnPropertyChanged(nameof(IsDiskSpaceActive));
                OnPropertyChanged(nameof(IsDiskSpaceProgressVisible));
                OnPropertyChanged(nameof(IsAnyOperationActive));
                OnPropertyChanged(nameof(CanScanDiskSpace));
                OnPropertyChanged(nameof(DiskTreeScanButtonText));
                OnPropertyChanged(nameof(DiskTreeScanButtonGlyph));
                OnPropertyChanged(nameof(HasDiskTreeEmptyPlaceholder));
                ScanDiskSpaceCommand.NotifyCanExecuteChanged();
                NotifyDiskSpaceProgressChangedImmediate();
                break;
            case nameof(DiskSpaceAnalysisViewModel.HasDiskTreeData):
                OnPropertyChanged(nameof(HasDiskTreeData));
                OnPropertyChanged(nameof(HasDiskTreeEmptyPlaceholder));
                OnPropertyChanged(nameof(IsNoSearchResultsVisible));
                break;
            case nameof(DiskSpaceAnalysisViewModel.HideSmallDiskTreeItems):
                OnPropertyChanged(nameof(HideSmallDiskTreeItems));
                break;
            case nameof(DiskSpaceAnalysisViewModel.SelectedDiskTreeTargetDrive):
                OnPropertyChanged(nameof(SelectedDiskTreeTargetDrive));
                break;
            case nameof(DiskSpaceAnalysisViewModel.SelectedDiskTreeRow):
                OnPropertyChanged(nameof(SelectedDiskTreeRow));
                break;
            case nameof(DiskSpaceAnalysisViewModel.DiskTreeSummaryCaption):
                OnPropertyChanged(nameof(DiskTreeSummaryCaption));
                break;
            case nameof(DiskSpaceAnalysisViewModel.HasDiskTreeTargetDrives):
                OnPropertyChanged(nameof(HasDiskTreeTargetDrives));
                break;
            case nameof(DiskSpaceAnalysisViewModel.HasDiskTreeRelocatedEntries):
                OnPropertyChanged(nameof(HasDiskTreeRelocatedEntries));
                break;
            case nameof(DiskSpaceAnalysisViewModel.HasNoDiskTreeRelocatedEntries):
                OnPropertyChanged(nameof(HasNoDiskTreeRelocatedEntries));
                break;
            case nameof(DiskSpaceAnalysisViewModel.DiskTreeRelocatedCount):
                OnPropertyChanged(nameof(DiskTreeRelocatedCount));
                break;
            case nameof(DiskSpaceAnalysisViewModel.DriveUsageText):
            case nameof(DiskSpaceAnalysisViewModel.DriveSubtitleText):
            case nameof(DiskSpaceAnalysisViewModel.DriveUsedPercent):
            case nameof(DiskSpaceAnalysisViewModel.DriveUsedPercentText):
                NotifyDiskSpaceHeroChanged();
                break;
            case nameof(DiskSpaceAnalysisViewModel.IsUnavailable):
                OnPropertyChanged(nameof(HasDiskTreeEmptyPlaceholder));
                OnPropertyChanged(nameof(HasDiskTreeTargetDrives));
                break;
        }
    }

    internal void NotifyDiskSpaceHeroChanged()
    {
        OnPropertyChanged(nameof(DiskSpaceHeroTitle));
        OnPropertyChanged(nameof(DiskSpaceHeroSubtitle));
        OnPropertyChanged(nameof(DiskSpaceHeroBadgeText));
        OnPropertyChanged(nameof(HasDiskSpaceHeroBadge));
        OnPropertyChanged(nameof(DiskSpaceHeroUsedPercent));
        OnPropertyChanged(nameof(IsDiskSpaceHeroUsageHigh));
        OnPropertyChanged(nameof(IsDiskSpaceHeroUsageCritical));
    }

    internal void NotifyDiskTreeScanProgress(DiskSpaceAnalysisViewModel tab)
    {
        OnPropertyChanged(nameof(IsAnyOperationActive));
        OnPropertyChanged(nameof(IsDiskSpaceActive));
        if (ReferenceEquals(tab, ActiveDiskTreeDrive))
            NotifyDiskSpaceProgressChangedImmediate();
    }

    internal void NotifyDiskTreeSelectionOrSearchChanged(DiskSpaceAnalysisViewModel tab)
    {
        if (ReferenceEquals(tab, ActiveDiskTreeDrive))
            OnPropertyChanged(nameof(IsNoSearchResultsVisible));
    }

    internal void RememberSystemMftSnapshot(NtfsVolumeSnapshot snapshot) =>
        _lastSystemMftSnapshot = snapshot;

    partial void OnDiskSpaceSubViewChanged(DiskSpaceSubViewMode value)
    {
        if (value == DiskSpaceSubViewMode.Tree)
            EnsureDiskTreeReadyOnSwitch();
        else if (_diskSpaceGroupsDirty)
            RefreshDisplayedDiskSpaceGroups();
        NotifyDiskSpaceProgressChangedImmediate();
    }

    [RelayCommand]
    private void SelectDiskSpaceCleanupMode() => DiskSpaceSubView = DiskSpaceSubViewMode.Cleanup;

    [RelayCommand]
    private void SelectDiskSpaceTreeMode() => DiskSpaceSubView = DiskSpaceSubViewMode.Tree;

    internal Task OnSystemMftSnapshotCapturedAsync(NtfsVolumeSnapshot snapshot)
    {
        _lastSystemMftSnapshot = snapshot;
        var sysTab = EnsureSystemDriveTab();
        if (IsDiskSpaceTreeMode && !sysTab.IsDiskTreeScanning && !sysTab.DiskTreeIndex.HasIndex)
            return sysTab.LoadFromSharedMftSnapshotAsync(snapshot);

        if (IsDiskSpaceTreeMode && !sysTab.IsDiskTreeScanning
            && string.Equals(sysTab.DiskTreeIndex.RootPath, snapshot.VolumeRoot, StringComparison.OrdinalIgnoreCase))
            return sysTab.LoadFromSharedMftSnapshotAsync(snapshot, preserveExpansion: true);

        return Task.CompletedTask;
    }

    private void EnsureDiskTreeReadyOnSwitch()
    {
        using var _total = Mcp.DiskSpaceTreeSwitchProbe.Measure("EnsureDiskTreeReadyOnSwitch");
        var sysTab = EnsureSystemDriveTab();
        var active = ActiveDiskTreeDrive ?? sysTab;
        if (!ReferenceEquals(ActiveDiskTreeDrive, active))
            ActiveDiskTreeDrive = active;

        using (Mcp.DiskSpaceTreeSwitchProbe.Measure("EnsureDiskTreeQuickJumps"))
            active.EnsureQuickJumps();

        if (!_probe)
            _ = RefreshDiskTreeDrivesAsync();

        if (active.DiskTreeIndex.HasIndex)
        {
            active.EnsureRowsFreshOnActivate();
            return;
        }

        if (active.IsSystemDrive && _lastSystemMftSnapshot is { } snapshot)
        {
            _ = active.LoadFromSharedMftSnapshotAsync(snapshot);
            return;
        }

        if (active.IsSystemDrive && !_probe && !SuppressTabScan && !active.IsDiskTreeScanning && !IsDiskSpaceScanning)
        {
            active.HasVisited = true;
            _ = active.ScanDiskTreeAsync();
        }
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
    }

    internal void RefreshAnalyzableDrivesCore()
    {
        var drives = DiskSpaceItemManager.GetAnalyzableDrives();
        ApplyAnalyzableDrivesSnapshot(drives);
    }

    internal void ApplyAnalyzableDrivesSnapshot(IReadOnlyList<AnalyzableDriveOption> drives)
    {
        EnsureSystemDriveTab();
        var allTargetDrives = DiskSpaceItemManager.ToTargetDrives(drives);

        var ordered = drives
            .OrderByDescending(d => d.IsSystemDrive)
            .ThenBy(d => d.Root, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var presentRoots = new HashSet<string>(
            ordered.Select(d => d.Root),
            StringComparer.OrdinalIgnoreCase
        );

        var existingByRoot = new Dictionary<string, DiskSpaceAnalysisViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var tab in DiskTreeDriveTabs)
            existingByRoot[tab.DriveRoot] = tab;

        // Handle drives that vanished / became unready: cancel scans, clear stale data, dispose & remove.
        var removedActiveDriveLetter = (string?)null;
        foreach (var tab in DiskTreeDriveTabs.ToList())
        {
            if (presentRoots.Contains(tab.DriveRoot))
                continue;
            if (tab.IsSystemDrive)
                continue;

            var wasActive = ReferenceEquals(ActiveDiskTreeDrive, tab);
            if (wasActive)
                removedActiveDriveLetter = tab.DriveLetter;

            tab.MarkUnavailable();
            DiskTreeDriveTabs.Remove(tab);
            existingByRoot.Remove(tab.DriveRoot);
            tab.Dispose();
        }

        // Upsert tabs in canonical sorted order while preserving existing instances & live scans/indices.
        var desiredOrder = new List<DiskSpaceAnalysisViewModel>(ordered.Count);
        foreach (var info in ordered)
        {
            if (existingByRoot.TryGetValue(info.Root, out var existingTab))
            {
                existingTab.UpdateDriveInfo(info, allTargetDrives);
                desiredOrder.Add(existingTab);
            }
            else
            {
                var created = CreateDriveTab(info);
                created.ApplyTargetDrives(allTargetDrives);
                existingByRoot[info.Root] = created;
                desiredOrder.Add(created);
            }
        }

        // Preserve system drive tab if snapshot did not include it (e.g. synthetic probe without C:).
        if (_systemDriveTab is not null && !desiredOrder.Contains(_systemDriveTab))
            desiredOrder.Insert(0, _systemDriveTab);

        if (!AreTabSequencesReferenceEqual(DiskTreeDriveTabs, desiredOrder))
            DiskTreeDriveTabs.Replace(desiredOrder);

        if (removedActiveDriveLetter is not null || ActiveDiskTreeDrive is null || !DiskTreeDriveTabs.Contains(ActiveDiskTreeDrive))
        {
            var fallback = _systemDriveTab is not null && DiskTreeDriveTabs.Contains(_systemDriveTab)
                ? _systemDriveTab
                : DiskTreeDriveTabs.FirstOrDefault();
            if (fallback is not null)
                SelectDiskTreeDriveTab(fallback, autoScanIfFirstVisit: false);
            if (removedActiveDriveLetter is not null)
                SetStatus("DiskTreeDriveUnavailableStatus", removedActiveDriveLetter);
        }
    }

    private static bool AreTabSequencesReferenceEqual(
        IReadOnlyList<DiskSpaceAnalysisViewModel> a,
        IReadOnlyList<DiskSpaceAnalysisViewModel> b
    )
    {
        if (a.Count != b.Count)
            return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!ReferenceEquals(a[i], b[i]))
                return false;
        }
        return true;
    }

    internal DiskSpaceAnalysisViewModel? TryGetDriveTab(string? driveInput)
    {
        var normalized = RelocationPathMapper.NormalizeDriveRoot(driveInput);
        if (string.IsNullOrEmpty(normalized))
            return null;

        EnsureSystemDriveTab();
        return DiskTreeDriveTabs.FirstOrDefault(t =>
            string.Equals(t.DriveRoot, normalized, StringComparison.OrdinalIgnoreCase));
    }

    internal DiskSpaceAnalysisViewModel? TryGetDriveTabForPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        return TryGetDriveTab(Path.GetPathRoot(path));
    }

    [RelayCommand]
    private void SelectDiskTreeDriveTabCommandTarget(DiskSpaceAnalysisViewModel? tab)
    {
        if (tab is not null)
            SelectDiskTreeDriveTab(tab, autoScanIfFirstVisit: true);
    }

    internal (DiskSpaceAnalysisViewModel? Tab, string? Error) SelectDiskTreeDrive(
        string? driveInput,
        bool autoScanIfFirstVisit = true
    )
    {
        var normalized = RelocationPathMapper.NormalizeDriveRoot(driveInput);
        if (string.IsNullOrEmpty(normalized))
            return (null, $"Invalid drive: '{driveInput}'.");

        SelectedTabIndex = DiskSpaceTabIndex;
        DiskSpaceSubView = DiskSpaceSubViewMode.Tree;

        var tab = TryGetDriveTab(normalized);
        if (tab is null && !_probe)
        {
            RefreshAnalyzableDrivesCore();
            tab = TryGetDriveTab(normalized);
        }

        if (tab is null)
            return (null, $"Drive '{normalized}' is not available or not ready.");

        SelectDiskTreeDriveTab(tab, autoScanIfFirstVisit: autoScanIfFirstVisit);
        return (tab, null);
    }

    internal void SelectDiskTreeDriveTab(DiskSpaceAnalysisViewModel tab, bool autoScanIfFirstVisit = true)
    {
        using var _probeScope = Mcp.DiskSpaceTreeSwitchProbe.Measure("SelectDiskTreeDriveTab", tab.DriveRoot);

        if (ReferenceEquals(ActiveDiskTreeDrive, tab))
        {
            if (tab.DiskTreeIndex.HasIndex)
                tab.EnsureRowsFreshOnActivate();
            else if (tab.IsSystemDrive && _lastSystemMftSnapshot is { } snap && !tab.IsDiskTreeScanning)
                _ = tab.LoadFromSharedMftSnapshotAsync(snap);
            else if (autoScanIfFirstVisit && !tab.HasVisited && !tab.IsDiskTreeScanning && !tab.IsUnavailable
                     && !_probe && !SuppressTabScan && !(tab.IsSystemDrive && IsDiskSpaceScanning))
            {
                tab.HasVisited = true;
                _ = tab.ScanDiskTreeAsync();
            }
            return;
        }

        ActiveDiskTreeDrive = tab;

        if (tab.DiskTreeIndex.HasIndex)
        {
            tab.EnsureRowsFreshOnActivate();
            return;
        }

        if (tab.IsSystemDrive && _lastSystemMftSnapshot is { } snapshot)
        {
            tab.HasVisited = true;
            _ = tab.LoadFromSharedMftSnapshotAsync(snapshot);
            return;
        }

        if (autoScanIfFirstVisit && !tab.HasVisited && !tab.IsDiskTreeScanning && !tab.IsUnavailable
            && !_probe && !SuppressTabScan && !(tab.IsSystemDrive && IsDiskSpaceScanning))
        {
            tab.HasVisited = true;
            _ = tab.ScanDiskTreeAsync();
        }
    }

    internal void MarkAllDiskTreeTabsRowsDirty()
    {
        foreach (var tab in DiskTreeDriveTabs)
            tab.MarkRowsDirty();
    }

    internal void EnsureDiskTreeQuickJumps() => ActiveOrSystemDriveTab.EnsureQuickJumps();

    internal void RefreshDiskTreeTargetDrives(IReadOnlyList<DriveOption>? overrideDrives = null) =>
        ActiveOrSystemDriveTab.RefreshTargetDrives(overrideDrives);

    internal void RefreshDiskTreeRelocatedEntries() =>
        ActiveOrSystemDriveTab.RefreshDiskTreeRelocatedEntries();

    internal void RefreshDiskTreeRows(string? selectRowKeyOverride = null) =>
        ActiveOrSystemDriveTab.RefreshDiskTreeRows(selectRowKeyOverride);

    internal Task ScanDiskTreeAsync(string? rootPath = null, bool forceWin32 = false) =>
        ActiveOrSystemDriveTab.ScanDiskTreeAsync(rootPath, forceWin32);

    [RelayCommand]
    private Task ScanOrCancelDiskTree() => ActiveOrSystemDriveTab.ScanOrCancelDiskTreeCommand.ExecuteAsync(null);

    [RelayCommand]
    private void SelectDiskTreeRow(DiskTreeRow? row) => ActiveOrSystemDriveTab.SelectDiskTreeRowCommand.Execute(row);

    [RelayCommand]
    private Task ToggleDiskTreeRow(DiskTreeRow? row) =>
        row is null ? Task.CompletedTask : ToggleDiskTreeRowAsync(row);

    internal Task ToggleDiskTreeRowAsync(DiskTreeRow row) => ActiveOrSystemDriveTab.ToggleDiskTreeRowAsync(row);

    [RelayCommand]
    private void CollapseAllDiskTree() => ActiveOrSystemDriveTab.CollapseAllDiskTreeCommand.Execute(null);

    [RelayCommand]
    private void NavigateToDiskTreePath(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            NavigateToDiskTreePathCore(path, expandTarget: true);
    }

    internal bool NavigateToDiskTreePathCore(string path, bool expandTarget = true)
    {
        if (TryGetDriveTabForPath(path) is { } targetTab && !ReferenceEquals(ActiveDiskTreeDrive, targetTab))
            SelectDiskTreeDriveTab(targetTab, autoScanIfFirstVisit: false);
        return ActiveOrSystemDriveTab.NavigateToDiskTreePathCore(path, expandTarget);
    }

    internal int IndexOfDiskTreeRow(string rowKey) => ActiveOrSystemDriveTab.IndexOfDiskTreeRow(rowKey);

    internal Task<bool> HandleDiskTreeKeyNavigationAsync(string key) =>
        ActiveOrSystemDriveTab.HandleDiskTreeKeyNavigationAsync(key);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RelocateDiskTreeRow(DiskTreeRow? row) => ActiveOrSystemDriveTab.RelocateDiskTreeRowCommand.ExecuteAsync(row);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RetargetDiskTreeRow(DiskTreeRow? row) => ActiveOrSystemDriveTab.RetargetDiskTreeRowCommand.ExecuteAsync(row);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RestoreDiskTreeRow(DiskTreeRow? row) => ActiveOrSystemDriveTab.RestoreDiskTreeRowCommand.ExecuteAsync(row);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RestoreRelocatedEntry(DiskTreeRelocatedEntry? entry) => ActiveOrSystemDriveTab.RestoreRelocatedEntryCommand.ExecuteAsync(entry);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task DeleteDiskTreeRow(DiskTreeRow? row) => ActiveOrSystemDriveTab.DeleteDiskTreeRowCommand.ExecuteAsync(row);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RescanDiskTreeRow(DiskTreeRow? row) => ActiveOrSystemDriveTab.RescanDiskTreeRowCommand.ExecuteAsync(row);

    [RelayCommand]
    private void JumpToParentDiskTreeRow(DiskTreeRow? row)
    {
        if (row is not null)
            JumpToParentDiskTreeRowCore(row);
    }

    internal bool JumpToParentDiskTreeRowCore(DiskTreeRow row) => ActiveOrSystemDriveTab.JumpToParentDiskTreeRowCore(row);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task JumpToDedicatedDiskTreeRow(DiskTreeRow? row) => ActiveOrSystemDriveTab.JumpToDedicatedDiskTreeRowCommand.ExecuteAsync(row);

    [RelayCommand]
    private void OpenDiskTreePathInExplorer(DiskTreeRow? row) => ActiveOrSystemDriveTab.OpenDiskTreePathInExplorerCommand.Execute(row);

    [RelayCommand]
    private void OpenDiskTreeTargetInExplorer(DiskTreeRow? row) => ActiveOrSystemDriveTab.OpenDiskTreeTargetInExplorerCommand.Execute(row);

    [RelayCommand]
    private Task CopyDiskTreePath(DiskTreeRow? row) => ActiveOrSystemDriveTab.CopyDiskTreePathCommand.ExecuteAsync(row);

    [RelayCommand]
    private Task CopyDiskTreeTargetPath(DiskTreeRow? row) => ActiveOrSystemDriveTab.CopyDiskTreeTargetPathCommand.ExecuteAsync(row);

    [RelayCommand]
    private void LocateRelocatedEntryInTree(DiskTreeRelocatedEntry? entry) => ActiveOrSystemDriveTab.LocateRelocatedEntryInTreeCommand.Execute(entry);

    [RelayCommand]
    private void OpenRelocatedEntryTargetInExplorer(DiskTreeRelocatedEntry? entry) => ActiveOrSystemDriveTab.OpenRelocatedEntryTargetInExplorerCommand.Execute(entry);

    [RelayCommand]
    private void OpenRelocatedEntrySourceInExplorer(DiskTreeRelocatedEntry? entry) => ActiveOrSystemDriveTab.OpenRelocatedEntrySourceInExplorerCommand.Execute(entry);

    [RelayCommand]
    private Task CopyRelocatedEntryTargetPath(DiskTreeRelocatedEntry? entry) => ActiveOrSystemDriveTab.CopyRelocatedEntryTargetPathCommand.ExecuteAsync(entry);

    [RelayCommand]
    private void AskAiForDiskTreeRow(DiskTreeRow? row) => ActiveOrSystemDriveTab.AskAiForDiskTreeRowCommand.Execute(row);

    internal static string BuildExplorerArguments(string path, bool selectItem) =>
        DiskTreeExplorerHelper.BuildExplorerArguments(path, selectItem);

    // ---------- Shared Confirmation Dialogs & Mutation Orchestration ----------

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

        var lockDirs = new List<string> { plan.SourcePath };
        if (plan.IsSourceJunction && !string.IsNullOrWhiteSpace(plan.CurrentJunctionTarget))
            lockDirs.Add(plan.CurrentJunctionTarget);
        if (!string.IsNullOrWhiteSpace(plan.Route.CurrentRelocatedTarget))
            lockDirs.Add(plan.Route.CurrentRelocatedTarget);

        var lockOutcome = await EnsureDirectoriesUnlockedBeforeMigrationAsync(lockDirs, dialogOwner);
        if (lockOutcome == DirectoryLockCheckOutcome.Cancelled)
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
            showCompletionNotice: true,
            skipPreLockCheck: lockOutcome == DirectoryLockCheckOutcome.ProceedIgnoringLocks
        );

        if (!outcome.Succeeded && !outcome.Cancelled && !string.IsNullOrWhiteSpace(outcome.Error))
        {
            reportError(outcome.Error);
            if (!_probe)
            {
                await ShowMessageDialogAsync(
                    Localizer.Get("DiskTreeOperationFailedTitle"),
                    outcome.Error,
                    ButtonEnum.Ok,
                    MsBox.Avalonia.Enums.Icon.Warning
                );
            }
        }
    }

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
        {
            reportError(outcome.Error);
            if (!_probe)
            {
                await ShowMessageDialogAsync(
                    Localizer.Get("DiskTreeOperationFailedTitle"),
                    outcome.Error,
                    ButtonEnum.Ok,
                    MsBox.Avalonia.Enums.Icon.Warning
                );
            }
        }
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
        RefreshSystemDriveUsage();
        if (!_probe)
            await RefreshDiskTreeDrivesAsync();

        DiskTreeMutationCompleted?.Invoke(outcome, mutatedIndex);

        RefreshDiskSpaceGroupTargetDrives();
        UpdateDiskSpaceSummary();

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
        NotifyDiskSpaceHeroChanged();
        foreach (var tab in DiskTreeDriveTabs)
            tab.NotifyLanguageChanged();
    }

    private void DisposeDiskTreeTabs()
    {
        if (_subscribedActiveDrive is not null)
        {
            _subscribedActiveDrive.PropertyChanged -= OnActiveDrivePropertyChanged;
            _subscribedActiveDrive = null;
        }

        foreach (var tab in DiskTreeDriveTabs.ToList())
            tab.Dispose();
        DiskTreeDriveTabs.Clear();
        _systemDriveTab = null;
        ActiveDiskTreeDrive = null;
    }
}
