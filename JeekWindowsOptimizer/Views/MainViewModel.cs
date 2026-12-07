using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using MsBox.Avalonia;
using MsBox.Avalonia.Dto;
using MsBox.Avalonia.Enums;
using ZLogger;

namespace JeekWindowsOptimizer;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private static readonly ILogger Log = LogManager.CreateLogger<MainViewModel>();
    private const string ApplicationTitle = "Jeek Windows Optimizer";
    private const string ProjectHomepageUrl = "https://github.com/tifish/JeekWindowsOptimizer";
    internal const int DiskSpaceTabIndex = 3;
    private const int StartupTabIndex = 4;
    private const int ToolsTabIndex = 5;
    private bool _uncheckedOptimizationItemsDirty;
    private static readonly char[] SearchTermSeparators = [' ', '\t', '\r', '\n'];
    private static readonly TimeSpan UpdateInitialDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan UpdatePollInterval = TimeSpan.FromMinutes(15);
    private DateTime _lastUpdateCheckUtc = DateTime.MinValue;
    private readonly CancellationTokenSource _autoUpdateCancellation = new();
    private bool _autoUpdateLoopStarted;
    private bool _isLoadingAutoUpdateSetting;
    private bool _updateInProgress;
    private bool _switchingStorageLocation;
    private bool _suppressOptimizationRefresh;
    private bool _suppressGroupNavSelection;

    /// <summary>
    /// Set while the left-nav selection is being driven by the content pane's scroll position.
    /// The selection still has to be remembered, but it must not scroll the content back.
    /// </summary>
    private bool _syncingNavFromScroll;
    private string? _selectedOptimizationNavKey;
    private string? _selectedToolNavKey;
    private readonly Dictionary<string, bool> _optimizationGroupExpanded = new(
        StringComparer.Ordinal
    );
    private readonly Dictionary<string, bool> _toolGroupExpanded = new(StringComparer.Ordinal);

    // Segoe Fluent Icons (Segoe MDL2 Assets fall-back on Win10): Brightness / QuietHours / Contrast.
    private const string ThemeLightGlyph = "\uE706";
    private const string ThemeDarkGlyph = "\uE708";
    private const string ThemeSystemGlyph = "\uE7A1";

    public MainViewModel()
    {
        Localizer.LanguageChanged += OnLanguageChanged;
        AppSettingsStore.RoamingSettingsReloaded += OnRoamingSettingsReloaded;
        RefreshLanguageMenuCheckState();
        RefreshThemeMenuCheckState();
        RefreshUpdateIntervalMenuCheckState();
        RefreshStorageModeMenuCheckState();
        _isLoadingAutoUpdateSetting = true;
        IsAutoUpdateEnabled = AppSettingsStore.Roaming.AutoUpdate;
        _isLoadingAutoUpdateSetting = false;
        ShowOnlyNotOptimized = AppSettingsStore.Roaming.ShowOnlyNotOptimized;
        LoadStartupSettings();
    }

    private void OnRoamingSettingsReloaded()
    {
        Dispatcher.UIThread.Post(() =>
        {
            RefreshLanguageMenuCheckState();
            RefreshThemeMenuCheckState();
            RefreshUpdateIntervalMenuCheckState();
            RefreshStorageModeMenuCheckState();
            _isLoadingAutoUpdateSetting = true;
            IsAutoUpdateEnabled = AppSettingsStore.Roaming.AutoUpdate;
            _isLoadingAutoUpdateSetting = false;
            ShowOnlyNotOptimized = AppSettingsStore.Roaming.ShowOnlyNotOptimized;
            LoadStartupSettings();
        });
    }

    public string WindowTitle
    {
        get
        {
            var localCommitCount = AutoUpdate.GetLocalCommitCount();
            return localCommitCount > 0
                ? $"{ApplicationTitle} - {string.Format(Localizer.Get("BuildVersion"), localCommitCount)}"
                : ApplicationTitle;
        }
    }

    public string CurrentVersionMenuHeader =>
        string.Format(Localizer.Get("CurrentVersionHeader"), VersionDisplay);

    public string VersionFooterText => VersionDisplay;

    private static string VersionDisplay
    {
        get
        {
            var localCommitCount = AutoUpdate.GetLocalCommitCount();
            if (localCommitCount > 0)
                return string.Format(Localizer.Get("BuildVersion"), localCommitCount);
            return string.IsNullOrEmpty(AutoUpdate.BuildTimeText)
                ? Localizer.Get("DevelopmentBuild")
                : $"{Localizer.Get("DevelopmentBuild")} ({AutoUpdate.BuildTimeText})";
        }
    }

    [ObservableProperty]
    public partial bool IsSystemLanguageMenuChecked { get; set; }

    [ObservableProperty]
    public partial bool IsEnglishMenuChecked { get; set; }

    [ObservableProperty]
    public partial bool IsChineseMenuChecked { get; set; }

    [ObservableProperty]
    public partial bool IsLightThemeMenuChecked { get; set; }

    [ObservableProperty]
    public partial bool IsDarkThemeMenuChecked { get; set; }

    [ObservableProperty]
    public partial bool IsSystemThemeMenuChecked { get; set; }

    [ObservableProperty]
    public partial string CurrentThemeGlyph { get; set; } = ThemeSystemGlyph;

    [ObservableProperty]
    public partial bool IsAutoUpdateEnabled { get; set; }

    partial void OnIsAutoUpdateEnabledChanged(bool value)
    {
        if (!_isLoadingAutoUpdateSetting)
            AppSettingsStore.SetAutoUpdate(value);
    }

    [ObservableProperty]
    public partial bool IsUpdateInterval6HoursChecked { get; set; }

    [ObservableProperty]
    public partial bool IsUpdateIntervalDailyChecked { get; set; }

    [ObservableProperty]
    public partial bool IsUpdateIntervalWeeklyChecked { get; set; }

    [ObservableProperty]
    public partial bool IsUpdateIntervalNeverChecked { get; set; }

    [ObservableProperty]
    public partial bool IsStorageModeDefaultChecked { get; set; }

    [ObservableProperty]
    public partial bool IsStorageModePortableChecked { get; set; }

    [ObservableProperty]
    public partial bool IsStorageModeCustomChecked { get; set; }

    private void RefreshLanguageMenuCheckState()
    {
        var followSystem = AppSettingsStore.IsFollowSystemLanguage;
        IsSystemLanguageMenuChecked = followSystem;
        IsEnglishMenuChecked =
            !followSystem
            && string.Equals(Localizer.Language, "en", StringComparison.OrdinalIgnoreCase);
        IsChineseMenuChecked =
            !followSystem
            && string.Equals(Localizer.Language, "zh", StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshUpdateIntervalMenuCheckState()
    {
        var interval = AppSettingsStore.Roaming.AutoUpdateInterval;
        IsUpdateInterval6HoursChecked = interval == AutoUpdateInterval.Every6Hours;
        IsUpdateIntervalDailyChecked = interval == AutoUpdateInterval.Daily;
        IsUpdateIntervalWeeklyChecked = interval == AutoUpdateInterval.Weekly;
        IsUpdateIntervalNeverChecked = interval == AutoUpdateInterval.Never;
    }

    public void RefreshStorageModeMenuCheckState()
    {
        var location = AppSettingsStore.EffectiveStorageLocation;
        IsStorageModeDefaultChecked = location == StorageLocation.UserDirectory;
        IsStorageModePortableChecked = location == StorageLocation.ProgramDirectory;
        IsStorageModeCustomChecked = location == StorageLocation.CustomDirectory;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        RefreshLanguageMenuCheckState();
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(CurrentVersionMenuHeader));
        OnPropertyChanged(nameof(VersionFooterText));
        OnPropertyChanged(nameof(SelectedTabTitle));
        OnPropertyChanged(nameof(OptimizingTabLabel));
        OnPropertyChanged(nameof(AntivirusTabLabel));
        OnPropertyChanged(nameof(PersonalTabLabel));
    }

    private void RefreshThemeMenuCheckState()
    {
        var v = Application.Current?.RequestedThemeVariant ?? ThemeVariant.Default;
        IsLightThemeMenuChecked = v == ThemeVariant.Light;
        IsDarkThemeMenuChecked = v == ThemeVariant.Dark;
        IsSystemThemeMenuChecked = v == ThemeVariant.Default;
        CurrentThemeGlyph =
            v == ThemeVariant.Light ? ThemeLightGlyph
            : v == ThemeVariant.Dark ? ThemeDarkGlyph
            : ThemeSystemGlyph;
    }

    [ObservableProperty]
    public partial int SelectedTabIndex { get; set; }

    private OptimizationItemCategory _selectedCategory;

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsOptimizationTabSelected));
        RefreshOptimizationItemStatesCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsDiskSpaceTabSelected));
        OnPropertyChanged(nameof(IsStartupTabSelected));
        OnPropertyChanged(nameof(IsToolsTabSelected));
        OnPropertyChanged(nameof(CanShowOptimizeButton));
        OnPropertyChanged(nameof(IsNoSearchResultsVisible));
        OnPropertyChanged(nameof(CanShowShowAllButton));
        OnPropertyChanged(nameof(SelectedTabDescription));
        OnPropertyChanged(nameof(SelectedTabTitle));

        if (value < DiskSpaceTabIndex)
            _selectedCategory = (OptimizationItemCategory)value;

        RefreshDisplayedGroups();
        UpdateOptimizeButtonText();
        UpdateSelectedOptimizationProgress();

        if (value == DiskSpaceTabIndex)
            OnDiskSpaceTabSelected();
        else if (value == StartupTabIndex)
            OnStartupTabSelected();
    }

    public string SelectedTabTitle =>
        SelectedTabIndex switch
        {
            0 => Localizer.Get("Optimizing"),
            1 => Localizer.Get("Antivirus"),
            2 => Localizer.Get("Personal"),
            DiskSpaceTabIndex => DiskSpaceTabHeader,
            StartupTabIndex => Localizer.Get("Startup"),
            ToolsTabIndex => Localizer.Get("Tools"),
            _ => "",
        };

    public string SelectedTabDescription =>
        SelectedTabIndex switch
        {
            0 => Localizer.Get("OptimizingDescription"),
            1 => Localizer.Get("AntivirusDescription"),
            2 => Localizer.Get("PersonalDescription"),
            DiskSpaceTabIndex => Localizer.Get("DiskSpaceDescription"),
            StartupTabIndex => Localizer.Get("StartupDescription"),
            ToolsTabIndex => Localizer.Get("ToolsDescription"),
            _ => "",
        };

    public FastObservableCollection<OptimizationGroup> Groups { get; } = [];
    public FastObservableCollection<GroupNavItem> GroupNavItems { get; } = [];
    public List<OptimizationGroup> OptimizingGroups { get; } = [];
    public List<OptimizationGroup> AntivirusGroups { get; } = [];
    public List<OptimizationGroup> PersonalGroups { get; } = [];
    public List<ToolGroup> AllToolGroups { get; } = [];
    public FastObservableCollection<ToolGroup> ToolGroups { get; } = [];
    public FastObservableCollection<GroupNavItem> ToolGroupNavItems { get; } = [];

    /// <summary>
    /// Raised when the left nav should scroll the content pane to a group.
    /// </summary>
    public event EventHandler<object>? ScrollToGroupRequested;

    [ObservableProperty]
    public partial GroupNavItem? SelectedGroupNavItem { get; set; }

    [ObservableProperty]
    public partial GroupNavItem? SelectedToolGroupNavItem { get; set; }

    partial void OnSelectedGroupNavItemChanged(GroupNavItem? value)
    {
        if (_suppressGroupNavSelection)
            return;

        _selectedOptimizationNavKey = value?.NameKey;
        if (_syncingNavFromScroll)
            return;

        RequestScrollToNavTarget(value, isTools: false);
    }

    partial void OnSelectedToolGroupNavItemChanged(GroupNavItem? value)
    {
        if (_suppressGroupNavSelection)
            return;

        _selectedToolNavKey = value?.NameKey;
        if (_syncingNavFromScroll)
            return;

        RequestScrollToNavTarget(value, isTools: true);
    }

    /// <summary>
    ///     Selects the left-nav row for the group the content pane has scrolled to. Deliberately
    ///     one-way: it records the selection but raises no scroll request, otherwise the content
    ///     would jump back under the user's wheel.
    /// </summary>
    public void SyncGroupNavigationToScroll(object group)
    {
        _syncingNavFromScroll = true;
        try
        {
            switch (group)
            {
                case OptimizationGroup optimizationGroup:
                    Select(GroupNavItems, nav => nav.OptimizationGroup == optimizationGroup,
                        item => SelectedGroupNavItem = item);
                    break;
                case ToolGroup toolGroup:
                    Select(ToolGroupNavItems, nav => nav.ToolGroup == toolGroup,
                        item => SelectedToolGroupNavItem = item);
                    break;
                case DiskSpaceGroup diskSpaceGroup:
                    Select(DiskSpaceGroupNavItems, nav => nav.DiskSpaceGroup == diskSpaceGroup,
                        item => SelectedDiskSpaceGroupNavItem = item);
                    break;
                case Startup.StartupGroup startupGroup:
                    Select(StartupGroupNavItems, nav => nav.StartupGroup == startupGroup,
                        item => SelectedStartupGroupNavItem = item);
                    break;
            }
        }
        finally
        {
            _syncingNavFromScroll = false;
        }

        // A group with no nav row (mid-refresh, or filtered out) must leave the current
        // selection alone rather than clearing it.
        static void Select(
            IEnumerable<GroupNavItem> navItems,
            Func<GroupNavItem, bool> match,
            Action<GroupNavItem> assign
        )
        {
            if (navItems.FirstOrDefault(match) is { } found)
                assign(found);
        }
    }

    /// <summary>Explicit activation also navigates when the selected entry has not changed.</summary>
    public void ActivateGroupNavigation(GroupNavItem item)
    {
        if (item.StartupGroup is not null)
        {
            if (SelectedStartupGroupNavItem == item) OnSelectedStartupGroupNavItemChanged(item);
            else SelectedStartupGroupNavItem = item;
        }
        else if (item.DiskSpaceGroup is not null)
        {
            if (SelectedDiskSpaceGroupNavItem == item) OnSelectedDiskSpaceGroupNavItemChanged(item);
            else SelectedDiskSpaceGroupNavItem = item;
        }
        else if (item.ToolGroup is not null)
        {
            if (SelectedToolGroupNavItem == item) OnSelectedToolGroupNavItemChanged(item);
            else SelectedToolGroupNavItem = item;
        }
        else if (item.OptimizationGroup is not null)
        {
            if (SelectedGroupNavItem == item) OnSelectedGroupNavItemChanged(item);
            else SelectedGroupNavItem = item;
        }
    }

    private void RequestScrollToNavTarget(GroupNavItem? value, bool isTools)
    {
        if (value is null)
            return;

        if (isTools)
        {
            if (value.ToolGroup is not { } toolGroup)
                return;
            toolGroup.IsExpanded = true;
            _toolGroupExpanded[toolGroup.NameKey] = true;
            ScrollToGroupRequested?.Invoke(this, toolGroup);
        }
        else
        {
            if (value.OptimizationGroup is not { } group)
                return;
            group.IsExpanded = true;
            _optimizationGroupExpanded[group.NameKey] = true;
            ScrollToGroupRequested?.Invoke(this, group);
        }
    }

    [RelayCommand]
    private void ExpandAllGroups()
    {
        if (IsDiskSpaceTabSelected)
        {
            SetDiskSpaceGroupsExpanded(true);
        }
        else if (IsStartupTabSelected)
        {
            foreach (var group in StartupGroups)
            {
                group.IsExpanded = true;
                _startupGroupExpanded[group.NameKey] = true;
            }
        }
        else if (IsToolsTabSelected)
        {
            foreach (var group in ToolGroups)
            {
                group.IsExpanded = true;
                _toolGroupExpanded[group.NameKey] = true;
            }
        }
        else
        {
            foreach (var group in Groups)
            {
                group.IsExpanded = true;
                _optimizationGroupExpanded[group.NameKey] = true;
            }
        }
    }

    [RelayCommand]
    private void CollapseAllGroups()
    {
        if (IsDiskSpaceTabSelected)
        {
            SetDiskSpaceGroupsExpanded(false);
        }
        else if (IsStartupTabSelected)
        {
            foreach (var group in StartupGroups)
            {
                group.IsExpanded = false;
                _startupGroupExpanded[group.NameKey] = false;
            }
        }
        else if (IsToolsTabSelected)
        {
            foreach (var group in ToolGroups)
            {
                group.IsExpanded = false;
                _toolGroupExpanded[group.NameKey] = false;
            }
        }
        else
        {
            foreach (var group in Groups)
            {
                group.IsExpanded = false;
                _optimizationGroupExpanded[group.NameKey] = false;
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSearchActive))]
    [NotifyPropertyChangedFor(nameof(IsNoSearchResultsVisible))]
    [NotifyPropertyChangedFor(nameof(CanShowShowAllButton))]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNoSearchResultsVisible))]
    public partial bool IsSearchVisible { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNoSearchResultsVisible))]
    [NotifyPropertyChangedFor(nameof(CanShowShowAllButton))]
    public partial bool ShowOnlyNotOptimized { get; set; }

    public bool IsSearchActive => !string.IsNullOrWhiteSpace(SearchText);

    public bool CanShowShowAllButton =>
        !IsSearchActive && ShowOnlyNotOptimized && IsOptimizationTabSelected;

    [RelayCommand]
    private void ShowAllOptimizationItems()
    {
        ShowOnlyNotOptimized = false;
    }

    public bool IsAnyOperationActive => IsBusy || IsDiskSpaceActive || IsStartupActive;

    public bool IsNoSearchResultsVisible =>
        !IsBusy
        && (
            IsOptimizationTabSelected
                && Groups.Count == 0
                && (IsSearchActive || ShowOnlyNotOptimized)
            || IsToolsTabSelected && ToolGroups.Count == 0 && IsSearchActive
            || IsDiskSpaceTabSelected && DiskSpaceGroups.Count == 0 && IsSearchActive
            || IsStartupTabSelected && StartupGroups.Count == 0 && IsSearchActive
        );

    public string NoResultsMessage =>
        IsSearchActive
            ? Localizer.Get("NoSearchResultsInCurrentTab")
            : Localizer.Get("NoUnoptimizedItemsInCurrentTab");

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = Localizer.Get("Initializing");

    [ObservableProperty]
    public partial bool IsBusy { get; set; } = true;

    public bool IsOptimizationTabSelected => SelectedTabIndex < DiskSpaceTabIndex;
    public bool IsToolsTabSelected => SelectedTabIndex == ToolsTabIndex;
    public bool CanShowOptimizeButton => !IsBusy && IsOptimizationTabSelected;

    public bool AreOptimizationItemControlsEnabled => !IsBusy;

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanShowOptimizeButton));
        OnPropertyChanged(nameof(AreOptimizationItemControlsEnabled));
        OnPropertyChanged(nameof(IsNoSearchResultsVisible));
        OnPropertyChanged(nameof(IsAnyOperationActive));
        CheckForUpdatesCommand.NotifyCanExecuteChanged();
        RefreshOptimizationItemStatesCommand.NotifyCanExecuteChanged();
    }

    partial void OnSearchTextChanged(string value)
    {
        RefreshDisplayedGroups();
        UpdateOptimizationTabHeaders();
        ClearSearchCommand.NotifyCanExecuteChanged();
        UpdateOptimizeButtonText();
        OnPropertyChanged(nameof(NoResultsMessage));
    }

    partial void OnShowOnlyNotOptimizedChanged(bool value)
    {
        AppSettingsStore.SetShowOnlyNotOptimized(value);
        if (IsOptimizationTabSelected)
        {
            RefreshDisplayedOptimizationGroups();
            UpdateOptimizeButtonText();
        }
        OnPropertyChanged(nameof(IsNoSearchResultsVisible));
        OnPropertyChanged(nameof(NoResultsMessage));
    }

    [RelayCommand]
    private void ToggleShowOnlyNotOptimized()
    {
        ShowOnlyNotOptimized = !ShowOnlyNotOptimized;
    }

    [RelayCommand]
    private async Task Loaded()
    {
        await InitializeItems();
        StartAutoUpdateLoop();

        Localizer.LanguageChanged += (_, _) =>
        {
            foreach (var group in GetAllOptimizationGroups())
            {
                group.NotifyLanguageChanged();

                foreach (var item in group.Items)
                    item.NotifyLanguageChanged();
            }

            foreach (var group in AllToolGroups)
            {
                group.NotifyLanguageChanged();

                foreach (var item in group.Items)
                    item.NotifyLanguageChanged();
            }

            NotifyDiskSpaceLanguageChanged();
            NotifyStartupLanguageChanged();

            RefreshDisplayedGroups();
            UpdateOptimizationTabHeaders();
            UpdateOptimizeButtonText();
            ToolsTabHeader = Localizer.Get("Tools");
            OnPropertyChanged(nameof(NoResultsMessage));
            OnPropertyChanged(nameof(SelectedTabDescription));
            foreach (var nav in GroupNavItems)
                nav.NotifyDisplayChanged();
            foreach (var nav in ToolGroupNavItems)
                nav.NotifyDisplayChanged();
        };
    }

    /// <summary>Startup detection timings, for the Debug MCP.</summary>
    public long ItemsInitializationMilliseconds { get; private set; }
    public long StorePackageSnapshotMilliseconds => MicrosoftStore.InitializeMilliseconds;
    public long StoreSnapshotWaitMilliseconds { get; private set; }
    public long DataLoadMilliseconds { get; private set; }
    public long BatteryCheckMilliseconds { get; private set; }
    public long DetectionMilliseconds { get; private set; }

    private async Task InitializeItems()
    {
        try
        {
            if (Design.IsDesignMode)
            {
                Groups.Add(new OptimizationGroup("System", [new TestItem(), new TestItem()]));
                Groups.Add(new OptimizationGroup("System", [new TestItem(), new TestItem()]));
                ToolGroups.Add(
                    new ToolGroup(
                        "Tools",
                        [
                            new ToolItem(
                                "Tools",
                                "CrystalDiskInfoName",
                                "CrystalDiskInfoDescription",
                                ToolExecutionKind.PackagedExecutable,
                                @"CrystalDiskInfo\DiskInfo64.exe",
                                "",
                                false,
                                false,
                                false,
                                false
                            ),
                        ]
                    )
                );
                return;
            }

            _suppressOptimizationRefresh = true;
            var totalStopwatch = Stopwatch.StartNew();

            // The Store snapshot (Windows PowerShell session, several seconds) already started
            // in App; it overlaps the battery query, data loads and detection.
            var storeSnapshot = MeasureAsync(
                MicrosoftStore.Initialize(),
                ms => StoreSnapshotWaitMilliseconds = ms
            );
            var batteryCheck = MeasureAsync(
                Battery.HasBatteryAsync(),
                ms => BatteryCheckMilliseconds = ms
            );
            await Task.WhenAll(
                RegistryItemManager.Load(),
                DriverItemManager.Load(),
                ServiceItemManager.Load(),
                ScheduledTaskItemManager.Load(),
                MicrosoftStoreItemManager.Load(),
                ToolItemManager.Load()
            );
            DataLoadMilliseconds = totalStopwatch.ElapsedMilliseconds;

            // Global power-throttling disable affects battery life, so on battery-equipped PCs
            // move it to Personal rather than hiding it (supports plugged-in laptop / UPS desktop use).
            // AC-only power plan tweaks and wired Ethernet power saving are shown for all PCs.
            var hasBattery = await batteryCheck;
            var hasPhysicalWiredEthernet = await OptimizationExecutionScheduler.RunAsync(
                OptimizationExecutionAffinity.Background,
                () => EthernetPowerManagement.HasPhysicalWiredAdapters()
            );

            foreach (var item in RegistryItemManager.Items)
            {
                if (item.NameKey is "DisablePowerThrottlingName")
                    item.Category = ResolvePowerThrottlingCategory(hasBattery);
                AddOptimizationItem(item);
            }

            foreach (var item in DriverItemManager.Items)
                AddOptimizationItem(item);

            AddOptimizationItem(new DisableWindowsDefenderPUAProtectionItem());
            foreach (var item in VisualEffectItem.CreateItems())
                AddOptimizationItem(item);
            AddOptimizationItem(new ShowThumbnailsItem());
            AddOptimizationItem(new UseClassicalContextMenuItem());
            AddOptimizationItem(new UninstallOneDriveItem());
            if (WindowsActivatorItem.IsAvailable)
                AddOptimizationItem(new WindowsActivatorItem());
            AddOptimizationItem(new WindowsUpdateItem());
            AddOptimizationItem(new EnableTimeSynchronizationItem());
            AddOptimizationItem(new BestPerformancePowerModeItem());
            foreach (var item in PowerPlanSettingItem.CreateAcOptimizationItems())
                AddOptimizationItem(item);
            if (hasPhysicalWiredEthernet)
                AddOptimizationItem(new DisableEthernetPowerSavingItem());
            AddOptimizationItem(new SetIdleTimeItem());
            AddOptimizationItem(PowerPlanSettingItem.CreateDisableDiskIdleItem());
            AddOptimizationItem(new DisableSystemSounds());
            AddOptimizationItem(new DisableHibernationItem());
            AddOptimizationItem(new DisableNtfsLastAccessUpdateItem());
            AddOptimizationItem(new DisableVbsItem());
            AddOptimizationItem(new DisableSearchHistoryItem());

            foreach (var item in ServiceItemManager.Items)
                AddOptimizationItem(item);

            foreach (var item in ScheduledTaskItemManager.Items)
                AddOptimizationItem(item);

            foreach (var item in MicrosoftStoreItemManager.Items)
                AddOptimizationItem(item);
            AddOptimizationItem(new WindowsTerminalUseNewWindow());

            RestoreUncheckedOptimizationItems();

            foreach (var item in ToolItemManager.Items)
                AddToolItem(item);

            // Detection is read-only, so items run together; PowerShell-backed checks still
            // serialize on the exclusive lock, and Store items wait for the snapshot.
            var detectionStopwatch = Stopwatch.StartNew();
            await Task.WhenAll(
                GetOptimizationItems().Select(item => InitializeItemAsync(item, recordTiming: true))
            );
            await storeSnapshot;
            DetectionMilliseconds = detectionStopwatch.ElapsedMilliseconds;

            ItemsInitializationMilliseconds = totalStopwatch.ElapsedMilliseconds;
            Log.ZLogInformation(
                $"Optimization items initialized in {ItemsInitializationMilliseconds} ms (data load {DataLoadMilliseconds} ms, battery {BatteryCheckMilliseconds} ms, detection {DetectionMilliseconds} ms, store snapshot {StorePackageSnapshotMilliseconds} ms, waited {StoreSnapshotWaitMilliseconds} ms)"
            );

            _suppressOptimizationRefresh = false;
            RefreshDisplayedOptimizationGroups();
            UpdateOptimizationTabHeaders();
            UpdateOptimizeButtonText();

            IsBusy = false;
            StatusMessage = Localizer.Get("InitializationFinished");
        }
        catch (Exception ex)
        {
            _suppressOptimizationRefresh = false;
            Log.ZLogError(ex, $"Failed to initialize items");
            IsBusy = false;
            StatusMessage = Localizer.Get("InitializationFailed");
        }
    }

    internal static OptimizationItemCategory ResolvePowerThrottlingCategory(bool hasBattery)
    {
        return hasBattery ? OptimizationItemCategory.Personal : OptimizationItemCategory.Default;
    }

    private bool CanRefreshOptimizationItemStates() => !IsBusy && IsOptimizationTabSelected;

    [RelayCommand(CanExecute = nameof(CanRefreshOptimizationItemStates))]
    private async Task RefreshOptimizationItemStates()
    {
        if (!CanRefreshOptimizationItemStates())
            return;

        IsBusy = true;
        StatusMessage = Localizer.Get("RefreshingOptimizationStatus");
        try
        {
            // Keep the existing items and their selections; only re-read system state.
            await MicrosoftStore.RefreshSnapshot();
            var results = await Task.WhenAll(
                GetOptimizationItems().Select(item => InitializeItemAsync(item, recordTiming: false))
            );
            var failures = results.Count(success => !success);
            StatusMessage = failures == 0
                ? Localizer.Get("OptimizationStatusRefreshFinished")
                : string.Format(Localizer.Get("OptimizationStatusRefreshPartial"), failures);
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Failed to refresh optimization status");
            StatusMessage = Localizer.Get("OptimizationStatusRefreshFailed");
        }
        finally
        {
            RefreshDisplayedOptimizationGroups();
            UpdateOptimizationTabHeaders();
            UpdateOptimizeButtonText();
            IsBusy = false;
        }
    }

    private static async Task<bool> InitializeItemAsync(OptimizationItem item, bool recordTiming)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await item.Initialize();
            return true;
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Failed to initialize {item.Name}");
            return false;
        }
        finally
        {
            if (recordTiming)
                item.InitializeMilliseconds = stopwatch.ElapsedMilliseconds;
        }
    }

    private static async Task MeasureAsync(Task task, Action<long> report)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await task;
        }
        finally
        {
            report(stopwatch.ElapsedMilliseconds);
        }
    }

    private static async Task<T> MeasureAsync<T>(Task<T> task, Action<long> report)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            return await task;
        }
        finally
        {
            report(stopwatch.ElapsedMilliseconds);
        }
    }

    private IEnumerable<OptimizationItem> GetOptimizationItems()
    {
        return GetAllOptimizationGroups().SelectMany(group => group.Items);
    }

    private IEnumerable<OptimizationGroup> GetAllOptimizationGroups()
    {
        return OptimizingGroups.Concat(AntivirusGroups).Concat(PersonalGroups);
    }

    private void RestoreUncheckedOptimizationItems()
    {
        var uncheckedNameKeys = AppSettingsStore.GetUncheckedOptimizationItemNameKeys();

        foreach (var item in GetOptimizationItems())
        {
            item.IsChecked = !uncheckedNameKeys.Contains(item.NameKey);
            item.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(OptimizationItem.IsChecked))
                {
                    _uncheckedOptimizationItemsDirty = true;
                    UpdateOptimizeButtonText();
                }
            };
        }

        _uncheckedOptimizationItemsDirty = false;
        UpdateOptimizeButtonText();
    }

    public void SaveUncheckedOptimizationItemsIfChanged()
    {
        SaveDiskSpaceCleanupSelectionsIfChanged();
        Startup.StartupDecisionStore.Flush();
        if (!_uncheckedOptimizationItemsDirty)
            return;

        var uncheckedNameKeys = GetOptimizationItems()
            .Where(item => !item.IsChecked)
            .Select(item => item.NameKey);
        AppSettingsStore.SetUncheckedOptimizationItemNameKeys(uncheckedNameKeys);
        _uncheckedOptimizationItemsDirty = false;
    }

    private void AddOptimizationItem(OptimizationItem item)
    {
        var groups = item.Category switch
        {
            OptimizationItemCategory.Default => OptimizingGroups,
            OptimizationItemCategory.Antivirus => AntivirusGroups,
            OptimizationItemCategory.Personal => PersonalGroups,
            _ => throw new Exception("Invalid optimization item category"),
        };

        var isNewGroup = true;
        foreach (var group in groups)
        {
            if (group.NameKey == item.GroupNameKey)
            {
                group.Items.Add(item);
                isNewGroup = false;
                break;
            }
        }

        if (isNewGroup)
        {
            var newGroup = new OptimizationGroup(item.GroupNameKey, [item]);
            groups.Add(newGroup);

            if (item.Category == _selectedCategory)
                Groups.Add(newGroup);
        }

        if (_suppressOptimizationRefresh)
            return;

        UpdateItemStat(item.Category);
        if (item.Category == _selectedCategory)
        {
            RefreshDisplayedOptimizationGroups();
            UpdateOptimizeButtonText();
        }
    }

    private void AddToolItem(ToolItem item)
    {
        foreach (var group in AllToolGroups)
        {
            if (group.NameKey == item.GroupNameKey)
            {
                group.Items.Add(item);
                if (SelectedTabIndex == ToolsTabIndex)
                    RefreshDisplayedToolGroups();
                return;
            }
        }

        AllToolGroups.Add(new ToolGroup(item.GroupNameKey, [item]));
        if (SelectedTabIndex == ToolsTabIndex)
            RefreshDisplayedToolGroups();
    }

    private IEnumerable<OptimizationGroup> GetSourceOptimizationGroups(
        OptimizationItemCategory category
    )
    {
        return category switch
        {
            OptimizationItemCategory.Default => OptimizingGroups,
            OptimizationItemCategory.Antivirus => AntivirusGroups,
            OptimizationItemCategory.Personal => PersonalGroups,
            _ => throw new Exception("Invalid optimization item category"),
        };
    }

    private void RefreshDisplayedGroups()
    {
        if (SelectedTabIndex == ToolsTabIndex)
            RefreshDisplayedToolGroups();
        else if (SelectedTabIndex == DiskSpaceTabIndex)
            RefreshDisplayedDiskSpaceGroups();
        else if (SelectedTabIndex == StartupTabIndex)
            RefreshDisplayedStartupGroups();
        else
            RefreshDisplayedOptimizationGroups();
    }

    private void RefreshDisplayedOptimizationGroups()
    {
        CaptureOptimizationExpandedState();
        var displayed = GetDisplayedOptimizationGroups(_selectedCategory).ToList();
        foreach (var group in displayed)
            ApplyOptimizationExpandedState(group);

        Groups.Replace(displayed);
        RebuildOptimizationGroupNav();
        OnPropertyChanged(nameof(IsNoSearchResultsVisible));
    }

    private void RefreshDisplayedToolGroups()
    {
        CaptureToolExpandedState();

        IEnumerable<ToolGroup> displayed;
        if (!IsSearchActive)
        {
            displayed = AllToolGroups;
        }
        else
        {
            var terms = GetSearchTerms();
            displayed = AllToolGroups
                .Select(group =>
                {
                    var items = group
                        .Items.Where(item =>
                            MatchesSearch(terms, group.Name, item.Name, item.Description)
                        )
                        .ToArray();
                    return new ToolGroup(group.NameKey, items);
                })
                .Where(group => group.Items.Count > 0);
        }

        var list = displayed.ToList();
        foreach (var group in list)
            ApplyToolExpandedState(group);

        ToolGroups.Replace(list);
        RebuildToolGroupNav();
        OnPropertyChanged(nameof(IsNoSearchResultsVisible));
    }

    private void CaptureOptimizationExpandedState()
    {
        foreach (var group in Groups)
            _optimizationGroupExpanded[group.NameKey] = group.IsExpanded;
    }

    private void ApplyOptimizationExpandedState(OptimizationGroup group)
    {
        group.IsExpanded =
            !_optimizationGroupExpanded.TryGetValue(group.NameKey, out var expanded) || expanded;
    }

    private void CaptureToolExpandedState()
    {
        foreach (var group in ToolGroups)
            _toolGroupExpanded[group.NameKey] = group.IsExpanded;
    }

    private void ApplyToolExpandedState(ToolGroup group)
    {
        group.IsExpanded =
            !_toolGroupExpanded.TryGetValue(group.NameKey, out var expanded) || expanded;
    }

    private void RebuildOptimizationGroupNav()
    {
        var navItems = Groups.Select(GroupNavItem.FromOptimizationGroup).ToList();

        _suppressGroupNavSelection = true;
        GroupNavItems.Replace(navItems);
        SelectedGroupNavItem = ResolveNavSelection(navItems, _selectedOptimizationNavKey);
        _suppressGroupNavSelection = false;
    }

    private void RebuildToolGroupNav()
    {
        var navItems = ToolGroups.Select(GroupNavItem.FromToolGroup).ToList();

        _suppressGroupNavSelection = true;
        ToolGroupNavItems.Replace(navItems);
        SelectedToolGroupNavItem = ResolveNavSelection(navItems, _selectedToolNavKey);
        _suppressGroupNavSelection = false;
    }

    private static GroupNavItem? ResolveNavSelection(
        IReadOnlyList<GroupNavItem> navItems,
        string? selectedNameKey
    )
    {
        if (navItems.Count == 0)
            return null;

        if (selectedNameKey is null)
            return navItems[0];

        return navItems.FirstOrDefault(item => item.NameKey == selectedNameKey) ?? navItems[0];
    }

    private IEnumerable<OptimizationGroup> GetDisplayedOptimizationGroups(
        OptimizationItemCategory category
    )
    {
        return GetFilteredOptimizationGroups(
            category,
            applySearch: true,
            applyNotOptimizedFilter: true
        );
    }

    /// <summary>
    /// Tab headers count optimized/total without the "only not optimized" view filter,
    /// so progress still reflects the full (search-filtered) category.
    /// </summary>
    private IEnumerable<OptimizationGroup> GetStatOptimizationGroups(
        OptimizationItemCategory category
    )
    {
        return GetFilteredOptimizationGroups(
            category,
            applySearch: true,
            applyNotOptimizedFilter: false
        );
    }

    private IEnumerable<OptimizationGroup> GetFilteredOptimizationGroups(
        OptimizationItemCategory category,
        bool applySearch,
        bool applyNotOptimizedFilter
    )
    {
        var sourceGroups = GetSourceOptimizationGroups(category).ToList();
        var terms = applySearch && IsSearchActive ? GetSearchTerms() : null;
        var onlyNotOptimized = applyNotOptimizedFilter && ShowOnlyNotOptimized;

        if (terms is null && !onlyNotOptimized)
            return sourceGroups;

        return sourceGroups
            .Select(group =>
            {
                var items = group
                    .Items.Where(item =>
                    {
                        if (onlyNotOptimized && item.IsOptimized)
                            return false;
                        if (
                            terms is not null
                            && !MatchesSearch(terms, group.Name, item.Name, item.Description)
                        )
                            return false;
                        return true;
                    })
                    .ToArray();
                return new OptimizationGroup(group.NameKey, items);
            })
            .Where(group => group.Items.Count > 0);
    }

    private string[] GetSearchTerms()
    {
        return SearchText.Trim().Split(SearchTermSeparators, StringSplitOptions.RemoveEmptyEntries);
    }

    private static bool MatchesSearch(IEnumerable<string> terms, params string[] fields)
    {
        return terms.All(term =>
            fields.Any(field => field.Contains(term, StringComparison.CurrentCultureIgnoreCase))
        );
    }

    private int _optimizingDone, _optimizingTotal;
    private int _antivirusDone, _antivirusTotal;
    private int _personalDone, _personalTotal;

    public string OptimizingTabLabel => Localizer.Get("Optimizing");
    public string AntivirusTabLabel => Localizer.Get("Antivirus");
    public string PersonalTabLabel => Localizer.Get("Personal");

    [ObservableProperty]
    public partial string OptimizingTabBadge { get; set; } = "";

    [ObservableProperty]
    public partial string AntivirusTabBadge { get; set; } = "";

    [ObservableProperty]
    public partial string PersonalTabBadge { get; set; } = "";

    [ObservableProperty]
    public partial double SelectedTabProgressPercent { get; set; }

    [ObservableProperty]
    public partial string SelectedTabProgressText { get; set; } = "";

    [ObservableProperty]
    public partial string SelectedTabProgressPercentText { get; set; } = "";

    [ObservableProperty]
    public partial bool IsSelectedTabFullyOptimized { get; set; }

    public void UpdateItemStat(OptimizationItemCategory category)
    {
        var groups = GetStatOptimizationGroups(category).ToList();

        var totalItemsCount = groups.Sum(group => group.Items.Count);
        var optimizedItemCount = groups.Sum(group => group.Items.Count(it => it.IsOptimized));
        var badge = totalItemsCount > 0 ? $"{optimizedItemCount}/{totalItemsCount}" : "";

        // Update the tab header & compact badge
        if (category == OptimizationItemCategory.Personal)
        {
            _personalDone = optimizedItemCount;
            _personalTotal = totalItemsCount;
            PersonalTabBadge = badge;
            PersonalTabHeader =
                $"{Localizer.Get("Personal")} ({optimizedItemCount}/{totalItemsCount})";
        }
        else if (category == OptimizationItemCategory.Antivirus)
        {
            _antivirusDone = optimizedItemCount;
            _antivirusTotal = totalItemsCount;
            AntivirusTabBadge = badge;
            AntivirusTabHeader =
                $"{Localizer.Get("Antivirus")} ({optimizedItemCount}/{totalItemsCount})";
        }
        else
        {
            _optimizingDone = optimizedItemCount;
            _optimizingTotal = totalItemsCount;
            OptimizingTabBadge = badge;
            OptimizingTabHeader =
                $"{Localizer.Get("Optimizing")} ({optimizedItemCount}/{totalItemsCount})";
        }

        if (IsOptimizationTabSelected && category == _selectedCategory)
            UpdateSelectedOptimizationProgress();
    }

    private void UpdateSelectedOptimizationProgress()
    {
        if (!IsOptimizationTabSelected)
            return;

        var (done, total) = _selectedCategory switch
        {
            OptimizationItemCategory.Antivirus => (_antivirusDone, _antivirusTotal),
            OptimizationItemCategory.Personal => (_personalDone, _personalTotal),
            _ => (_optimizingDone, _optimizingTotal),
        };

        var percent = total > 0 ? Math.Round(done * 100.0 / total) : 0;
        SelectedTabProgressPercent = total > 0 ? done * 100.0 / total : 0;
        SelectedTabProgressText = total > 0 ? $"{done} / {total}" : "0 / 0";
        SelectedTabProgressPercentText = $"{(int)percent}%";
        IsSelectedTabFullyOptimized = total > 0 && done >= total;
    }

    private void UpdateOptimizationTabHeaders()
    {
        UpdateItemStat(OptimizationItemCategory.Default);
        UpdateItemStat(OptimizationItemCategory.Antivirus);
        UpdateItemStat(OptimizationItemCategory.Personal);
    }

    [ObservableProperty]
    public partial string OptimizingTabHeader { get; set; } = Localizer.Get("Optimizing");

    [ObservableProperty]
    public partial string AntivirusTabHeader { get; set; } = Localizer.Get("Antivirus");

    [ObservableProperty]
    public partial string PersonalTabHeader { get; set; } = Localizer.Get("Personal");

    [ObservableProperty]
    public partial string ToolsTabHeader { get; set; } = Localizer.Get("Tools");

    [ObservableProperty]
    public partial string OptimizeButtonText { get; set; } = Localizer.Get("OptimizeSelectedItems");

    private void UpdateOptimizeButtonText()
    {
        if (!IsOptimizationTabSelected)
            return;

        var uncheckedItemCount = Groups.Sum(group => group.Items.Count(it => !it.IsChecked));
        OptimizeButtonText =
            uncheckedItemCount == 0
                ? Localizer.Get("OptimizeSelectedItems")
                : string.Format(
                    Localizer.Get("OptimizeSelectedItemsWithExcludedCount"),
                    uncheckedItemCount
                );
    }

    public async Task OptimizeCheckedItems()
    {
        OptimizationItem.InBatching = true;
        IsBusy = true;
        var itemsToOptimize = Groups
            .SelectMany(group => group.Items)
            .Where(item => item.IsChecked && !item.IsOptimized)
            .ToList();

        var cancelled = false;

        try
        {
            StatusMessage = Localizer.Get("PreOptimizationPreparations");

            var shouldTurnOffTamperProtection = false;
            var shouldTurnOffOnAccessProtection = false;

            foreach (var item in itemsToOptimize)
            {
                shouldTurnOffTamperProtection |= item.ShouldTurnOffTamperProtection;
                shouldTurnOffOnAccessProtection |= item.ShouldTurnOffOnAccessProtection;
            }

            if (shouldTurnOffTamperProtection)
            {
                if (!await OptimizationItem.TurnOffTamperProtection())
                {
                    foreach (var item in itemsToOptimize.Where(item => item.ShouldTurnOffTamperProtection))
                        await item.OnTamperProtectionCheckFailedAsync();
                    cancelled = true;
                    return;
                }
            }

            if (shouldTurnOffOnAccessProtection)
            {
                if (!await OptimizationItem.TurnOffOnAccessProtection())
                {
                    cancelled = true;
                    return;
                }
            }

            var shouldUpdateGroupPolicy = false;
            var shouldReboot = false;
            var shouldRestartExplorer = false;

            foreach (var item in itemsToOptimize)
            {
                StatusMessage = string.Format(Localizer.Get("OptimizingItem"), item.Name);
                try
                {
                    await item.SetIsOptimized(true);
                    UpdateItemStat(item.Category);
                }
                catch (Exception ex)
                {
                    Log.ZLogError(ex, $"Failed to optimize: {item.Name}");
                    continue;
                }

                shouldUpdateGroupPolicy |= item.ShouldUpdateGroupPolicy;
                shouldReboot |= item.ShouldReboot;
                shouldRestartExplorer |= item.ShouldRestartExplorer;
            }

            StatusMessage = Localizer.Get("PostOptimizationProcessing");

            if (shouldUpdateGroupPolicy)
                await OptimizationItem.UpdateGroupPolicy();

            if (shouldRestartExplorer)
                await OptimizationItem.RestartExplorer();

            if (shouldReboot)
                await OptimizationItem.PromptReboot();
        }
        finally
        {
            OptimizationItem.InBatching = false;
            IsBusy = false;
            StatusMessage = cancelled
                ? Localizer.Get("OptimizationCancelled")
                : Localizer.Get("OptimizationCompleted");
            if (ShowOnlyNotOptimized)
                RefreshDisplayedOptimizationGroups();
            UpdateOptimizeButtonText();
        }
    }

    private OptimizationItem? _pendingPrerequisiteRecheckItem;
    private bool _isRecheckingPrerequisite;

    public async Task OpenOptimizationPrerequisiteSettingsAsync(OptimizationItem item)
    {
        _pendingPrerequisiteRecheckItem = item;
        try
        {
            await item.OpenPrerequisiteSettingsAsync();
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Failed to open prerequisite settings for '{item.Name}'");
        }
    }

    public async Task RecheckPendingPrerequisiteItemAsync()
    {
        var pendingItem = _pendingPrerequisiteRecheckItem;
        if (pendingItem is null || IsBusy || _isRecheckingPrerequisite)
            return;

        _isRecheckingPrerequisite = true;
        try
        {
            var itemsToRecheck = GetOptimizationItems()
                .Where(item => item.IsPrerequisiteBlocked || ReferenceEquals(item, pendingItem))
                .ToList();
            if (!itemsToRecheck.Contains(pendingItem))
                itemsToRecheck.Add(pendingItem);

            var changedCategories = new HashSet<OptimizationItemCategory>();
            foreach (var item in itemsToRecheck)
            {
                var oldIsOptimized = item.IsOptimized;
                await item.Initialize();
                if (oldIsOptimized != item.IsOptimized)
                    changedCategories.Add(item.Category);
            }

            if (itemsToRecheck.All(item => !item.IsPrerequisiteBlocked))
                _pendingPrerequisiteRecheckItem = null;

            foreach (var category in changedCategories)
                OnOptimizationItemStatusChanged(category);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to recheck prerequisite state for '{pendingItem.Name}'");
        }
        finally
        {
            _isRecheckingPrerequisite = false;
        }
    }

    public async Task RefreshTamperProtectedSiblingItemsAsync(OptimizationItem? exclude = null)
    {
        var siblings = GetOptimizationItems()
            .Where(item =>
                item is DefenderTamperProtectedRegistryItem
                && !ReferenceEquals(item, exclude)
            )
            .ToList();

        var changedCategories = new HashSet<OptimizationItemCategory>();
        foreach (var item in siblings)
        {
            try
            {
                var oldIsOptimized = item.IsOptimized;
                await item.Initialize();
                if (oldIsOptimized != item.IsOptimized)
                    changedCategories.Add(item.Category);
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Failed to refresh sibling tamper-protected item '{item.Name}'");
            }
        }

        foreach (var category in changedCategories)
            OnOptimizationItemStatusChanged(category);
    }

    /// <summary>
    /// Call after an item's <see cref="OptimizationItem.IsOptimized"/> changes so the
    /// "show only not optimized" filter can hide newly optimized rows.
    /// </summary>
    public void OnOptimizationItemStatusChanged(OptimizationItemCategory category)
    {
        UpdateItemStat(category);
        if (ShowOnlyNotOptimized && category == _selectedCategory)
        {
            RefreshDisplayedOptimizationGroups();
            UpdateOptimizeButtonText();
        }
    }

    private void StartAutoUpdateLoop()
    {
        if (_autoUpdateLoopStarted || Design.IsDesignMode)
            return;

        _autoUpdateLoopStarted = true;
        _ = RunAutoUpdateLoopAsync(_autoUpdateCancellation.Token);
    }

    private async Task RunAutoUpdateLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(UpdateInitialDelay, cancellationToken);

            while (!cancellationToken.IsCancellationRequested)
            {
                var interval = AppSettingsStore.Roaming.AutoUpdateInterval;
                if (IsAutoUpdateEnabled && !IsBusy && IsAutoUpdateDue(interval, DateTime.UtcNow - _lastUpdateCheckUtc))
                {
                    await CheckForUpdatesAsync(manual: false);
                    _lastUpdateCheckUtc = DateTime.UtcNow;
                }

                await Task.Delay(UpdatePollInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException) { }
    }

    internal static bool IsAutoUpdateDue(AutoUpdateInterval interval, TimeSpan elapsed)
    {
        return interval switch
        {
            AutoUpdateInterval.Never => false,
            AutoUpdateInterval.Every6Hours => elapsed >= TimeSpan.FromHours(6),
            AutoUpdateInterval.Weekly => elapsed >= TimeSpan.FromDays(7),
            _ => elapsed >= TimeSpan.FromDays(1),
        };
    }

    [RelayCommand]
    private void OpenProjectHomepage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(ProjectHomepageUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Failed to open project homepage");
        }
    }

    private bool CanCheckForUpdates()
    {
        return !_updateInProgress && !IsBusy;
    }

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private async Task CheckForUpdates()
    {
        await CheckForUpdatesAsync(manual: true);
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_updateInProgress)
            return;

        _updateInProgress = true;
        CheckForUpdatesCommand.NotifyCanExecuteChanged();

        try
        {
            if (manual)
                StatusMessage = Localizer.Get("UpdateChecking");

            Log.ZLogInformation($"AutoUpdate check started (manual={manual})");
            var outcome = await AutoUpdate.HasUpdateAsync(
                AppSettingsStore.Roaming.DisableMirrorDownload
            );

            switch (outcome)
            {
                case UpdateCheckOutcome.Available:
                    await ConfirmAndLaunchUpdateAsync();
                    break;

                case UpdateCheckOutcome.UpToDate when manual:
                    await ShowUpdateDialogAsync(
                        Localizer.Get("UpdateNoneTitle"),
                        Localizer.Get("UpdateNoneMessage"),
                        ButtonEnum.Ok,
                        MsBox.Avalonia.Enums.Icon.Info
                    );
                    break;

                case UpdateCheckOutcome.Failed when manual:
                    await ShowUpdateDialogAsync(
                        Localizer.Get("UpdateFailedTitle"),
                        string.Format(
                            Localizer.Get("UpdateFailedMessage"),
                            string.IsNullOrEmpty(AutoUpdate.FailureReason)
                                ? "unknown"
                                : AutoUpdate.FailureReason
                        ),
                        ButtonEnum.Ok,
                        MsBox.Avalonia.Enums.Icon.Warning
                    );
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "AutoUpdate check threw");
            if (manual)
            {
                await ShowUpdateDialogAsync(
                    Localizer.Get("UpdateFailedTitle"),
                    string.Format(Localizer.Get("UpdateFailedMessage"), ex.Message),
                    ButtonEnum.Ok,
                    MsBox.Avalonia.Enums.Icon.Warning
                );
            }
        }
        finally
        {
            _updateInProgress = false;
            CheckForUpdatesCommand.NotifyCanExecuteChanged();

            if (manual)
                StatusMessage = Localizer.Get("UpdateCheckFinished");
        }
    }

    private async Task ConfirmAndLaunchUpdateAsync()
    {
        // Spec: do not ask before download; stage the package first (or reuse a
        // still-valid postponed package), then ask once whether to install now.
        StatusMessage = string.Format(Localizer.Get("UpdateDownloading"), 0);
        var staged = await AutoUpdate.DownloadAndStageAsync(percent =>
            Dispatcher.UIThread.Post(() =>
                StatusMessage = string.Format(Localizer.Get("UpdateDownloading"), (int)percent)
            )
        );

        if (!staged)
        {
            await ShowUpdateDialogAsync(
                Localizer.Get("UpdateFailedTitle"),
                string.Format(
                    Localizer.Get("UpdateDownloadFailedMessage"),
                    string.IsNullOrEmpty(AutoUpdate.FailureReason)
                        ? "unknown"
                        : AutoUpdate.FailureReason
                ),
                ButtonEnum.Ok,
                MsBox.Avalonia.Enums.Icon.Warning
            );
            return;
        }

        var remoteVersion =
            AutoUpdate.RemoteCommitCount > 0 ? AutoUpdate.RemoteCommitCount.ToString() : "?";
        var result = await ShowUpdateDialogAsync(
            Localizer.Get("UpdateAvailableTitle"),
            string.Format(Localizer.Get("UpdateAvailableMessage"), remoteVersion),
            ButtonEnum.OkCancel,
            MsBox.Avalonia.Enums.Icon.Info
        );

        if (result != ButtonResult.Ok)
            return;

        if (!AutoUpdate.LaunchUpdate())
        {
            await ShowUpdateDialogAsync(
                Localizer.Get("UpdateFailedTitle"),
                Localizer.Get("UpdateLaunchFailedMessage"),
                ButtonEnum.Ok,
                MsBox.Avalonia.Enums.Icon.Warning
            );
            return;
        }

        ShutdownApplication();
    }

    private static async Task<ButtonResult> ShowUpdateDialogAsync(
        string title,
        string message,
        ButtonEnum buttons,
        MsBox.Avalonia.Enums.Icon icon
    )
    {
        return await MessageBoxManager
            .GetMessageBoxStandard(
                new MessageBoxStandardParams
                {
                    ContentTitle = title,
                    ContentMessage = message,
                    ButtonDefinitions = buttons,
                    Icon = icon,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    Topmost = true,
                    FontFamily = Localizer.Get("DefaultFontName"),
                }
            )
            .ShowAsync();
    }

    private static void ShutdownApplication()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
        else
            Environment.Exit(0);
    }

    [RelayCommand]
    private void SwitchToSystemLanguage()
    {
        AppSettingsStore.SetLanguage(null);
        Localizer.Language = AppSettingsStore.ResolveEffectiveLanguage(Localizer.Languages);
        RefreshLanguageMenuCheckState();
    }

    [RelayCommand]
    private void SwitchToEnglish()
    {
        Localizer.Language = "en";
        AppSettingsStore.SetLanguage("en");
    }

    [RelayCommand]
    private void SwitchToChinese()
    {
        Localizer.Language = "zh";
        AppSettingsStore.SetLanguage("zh");
    }

    [RelayCommand]
    private void SwitchToLightTheme()
    {
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = ThemeVariant.Light;
            AppSettingsStore.SetThemeVariant(ThemeVariant.Light);
        }
        RefreshThemeMenuCheckState();
    }

    [RelayCommand]
    private void SwitchToDarkTheme()
    {
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = ThemeVariant.Dark;
            AppSettingsStore.SetThemeVariant(ThemeVariant.Dark);
        }
        RefreshThemeMenuCheckState();
    }

    [RelayCommand]
    private void SwitchToSystemTheme()
    {
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = ThemeVariant.Default;
            AppSettingsStore.SetThemeVariant(ThemeVariant.Default);
        }
        RefreshThemeMenuCheckState();
    }

    private void ApplyUpdateInterval(AutoUpdateInterval interval)
    {
        AppSettingsStore.SetAutoUpdateInterval(interval);
        RefreshUpdateIntervalMenuCheckState();
    }

    [RelayCommand]
    private void SetUpdateIntervalTo6Hours()
    {
        ApplyUpdateInterval(AutoUpdateInterval.Every6Hours);
    }

    [RelayCommand]
    private void SetUpdateIntervalToDaily()
    {
        ApplyUpdateInterval(AutoUpdateInterval.Daily);
    }

    [RelayCommand]
    private void SetUpdateIntervalToWeekly()
    {
        ApplyUpdateInterval(AutoUpdateInterval.Weekly);
    }

    [RelayCommand]
    private void SetUpdateIntervalToNever()
    {
        ApplyUpdateInterval(AutoUpdateInterval.Never);
    }

    [RelayCommand]
    private Task SwitchToDefaultStorage()
    {
        return SwitchStorageLocationAsync(StorageLocation.UserDirectory);
    }

    [RelayCommand]
    private Task SwitchToPortableStorage()
    {
        return SwitchStorageLocationAsync(StorageLocation.ProgramDirectory);
    }

    /// <summary>
    ///     Switch the roaming settings storage location, asking whether to move the
    ///     existing files. Leaving portable mode always moves them, because a
    ///     Config folder next to the executable forces portable mode back on at
    ///     the next start.
    /// </summary>
    public async Task SwitchStorageLocationAsync(
        StorageLocation newLocation,
        string? customDir = null
    )
    {
        if (_switchingStorageLocation)
            return;
        _switchingStorageLocation = true;
        try
        {
            var current = AppSettingsStore.EffectiveStorageLocation;
            var isSameLocation =
                newLocation == current
                && (
                    newLocation != StorageLocation.CustomDirectory
                    || string.Equals(
                        customDir,
                        AppSettingsStore.Machine.CustomStoragePath,
                        StringComparison.OrdinalIgnoreCase
                    )
                );
            if (isSameLocation)
                return;

            bool moveFiles;
            if (current == StorageLocation.ProgramDirectory)
            {
                var result = await ShowUpdateDialogAsync(
                    Localizer.Get("StorageSwitchTitle"),
                    Localizer.Get("StorageSwitchPortableMustMoveMessage"),
                    ButtonEnum.OkCancel,
                    MsBox.Avalonia.Enums.Icon.Question
                );
                if (result != ButtonResult.Ok)
                    return;

                moveFiles = true;
            }
            else
            {
                var result = await ShowUpdateDialogAsync(
                    Localizer.Get("StorageSwitchTitle"),
                    Localizer.Get("StorageSwitchMoveFilesMessage"),
                    ButtonEnum.YesNoCancel,
                    MsBox.Avalonia.Enums.Icon.Question
                );
                if (result is not (ButtonResult.Yes or ButtonResult.No))
                    return;
                moveFiles = result == ButtonResult.Yes;
            }

            await AppSettingsStore.SwitchStorageLocationAsync(newLocation, customDir, moveFiles, ChooseStorageConflictAsync);
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Failed to switch storage location");
            await ShowUpdateDialogAsync(Localizer.Get("StorageSwitchTitle"),
                string.Format(Localizer.Get("StorageSwitchFailed"), ex.Message),
                ButtonEnum.Ok, MsBox.Avalonia.Enums.Icon.Warning);
        }
        finally
        {
            _switchingStorageLocation = false;
            RefreshStorageModeMenuCheckState();
        }
    }

    internal static async Task<ConfigFileConflictChoice> ChooseStorageConflictAsync(string source, string destination)
    {
        var useSource = Localizer.Get("StorageConflictUseSource");
        var keepDestination = Localizer.Get("StorageConflictKeepDestination");
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var box = MessageBoxManager.GetMessageBoxCustom(new MessageBoxCustomParams
        {
            ContentTitle = Localizer.Get("StorageConflictTitle"),
            ContentMessage = string.Format(Localizer.Get("StorageConflictMessage"), source, destination),
            ButtonDefinitions = [
                new() { Name = useSource },
                new() { Name = keepDestination },
                new() { Name = Localizer.Get("StorageConflictCancel"), IsDefault = true, IsCancel = true },
            ],
            Icon = MsBox.Avalonia.Enums.Icon.Question,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            FontFamily = Localizer.Get("DefaultFontName"),
        });
        var answer = owner is null ? await box.ShowAsync() : await box.ShowWindowDialogAsync(owner);
        if (answer == useSource) return ConfigFileConflictChoice.UseSource;
        if (answer == keepDestination) return ConfigFileConflictChoice.KeepDestination;
        return ConfigFileConflictChoice.Cancel;
    }

    private bool CanClearSearch()
    {
        return IsSearchActive;
    }

    [RelayCommand(CanExecute = nameof(CanClearSearch))]
    private void ClearSearch()
    {
        SearchText = "";
    }

    [RelayCommand]
    private void ShowSearch()
    {
        IsSearchVisible = true;
    }

    [RelayCommand]
    private void ToggleSearch()
    {
        if (IsSearchVisible)
            ExitSearch();
        else
            ShowSearch();
    }

    [RelayCommand]
    private void ExitSearch()
    {
        SearchText = "";
    }

    public void Dispose()
    {
        OperationQueue.Dispose();
        foreach (var item in DiskSpaceItems.OfType<IDisposable>())
            item.Dispose();
        Localizer.LanguageChanged -= OnLanguageChanged;
        AppSettingsStore.RoamingSettingsReloaded -= OnRoamingSettingsReloaded;
        _autoUpdateCancellation.Cancel();
        _autoUpdateCancellation.Dispose();
    }
}
