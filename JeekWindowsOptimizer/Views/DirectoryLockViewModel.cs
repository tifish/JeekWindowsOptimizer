using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Views;

internal enum DirectoryLockDialogResult
{
    Cancelled = 0,
    Continue = 1,
    ContinueIgnoringLocks = 2,
}

internal sealed partial class DirectoryLockProcessRowViewModel : ObservableObject
{
    private readonly DirectoryLockViewModel _parent;

    public DirectoryLockProcessRowViewModel(DirectoryLockViewModel parent, DirectoryLockProcess info, bool isLast)
    {
        _parent = parent;
        Info = info;
        IsLast = isLast;
        EndCommand = new AsyncRelayCommand(() => _parent.EndSingleProcessAsync(this), () => CanEndNow);
    }

    public DirectoryLockProcess Info { get; }
    public bool IsLast { get; }

    public int ProcessId => Info.ProcessId;
    public string ProcessName => Info.ProcessName;

    public string PrimaryTitle =>
        !string.IsNullOrWhiteSpace(Info.DisplayName)
        && !string.Equals(Info.DisplayName, Info.ProcessName, StringComparison.OrdinalIgnoreCase)
            ? $"{Info.DisplayName} ({Info.ProcessName})"
            : Info.ProcessName;

    public string PidBadgeText => $"PID {Info.ProcessId}";

    public bool HasExecutablePath => !string.IsNullOrWhiteSpace(Info.ExecutablePath);
    public string ExecutablePathText => Info.ExecutablePath ?? "";

    public bool IsCriticalOrProtected =>
        Info.Kind is DirectoryLockProcessKind.CriticalSystem
            or DirectoryLockProcessKind.ProtectedProcess
            or DirectoryLockProcessKind.CriticalService;

    public bool IsExplorer => Info.IsExplorer;
    public bool IsService => Info.Services.Count > 0;
    public bool CanTerminate => Info.CanTerminate;

    public bool HasStatusBadge => IsCriticalOrProtected || IsExplorer || IsService;

    public string StatusBadgeText
    {
        get
        {
            if (Info.Kind == DirectoryLockProcessKind.CriticalSystem)
                return Localizer.Get("DirectoryLockBadgeCritical");
            if (Info.Kind == DirectoryLockProcessKind.ProtectedProcess)
                return Localizer.Get("DirectoryLockBadgeProtected");
            if (Info.IsExplorer)
                return Localizer.Get("DirectoryLockBadgeExplorer");
            if (Info.Services.Count == 1)
                return string.Format(Localizer.Get("DirectoryLockBadgeService"), Info.Services[0].ServiceName);
            if (Info.Services.Count > 1)
            {
                var names = string.Join(", ", Info.Services.Take(3).Select(s => s.ServiceName));
                if (Info.Services.Count > 3)
                    names += $" (+{Info.Services.Count - 3})";
                return string.Format(Localizer.Get("DirectoryLockBadgeServices"), names);
            }
            return "";
        }
    }

    public bool IsBadgeDanger => IsCriticalOrProtected;
    public bool IsBadgeWarning => IsExplorer && !IsCriticalOrProtected;
    public bool IsBadgeAccent => IsService && !IsCriticalOrProtected && !IsExplorer;

    public bool HasLockedPaths => Info.SamplePaths.Count > 0;

    public string LockedPathsSummary
    {
        get
        {
            if (Info.SamplePaths.Count == 0)
                return "";

            var shown = Info.SamplePaths.Take(2).ToList();
            var joined = string.Join(" · ", shown);
            var extraCount = Math.Max(0, Info.TotalLockedHandleCount - shown.Count);

            if (Info.TotalLockedHandleCount <= 1)
                return string.Format(Localizer.Get("DirectoryLockHandlesSingle"), joined);

            var suffix = extraCount > 0
                ? string.Format(Localizer.Get("DirectoryLockHandlesMoreSuffix"), extraCount)
                : "";
            return string.Format(Localizer.Get("DirectoryLockHandlesMultiple"), Info.TotalLockedHandleCount, joined + suffix);
        }
    }

    public bool HasRowHint => !string.IsNullOrWhiteSpace(RowHintText);
    public bool IsRowHintDanger => !Info.CanTerminate;

    public string RowHintText
    {
        get
        {
            if (!Info.CanTerminate)
            {
                return !string.IsNullOrWhiteSpace(Info.CannotTerminateReasonKey)
                    ? Localizer.Get(Info.CannotTerminateReasonKey)
                    : Localizer.Get("DirectoryLockReasonCritical");
            }

            if (Info.IsExplorer)
                return Localizer.Get("DirectoryLockHintExplorer");

            if (Info.Kind == DirectoryLockProcessKind.StoppableService)
                return Localizer.Get("DirectoryLockHintService");

            return "";
        }
    }

    public string ActionButtonText =>
        !Info.CanTerminate ? Localizer.Get("DirectoryLockProtectedButton")
        : Info.Kind == DirectoryLockProcessKind.StoppableService ? Localizer.Get("DirectoryLockStopServiceButton")
        : Info.IsExplorer ? Localizer.Get("DirectoryLockRestartExplorerButton")
        : Localizer.Get("DirectoryLockEndProcessButton");

    public bool CanEndNow => Info.CanTerminate && !_parent.IsBusy;

    public IAsyncRelayCommand EndCommand { get; }

    public void NotifyParentBusyChanged()
    {
        OnPropertyChanged(nameof(CanEndNow));
        EndCommand.NotifyCanExecuteChanged();
    }
}

internal sealed partial class DirectoryLockViewModel : ObservableObject
{
    private readonly Func<CancellationToken, Task<IReadOnlyList<DirectoryLockProcess>>> _rescanAsync;
    private readonly Func<DirectoryLockProcess, CancellationToken, Task<ProcessTerminationResult>> _terminateAsync;

    public DirectoryLockViewModel()
        : this(
            [@"C:\Sample"],
            [],
            _ => Task.FromResult<IReadOnlyList<DirectoryLockProcess>>([]),
            (_, _) => Task.FromResult(new ProcessTerminationResult(true))
        )
    { }

    public DirectoryLockViewModel(
        IReadOnlyList<string> targetDirectories,
        IReadOnlyList<DirectoryLockProcess> initialLocks,
        Func<CancellationToken, Task<IReadOnlyList<DirectoryLockProcess>>> rescanAsync,
        Func<DirectoryLockProcess, CancellationToken, Task<ProcessTerminationResult>> terminateAsync
    )
    {
        TargetDirectories = targetDirectories;
        _rescanAsync = rescanAsync;
        _terminateAsync = terminateAsync;

        RescanCommand = new AsyncRelayCommand(RescanAsync, () => !IsBusy);
        EndAllSafeCommand = new AsyncRelayCommand(EndAllSafeAsync, () => CanEndAllSafe);

        ApplyLockList(initialLocks);
    }

    public IReadOnlyList<string> TargetDirectories { get; }
    public ObservableCollection<DirectoryLockProcessRowViewModel> Rows { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEndAllSafe))]
    [NotifyPropertyChangedFor(nameof(RescanButtonText))]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFeedback))]
    private string _feedbackText = "";

    [ObservableProperty]
    private bool _isFeedbackError;

    [ObservableProperty]
    private bool _isFeedbackSuccess;

    public bool HasFeedback => !string.IsNullOrWhiteSpace(FeedbackText);

    public bool IsAllCleared => Rows.Count == 0;
    public bool HasLocks => Rows.Count > 0;
    public int BlockingCount => Rows.Count;
    public int TerminableCount => Rows.Count(r => r.CanTerminate);
    public bool HasTerminableProcesses => TerminableCount > 0;
    public bool CanEndAllSafe => !IsBusy && HasTerminableProcesses;

    public string TitleText =>
        Localizer.Get(IsAllCleared ? "DirectoryLockDialogTitleCleared" : "DirectoryLockDialogTitle");

    public string SubtitleText =>
        Localizer.Get(IsAllCleared ? "DirectoryLockDialogSubtitleCleared" : "DirectoryLockDialogSubtitle");

    public string HeaderIconGlyph => IsAllCleared ? "\uE73E" : "\uE7BA";
    public string BlockingCountText => BlockingCount.ToString();
    public string MetricCaptionText => Localizer.Get("DirectoryLockMetricCaption");

    public string TargetDirsLabelText =>
        TargetDirectories.Count <= 1
            ? Localizer.Get("DirectoryLockTargetDirsLabel")
            : string.Format(Localizer.Get("DirectoryLockTargetDirsBatchLabel"), TargetDirectories.Count);

    public string TargetDirsDisplayText =>
        TargetDirectories.Count <= 3
            ? string.Join("\n", TargetDirectories)
            : string.Join("\n", TargetDirectories.Take(3))
              + string.Format(Localizer.Get("DirectoryLockHandlesMoreSuffix"), TargetDirectories.Count - 3);

    public string ListHeaderText =>
        IsAllCleared
            ? Localizer.Get("DirectoryLockListHeaderCleared")
            : TerminableCount > 0
                ? string.Format(Localizer.Get("DirectoryLockListHeader"), BlockingCount, TerminableCount)
                : string.Format(Localizer.Get("DirectoryLockListHeaderNoneSafe"), BlockingCount);

    public string EndAllSafeButtonText =>
        string.Format(Localizer.Get("DirectoryLockEndAllSafeButton"), TerminableCount);

    public string ClearedEmptyTitleText => Localizer.Get("DirectoryLockClearedEmptyTitle");
    public string ClearedEmptySubtitleText => Localizer.Get("DirectoryLockClearedEmptySubtitle");

    public string RescanButtonText =>
        Localizer.Get(IsBusy ? "DirectoryLockRescanningButton" : "DirectoryLockRescanButton");

    public string CancelButtonText => Localizer.Get("DiskSpaceCleanConfirmCancel");

    public string ContinueButtonText =>
        Localizer.Get(IsAllCleared ? "DirectoryLockContinueButton" : "DirectoryLockIgnoreContinueButton");

    public IAsyncRelayCommand RescanCommand { get; }
    public IAsyncRelayCommand EndAllSafeCommand { get; }

    partial void OnIsBusyChanged(bool value)
    {
        RescanCommand.NotifyCanExecuteChanged();
        EndAllSafeCommand.NotifyCanExecuteChanged();
        foreach (var row in Rows)
            row.NotifyParentBusyChanged();
    }

    internal async Task EndSingleProcessAsync(DirectoryLockProcessRowViewModel row)
    {
        if (IsBusy || !row.CanTerminate)
            return;

        IsBusy = true;
        try
        {
            var result = await _terminateAsync(row.Info, CancellationToken.None);
            if (result.Succeeded)
            {
                IsFeedbackError = false;
                IsFeedbackSuccess = true;
                FeedbackText = result.ExplorerRestarted
                    ? Localizer.Get("DirectoryLockFeedbackExplorerRestarted")
                    : result.ServiceStopped
                        ? string.Format(Localizer.Get("DirectoryLockFeedbackServiceStopped"), row.PrimaryTitle)
                        : string.Format(Localizer.Get("DirectoryLockFeedbackProcessEnded"), row.ProcessName, row.ProcessId);
            }
            else
            {
                IsFeedbackError = true;
                IsFeedbackSuccess = false;
                FeedbackText = string.Format(
                    Localizer.Get("DirectoryLockFeedbackEndFailed"),
                    row.ProcessName,
                    row.ProcessId,
                    result.ErrorMessage ?? Localizer.Get("DirectoryLockTerminateFailedGeneric")
                );
            }

            await RescanCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal async Task EndAllSafeAsync()
    {
        if (IsBusy)
            return;

        var targets = Rows.Where(r => r.CanTerminate).Select(r => r.Info).ToList();
        if (targets.Count == 0)
            return;

        IsBusy = true;
        try
        {
            var succeeded = 0;
            var failed = 0;
            string? firstError = null;
            var restartedExplorer = false;

            // End normal processes and stoppable services before explorer.exe so shell restarts cleanly last.
            foreach (var proc in targets.OrderBy(p => p.IsExplorer ? 1 : 0))
            {
                var result = await _terminateAsync(proc, CancellationToken.None);
                if (result.Succeeded)
                {
                    succeeded++;
                    if (result.ExplorerRestarted)
                        restartedExplorer = true;
                }
                else
                {
                    failed++;
                    firstError ??= $"{proc.ProcessName} (PID {proc.ProcessId}): {result.ErrorMessage}";
                }
            }

            if (failed == 0)
            {
                IsFeedbackError = false;
                IsFeedbackSuccess = true;
                FeedbackText = restartedExplorer && succeeded == 1
                    ? Localizer.Get("DirectoryLockFeedbackExplorerRestarted")
                    : string.Format(Localizer.Get("DirectoryLockFeedbackBatchEnded"), succeeded);
            }
            else
            {
                IsFeedbackError = true;
                IsFeedbackSuccess = false;
                FeedbackText = string.Format(
                    Localizer.Get("DirectoryLockFeedbackBatchPartial"),
                    succeeded,
                    failed,
                    firstError ?? ""
                );
            }

            await RescanCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal async Task RescanAsync()
    {
        if (IsBusy)
            return;

        IsBusy = true;
        try
        {
            FeedbackText = "";
            IsFeedbackError = false;
            IsFeedbackSuccess = false;
            await RescanCoreAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RescanCoreAsync()
    {
        var updated = await _rescanAsync(CancellationToken.None);
        ApplyLockList(updated);
    }

    internal void ApplyLockList(IReadOnlyList<DirectoryLockProcess> locks)
    {
        Rows.Clear();
        for (var i = 0; i < locks.Count; i++)
            Rows.Add(new DirectoryLockProcessRowViewModel(this, locks[i], isLast: i == locks.Count - 1));

        OnPropertyChanged(nameof(IsAllCleared));
        OnPropertyChanged(nameof(HasLocks));
        OnPropertyChanged(nameof(BlockingCount));
        OnPropertyChanged(nameof(BlockingCountText));
        OnPropertyChanged(nameof(TerminableCount));
        OnPropertyChanged(nameof(HasTerminableProcesses));
        OnPropertyChanged(nameof(CanEndAllSafe));
        OnPropertyChanged(nameof(TitleText));
        OnPropertyChanged(nameof(SubtitleText));
        OnPropertyChanged(nameof(HeaderIconGlyph));
        OnPropertyChanged(nameof(ListHeaderText));
        OnPropertyChanged(nameof(EndAllSafeButtonText));
        OnPropertyChanged(nameof(ContinueButtonText));
        EndAllSafeCommand.NotifyCanExecuteChanged();
    }
}
