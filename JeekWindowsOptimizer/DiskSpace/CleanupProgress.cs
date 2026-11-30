using System.Diagnostics;

namespace JeekWindowsOptimizer;

public enum CleanupPhase
{
    Measuring,
    Cleaning,
    Verifying,
}

public readonly record struct CleanupProgressSnapshot(
    CleanupPhase Phase,
    bool IsDeterminate,
    double Percent,
    long ProcessedBytes,
    long TotalBytes,
    int FilesProcessed,
    int CompletedSteps,
    int TotalSteps,
    int ActiveElapsedSeconds
);

/// <summary>
///     Ambient, throttled progress reporting for disk-space cleanup operations.
///     Worker loops report deleted bytes or completed steps lock-free; UI subscribers
///     receive snapshots at most once per emit interval plus on phase/step changes.
/// </summary>
public static class CleanupProgress
{
    private static readonly AsyncLocal<CleanupProgressTracker?> Ambient = new();

    internal static CleanupProgressTracker? Current => Ambient.Value;

    public static CleanupProgressTracker Begin(
        Action<CleanupProgressSnapshot> onUpdate,
        PauseGate? pauseGate = null
    )
    {
        var previous = Ambient.Value;
        var tracker = new CleanupProgressTracker(onUpdate, pauseGate, previous);
        Ambient.Value = tracker;
        return tracker;
    }

    public static void ReportMeasuredFile(long fileLength) =>
        Ambient.Value?.ReportMeasuredFile(fileLength);

    public static void ReportBytesDelta(long processedDelta, long freedDelta, int filesDelta = 1) =>
        Ambient.Value?.ReportBytesDelta(processedDelta, freedDelta, filesDelta);

    public static void SetByteProgress(long processedBytes, long totalBytes) =>
        Ambient.Value?.SetByteProgress(processedBytes, totalBytes);

    public static void SetStepProgress(int completedSteps, int totalSteps) =>
        Ambient.Value?.SetStepProgress(completedSteps, totalSteps);

    internal static void Restore(CleanupProgressTracker? previous) => Ambient.Value = previous;
}

public sealed class CleanupProgressTracker : IDisposable
{
    private const long MinEmitIntervalMs = 80;

    private readonly Action<CleanupProgressSnapshot> _onUpdate;
    private readonly PauseGate? _pauseGate;
    private readonly CleanupProgressTracker? _previous;
    private readonly Timer _elapsedTimer;

    private volatile int _phase = (int)CleanupPhase.Measuring;
    private long _expectedTotalBytes;
    private long _externalTotalBytes;
    private long _processedBytes;
    private int _filesProcessed;
    private int _completedSteps;
    private int _totalSteps;
    private int _activeElapsedSeconds;
    private volatile bool _hasByteProgress;
    private volatile bool _hasStepProgress;
    private long _lastEmitTick = long.MinValue;
    private volatile bool _disposed;

    internal CleanupProgressTracker(
        Action<CleanupProgressSnapshot> onUpdate,
        PauseGate? pauseGate,
        CleanupProgressTracker? previous
    )
    {
        _onUpdate = onUpdate;
        _pauseGate = pauseGate;
        _previous = previous;
        _elapsedTimer = new Timer(OnElapsedTick, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public void SetPhase(CleanupPhase phase, long expectedTotalBytes = 0)
    {
        if (_disposed)
            return;

        _phase = (int)phase;
        Interlocked.Exchange(ref _expectedTotalBytes, Math.Max(0, expectedTotalBytes));
        Interlocked.Exchange(ref _externalTotalBytes, 0);
        Interlocked.Exchange(ref _processedBytes, 0);
        Interlocked.Exchange(ref _filesProcessed, 0);
        Interlocked.Exchange(ref _completedSteps, 0);
        Interlocked.Exchange(ref _totalSteps, 0);
        Interlocked.Exchange(ref _activeElapsedSeconds, 0);
        _hasByteProgress = false;
        _hasStepProgress = false;
        Emit(force: true);
    }

    public void ReportMeasuredFile(long fileLength)
    {
        if (_disposed || _phase != (int)CleanupPhase.Measuring)
            return;

        Interlocked.Add(ref _processedBytes, Math.Max(0, fileLength));
        Interlocked.Increment(ref _filesProcessed);
        Emit(force: false);
    }

    public void ReportBytesDelta(long processedDelta, long freedDelta, int filesDelta = 1)
    {
        if (_disposed || _phase != (int)CleanupPhase.Cleaning)
            return;

        Interlocked.Add(ref _processedBytes, Math.Max(0, processedDelta));
        Interlocked.Add(ref _filesProcessed, Math.Max(0, filesDelta));
        _hasByteProgress = true;
        Emit(force: false);
    }

    public void SetByteProgress(long processedBytes, long totalBytes)
    {
        if (_disposed || _phase != (int)CleanupPhase.Cleaning)
            return;

        Interlocked.Exchange(ref _processedBytes, Math.Max(0, processedBytes));
        if (totalBytes > 0)
            Interlocked.Exchange(ref _externalTotalBytes, totalBytes);
        _hasByteProgress = true;
        Emit(force: false);
    }

    public void SetStepProgress(int completedSteps, int totalSteps)
    {
        if (_disposed || _phase != (int)CleanupPhase.Cleaning || totalSteps <= 0)
            return;

        Interlocked.Exchange(ref _completedSteps, Math.Clamp(completedSteps, 0, totalSteps));
        Interlocked.Exchange(ref _totalSteps, totalSteps);
        _hasStepProgress = true;
        Emit(force: true);
    }

    private void OnElapsedTick(object? state)
    {
        if (_disposed || _pauseGate?.IsPaused == true)
            return;

        Interlocked.Increment(ref _activeElapsedSeconds);
        // Only emit periodic elapsed ticks when no determinate bar is already driving updates.
        if (!BuildSnapshot().IsDeterminate)
            Emit(force: true);
    }

    private void Emit(bool force)
    {
        if (_disposed)
            return;

        var now = Environment.TickCount64;
        if (!force)
        {
            var last = Interlocked.Read(ref _lastEmitTick);
            if (now - last < MinEmitIntervalMs)
                return;
            if (Interlocked.CompareExchange(ref _lastEmitTick, now, last) != last)
                return;
        }
        else
        {
            Interlocked.Exchange(ref _lastEmitTick, now);
        }

        _onUpdate(BuildSnapshot());
    }

    private CleanupProgressSnapshot BuildSnapshot()
    {
        var phase = (CleanupPhase)_phase;
        var processedBytes = Interlocked.Read(ref _processedBytes);
        var expectedTotal = Interlocked.Read(ref _expectedTotalBytes);
        var externalTotal = Interlocked.Read(ref _externalTotalBytes);
        var totalBytes = Math.Max(expectedTotal, externalTotal);
        var files = Volatile.Read(ref _filesProcessed);
        var completedSteps = Volatile.Read(ref _completedSteps);
        var totalSteps = Volatile.Read(ref _totalSteps);
        var elapsed = Volatile.Read(ref _activeElapsedSeconds);

        var isDeterminate = false;
        var percent = 0d;

        if (phase == CleanupPhase.Cleaning)
        {
            if (_hasStepProgress && totalSteps > 0)
            {
                isDeterminate = true;
                percent = Math.Clamp(completedSteps * 100.0 / totalSteps, 0, 100);
            }
            else if (_hasByteProgress && totalBytes > 0)
            {
                isDeterminate = true;
                var clamped = Math.Min(processedBytes, totalBytes);
                percent = Math.Clamp(clamped * 100.0 / totalBytes, 0, 99);
                processedBytes = clamped;
            }
        }

        return new CleanupProgressSnapshot(
            phase,
            isDeterminate,
            percent,
            processedBytes,
            totalBytes,
            files,
            completedSteps,
            totalSteps,
            elapsed
        );
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _elapsedTimer.Dispose();
        CleanupProgress.Restore(_previous);
    }
}
