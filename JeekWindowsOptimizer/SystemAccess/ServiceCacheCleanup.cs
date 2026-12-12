using System.ComponentModel;
using System.ServiceProcess;

namespace JeekWindowsOptimizer;

internal static class ServiceCacheCleanup
{
    internal static Task<long> CleanAsync(IReadOnlyList<string> services, IReadOnlyList<string> paths,
        CancellationToken token) => Task.Run(() => WithServicesStopped(services, token,
            NeedsStop,
            name => ServiceRuntime.Stop(name, ServiceRuntime.DefaultTimeout),
            name => ServiceRuntime.Start(name, ServiceRuntime.DefaultTimeout, out _),
            () => paths.Sum(path => FileSystemCleaner.DeleteDirectoryContents(path, token))), token);

    private static bool NeedsStop(string name)
    {
        using var service = new ServiceController(name);
        try
        {
            return service.Status switch
            {
                ServiceControllerStatus.Running => true,
                ServiceControllerStatus.Stopped => false,
                _ => throw new IOException($"Service {name} is {service.Status}. Try again when it is running or stopped."),
            };
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 1060 })
        {
            return false; // This Windows installation does not have the service.
        }
    }

    internal static long WithServicesStopped(IReadOnlyList<string> services, CancellationToken token,
        Func<string, bool> isRunning, Func<string, ServiceStopResult> stop, Func<string, bool> start,
        Func<long> clean)
    {
        // Pause only before stopping system services so services are never left stopped during a user pause.
        PauseGate.WaitCurrentIfPaused(token);
        using var _ = PauseGate.Suppress();
        var restore = new Stack<string>();
        Exception? cleanException = null;
        try
        {
            var stoppedAny = false;
            foreach (var name in services)
            {
                token.ThrowIfCancellationRequested();
                if (!isRunning(name))
                    continue;

                if (!stoppedAny)
                {
                    stoppedAny = true;
                    CleanupProgress.SetPreparingDetail("DiskSpacePreparingServices");
                }
                // A timeout can leave an accepted stop request pending.
                restore.Push(name);
                var result = stop(name);
                if (result.Outcome is ServiceStopOutcome.AlreadyStopped or ServiceStopOutcome.NotFound)
                    restore.Pop();
                if (!result.IsStopped)
                    throw new IOException($"Could not stop {name}: {result.Error ?? result.Outcome.ToString()}");
            }
            token.ThrowIfCancellationRequested();
            CleanupProgress.BeginActiveCleaning();
            return clean();
        }
        catch (Exception ex)
        {
            cleanException = ex;
            throw;
        }
        finally
        {
            var failed = new List<string>();
            foreach (var name in restore)
            {
                try
                {
                    if (!start(name))
                        failed.Add(name);
                }
                catch
                {
                    failed.Add(name);
                }
            }
            if (failed.Count > 0 && cleanException is null)
                throw new IOException($"Could not restart {string.Join(", ", failed)}.");
        }
    }
}
