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

    protected DiskSpaceCleanupItem()
    {
        IsChecked = DefaultChecked;
        _autoCheckApplied = false;
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(State) or nameof(QueuePosition) or nameof(IsPaused))
                OnPropertyChanged(nameof(CleanButtonText));
        };
    }

    /// <summary>Items that give up something Windows cannot rebuild start unchecked.</summary>
    protected virtual bool DefaultChecked => true;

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

    public bool WasCancelled { get; private set; }

    public string CleanButtonText => Localizer.Get(QueuePosition > 0 ? "DiskSpaceQueuedButton"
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
        SizeBytes = await Task.Run(() => ScanCore(cancellationToken), cancellationToken);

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

        State = DiskSpaceItemState.Working;
        ErrorMessage = null;
        FreedBytes = 0;
        IsFreedBytesKnown = false;
        WasCancelled = false;

        long? before = null;
        var startedDeleting = false;
        var succeeded = false;
        var cancelled = false;
        string? failure = null;
        try
        {
            if (pauseGate is not null)
                await pauseGate.WaitIfPausedAsync(cancellationToken);
            using (PauseGate.Enter(pauseGate))
            {
                // Measure immediately before deleting; the last UI scan may be stale.
                before = await Task.Run(() => ScanCore(cancellationToken), cancellationToken);
                SizeBytes = before;
                if (pauseGate is not null)
                    await pauseGate.WaitIfPausedAsync(cancellationToken);
                startedDeleting = true;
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

        // Re-measure even after a failure or cancellation: a run that stopped part way through still
        // freed whatever it had already deleted, and the row must show what is actually left.
        long? after = null;
        string? measurementFailure = null;
        if (before is not null && startedDeleting)
        {
            try
            {
                after = await Task.Run(() => ScanCore(CancellationToken.None), CancellationToken.None);
            }
            catch (Exception ex)
            {
                measurementFailure = Localizer.Get("DiskSpaceCleanMeasurementFailed") + " " + ex.Message;
            }
        }

        if (before is { } start && after is { } remaining)
        {
            SizeBytes = remaining;
            FreedBytes = Math.Max(0, start - remaining);
            IsFreedBytesKnown = true;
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

    protected override string BuildStatusText()
    {
        if (QueuePosition > 0)
            return string.Format(Localizer.Get("DiskSpaceQueuePosition"), QueuePosition);
        if (IsPaused)
            return Localizer.Get("DiskSpacePaused");
        return State switch
        {
            DiskSpaceItemState.Working => Localizer.Get("DiskSpaceCleaning"),
            DiskSpaceItemState.Done => string.Format(
                Localizer.Get("DiskSpaceCleaned"),
                ByteSize.Format(FreedBytes)
            ),
            _ => base.BuildStatusText(),
        };
    }

    public override void NotifyLanguageChanged()
    {
        base.NotifyLanguageChanged();
        OnPropertyChanged(nameof(CleanButtonText));
    }

    /// <summary>Runs on a thread-pool thread. Returns reclaimable bytes.</summary>
    protected abstract Task<long> ScanCore(CancellationToken cancellationToken);

    /// <summary>Runs on a thread-pool thread. Returns false when the cleanup did not complete.</summary>
    protected abstract Task<bool> CleanCore(CancellationToken cancellationToken);
}
