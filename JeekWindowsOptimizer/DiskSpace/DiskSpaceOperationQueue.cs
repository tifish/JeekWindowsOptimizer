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
        IReadOnlyList<string> LockedPaths,
        Func<CancellationToken, Task<DiskSpaceOperationResult>> Run,
        TaskCompletionSource<DiskSpaceOperationResult> Completion
    );

    private readonly List<QueueEntry> _pending = [];
    private IReadOnlyList<string> _currentLockedPaths = [];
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

    public bool CanEnqueue(DiskSpaceItem item) => CanEnqueue(item, lockedPaths: null);

    public bool CanEnqueue(DiskSpaceItem item, IEnumerable<string>? lockedPaths)
    {
        if (item.IsBusy || item == CurrentItem || _pending.Any(entry => entry.Item == item))
            return false;
        if (lockedPaths is not null && HasPathConflict(lockedPaths, out _))
            return false;
        return true;
    }

    public static bool PathsOverlap(string pathA, string pathB)
    {
        if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB))
            return false;
        string a, b;
        try
        {
            a = CanonicalizeForOverlap(pathA);
            b = CanonicalizeForOverlap(pathB);
        }
        catch
        {
            return false;
        }

        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            return true;
        var aPrefix = a.EndsWith('\\') ? a : a + "\\";
        var bPrefix = b.EndsWith('\\') ? b : b + "\\";
        return b.StartsWith(aPrefix, StringComparison.OrdinalIgnoreCase)
            || a.StartsWith(bPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string CanonicalizeForOverlap(string rawPath)
    {
        var normalized = DirectoryJunction.NormalizeDisplayPath(rawPath);
        // Map local loopback administrative shares (e.g. \\localhost\C$\Foo, \\127.0.0.1\C$\Foo)
        // to the corresponding local drive path so overlap detection always matches C:\Foo.
        if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var rest = normalized[2..];
            var hostEnd = rest.IndexOf('\\');
            if (hostEnd > 0 && hostEnd + 2 < rest.Length)
            {
                var host = rest[..hostEnd];
                var afterHost = rest[(hostEnd + 1)..];
                if ((string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(host, "127.0.0.1", StringComparison.Ordinal)
                     || string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                    && afterHost.Length >= 2
                    && char.IsAsciiLetter(afterHost[0])
                    && afterHost[1] == '$'
                    && (afterHost.Length == 2 || afterHost[2] == '\\'))
                {
                    var localEquivalent = $"{char.ToUpperInvariant(afterHost[0])}:{(afterHost.Length == 2 ? "\\" : afterHost[2..])}";
                    return DirectoryJunction.NormalizeDisplayPath(localEquivalent);
                }
            }
        }
        return normalized;
    }

    public bool HasPathConflict(IEnumerable<string> paths, out string? conflictingPath)
    {
        conflictingPath = null;
        var candidates = NormalizeLockedPaths(paths);
        if (candidates.Length == 0)
            return false;

        foreach (var candidate in candidates)
        {
            foreach (var active in _currentLockedPaths)
            {
                if (PathsOverlap(candidate, active))
                {
                    conflictingPath = active;
                    return true;
                }
            }

            foreach (var entry in _pending)
            {
                foreach (var pendingPath in entry.LockedPaths)
                {
                    if (PathsOverlap(candidate, pendingPath))
                    {
                        conflictingPath = pendingPath;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    internal readonly record struct TreeQueueSnapshot(string? RunningSourcePath, string[] PendingSourcePaths)
    {
        public (bool IsRunning, bool IsQueued) GetState(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return (false, false);
            if (!string.IsNullOrEmpty(RunningSourcePath) && PathsOverlap(path, RunningSourcePath))
                return (true, false);
            foreach (var pending in PendingSourcePaths)
            {
                if (PathsOverlap(path, pending))
                    return (false, true);
            }
            return (false, false);
        }
    }

    /// <summary>Captures an immutable snapshot of active/queued tree operation paths on the UI thread so background row building is lock-free.</summary>
    internal TreeQueueSnapshot SnapshotTreeOperations()
    {
        var running = CurrentItem is DiskTreeOperationItem current ? current.SourcePath : null;
        if (_pending.Count == 0)
            return new TreeQueueSnapshot(running, []);

        var pending = new List<string>(_pending.Count);
        foreach (var entry in _pending)
        {
            if (entry.Item is DiskTreeOperationItem op)
                pending.Add(op.SourcePath);
        }
        return new TreeQueueSnapshot(running, [.. pending]);
    }

    internal (bool IsRunning, bool IsQueued) GetTreeOperationState(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return (false, false);

        if (CurrentItem is DiskTreeOperationItem current && PathsOverlap(path, current.SourcePath))
            return (true, false);

        foreach (var entry in _pending)
        {
            if (entry.Item is DiskTreeOperationItem pending && PathsOverlap(path, pending.SourcePath))
                return (false, true);
        }

        return (false, false);
    }

    private static string[] NormalizeLockedPaths(IEnumerable<string>? paths)
    {
        if (paths is null)
            return [];
        var list = new List<string>();
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p))
                continue;
            try
            {
                list.Add(CanonicalizeForOverlap(p));
            }
            catch
            {
                // Ignore malformed path.
            }
        }
        return list.Count == 0 ? [] : [.. list.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    public Task<DiskSpaceOperationResult>? Enqueue(DiskSpaceItem item, Func<Task<DiskSpaceOperationResult>> run) =>
        Enqueue(item, lockedPaths: null, _ => run());

    public Task<DiskSpaceOperationResult>? Enqueue(
        DiskSpaceItem item,
        Func<CancellationToken, Task<DiskSpaceOperationResult>> run
    ) => Enqueue(item, lockedPaths: null, run);

    public Task<DiskSpaceOperationResult>? Enqueue(
        DiskSpaceItem item,
        IEnumerable<string>? lockedPaths,
        Func<CancellationToken, Task<DiskSpaceOperationResult>> run
    )
    {
        var normalizedPaths = NormalizeLockedPaths(lockedPaths);
        if (!CanEnqueue(item, normalizedPaths))
            return null;
        var completion = new TaskCompletionSource<DiskSpaceOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.Add(new QueueEntry(item, normalizedPaths, run, completion));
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
            _currentLockedPaths = entry.LockedPaths;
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
                _currentLockedPaths = [];
                CurrentItem = null;
            }
        }
        PauseGate.Resume();
        IsCancelling = false;
        _currentLockedPaths = [];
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
