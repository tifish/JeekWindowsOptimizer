namespace JeekWindowsOptimizer;

/// <summary>
///     Cooperative pause gate shared by the disk-space operation queue and cleanup workers.
///     Thread-safe and supports both synchronous (worker thread) and asynchronous (UI thread) waits.
/// </summary>
public sealed class PauseGate : IDisposable
{
    private static readonly AsyncLocal<PauseGate?> Ambient = new();
    private readonly object _lock = new();
    private readonly ManualResetEventSlim _notPaused = new(initialState: true);
    private TaskCompletionSource? _resumeTcs;
    private volatile bool _isPaused;
    private bool _disposed;

    public static PauseGate? Current => Ambient.Value;

    public bool IsPaused => _isPaused;

    public static IDisposable Enter(PauseGate? gate)
    {
        var previous = Ambient.Value;
        Ambient.Value = gate;
        return new Scope(previous);
    }

    /// <summary>Temporarily suppresses ambient pausing (e.g. while system services are stopped).</summary>
    public static IDisposable Suppress() => Enter(null);

    public static void WaitCurrentIfPaused(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Ambient.Value?.WaitIfPaused(cancellationToken);
    }

    public static Task WaitCurrentIfPausedAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Ambient.Value is { } gate ? gate.WaitIfPausedAsync(cancellationToken) : Task.CompletedTask;
    }

    public void Pause()
    {
        lock (_lock)
        {
            if (_disposed || _resumeTcs is not null)
                return;
            _resumeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _notPaused.Reset();
            _isPaused = true;
        }
    }

    public void Resume()
    {
        TaskCompletionSource? tcs;
        lock (_lock)
        {
            tcs = _resumeTcs;
            _resumeTcs = null;
            _isPaused = false;
            if (!_disposed)
                _notPaused.Set();
        }
        tcs?.TrySetResult();
    }

    public void WaitIfPaused(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_isPaused)
            return;

        ManualResetEventSlim? gate;
        lock (_lock)
        {
            if (_disposed || _resumeTcs is null)
                return;
            gate = _notPaused;
        }

        try
        {
            gate.Wait(cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            // Disposed during shutdown; allow exit or cancellation to proceed.
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    public Task WaitIfPausedAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_isPaused)
            return Task.CompletedTask;

        Task? waitTask;
        lock (_lock)
        {
            waitTask = _resumeTcs?.Task;
        }

        return waitTask is null ? Task.CompletedTask : waitTask.WaitAsync(cancellationToken);
    }

    public void Dispose()
    {
        TaskCompletionSource? tcs;
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            tcs = _resumeTcs;
            _resumeTcs = null;
            _isPaused = false;
            _notPaused.Set();
            _notPaused.Dispose();
        }
        tcs?.TrySetResult();
    }

    private sealed class Scope(PauseGate? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}
