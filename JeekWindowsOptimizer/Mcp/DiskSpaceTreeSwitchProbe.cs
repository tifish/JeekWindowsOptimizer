using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia.Threading;

namespace JeekWindowsOptimizer.Mcp;

internal readonly record struct UiPhaseTiming(
    long ProcessMs,
    string Phase,
    double DurationMs,
    string? Detail
);

internal readonly record struct UiStallSample(
    long ProcessMs,
    double DispatchDelayMs
);

/// <summary>
///     Lightweight process-lifetime phase timer and on-demand UI-thread stall monitor
///     used to measure Space Analysis tab switching and startup contention without
///     affecting normal runtime behavior.
/// </summary>
internal static class DiskSpaceTreeSwitchProbe
{
    private const int MaxPhaseEntries = 256;
    private static readonly long ProcessStartTimestamp = Stopwatch.GetTimestamp();
    private static readonly Lock PhaseLock = new();
    private static readonly List<UiPhaseTiming> Phases = [];

    internal readonly struct Scope(string phase, string? detail = null) : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly string _phase = phase;
        private readonly string? _detail = detail;

        public void Dispose()
        {
            var elapsedMs = Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
            Record(_phase, elapsedMs, _detail);
        }
    }

    internal static Scope Measure(string phase, string? detail = null) => new(phase, detail);

    internal static long CurrentProcessMs =>
        (long)Stopwatch.GetElapsedTime(ProcessStartTimestamp).TotalMilliseconds;

    internal static void Record(string phase, double durationMs, string? detail = null)
    {
        var entry = new UiPhaseTiming(CurrentProcessMs, phase, Math.Round(durationMs, 2), detail);
        lock (PhaseLock)
        {
            if (Phases.Count >= MaxPhaseEntries)
                Phases.RemoveAt(0);
            Phases.Add(entry);
        }
    }

    internal static void ClearPhases()
    {
        lock (PhaseLock)
            Phases.Clear();
    }

    internal static List<UiPhaseTiming> SnapshotPhases()
    {
        lock (PhaseLock)
            return [.. Phases];
    }

    /// <summary>
    ///     Measures UI-thread responsiveness while switching to the Disk Space tab and Space Analysis
    ///     sub-view, and optionally monitors UI stalls until the tree index is ready (or a timeout elapses).
    /// </summary>
    internal static async Task<JsonObject> RunAsync(
        Func<MainViewModel> getVm,
        bool switchNow,
        bool waitForTreeReady,
        int monitorMs,
        int timeoutSeconds,
        bool clearTrace,
        string? driveArg = null
    )
    {
        if (clearTrace)
            ClearPhases();

        var stalls = new List<UiStallSample>();
        var stallLock = new Lock();
        double maxStallMs = 0;
        var sampleCount = 0;
        var monitorCts = new CancellationTokenSource();

        // Dedicated background thread probes DispatcherPriority.Input latency every ~10ms.
        // Because it waits for each probe to run on the UI thread before sleeping, any UI freeze
        // of duration D is observed directly as a single DispatchDelayMs ~= D.
        var monitorThread = new Thread(() =>
        {
            var ct = monitorCts.Token;
            while (!ct.IsCancellationRequested)
            {
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var postedAt = Stopwatch.GetTimestamp();
                Dispatcher.UIThread.Post(() => tcs.TrySetResult(), DispatcherPriority.Input);
                try
                {
                    tcs.Task.Wait(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var delayMs = Stopwatch.GetElapsedTime(postedAt).TotalMilliseconds;
                var nowMs = CurrentProcessMs;
                lock (stallLock)
                {
                    sampleCount++;
                    if (delayMs > maxStallMs)
                        maxStallMs = delayMs;
                    if (delayMs >= 20.0)
                        stalls.Add(new UiStallSample(nowMs, Math.Round(delayMs, 2)));
                }

                try
                {
                    ct.WaitHandle.WaitOne(10);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "UiStallMonitor",
        };

        monitorThread.Start();

        double switchSyncMs = 0;
        double firstRenderMs = 0;
        long switchStartedProcessMs = CurrentProcessMs;

        try
        {
            if (switchNow)
            {
                var switchOuterSw = Stopwatch.StartNew();
                switchSyncMs = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var sw = Stopwatch.StartNew();
                    var vm = getVm();
                    if (!string.IsNullOrWhiteSpace(driveArg))
                    {
                        vm.SelectDiskTreeDrive(driveArg, autoScanIfFirstVisit: true);
                    }
                    else
                    {
                        vm.SelectedTabIndex = MainViewModel.DiskSpaceTabIndex;
                        vm.DiskSpaceSubView = Views.DiskSpaceSubViewMode.Tree;
                    }
                    sw.Stop();
                    return sw.Elapsed.TotalMilliseconds;
                });

                // Measure when the UI thread finishes its pending Render + Input pass after the switch.
                var renderTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Dispatcher.UIThread.Post(() => renderTcs.TrySetResult(), DispatcherPriority.Render);
                await renderTcs.Task;
                switchOuterSw.Stop();
                firstRenderMs = switchOuterSw.Elapsed.TotalMilliseconds;
            }

            if (waitForTreeReady)
            {
                var deadline = Stopwatch.StartNew();
                var maxWait = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 120));
                while (deadline.Elapsed < maxWait)
                {
                    var state = await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var vm = getVm();
                        return (vm.HasDiskTreeData, vm.IsDiskTreeScanning, vm.IsDiskSpaceScanning, vm.IsBusy);
                    });
                    if (state.HasDiskTreeData && !state.IsDiskTreeScanning && !state.IsDiskSpaceScanning)
                    {
                        // Let one trailing layout/render settle window run (~250ms).
                        await Task.Delay(250);
                        break;
                    }
                    await Task.Delay(50);
                }
            }
            else if (monitorMs > 0)
            {
                await Task.Delay(Math.Clamp(monitorMs, 50, 60000));
            }
        }
        finally
        {
            monitorCts.Cancel();
            monitorThread.Join(1000);
            monitorCts.Dispose();
        }

        var finalState = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var vm = getVm();
            return (
                vm.SelectedTabIndex,
                vm.DiskSpaceSubView,
                vm.HasDiskTreeData,
                vm.IsDiskTreeScanning,
                vm.IsDiskSpaceScanning,
                vm.IsBusy,
                Rows: vm.DiskTreeRows.Count,
                Drives: vm.DiskTreeDriveTabs.Count,
                ActiveDrive: vm.ActiveDiskTreeDrive?.DriveRoot ?? "",
                Relocated: vm.DiskTreeRelocatedCount
            );
        });

        List<UiStallSample> stallCopy;
        double maxStall;
        int samples;
        lock (stallLock)
        {
            stallCopy = [.. stalls];
            maxStall = maxStallMs;
            samples = sampleCount;
        }

        var phases = SnapshotPhases();
        var stallsJson = new JsonArray();
        foreach (var s in stallCopy.OrderByDescending(x => x.DispatchDelayMs).Take(25))
        {
            stallsJson.Add((JsonNode)new JsonObject
            {
                ["tMs"] = s.ProcessMs,
                ["delayMs"] = s.DispatchDelayMs,
            });
        }

        var phasesJson = new JsonArray();
        foreach (var p in phases)
        {
            if (p.DurationMs < 0.5 && string.IsNullOrEmpty(p.Detail))
                continue;
            var obj = new JsonObject
            {
                ["tMs"] = p.ProcessMs,
                ["phase"] = p.Phase,
                ["ms"] = p.DurationMs,
            };
            if (!string.IsNullOrEmpty(p.Detail))
                obj["detail"] = p.Detail;
            phasesJson.Add((JsonNode)obj);
        }

        return new JsonObject
        {
            ["switchStartedProcessMs"] = switchStartedProcessMs,
            ["switchSyncMs"] = Math.Round(switchSyncMs, 2),
            ["firstRenderMs"] = Math.Round(firstRenderMs, 2),
            ["maxUiStallMs"] = Math.Round(maxStall, 2),
            ["stallSamples"] = samples,
            ["stallsOver50ms"] = stallCopy.Count(s => s.DispatchDelayMs >= 50.0),
            ["stallsOver100ms"] = stallCopy.Count(s => s.DispatchDelayMs >= 100.0),
            ["selectedTab"] = finalState.SelectedTabIndex,
            ["subView"] = finalState.DiskSpaceSubView.ToString(),
            ["hasTreeData"] = finalState.HasDiskTreeData,
            ["isDiskTreeScanning"] = finalState.IsDiskTreeScanning,
            ["isDiskSpaceScanning"] = finalState.IsDiskSpaceScanning,
            ["isStartupBusy"] = finalState.IsBusy,
            ["treeRows"] = finalState.Rows,
            ["analyzableDrives"] = finalState.Drives,
            ["activeDrive"] = finalState.ActiveDrive,
            ["relocatedCount"] = finalState.Relocated,
            ["topStalls"] = stallsJson,
            ["phases"] = phasesJson,
        };
    }
}
