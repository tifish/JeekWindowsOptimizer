namespace JeekWindowsOptimizer;

public readonly record struct DiskSpaceOperationResult(
    bool Succeeded,
    long FreedBytes = 0,
    bool RequiresReboot = false,
    bool Cancelled = false
);

/// <summary>A single FIFO worker. All queue operations and notifications use the UI thread.</summary>
public sealed class DiskSpaceOperationQueue : IDisposable
{
    private sealed record QueueEntry(
        DiskSpaceItem Item,
        Func<CancellationToken, Task<DiskSpaceOperationResult>> Run,
        TaskCompletionSource<DiskSpaceOperationResult> Completion
    );

    private readonly List<QueueEntry> _pending = [];
    private CancellationTokenSource? _currentItemCts;

    public PauseGate PauseGate { get; } = new();
    public event Action? Changed;
    public bool IsRunning { get; private set; }
    public bool IsPaused => IsRunning && PauseGate.IsPaused;
    public bool IsCancelling { get; private set; }
    public DiskSpaceItem? CurrentItem { get; private set; }
    public int PendingCount => _pending.Count;
    public bool HasCleanupWork =>
        CurrentItem is DiskSpaceCleanupItem || _pending.Any(entry => entry.Item is DiskSpaceCleanupItem);
    public bool CanPause => IsRunning && HasCleanupWork && !IsPaused && !IsCancelling;
    public bool CanResume => IsRunning && IsPaused && !IsCancelling;
    public bool CanCancelCleanup => IsRunning && HasCleanupWork && !IsCancelling;
    public long FreedBytes { get; private set; }
    public int FailedCount { get; private set; }
    public int CompletedCount { get; private set; }
    public int CancelledCount { get; private set; }
    public int FinishedSessionCount => CompletedCount + CancelledCount;
    public int TotalSessionCount => FinishedSessionCount + (CurrentItem is not null ? 1 : 0) + _pending.Count;
    public bool WasCancelled => CancelledCount > 0;
    public bool RequiresReboot { get; private set; }

    public bool CanEnqueue(DiskSpaceItem item) => !item.IsBusy
        && item != CurrentItem
        && !_pending.Any(entry => entry.Item == item);

    public Task<DiskSpaceOperationResult>? Enqueue(DiskSpaceItem item, Func<Task<DiskSpaceOperationResult>> run) =>
        Enqueue(item, _ => run());

    public Task<DiskSpaceOperationResult>? Enqueue(
        DiskSpaceItem item,
        Func<CancellationToken, Task<DiskSpaceOperationResult>> run
    )
    {
        if (!CanEnqueue(item))
            return null;
        var completion = new TaskCompletionSource<DiskSpaceOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.Add(new QueueEntry(item, run, completion));
        item.QueuePosition = _pending.Count;
        if (!IsRunning)
        {
            IsRunning = true;
            PauseGate.Resume();
            FreedBytes = 0;
            FailedCount = 0;
            CompletedCount = 0;
            CancelledCount = 0;
            RequiresReboot = false;
            _ = DrainAsync();
        }
        Changed?.Invoke();
        return completion.Task;
    }

    public bool Pause()
    {
        if (!CanPause)
            return false;
        PauseGate.Pause();
        if (CurrentItem is DiskSpaceCleanupItem cleanup)
            cleanup.IsPaused = true;
        Changed?.Invoke();
        return true;
    }

    public bool Resume()
    {
        if (!CanResume)
            return false;
        if (CurrentItem is not null)
            CurrentItem.IsPaused = false;
        PauseGate.Resume();
        Changed?.Invoke();
        return true;
    }

    public bool CancelCleanup()
    {
        if (!CanCancelCleanup)
            return false;

        var removed = new List<QueueEntry>();
        for (var i = _pending.Count - 1; i >= 0; i--)
        {
            if (_pending[i].Item is DiskSpaceCleanupItem)
            {
                removed.Add(_pending[i]);
                _pending.RemoveAt(i);
            }
        }
        removed.Reverse();
        foreach (var entry in removed)
        {
            entry.Item.QueuePosition = 0;
            entry.Item.IsPaused = false;
            CancelledCount++;
            entry.Completion.TrySetResult(new DiskSpaceOperationResult(Succeeded: false, Cancelled: true));
        }

        RenumberPending();

        if (CurrentItem is DiskSpaceCleanupItem current)
        {
            current.IsPaused = false;
            current.IsCancelling = true;
            IsCancelling = true;
            _currentItemCts?.Cancel();
        }

        PauseGate.Resume();
        Changed?.Invoke();
        return true;
    }

    public async Task WaitForIdleAsync(TimeSpan timeout)
    {
        if (!IsRunning)
            return;

        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged()
        {
            if (!IsRunning)
                idle.TrySetResult();
        }

        Changed += OnChanged;
        try
        {
            if (!IsRunning)
                return;
            await Task.WhenAny(idle.Task, Task.Delay(timeout));
        }
        finally
        {
            Changed -= OnChanged;
        }
    }

    private void RenumberPending()
    {
        for (var i = 0; i < _pending.Count; i++)
            _pending[i].Item.QueuePosition = i + 1;
    }

    private async Task DrainAsync()
    {
        // Let a batch enqueue all entries before even a synchronous validation failure completes.
        await Task.Yield();
        while (_pending.Count > 0)
        {
            if (PauseGate.IsPaused)
            {
                Changed?.Invoke();
                await PauseGate.WaitIfPausedAsync();
                continue;
            }

            var entry = _pending[0];
            _pending.RemoveAt(0);
            CurrentItem = entry.Item;
            entry.Item.QueuePosition = 0;
            entry.Item.IsPaused = false;
            RenumberPending();
            using var itemCts = new CancellationTokenSource();
            _currentItemCts = itemCts;
            Changed?.Invoke();
            try
            {
                var result = await entry.Run(itemCts.Token);
                FreedBytes += result.FreedBytes;
                RequiresReboot |= result.Succeeded && result.RequiresReboot;
                if (result.Cancelled)
                {
                    CancelledCount++;
                }
                else
                {
                    if (!result.Succeeded)
                        FailedCount++;
                    CompletedCount++;
                }
                entry.Completion.TrySetResult(result);
            }
            catch (OperationCanceledException)
            {
                CancelledCount++;
                entry.Completion.TrySetResult(new DiskSpaceOperationResult(Succeeded: false, Cancelled: true));
            }
            catch (Exception ex)
            {
                FailedCount++;
                CompletedCount++;
                entry.Item.ReportOperationFailure(ex.Message);
                entry.Completion.TrySetResult(new(false));
            }
            finally
            {
                entry.Item.IsPaused = false;
                entry.Item.IsCancelling = false;
                IsCancelling = false;
                if (ReferenceEquals(_currentItemCts, itemCts))
                    _currentItemCts = null;
                CurrentItem = null;
            }
        }
        PauseGate.Resume();
        IsCancelling = false;
        CurrentItem = null;
        IsRunning = false;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        CancelCleanup();
        PauseGate.Dispose();
    }
}
