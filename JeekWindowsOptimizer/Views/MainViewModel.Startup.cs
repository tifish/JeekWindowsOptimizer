using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JeekTools;
using JeekWindowsOptimizer.Startup;
using JeekWindowsOptimizer.Views;
using Microsoft.Extensions.Logging;
using MsBox.Avalonia.Enums;
using ZLogger;

namespace JeekWindowsOptimizer;

public readonly record struct StartupBatchCleanResult(
    bool Confirmed,
    int TotalCount,
    int SucceededCount,
    int PendingRebootCount,
    int FailedCount
);

/// <summary>
///     Startup tab: an allow-list over everything that runs at startup, whether that is a Run key,
///     a Startup folder shortcut, a logon-triggered task, a service, a driver, or an Explorer
///     extension.
///     <para>
///         The tab shows two independent facts per row: what the system does today, and what the
///         user decided. They can disagree, and that disagreement is the point. A decision made on
///         another machine arrives through the synced ledger and shows up here as "denied, not yet
///         applied" rather than silently switching something off.
///     </para>
/// </summary>
public partial class MainViewModel
{
    private static readonly ILogger StartupLog = LogManager.CreateLogger("StartupTab");

    public List<StartupGroup> AllStartupGroups { get; } = [];
    internal readonly GroupedRows<StartupGroup> StartupRows = new(group => group.Items);
    public FastObservableCollection<StartupGroup> StartupGroups => StartupRows.Groups;
    public FastObservableCollection<object> StartupDisplayRows => StartupRows.Rows;
    public FastObservableCollection<GroupNavItem> StartupGroupNavItems { get; } = [];

    private string? _selectedStartupNavKey;
    internal bool StartupScannedOnce { get; private set; }
    private Task? _startupScanTask;
    private bool _startupHandlersAttached;
    private bool _isLoadingStartupSettings;

    [ObservableProperty]
    public partial GroupNavItem? SelectedStartupGroupNavItem { get; set; }

    [ObservableProperty]
    public partial string StartupTabHeader { get; set; } = Localizer.Get("Startup");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStartupActive))]
    [NotifyPropertyChangedFor(nameof(IsAnyOperationActive))]
    [NotifyCanExecuteChangedFor(nameof(ScanStartupCommand))]
    [NotifyCanExecuteChangedFor(nameof(EnforceStartupDecisionsCommand))]
    [NotifyCanExecuteChangedFor(nameof(AcceptStartupBaselineCommand))]
    [NotifyCanExecuteChangedFor(nameof(CleanOrphanedStartupItemsCommand))]
    public partial bool IsStartupBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStartupActive))]
    [NotifyPropertyChangedFor(nameof(IsAnyOperationActive))]
    [NotifyCanExecuteChangedFor(nameof(ScanStartupCommand))]
    [NotifyCanExecuteChangedFor(nameof(EnforceStartupDecisionsCommand))]
    [NotifyCanExecuteChangedFor(nameof(AcceptStartupBaselineCommand))]
    [NotifyCanExecuteChangedFor(nameof(CleanOrphanedStartupItemsCommand))]
    public partial bool IsStartupScanning { get; private set; }

    [ObservableProperty]
    public partial string StartupSummaryText { get; set; } = "";

    [ObservableProperty]
    public partial int StartupTotalCount { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStartupPending))]
    [NotifyPropertyChangedFor(nameof(StartupTabPendingBadge))]
    public partial int StartupPendingCount { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStartupNeedsEnforcement))]
    public partial int StartupNeedsEnforcementCount { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStartupOrphaned))]
    public partial int StartupOrphanedCount { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStartupDeletableOrphaned))]
    [NotifyPropertyChangedFor(nameof(CleanOrphanedStartupItemsButtonText))]
    [NotifyPropertyChangedFor(nameof(CleanOrphanedStartupItemsToolTip))]
    [NotifyCanExecuteChangedFor(nameof(CleanOrphanedStartupItemsCommand))]
    public partial int StartupDeletableOrphanedCount { get; private set; }

    public bool HasStartupPending => StartupPendingCount > 0;
    public bool HasStartupNeedsEnforcement => StartupNeedsEnforcementCount > 0;
    public bool HasStartupOrphaned => StartupOrphanedCount > 0;
    public bool HasStartupDeletableOrphaned => StartupDeletableOrphanedCount > 0;
    public string StartupTabPendingBadge => StartupPendingCount > 0 ? StartupPendingCount.ToString() : "";

    public string CleanOrphanedStartupItemsButtonText =>
        StartupDeletableOrphanedCount > 0
            ? string.Format(Localizer.Get("StartupCleanMissingCount"), StartupDeletableOrphanedCount)
            : Localizer.Get("StartupCleanMissing");

    public string CleanOrphanedStartupItemsToolTip =>
        Localizer.Get(StartupDeletableOrphanedCount > 0
            ? "StartupCleanMissingHint"
            : "StartupCleanMissingEmptyHint");

    /// <summary>
    ///     Every problem the tab knows about, with paths and error codes: an unreadable or unsaved
    ///     ledger, places the scan could not read, a failed scan or baseline, and an account mismatch.
    ///     Selectable, so it can be copied as well as screenshotted.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStartupWarning))]
    public partial string StartupWarningText { get; set; } = "";

    public bool HasStartupWarning => StartupWarningText.Length > 0;

    /// <summary>Where decisions are stored and who the app runs as; always shown, small, selectable.</summary>
    [ObservableProperty]
    public partial string StartupDiagnosticsText { get; set; } = "";

    private string? _startupScanError;
    private List<string> _startupScanIssues = [];
    private string? _startupActionError;

    /// <summary>True on a machine whose first sweep has not been accepted yet.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptStartupBaselineCommand))]
    public partial bool IsStartupBaselinePending { get; set; }

    [ObservableProperty]
    public partial string StartupBaselinePromptText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStartupActive))]
    [NotifyPropertyChangedFor(nameof(IsAnyOperationActive))]
    [NotifyCanExecuteChangedFor(nameof(ScanStartupCommand))]
    [NotifyCanExecuteChangedFor(nameof(EnforceStartupDecisionsCommand))]
    [NotifyCanExecuteChangedFor(nameof(AcceptStartupBaselineCommand))]
    [NotifyCanExecuteChangedFor(nameof(CleanOrphanedStartupItemsCommand))]
    public partial int StartupApplyingCount { get; private set; }

    public bool IsStartupActive => IsStartupBusy || IsStartupScanning || StartupApplyingCount > 0;

    public bool IsStartupTabSelected => SelectedTabIndex == StartupTabIndex;

    // ---------- Filters ----------

    [ObservableProperty]
    public partial bool ShowWindowsStartupEntries { get; set; }

    [ObservableProperty]
    public partial bool HideMicrosoftStartupEntries { get; set; }

    [ObservableProperty]
    public partial bool ShowOnlyPendingStartupItems { get; set; }

    [ObservableProperty]
    public partial bool ShowOnlyOrphanedStartupItems { get; set; }

    [ObservableProperty]
    public partial bool AutoEnforceStartupDecisions { get; set; }

    partial void OnShowWindowsStartupEntriesChanged(bool value)
    {
        if (_isLoadingStartupSettings)
            return;
        AppSettingsStore.SetShowWindowsStartupEntries(value);
        RefreshDisplayedStartupGroups();
        if (StartupScannedOnce)
            UpdateStartupSummary();
    }

    partial void OnHideMicrosoftStartupEntriesChanged(bool value)
    {
        if (_isLoadingStartupSettings)
            return;
        AppSettingsStore.SetHideMicrosoftStartupEntries(value);
        RefreshDisplayedStartupGroups();
        if (StartupScannedOnce)
            UpdateStartupSummary();
    }

    partial void OnShowOnlyPendingStartupItemsChanged(bool value)
    {
        if (_isLoadingStartupSettings)
            return;
        AppSettingsStore.SetShowOnlyPendingStartupItems(value);
        RefreshDisplayedStartupGroups();
        if (StartupScannedOnce)
            UpdateStartupSummary();
    }

    partial void OnShowOnlyOrphanedStartupItemsChanged(bool value)
    {
        if (_isLoadingStartupSettings)
            return;
        RefreshDisplayedStartupGroups();
        if (StartupScannedOnce)
            UpdateStartupSummary();
    }

    partial void OnAutoEnforceStartupDecisionsChanged(bool value)
    {
        if (_isLoadingStartupSettings)
            return;
        AppSettingsStore.SetAutoEnforceStartupDecisions(value);
    }

    public void LoadStartupSettings()
    {
        _isLoadingStartupSettings = true;
        ShowWindowsStartupEntries = AppSettingsStore.Roaming.ShowWindowsStartupEntries;
        HideMicrosoftStartupEntries = AppSettingsStore.Roaming.HideMicrosoftStartupEntries;
        ShowOnlyPendingStartupItems = AppSettingsStore.Roaming.ShowOnlyPendingStartupItems;
        AutoEnforceStartupDecisions = AppSettingsStore.Roaming.AutoEnforceStartupDecisions;
        _isLoadingStartupSettings = false;
    }

    // ---------- Items ----------

    public IEnumerable<StartupItem> StartupItems =>
        AllStartupGroups.SelectMany(group => group.Items);

    /// <summary>Items the current filters let through. Decisions still cover the hidden ones.</summary>
    public IEnumerable<StartupItem> VisibleStartupItems
    {
        get
        {
            var terms = IsSearchActive ? GetSearchTerms() : null;
            return StartupItems.Where(item => IsStartupItemVisible(item, terms));
        }
    }

    private bool IsStartupItemVisible(StartupItem item, string[]? searchTerms)
    {
        // Windows' own components are hidden by default. There are several hundred of them, they
        // are replaced on every cumulative update, and asking about each would drown the handful of
        // third-party entries the user came here for. They are still scanned, so a file that stops
        // being Windows-signed stops being hidden.
        if (item.SignerKind == StartupSignerKind.Windows && !ShowWindowsStartupEntries)
            return false;

        if (item.SignerKind == StartupSignerKind.Microsoft && HideMicrosoftStartupEntries)
            return false;

        if (ShowOnlyPendingStartupItems && !item.IsPending)
            return false;

        if (ShowOnlyOrphanedStartupItems && !item.IsOrphaned)
            return false;

        if (searchTerms is null || searchTerms.Length == 0)
            return true;

        return MatchesStartupSearch(item, searchTerms);
    }

    private static bool MatchesStartupSearch(StartupItem item, string[] terms)
    {
        return terms.All(term =>
            item.DisplayName.Contains(term, StringComparison.CurrentCultureIgnoreCase)
            || item.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase)
            || item.Command.Contains(term, StringComparison.CurrentCultureIgnoreCase)
            || item.Location.Contains(term, StringComparison.CurrentCultureIgnoreCase)
            || (item.Publisher ?? "").Contains(term, StringComparison.CurrentCultureIgnoreCase)
            || item.TaskEnabledText.Contains(term, StringComparison.CurrentCultureIgnoreCase)
            || item.TaskTriggersText.Contains(term, StringComparison.CurrentCultureIgnoreCase)
            || item.ServiceStartModeText.Contains(term, StringComparison.CurrentCultureIgnoreCase)
            || item.ServiceRunStateText.Contains(term, StringComparison.CurrentCultureIgnoreCase)
        );
    }

    partial void OnSelectedStartupGroupNavItemChanged(GroupNavItem? value)
    {
        if (_suppressGroupNavSelection)
            return;

        _selectedStartupNavKey = value?.NameKey;
        if (_syncingNavFromScroll)
            return;

        if (value?.StartupGroup is not { } group)
            return;

        group.IsExpanded = true;
        ScrollToGroupRequested?.Invoke(this, group);
    }

    private void OnStartupTabSelected()
    {
        AttachStartupHandlers();

        if (SuppressTabScan || StartupScannedOnce || IsStartupActive)
            return;

        StartupScannedOnce = true;
        _ = ScanStartupCommand.ExecuteAsync(null);
    }

    private void AttachStartupHandlers()
    {
        if (_startupHandlersAttached)
            return;
        _startupHandlersAttached = true;

        // The ledger reloads itself when a sync tool replaces the file. Re-apply the merged result
        // to the rows already on screen instead of forcing a full rescan of the system.
        StartupDecisionStore.ExternallyChanged += OnStartupDecisionsExternallyChanged;
        // A background save has no caller to report to; surface its failure in the banner.
        StartupDecisionStore.SaveStateChanged += OnStartupSaveStateChanged;
    }

    private void DetachStartupHandlers()
    {
        if (!_startupHandlersAttached)
            return;
        _startupHandlersAttached = false;
        StartupDecisionStore.ExternallyChanged -= OnStartupDecisionsExternallyChanged;
        StartupDecisionStore.SaveStateChanged -= OnStartupSaveStateChanged;
    }

    private void OnStartupSaveStateChanged() => Dispatcher.UIThread.Post(UpdateStartupSummary);

    private void OnStartupDecisionsExternallyChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            ReapplyStartupDecisions();
            UpdateStartupSummary();
            RefreshDisplayedStartupGroups();
            StartupLog.ZLogInformation($"Startup decisions reloaded after an external change");
        });
    }

    /// <summary>Re-reads the ledger into the rows on screen without touching the system.</summary>
    private void ReapplyStartupDecisions()
    {
        var decisions = StartupDecisionStore.Snapshot();
        StartupItemManager.ApplyDecisions(StartupItems, decisions);

        foreach (var group in AllStartupGroups)
            group.NotifyCountsChanged();
    }

    // ---------- Scan ----------

    private bool CanScanStartup => !IsStartupActive;

    [RelayCommand(CanExecute = nameof(CanScanStartup))]
    private Task ScanStartup()
    {
        if (_startupScanTask is { IsCompleted: false } inFlight)
            return inFlight;

        _startupScanTask = ScanStartupCoreAsync();
        return _startupScanTask;
    }

    private async Task ScanStartupCoreAsync()
    {
        AttachStartupHandlers();

        IsStartupScanning = true;
        SetStatus("StartupScanning");
        string? scanError = null;
        _startupScanError = null;

        try
        {
            var result = await StartupItemManager.ScanAsync();
            RebuildStartupGroups(result.Items);
            IsStartupBaselinePending = result.BaselinePending;
            _startupScanIssues = result.Issues;

            if (AutoEnforceStartupDecisions)
                await EnforceStartupDecisionsCore(silent: true);
        }
        catch (Exception ex)
        {
            StartupLog.ZLogError(ex, $"Startup scan failed");
            scanError = ErrorInfo.Describe(ex);
            _startupScanError = scanError;
        }
        finally
        {
            IsStartupScanning = false;
            UpdateStartupSummary();
        }
        if (scanError is not null)
        {
            SetStatus("StartupScanFailed", scanError);
            return;
        }
        var visible = VisibleStartupItems.ToList();
        SetStatus("StartupScanFinished", visible.Count, visible.Count(item => item.IsPending));
    }

    internal void RebuildStartupGroups(List<StartupItem> items)
    {
        AllStartupGroups.Clear();

        foreach (var kind in StartupItemManager.KindOrder)
        {
            var groupItems = items.Where(item => item.Kind == kind).ToList();
            if (groupItems.Count == 0)
                continue;

            var group = new StartupGroup(kind, groupItems);
            AllStartupGroups.Add(group);
        }

        RefreshDisplayedStartupGroups();
    }

    private void RefreshDisplayedStartupGroups()
    {
        var terms = IsSearchActive ? GetSearchTerms() : null;
        var displayed = new List<StartupGroup>();
        foreach (var group in AllStartupGroups)
        {
            var visible = group.Items.Where(item => IsStartupItemVisible(item, terms)).ToList();
            if (visible.Count > 0)
                displayed.Add(visible.Count == group.Items.Count ? group : new StartupGroup(group.Kind, visible));
        }

        StartupRows.Replace(displayed);
        WithoutGroupNavSelection(() =>
        {
            StartupGroupNavItems.Replace(displayed.Select(GroupNavItem.FromStartupGroup));
            SelectedStartupGroupNavItem =
                StartupGroupNavItems.FirstOrDefault(nav => nav.NameKey == _selectedStartupNavKey)
                ?? StartupGroupNavItems.FirstOrDefault();
        });

        OnPropertyChanged(nameof(IsNoSearchResultsVisible));
    }

    internal void UpdateStartupSummary()
    {
        var visible = VisibleStartupItems.ToList();
        var pending = visible.Count(item => item.IsPending);
        var notApplied = visible.Count(item => item.NeedsEnforcement);
        var orphanedVisible = visible.Count(item => item.IsOrphaned);
        var deletableOrphaned = StartupItems.Count(item => item.CanDelete);

        StartupTotalCount = visible.Count;
        StartupPendingCount = pending;
        StartupNeedsEnforcementCount = notApplied;
        StartupOrphanedCount = orphanedVisible;
        StartupDeletableOrphanedCount = deletableOrphaned;

        StartupSummaryText = string.Format(
            Localizer.Get("StartupSummary"),
            visible.Count,
            pending,
            notApplied
        );

        StartupBaselinePromptText = string.Format(
            Localizer.Get("StartupBaselinePrompt"),
            visible.Count(item => item.IsPending && !item.IsWindowsEntry)
        );

        StartupWarningText = ComposeStartupWarning();
        StartupDiagnosticsText = string.Format(
            Localizer.Get("StartupDiagnostics"),
            StartupDecisionStore.FilePath,
            StartupDecisionStore.Count,
            StartupDecisionStore.LastSavedUtc?.ToLocalTime().ToString("HH:mm:ss") ?? "-",
            ErrorInfo.ProcessUser + (ErrorInfo.IsElevated ? Localizer.Get("ErrorContextElevated") : ""),
            AutoUpdate.DisplayVersion
        );

        foreach (var group in AllStartupGroups)
            group.NotifyCountsChanged();
        foreach (var nav in StartupGroupNavItems)
            nav.NotifyDisplayChanged();

        EnforceStartupDecisionsCommand.NotifyCanExecuteChanged();
        AcceptStartupBaselineCommand.NotifyCanExecuteChanged();
        CleanOrphanedStartupItemsCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CleanOrphanedStartupItemsButtonText));
        OnPropertyChanged(nameof(CleanOrphanedStartupItemsToolTip));
    }

    private string ComposeStartupWarning()
    {
        var parts = new List<string>();

        if (_startupScanError is { } scanError)
            parts.Add(string.Format(Localizer.Get("StartupScanFailed"), scanError));

        if (StartupDecisionStore.IsPoisoned)
            parts.Add(
                string.Format(Localizer.Get("StartupLedgerUnreadable"), StartupDecisionStore.PoisonReason ?? "")
                    + "\n" + StartupDecisionStore.FilePath
            );

        if (StartupDecisionStore.LastSaveError is { } saveError)
            parts.Add(string.Format(Localizer.Get("StartupDecisionSaveFailedDetails"), saveError));

        if (_startupActionError is { } actionError)
            parts.Add(actionError);

        if (ErrorInfo.RunsAsAnotherUser)
            parts.Add(
                string.Format(Localizer.Get("StartupRunsAsAnotherUser"), ErrorInfo.ProcessUser, ErrorInfo.SessionUser)
            );

        if (_startupScanIssues.Count > 0)
        {
            const int shown = 8;
            var text = string.Format(Localizer.Get("StartupScanIssues"), _startupScanIssues.Count)
                + "\n" + string.Join("\n", _startupScanIssues.Take(shown));
            if (_startupScanIssues.Count > shown)
                text += "\n" + string.Format(Localizer.Get("StartupScanIssuesMore"), _startupScanIssues.Count - shown);
            parts.Add(text);
        }

        if (parts.Count == 0)
            return "";

        parts.Add(ErrorInfo.ContextLine());
        return string.Join("\n\n", parts);
    }

    /// <summary>The technical lines under a failed row: what the entry is, its switch, and the context.</summary>
    private static string StartupItemDetails(StartupItem item) =>
        $"{item.Kind} · key={item.Key}"
        + (string.IsNullOrEmpty(item.RestoreState) ? "" : $" · state={item.RestoreState}")
        + "\n" + ErrorInfo.ContextLine();

    // ---------- Decisions ----------

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task AllowStartupItem(StartupItem? item) =>
        await DecideStartupItem(item, StartupDecision.Allow);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task DenyStartupItem(StartupItem? item) =>
        await DecideStartupItem(item, StartupDecision.Deny);

    /// <summary>
    ///     Records a decision and, because the user made it here and now, puts it into effect
    ///     immediately. A decision that merely arrived over sync is not applied this way; it waits
    ///     for an explicit selection here or the automatic enforcement setting.
    /// </summary>
    private async Task DecideStartupItem(StartupItem? item, StartupDecision decision)
    {
        if (item is null || !item.CanChoose || IsStartupBusy || IsStartupScanning)
            return;

        if (!StartupDecisionWriter(item, decision))
        {
            item.SetError(
                "StartupSaveFailed",
                Localizer.Get("StartupLedgerBlocked")
                    + (StartupDecisionStore.PoisonReason is { } reason ? $" {reason}" : ""),
                StartupDecisionStore.FilePath + "\n" + StartupItemDetails(item)
            );
            UpdateStartupSummary();
            return;
        }

        item.Decision = decision;
        item.DecisionSource = StartupDecisionSource.ThisMachine;
        item.DecidedOnMachine = Environment.MachineName;
        item.DecidedAtUtc = DateTime.UtcNow;
        item.ClearError();

        var wanted = decision == StartupDecision.Allow;
        if (item.CanToggle && item.IsEnabled != wanted)
            await ApplyStartupItem(item, wanted);

        // Write the decision now and read it back, so one that would vanish on the next launch is
        // reported while the user is still looking at it.
        var saveError = await Task.Run(() => StartupDecisionPersister(item, decision));
        if (saveError is not null)
        {
            StartupLog.ZLogWarning($"Decision for {item.Name} was not stored: {saveError}");
            if (item.HasErrorText)
                item.ErrorDetails = string.Format(Localizer.Get("StartupSaveFailed"), saveError)
                    + "\n" + item.ErrorDetails;
            else
                item.SetError("StartupSaveFailed", saveError, StartupItemDetails(item));
        }

        UpdateStartupSummary();
    }

    private async Task<bool> ApplyStartupItem(StartupItem item, bool enabled)
    {
        item.ClearError();
        item.WarningMessage = null;
        item.IsApplying = true;
        StartupApplyingCount++;
        try
        {
            var (result, verifyError) = await Task.Run(() =>
            {
                var applied = StartupToggleHandler(item, enabled);
                return (applied, applied.Succeeded ? StartupVerifyHandler(item, enabled) : null);
            });

            if (result.ServiceState is not null)
                item.ApplyServiceRuntime(result.ServiceState);

            if (result.RequiresExplorerRestart)
                _startupNeedsExplorerRestart = true;

            if (!result.Succeeded)
            {
                item.WarningMessage = null;
                item.SetError("StartupApplyFailed", result.Error, StartupItemDetails(item));
                StartupLog.ZLogWarning(
                    $"Failed to apply startup decision for {item.Name}: {result.Error}"
                );
                return false;
            }

            if (verifyError is not null)
            {
                // Windows accepted the write but a fresh read disagrees. Leave the row showing the
                // state the system actually reports rather than the one that was requested.
                item.WarningMessage = null;
                item.SetError("StartupVerifyFailed", verifyError, StartupItemDetails(item));
                return false;
            }

            item.IsEnabled = enabled;
            item.WarningMessage = result.Warning;
            return true;
        }
        finally
        {
            item.IsApplying = false;
            StartupApplyingCount--;
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task DeleteStartupItem(StartupItem? item) => DeleteStartupItemAsync(item, confirm: true);

    internal static string BuildDeleteConfirmMessage(StartupItem item)
    {
        if (item.DeleteTarget is ServiceDeleteTarget { RequiresHighRiskBootDriverConfirmation: true } driverTarget)
        {
            var startText = driverTarget.BootDriverStartType switch
            {
                0 => "Boot (0)",
                1 => "System (1)",
                int other => other.ToString(),
                null => "Boot/System",
            };
            var groupText = string.IsNullOrWhiteSpace(driverTarget.LoadOrderGroup)
                ? "-"
                : driverTarget.LoadOrderGroup;
            var rawImagePath = string.IsNullOrWhiteSpace(item.Command)
                ? "-"
                : item.Command;

            return string.Format(
                Localizer.Get("StartupDeleteBootDriverHighRiskConfirm"),
                item.DisplayName,
                item.Location,
                item.ImagePath,
                startText,
                groupText,
                rawImagePath
            );
        }

        return string.Format(
            Localizer.Get("StartupDeleteConfirm"),
            item.DisplayName,
            item.Location,
            item.ImagePath
        );
    }

    internal async Task<bool> DeleteStartupItemAsync(StartupItem? item, bool confirm)
    {
        if (item is null || !item.CanDeleteNow || IsStartupBusy || IsStartupScanning)
            return false;

        if (confirm)
        {
            var answer = await ShowMessageDialogAsync(
                Localizer.Get("Startup"),
                BuildDeleteConfirmMessage(item),
                ButtonEnum.YesNo,
                MsBox.Avalonia.Enums.Icon.Warning
            );
            if (answer != ButtonResult.Yes)
                return false;

            if (!item.CanDeleteNow || IsStartupBusy || IsStartupScanning)
                return false;
        }

        item.ClearError();
        item.WarningMessage = null;
        item.IsDeleting = true;
        item.IsApplying = true;
        StartupApplyingCount++;
        try
        {
            var result = await Task.Run(() => StartupDeleteHandler(item));
            if (result.Succeeded)
            {
                if (result.PendingReboot)
                {
                    item.WarningMessage = string.IsNullOrWhiteSpace(result.Warning)
                        ? Localizer.Get("StartupDeletePendingRebootWarning")
                        : result.Warning;
                    SetStatus("StartupDeletePendingReboot", item.DisplayName);
                    StartupLog.ZLogInformation(
                        $"Marked orphaned startup entry {item.Name} ({item.Kind}) for deletion on reboot at {item.Location}: {result.Warning}"
                    );
                    return true;
                }

                RemoveStartupItemFromGroups(item);
                RefreshDisplayedStartupGroups();
                SetStatus("StartupDeleteSucceeded", item.DisplayName);
                StartupLog.ZLogInformation(
                    $"Deleted orphaned startup entry {item.Name} ({item.Kind}) at {item.Location}"
                );
                return true;
            }

            item.SetError("StartupDeleteFailed", result.Error, StartupItemDetails(item));
            StartupLog.ZLogWarning(
                $"Failed to delete orphaned startup entry {item.Name} ({item.Kind}): {result.Error}"
            );
            return false;
        }
        finally
        {
            item.IsDeleting = false;
            item.IsApplying = false;
            StartupApplyingCount--;
            UpdateStartupSummary();
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RunOnceAndDeleteStartupItem(StartupItem? item) =>
        RunOnceAndDeleteStartupItemAsync(item, confirm: true);

    internal async Task<bool> RunOnceAndDeleteStartupItemAsync(StartupItem? item, bool confirm)
    {
        if (item is null || !item.CanRunOnceAndDeleteNow || IsStartupBusy || IsStartupScanning)
            return false;

        if (confirm)
        {
            var answer = await ShowMessageDialogAsync(
                Localizer.Get("Startup"),
                string.Format(
                    Localizer.Get("StartupRunOnceConfirm"),
                    item.DisplayName,
                    item.Command,
                    item.Location
                ),
                ButtonEnum.YesNo,
                MsBox.Avalonia.Enums.Icon.Question
            );
            if (answer != ButtonResult.Yes)
                return false;

            if (!item.CanRunOnceAndDeleteNow || IsStartupBusy || IsStartupScanning)
                return false;
        }

        item.ClearError();
        item.WarningMessage = null;
        item.IsRunningOnce = true;
        item.IsApplying = true;
        StartupApplyingCount++;
        try
        {
            var result = await Task.Run(() => StartupRunOnceHandler(item));
            if (result.Succeeded)
            {
                RemoveStartupItemFromGroups(item);
                RefreshDisplayedStartupGroups();
                SetStatus("StartupRunOnceSucceeded", item.DisplayName);
                StartupLog.ZLogInformation(
                    $"Ran and deleted RunOnce startup entry {item.Name} at {item.Location}"
                );
                return true;
            }

            item.SetError("StartupRunOnceFailed", result.Error, StartupItemDetails(item));
            StartupLog.ZLogWarning(
                $"Failed to run and delete RunOnce startup entry {item.Name}: {result.Error}"
            );
            return false;
        }
        finally
        {
            item.IsRunningOnce = false;
            item.IsApplying = false;
            StartupApplyingCount--;
            UpdateStartupSummary();
        }
    }

    private void RemoveStartupItemFromGroups(StartupItem item)
    {
        for (var i = AllStartupGroups.Count - 1; i >= 0; i--)
        {
            var group = AllStartupGroups[i];
            if (!group.Items.Remove(item))
                continue;

            if (group.Items.Count == 0)
                AllStartupGroups.RemoveAt(i);
            break;
        }
    }

    // Detached Debug probes use synthetic decisions, toggles, deletes and runs instead of changing Windows.
    internal Func<StartupItem, StartupDecision, bool> StartupDecisionWriter { get; init; } =
        (item, decision) => StartupDecisionStore.Decide(item.Key, decision, item.ToSnapshot());

    internal Func<StartupItem, bool, StartupToggleResult> StartupToggleHandler { get; init; } =
        StartupToggle.Apply;

    /// <summary>Re-reads the system after a successful toggle; null when the change stuck.</summary>
    internal Func<StartupItem, bool, string?> StartupVerifyHandler { get; init; } =
        StartupToggle.VerifyApplied;

    /// <summary>Writes the decision to disk and reads it back; null when it is safely stored.</summary>
    internal Func<StartupItem, StartupDecision, string?> StartupDecisionPersister { get; init; } =
        (item, decision) => StartupDecisionStore.SaveAndVerify(item.Key, decision);

    internal Func<StartupItem, StartupDeleteResult> StartupDeleteHandler { get; init; } =
        StartupToggle.Delete;

    internal Func<IReadOnlyList<StartupItem>, Task<bool>> StartupCleanOrphanedConfirmHandler { get; init; } =
        ShowStartupCleanOrphanedConfirmDialogAsync;

    internal Func<StartupItem, StartupRunOnceResult> StartupRunOnceHandler { get; init; } =
        StartupToggle.RunOnceAndDelete;

    private bool CanCleanOrphanedStartupItems =>
        !IsStartupActive && StartupDeletableOrphanedCount > 0;

    [RelayCommand(CanExecute = nameof(CanCleanOrphanedStartupItems))]
    private Task CleanOrphanedStartupItems() =>
        CleanOrphanedStartupItemsAsync(confirm: true, showResultDialog: true);

    internal async Task<StartupBatchCleanResult> CleanOrphanedStartupItemsAsync(
        bool confirm = true,
        bool showResultDialog = true
    )
    {
        if (IsStartupActive)
            return new StartupBatchCleanResult(false, 0, 0, 0, 0);

        var candidates = StartupItems.Where(item => item.CanDeleteNow).ToList();
        if (candidates.Count == 0)
            return new StartupBatchCleanResult(false, 0, 0, 0, 0);

        if (confirm)
        {
            var confirmed = await StartupCleanOrphanedConfirmHandler(candidates);
            if (!confirmed)
                return new StartupBatchCleanResult(false, candidates.Count, 0, 0, 0);

            if (IsStartupActive)
                return new StartupBatchCleanResult(false, candidates.Count, 0, 0, 0);

            candidates = candidates.Where(item => item.CanDeleteNow).ToList();
            if (candidates.Count == 0)
                return new StartupBatchCleanResult(false, 0, 0, 0, 0);
        }

        IsStartupBusy = true;
        var succeeded = 0;
        var pendingReboot = 0;
        var failed = 0;

        try
        {
            foreach (var item in candidates)
            {
                item.ClearError();
                item.WarningMessage = null;
                item.IsDeleting = true;
                item.IsApplying = true;
                StartupApplyingCount++;
                try
                {
                    var result = await Task.Run(() => StartupDeleteHandler(item));
                    if (result.Succeeded)
                    {
                        succeeded++;
                        if (result.PendingReboot)
                        {
                            pendingReboot++;
                            item.WarningMessage = string.IsNullOrWhiteSpace(result.Warning)
                                ? Localizer.Get("StartupDeletePendingRebootWarning")
                                : result.Warning;
                            StartupLog.ZLogInformation(
                                $"Batch-clean marked orphaned startup entry {item.Name} ({item.Kind}) for deletion on reboot at {item.Location}: {result.Warning}"
                            );
                        }
                        else
                        {
                            RemoveStartupItemFromGroups(item);
                            StartupLog.ZLogInformation(
                                $"Batch-clean deleted orphaned startup entry {item.Name} ({item.Kind}) at {item.Location}"
                            );
                        }
                    }
                    else
                    {
                        failed++;
                        item.SetError("StartupDeleteFailed", result.Error, StartupItemDetails(item));
                        StartupLog.ZLogWarning(
                            $"Batch-clean failed to delete orphaned startup entry {item.Name} ({item.Kind}): {result.Error}"
                        );
                    }
                }
                finally
                {
                    item.IsDeleting = false;
                    item.IsApplying = false;
                    StartupApplyingCount--;
                }
            }

            RefreshDisplayedStartupGroups();
            UpdateStartupSummary();

            SetStatus("StartupCleanMissingStatusDone", succeeded, failed);

            if (showResultDialog)
            {
                var message = pendingReboot > 0
                    ? string.Format(
                        Localizer.Get("StartupCleanMissingResultWithReboot"),
                        succeeded,
                        pendingReboot,
                        failed
                    )
                    : string.Format(
                        Localizer.Get("StartupCleanMissingResult"),
                        succeeded,
                        failed
                    );

                await ShowMessageDialogAsync(
                    Localizer.Get("Startup"),
                    message,
                    ButtonEnum.Ok,
                    failed > 0
                        ? MsBox.Avalonia.Enums.Icon.Warning
                        : MsBox.Avalonia.Enums.Icon.Success
                );
            }

            return new StartupBatchCleanResult(true, candidates.Count, succeeded, pendingReboot, failed);
        }
        finally
        {
            IsStartupBusy = false;
            UpdateStartupSummary();
        }
    }

    private static async Task<bool> ShowStartupCleanOrphanedConfirmDialogAsync(
        IReadOnlyList<StartupItem> targets
    )
    {
        var owner =
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
                ?.MainWindow;
        var dialog = new StartupCleanOrphanedConfirmWindow(new StartupCleanOrphanedConfirmViewModel(targets));
        if (owner is { IsVisible: true })
            return await dialog.ShowDialog<bool>(owner);

        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.Topmost = true;
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Closed += (_, _) => closed.TrySetResult(dialog.Confirmed);
        dialog.Show();
        return await closed.Task;
    }

    private bool _startupNeedsExplorerRestart;

    private bool CanEnforceStartupDecisions =>
        !IsStartupActive && StartupItems.Any(item => item.NeedsEnforcement);

    /// <summary>Brings the system in line with every recorded decision that is not in force.</summary>
    [RelayCommand(CanExecute = nameof(CanEnforceStartupDecisions))]
    private async Task EnforceStartupDecisions() => await EnforceStartupDecisionsCore(silent: false);

    private async Task EnforceStartupDecisionsCore(bool silent)
    {
        var pending = StartupItems.Where(item => item.NeedsEnforcement).ToList();
        if (pending.Count == 0)
            return;

        if (!silent)
        {
            var confirm = await ShowMessageDialogAsync(
                Localizer.Get("Startup"),
                string.Format(Localizer.Get("StartupEnforceConfirm"), pending.Count),
                ButtonEnum.YesNo,
                MsBox.Avalonia.Enums.Icon.Question
            );
            if (confirm != ButtonResult.Yes)
                return;
        }

        IsStartupBusy = true;
        _startupNeedsExplorerRestart = false;

        try
        {
            var failed = 0;
            foreach (var item in pending)
                if (!await ApplyStartupItem(item, enabled: false))
                    failed++;

            UpdateStartupSummary();

            if (!silent)
                await ShowMessageDialogAsync(
                    Localizer.Get("Startup"),
                    string.Format(
                        Localizer.Get("StartupEnforceResult"),
                        pending.Count - failed,
                        failed
                    ),
                    ButtonEnum.Ok,
                    failed > 0
                        ? MsBox.Avalonia.Enums.Icon.Warning
                        : MsBox.Avalonia.Enums.Icon.Success
                );

            await OfferExplorerRestart(silent);
        }
        finally
        {
            IsStartupBusy = false;
        }
    }

    private async Task OfferExplorerRestart(bool silent)
    {
        if (!_startupNeedsExplorerRestart)
            return;

        _startupNeedsExplorerRestart = false;
        if (silent)
            return;

        var answer = await ShowMessageDialogAsync(
            Localizer.Get("Startup"),
            Localizer.Get("StartupRestartExplorerPrompt"),
            ButtonEnum.YesNo,
            MsBox.Avalonia.Enums.Icon.Question
        );

        if (answer == ButtonResult.Yes)
            await OptimizationItem.RestartExplorer();
    }

    private bool CanAcceptStartupBaseline => IsStartupBaselinePending && !IsStartupActive;

    /// <summary>
    ///     Turns the current state of this machine into decisions in one step, so an existing
    ///     install does not present hundreds of rows to confirm one at a time.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAcceptStartupBaseline))]
    private async Task AcceptStartupBaseline()
    {
        var candidates = StartupItems.Count(item => item.IsPending && !item.IsWindowsEntry && item.CanToggle);

        var confirm = await ShowMessageDialogAsync(
            Localizer.Get("Startup"),
            string.Format(Localizer.Get("StartupBaselineConfirm"), candidates),
            ButtonEnum.YesNo,
            MsBox.Avalonia.Enums.Icon.Question
        );
        if (confirm != ButtonResult.Yes)
            return;

        IsStartupBusy = true;
        _startupActionError = null;
        try
        {
            var items = StartupItems.ToList();
            var recorded = await Task.Run(() => StartupItemManager.AcceptBaseline(items));
            ReapplyStartupDecisions();
            IsStartupBaselinePending = false;
            RefreshDisplayedStartupGroups();

            StartupLog.ZLogInformation($"Accepted the startup baseline with {recorded} decisions");
        }
        catch (Exception ex)
        {
            StartupLog.ZLogWarning(ex, $"Failed to save the startup baseline");
            // AcceptBaseline throws its own localized text when the store refused; the store's
            // save error then sits in the banner. Anything else gets its exception details.
            _startupActionError = ex.Message == Localizer.Get("StartupBaselineSaveFailed")
                ? ex.Message
                : Localizer.Get("StartupBaselineSaveFailed") + "\n" + ErrorInfo.Describe(ex);
        }
        finally
        {
            IsStartupBusy = false;
            UpdateStartupSummary();
        }
    }

    [RelayCommand]
    private void OpenStartupItemLocation(StartupItem? item)
    {
        if (item is null)
            return;

        try
        {
            var target = item.ImagePath;
            if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
            {
                StartupLog.ZLogWarning($"Nothing to reveal for {item.Name}: '{target}' does not exist");
                return;
            }

            using var _ = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{target}\"",
                    UseShellExecute = true,
                }
            );
        }
        catch (Exception ex)
        {
            StartupLog.ZLogWarning(ex, $"Failed to reveal {item.ImagePath}");
        }
    }

    public void NotifyStartupLanguageChanged()
    {
        StartupTabHeader = Localizer.Get("Startup");
        foreach (var group in AllStartupGroups)
            group.NotifyLanguageChanged();
        foreach (var nav in StartupGroupNavItems)
            nav.NotifyDisplayChanged();
        UpdateStartupSummary();
    }

    /// <summary>Enforces without the confirmation dialog. Debug surface only.</summary>
    public Task EnforceStartupDecisionsForDebugAsync() => EnforceStartupDecisionsCore(silent: true);

    /// <summary>Deletes an orphaned entry without the confirmation dialog. Debug surface only.</summary>
    public Task<bool> DeleteStartupItemForDebugAsync(StartupItem item) =>
        DeleteStartupItemAsync(item, confirm: false);

    /// <summary>Runs a RunOnce entry and deletes its registry value without the confirmation dialog. Debug surface only.</summary>
    public Task<bool> RunOnceAndDeleteStartupItemForDebugAsync(StartupItem item) =>
        RunOnceAndDeleteStartupItemAsync(item, confirm: false);

    /// <summary>Re-reads the ledger into the rows and refreshes the tab. Debug surface only.</summary>
    public void RefreshStartupAfterLedgerChangeForDebug()
    {
        ReapplyStartupDecisions();
        IsStartupBaselinePending = !StartupLocalState.HasBaseline;
        UpdateStartupSummary();
        RefreshDisplayedStartupGroups();
    }

    /// <summary>Builds the tab's state without showing it, so debug probes can inspect it.</summary>
    public async Task EnsureStartupItemsAsync()
    {
        AttachStartupHandlers();
        if (_startupScanTask is { IsCompleted: false } inFlight)
        {
            await inFlight;
            return;
        }
        if (StartupScannedOnce)
            return;
        StartupScannedOnce = true;
        await ScanStartup();
    }
}
