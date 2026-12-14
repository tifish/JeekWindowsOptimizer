using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer;

/// <summary>
///     A reclaimable-space item: scan reports how many bytes can be freed, clean
///     frees them and re-scans so the row shows what is left.
/// </summary>
public abstract partial class DiskSpaceCleanupItem : DiskSpaceItem
{
    public override string GroupNameKey => "DiskSpaceCleanup";

    protected DiskSpaceCleanupItem() : this(initialChecked: null) { }

    protected DiskSpaceCleanupItem(bool? initialChecked)
    {
        _applyingAutoCheck = true;
        try { IsChecked = initialChecked ?? DefaultChecked; }
        finally { _applyingAutoCheck = false; }
        _autoCheckApplied = false;
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(State) or nameof(QueuePosition) or nameof(IsPaused) or nameof(IsCancelling))
            {
                OnPropertyChanged(nameof(CleanButtonText));
                OnPropertyChanged(nameof(IsProgressBarVisible));
            }
        };
    }

    /// <summary>Items that give up something Windows cannot rebuild start unchecked.</summary>
    protected virtual bool DefaultChecked => true;

    /// <summary>
    ///     Whether this cleanup item was discovered on the machine during the latest scan.
    ///     Built-in Windows items always return true; optional/third-party items override this
    ///     so undiscovered apps, caches, and tools stay hidden.
    /// </summary>
    protected virtual bool IsDiscoveredAfterScan => true;

    private bool _autoCheckApplied;

    /// <summary>
    ///     Lets an item revise its checked state once the first scan knows enough — the
    ///     previous installation only keeps a rollback for a few days, and after that
    ///     window there is nothing left to lose. Applied once so a later rescan never
    ///     overrides what the user picked.
    /// </summary>
    protected virtual bool? AutoCheckAfterScan => null;

    /// <summary>True for operations that run for minutes (cleanmgr).</summary>
    public virtual bool IsSlow => false;

    /// <summary>
    ///     True when cleaning permanently gives up rollback, repair, or locally-only data
    ///     rather than a cache that rebuilds automatically.
    /// </summary>
    public virtual bool RequiresCaution => false;

    /// <summary>
    ///     Short note shown under the item in the cleanup confirmation dialog when extra
    ///     attention is warranted.
    /// </summary>
    public virtual string? CleanupConfirmNote => null;

    [ObservableProperty]
    public partial bool IsChecked { get; set; }

    private bool _applyingAutoCheck;

    partial void OnIsCheckedChanged(bool value)
    {
        _autoCheckApplied = true;
        HasExplicitCheckedChoice |= !_applyingAutoCheck;
    }

    /// <summary>
    ///     False while the row still shows a default or a choice derived from the scan, so the
    ///     caller can tell a decision worth remembering from one that is recomputed every run.
    /// </summary>
    internal bool HasExplicitCheckedChoice { get; private set; }

    /// <summary>
    ///     Records a deliberate choice — restored settings or a group action. Marks the row even
    ///     when the value does not change, so a first scan never revises what the user picked.
    /// </summary>
    internal void SetCheckedExplicitly(bool value)
    {
        _autoCheckApplied = true;
        HasExplicitCheckedChoice = true;
        IsChecked = value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(HasStatusText))]
    public partial long FreedBytes { get; private set; }

    [ObservableProperty]
    public partial bool IsFreedBytesKnown { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(HasStatusText))]
    public partial string ProgressText { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProgressBarVisible))]
    [NotifyPropertyChangedFor(nameof(IsProgressIndeterminate))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    public partial bool HasDeterminateProgress { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    public partial double ProgressPercent { get; private set; }

    public bool IsProgressBarVisible =>
        State == DiskSpaceItemState.Working && (HasDeterminateProgress || !IsPaused);

    public bool IsProgressIndeterminate => !HasDeterminateProgress;

    public bool WasCancelled { get; private set; }

    private int _cleanRunId;
    private bool _hasScannedResult;
    private CleanupProgressSnapshot? _lastProgressSnapshot;

    internal CleanupProgressSnapshot? LastProgressSnapshot => _lastProgressSnapshot;

    internal bool HasScannedResult =>
        _hasScannedResult
        && SizeBytes is not null
        && (State == DiskSpaceItemState.Scanned || (State == DiskSpaceItemState.Failed && WasCancelled));

    /// <summary>
    ///     True when <see cref="CleanCore" /> reports every freed byte through
    ///     <see cref="CleanupProgress" /> so cancelling mid-run can compute the remaining
    ///     size immediately from tracked progress instead of walking the tree again.
    /// </summary>
    protected virtual bool TracksFreedBytesDuringClean => false;

    public string CleanButtonText => Localizer.Get(QueuePosition > 0 ? "DiskSpaceQueuedButton"
        : IsCancelling ? "DiskSpaceStopping"
        : IsPaused ? "DiskSpacePausedButton"
        : State == DiskSpaceItemState.Working ? "DiskSpaceCleaning" : "CleanDiskSpaceItem");

    public virtual bool CanClean => true;

    public virtual long ReclaimableBytes => CanClean ? SizeBytes ?? 0 : 0;

    /// <summary>
    ///     True when cleaning keeps part of what the row measures, so <see cref="ReclaimableBytes" />
    ///     is an upper bound rather than the space the run will free.
    /// </summary>
    public virtual bool IsReclaimableUpperBound => false;

    public void ToggleChecked()
    {
        IsChecked = !IsChecked;
    }

    protected override async Task RefreshCoreAsync(CancellationToken cancellationToken)
    {
        _hasScannedResult = false;
        SizeBytes = await Task.Run(() => ScanCore(cancellationToken), cancellationToken);
        OnScanCompletedOnUi();
        _hasScannedResult = true;
        SetAvailable(IsDiscoveredAfterScan);

        if (!_autoCheckApplied && AutoCheckAfterScan is { } shouldCheck)
        {
            _autoCheckApplied = true;
            _applyingAutoCheck = true;
            try { IsChecked = shouldCheck; }
            finally { _applyingAutoCheck = false; }
        }
    }

    /// <summary>Frees the space and returns the bytes actually reclaimed (measured by re-scan).</summary>
    public async Task<long> CleanAsync(
        CancellationToken cancellationToken = default,
        PauseGate? pauseGate = null
    )
    {
        if (IsBusy)
            return 0;

        // Capture before flipping State to Working, which clears HasScannedResult.
        var reusableBefore = HasScannedResult ? SizeBytes : null;
        _hasScannedResult = false;

        State = DiskSpaceItemState.Working;
        ErrorMessage = null;
        FreedBytes = 0;
        IsFreedBytesKnown = false;
        WasCancelled = false;
        ProgressText = "";
        HasDeterminateProgress = false;
        ProgressPercent = 0;
        var runId = ++_cleanRunId;

        long? before = null;
        var startedDeleting = false;
        var succeeded = false;
        var cancelled = false;
        string? failure = null;
        long? after = null;
        string? measurementFailure = null;
        using (var tracker = CleanupProgress.Begin(s => ApplyProgressSnapshot(runId, s), pauseGate))
        {
            try
            {
                if (pauseGate is not null)
                    await pauseGate.WaitIfPausedAsync(cancellationToken);
                using (PauseGate.Enter(pauseGate))
                {
                    if (reusableBefore is { } cachedBefore)
                    {
                        before = cachedBefore;
                    }
                    else
                    {
                        // No fresh scan available; measure before deleting so FreedBytes stays accurate.
                        tracker.SetPhase(CleanupPhase.Measuring);
                        before = await Task.Run(() => ScanCore(cancellationToken), cancellationToken);
                        SizeBytes = before;
                    }
                    if (pauseGate is not null)
                        await pauseGate.WaitIfPausedAsync(cancellationToken);
                    startedDeleting = true;
                    tracker.SetPhase(CleanupPhase.Cleaning, expectedTotalBytes: Math.Max(0, before.Value));
                    succeeded = await Task.Run(() => CleanCore(cancellationToken), cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            catch (Exception ex)
            {
                failure = ex.Message;
            }

            // Re-measure after normal completion or failure, and after cancellation only when
            // CleanCore did not track freed bytes directly. When progress already tracked freed
            // bytes (or the item guarantees byte-level tracking), stopping computes the remaining
            // space immediately without walking a huge directory tree all over again.
            if (before is not null && startedDeleting)
            {
                if (cancelled && (TracksFreedBytesDuringClean || tracker.HasFreedBytes))
                {
                    var trackedFreed = Math.Clamp(tracker.FreedBytes, 0, Math.Max(0, before.Value));
                    after = Math.Max(0, before.Value - trackedFreed);
                }
                else
                {
                    tracker.SetPhase(CleanupPhase.Verifying);
                    try
                    {
                        after = await Task.Run(() => MeasureRemainingCore(CancellationToken.None), CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        measurementFailure = Localizer.Get("DiskSpaceCleanMeasurementFailed") + " " + ex.Message;
                    }
                }
            }
        }

        _cleanRunId++;
        _lastProgressSnapshot = null;
        ProgressText = "";
        HasDeterminateProgress = false;
        ProgressPercent = 0;

        if (before is { } start && after is { } remaining)
        {
            SizeBytes = remaining;
            FreedBytes = Math.Max(0, start - remaining);
            IsFreedBytesKnown = true;
            if (cancelled)
                _hasScannedResult = true;
        }
        else if (startedDeleting)
        {
            // Without both measurements the freed amount is unknown; never report it as zero.
            SizeBytes = null;
        }
        else if (before is not null)
        {
            // Cancelled before deletion started: the pre-scan measurement is still accurate.
            SizeBytes = before;
            FreedBytes = 0;
            IsFreedBytesKnown = true;
            if (cancelled)
                _hasScannedResult = true;
        }

        WasCancelled = cancelled;
        if (succeeded && measurementFailure is null)
        {
            State = DiskSpaceItemState.Done;
        }
        else
        {
            if (cancelled)
            {
                failure = !IsFreedBytesKnown
                    ? Localizer.Get("DiskSpaceCleanCancelled")
                    : FreedBytes > 0
                        ? string.Format(Localizer.Get("DiskSpaceCleanCancelledFreed"), ByteSize.Format(FreedBytes))
                        : Localizer.Get("DiskSpaceCleanCancelledNone");
            }
            ErrorMessage = failure ?? measurementFailure ?? ErrorMessage ?? Localizer.Get("DiskSpaceCleanIncomplete");
            State = DiskSpaceItemState.Failed;
        }

        return FreedBytes;
    }

    private void ApplyProgressSnapshot(int runId, CleanupProgressSnapshot snapshot)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyProgressOnUi(runId, snapshot);
            return;
        }
        Dispatcher.UIThread.Post(() => ApplyProgressOnUi(runId, snapshot));
    }

    private void ApplyProgressOnUi(int runId, CleanupProgressSnapshot snapshot)
    {
        if (runId != _cleanRunId || State != DiskSpaceItemState.Working)
            return;

        _lastProgressSnapshot = snapshot;
        if (snapshot.Phase == CleanupPhase.Verifying)
        {
            if (HasDeterminateProgress)
                ProgressPercent = 100;
        }
        else
        {
            HasDeterminateProgress = snapshot.IsDeterminate;
            ProgressPercent = snapshot.Percent;
        }
        ProgressText = FormatProgress(snapshot);
    }

    private static string FormatProgress(CleanupProgressSnapshot snapshot) =>
        snapshot.Phase switch
        {
            CleanupPhase.Measuring => snapshot.FilesProcessed > 0
                ? string.Format(
                    Localizer.Get("DiskSpaceMeasuringProgress"),
                    snapshot.FilesProcessed,
                    ByteSize.Format(snapshot.ProcessedBytes)
                )
                : snapshot.ProcessedBytes > 0
                    ? string.Format(
                        Localizer.Get("DiskSpaceMeasuringBytesProgress"),
                        ByteSize.Format(snapshot.ProcessedBytes)
                    )
                    : snapshot.ActiveElapsedSeconds >= 2
                        ? string.Format(Localizer.Get("DiskSpaceMeasuringElapsed"), FormatElapsed(snapshot.ActiveElapsedSeconds))
                        : Localizer.Get("DiskSpaceMeasuring"),
            CleanupPhase.Preparing => FormatPreparingProgress(snapshot),
            CleanupPhase.Verifying => Localizer.Get("DiskSpaceVerifying"),
            _ => snapshot.TotalSteps > 0
                ? string.Format(
                    Localizer.Get("DiskSpaceCleaningStepProgress"),
                    snapshot.CompletedSteps,
                    snapshot.TotalSteps,
                    (int)Math.Round(snapshot.Percent)
                )
                : snapshot.IsDeterminate && snapshot.TotalBytes > 0
                    ? string.Format(
                        Localizer.Get("DiskSpaceCleaningByteProgress"),
                        (int)Math.Round(snapshot.Percent),
                        ByteSize.Format(snapshot.ProcessedBytes),
                        ByteSize.Format(snapshot.TotalBytes)
                    )
                    : snapshot.FilesProcessed > 0
                        ? string.Format(Localizer.Get("DiskSpaceCleaningFileProgress"), snapshot.FilesProcessed)
                        : snapshot.ActiveElapsedSeconds >= 1
                            ? string.Format(Localizer.Get("DiskSpaceCleaningElapsed"), FormatElapsed(snapshot.ActiveElapsedSeconds))
                            : Localizer.Get("DiskSpaceCleaning"),
        };

    private static string FormatPreparingProgress(CleanupProgressSnapshot snapshot)
    {
        var label = Localizer.Get(snapshot.DetailKey ?? "DiskSpacePreparing");
        if (snapshot.FilesProcessed > 0)
            return string.Format(Localizer.Get("DiskSpacePreparingItemsProgress"), label, snapshot.FilesProcessed);
        if (snapshot.ProcessedBytes > 0)
            return string.Format(Localizer.Get("DiskSpacePreparingBytesProgress"), label, ByteSize.Format(snapshot.ProcessedBytes));
        if (snapshot.ActiveElapsedSeconds >= 1)
            return string.Format(Localizer.Get("DiskSpacePreparingElapsed"), label, FormatElapsed(snapshot.ActiveElapsedSeconds));
        return label;
    }

    private static string FormatElapsed(int totalSeconds)
    {
        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        return $"{minutes}:{seconds:D2}";
    }

    protected override string BuildStatusText()
    {
        if (QueuePosition > 0)
            return string.Format(Localizer.Get("DiskSpaceQueuePosition"), QueuePosition);
        if (IsCancelling)
            return Localizer.Get("DiskSpaceStopping");
        if (IsPaused)
            return HasDeterminateProgress
                ? string.Format(Localizer.Get("DiskSpacePausedProgress"), (int)Math.Round(ProgressPercent))
                : Localizer.Get("DiskSpacePaused");
        return State switch
        {
            DiskSpaceItemState.Working => ProgressText.Length > 0
                ? ProgressText
                : Localizer.Get("DiskSpaceCleaning"),
            DiskSpaceItemState.Done => string.Format(
                Localizer.Get("DiskSpaceCleaned"),
                ByteSize.Format(FreedBytes)
            ),
            _ => base.BuildStatusText(),
        };
    }

    public override void NotifyLanguageChanged()
    {
        if (_lastProgressSnapshot is { } snapshot && State == DiskSpaceItemState.Working)
            ProgressText = FormatProgress(snapshot);
        base.NotifyLanguageChanged();
        OnPropertyChanged(nameof(CleanButtonText));
    }

    /// <summary>Called on the UI thread immediately after <see cref="ScanCore" /> succeeds.</summary>
    protected virtual void OnScanCompletedOnUi() { }

    /// <summary>Runs on a thread-pool thread. Returns reclaimable bytes.</summary>
    protected abstract Task<long> ScanCore(CancellationToken cancellationToken);

    /// <summary>
    ///     Runs on a thread-pool thread after <see cref="CleanCore" /> to measure remaining bytes.
    ///     Defaults to <see cref="ScanCore" />; subclasses with expensive path discovery can measure
    ///     the already-resolved directory directly.
    /// </summary>
    protected virtual Task<long> MeasureRemainingCore(CancellationToken cancellationToken) =>
        ScanCore(cancellationToken);

    /// <summary>Runs on a thread-pool thread. Returns false when the cleanup did not complete.</summary>
    protected abstract Task<bool> CleanCore(CancellationToken cancellationToken);
}
