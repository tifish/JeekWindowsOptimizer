using System.Diagnostics;
using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer.Startup;

/// <summary>The outcome of putting one decision into effect.</summary>
/// <param name="Warning">
///     Set when the decision was recorded in the system but has not fully taken effect yet, for
///     example a disabled service that could not be stopped right now.
/// </param>
public readonly record struct StartupToggleResult(
    bool Succeeded,
    string? Error,
    bool RequiresExplorerRestart,
    string? Warning = null,
    ServiceRuntimeSnapshot? ServiceState = null
)
{
    public static StartupToggleResult Ok(
        bool requiresExplorerRestart = false,
        string? warning = null,
        ServiceRuntimeSnapshot? serviceState = null
    ) => new(true, null, requiresExplorerRestart, warning, serviceState);

    public static StartupToggleResult Fail(string? error) => new(false, error, false);
}

/// <summary>The outcome of permanently deleting an orphaned startup entry.</summary>
public readonly record struct StartupDeleteResult(
    bool Succeeded,
    string? Error,
    bool PendingReboot = false,
    string? Warning = null
)
{
    public static StartupDeleteResult Ok() => new(true, null);

    public static StartupDeleteResult MarkedForDelete(string warning) =>
        new(true, null, PendingReboot: true, Warning: warning);

    public static StartupDeleteResult Fail(string? error) => new(false, error);
}

/// <summary>The outcome of running a RunOnce entry immediately and deleting its registry value.</summary>
public readonly record struct StartupRunOnceResult(bool Succeeded, string? Error)
{
    public static StartupRunOnceResult Ok() => new(true, null);

    public static StartupRunOnceResult Fail(string? error) => new(false, error);
}

/// <summary>
///     Turns a decision into an actual system change.
///     <para>
///         Every toggle mechanism here is Windows' own on/off switch rather than a private scheme:
///         the StartupApproved flags Task Manager writes, a service's Start value, the Task
///         Scheduler Enabled flag, Explorer's blocked-CLSID list. Healthy registrations are never
///         deleted or moved, keeping this tab consistent with Windows and making re-enabling exact.
///         Only orphaned registrations whose target file no longer exists may be deleted directly.
///     </para>
/// </summary>
public static class StartupToggle
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(StartupToggle));

    public static StartupToggleResult Apply(StartupItem item, bool enabled)
    {
        if (!item.CanToggle)
            return StartupToggleResult.Fail(Localizer.Get("StartupErrorReadOnly"));

        try
        {
            switch (item.Kind)
            {
                case StartupItemKind.LogonRegistry:
                case StartupItemKind.StartupFolder:
                    return StartupRegistryScanner.SetEnabled(item.RestoreState, enabled, out var registryError)
                        ? StartupToggleResult.Ok()
                        : StartupToggleResult.Fail(registryError);

                case StartupItemKind.Service:
                case StartupItemKind.Driver:
                    return ApplyService(item, enabled);

                case StartupItemKind.ScheduledTask:
                {
                    var path = item.RestoreState ?? item.Name;
                    var result = WindowsScheduledTask.TrySetEnabled(path, enabled);
                    return result switch
                    {
                        WindowsScheduledTask.SetEnabledResult.Success => StartupToggleResult.Ok(),
                        WindowsScheduledTask.SetEnabledResult.NotFound => StartupToggleResult.Fail(
                            string.Format(Localizer.Get("StartupErrorTaskNotFound"), path)
                        ),
                        WindowsScheduledTask.SetEnabledResult.AccessDenied => StartupToggleResult.Fail(
                            string.Format(Localizer.Get("StartupErrorTaskAccessDenied"), path)
                        ),
                        _ => StartupToggleResult.Fail(
                            string.Format(Localizer.Get("StartupErrorTaskChangeFailed"), result, path)
                        ),
                    };
                }

                case StartupItemKind.ExplorerExtension:
                    return ShellExtensionScanner.SetEnabled(item.RestoreState, enabled, out var shellError)
                        ? StartupToggleResult.Ok(requiresExplorerRestart: true)
                        : StartupToggleResult.Fail(shellError);

                case StartupItemKind.InternetExplorerExtension:
                    // A browser add-on needs the browser's own switch. Explorer's blocked list does
                    // not stop the browser host loading it, so using that here would report success
                    // while the add-on kept loading.
                    return BrowserAddOnRegistry.SetEnabled(item.RestoreState, enabled, out var addOnError)
                        ? StartupToggleResult.Ok()
                        : StartupToggleResult.Fail(addOnError);

                default:
                    return StartupToggleResult.Fail(Localizer.Get("StartupErrorUnsupportedType"));
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to apply startup decision for {item.Name}");
            return StartupToggleResult.Fail(ErrorInfo.Describe(ex));
        }
    }

    /// <summary>
    ///     Re-reads the system with the same scanner the next launch will use and checks that the
    ///     entry is still found under the same key and now reports the wanted state. Returns null when
    ///     it does, otherwise what was found, with enough detail to diagnose it from a screenshot.
    ///     <para>
    ///         A switch that Windows accepted can still not stick: a policy or a program puts it back,
    ///         another hive overrides it, or the entry's identity shifts so the decision no longer
    ///         matches it. Without this check the row would claim success until the next scan.
    ///     </para>
    /// </summary>
    public static string? VerifyApplied(StartupItem item, bool enabled)
    {
        using var issues = StartupScanIssues.Collect();
        List<RawStartupEntry> entries;
        try
        {
            entries = item.Kind switch
            {
                StartupItemKind.LogonRegistry or StartupItemKind.RunOnce => StartupRegistryScanner.Scan(),
                StartupItemKind.StartupFolder => StartupFolderScanner.Scan(),
                StartupItemKind.ScheduledTask => ScheduledTaskScanner.ScanSingle(item.RestoreState ?? item.Name) is { } singleTask
                    ? [singleTask]
                    : [],
                StartupItemKind.Service or StartupItemKind.Driver => ServiceRegistryScanner.ScanSingle(item.Name) is { } singleService
                    ? [singleService]
                    : [],
                StartupItemKind.ExplorerExtension or StartupItemKind.InternetExplorerExtension =>
                    ShellExtensionScanner.Scan(),
                _ => [],
            };
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to re-read {item.Name} after applying");
            return string.Format(Localizer.Get("StartupVerifyReadFailed"), ErrorInfo.Describe(ex));
        }

        var sameKind = entries.Where(entry => entry.Kind == item.Kind).ToList();
        var match = sameKind.FirstOrDefault(entry => KeyOf(entry) == item.Key);
        var readProblems = issues.Issues;

        if (match is null)
        {
            var candidates = sameKind
                .Where(entry => string.Equals(entry.Name, item.Name, StringComparison.OrdinalIgnoreCase))
                .Select(KeyOf)
                .ToList();
            Log.ZLogWarning(
                $"Startup entry {item.Name} not found under its key after applying: key={item.Key} candidates={string.Join(" | ", candidates)}"
            );
            return string.Format(
                Localizer.Get("StartupVerifyNotFound"),
                item.Key,
                candidates.Count == 0 ? "-" : string.Join("\n", candidates)
            ) + FormatReadProblems(readProblems);
        }

        if (match.IsEnabled == enabled)
            return null;

        var evidence = Evidence(item);
        Log.ZLogWarning(
            $"Startup entry {item.Name} still reports enabled={match.IsEnabled} after setting enabled={enabled}: {evidence}"
        );
        return string.Format(
            Localizer.Get(enabled ? "StartupVerifyStillOff" : "StartupVerifyStillOn"),
            evidence
        ) + FormatReadProblems(readProblems);

        static string KeyOf(RawStartupEntry entry) =>
            StartupIdentity.ComputeKey(entry.Kind, entry.Location, entry.Name, entry.ImagePath);
    }

    private static string FormatReadProblems(List<string> problems) =>
        problems.Count == 0 ? "" : "\n" + string.Join("\n", problems.Take(3));

    /// <summary>The raw system value behind an entry's switch, for the failure report.</summary>
    private static string Evidence(StartupItem item) =>
        item.Kind switch
        {
            StartupItemKind.LogonRegistry or StartupItemKind.StartupFolder =>
                StartupRegistryScanner.DescribeApprovedValue(item.RestoreState),
            StartupItemKind.Service or StartupItemKind.Driver =>
                ServiceRegistryScanner.DescribeStartValue(item.Name),
            _ => $"{item.Location} ({item.RestoreState})",
        };

    private const int StartAutomatic = 2;
    private const int StartDisabled = 4;

    private static StartupToggleResult ApplyService(StartupItem item, bool enabled)
    {
        var isDriver = item.Kind == StartupItemKind.Driver;
        var start = StartupLocalState.RecallServiceStart(item.Name);
        var current = ServiceRegistryScanner.ReadMutableStart(item, start);

        if (enabled)
        {
            if (current != StartDisabled)
                return StartupToggleResult.Ok(serviceState: isDriver ? null : ServiceRegistryScanner.ReadRuntimeSnapshot(item.Name));
            // Put back the start type the service had before it was denied, not a guessed default.
            if (!isDriver && start is 0 or 1)
                return StartupToggleResult.Fail(Localizer.Get("StartupRegistrationChanged"));
            if (!ServiceRegistryScanner.SetStartMode(item.Name, start, out var enableError))
                return StartupToggleResult.Fail(enableError);

            if (isDriver && (int?)new WindowsService(item.Name).GetStartModeFromRegistry() != start)
                return StartupToggleResult.Fail(Localizer.Get("StartupRegistrationChanged"));
            StartupLocalState.ForgetServiceStart(item.Name);

            if (isDriver)
                return StartupToggleResult.Ok(warning: Localizer.Get("StartupWarningDriverReboot"));

            var isUserTemplate = ServiceRegistryScanner.IsUserServiceTemplate(item.Name);

            // The mirror of stopping on deny: an automatic service that was stopped because it was
            // denied would otherwise stay down until the next reboot. Manual services are left for
            // whatever triggers them, and user-service templates never run themselves.
            if (start == StartAutomatic
                && !isUserTemplate
                && !ServiceRuntime.Start(item.Name, ServiceRuntime.DefaultTimeout, out var startError))
                return StartupToggleResult.Ok(
                    warning: string.Format(Localizer.Get("StartupWarningServiceStartFailed"), startError),
                    serviceState: ServiceRegistryScanner.ReadRuntimeSnapshot(item.Name)
                );

            return StartupToggleResult.Ok(
                serviceState: ServiceRegistryScanner.ReadRuntimeSnapshot(item.Name)
            );
        }

        // Capture the current start type before overwriting it, or the original is lost forever.
        StartupLocalState.RememberServiceStart(item.Name, current);

        // Disable first. If stopping then fails the service at least cannot come back after a
        // reboot, and the row says it is still running rather than pretending otherwise.
        if (!ServiceRegistryScanner.SetStartMode(item.Name, StartDisabled, out var disableError))
            return StartupToggleResult.Fail(disableError);

        // Kernel drivers are not unloaded on the spot. Many refuse, and yanking a filter driver
        // that is in use can take the machine down with it; the disabled start type is enough.
        if (isDriver)
            return StartupToggleResult.Ok(warning: Localizer.Get("StartupWarningDriverReboot"));

        var stopWarning = StopServiceAndInstances(item.Name, ServiceRegistryScanner.IsUserServiceTemplate(item.Name));
        return StartupToggleResult.Ok(
            warning: stopWarning,
            serviceState: ServiceRegistryScanner.ReadRuntimeSnapshot(item.Name)
        );
    }

    /// <summary>
    ///     Stops a denied service and, for a user-service template, the per-logon instances that are
    ///     what actually run. Returns a warning for whatever is still running, or null.
    /// </summary>
    private static string? StopServiceAndInstances(string serviceName, bool isUserTemplate)
    {
        var results = new List<ServiceStopResult>
        {
            ServiceRuntime.Stop(serviceName, ServiceRuntime.DefaultTimeout),
        };

        if (isUserTemplate)
        {
            foreach (var instance in ServiceRuntime.FindUserServiceInstances(serviceName))
                results.Add(ServiceRuntime.Stop(instance, ServiceRuntime.DefaultTimeout));
        }

        var problem = results.FirstOrDefault(result => !result.IsStopped);
        if (problem is null)
            return null;

        Log.ZLogWarning(
            $"Service {problem.ServiceName} was disabled but not stopped: {problem.Outcome} {problem.Error}"
        );

        return problem.Outcome switch
        {
            ServiceStopOutcome.HasRunningDependents => string.Format(
                Localizer.Get("StartupWarningServiceHasDependents"),
                string.Join(", ", problem.RunningDependents.Take(3))
                    + (problem.RunningDependents.Count > 3 ? "…" : "")
            ),
            ServiceStopOutcome.CannotStop => Localizer.Get("StartupWarningServiceCannotStop"),
            ServiceStopOutcome.TimedOut => Localizer.Get("StartupWarningServiceStopTimedOut"),
            _ => string.Format(Localizer.Get("StartupWarningServiceStopFailed"), problem.Error ?? ""),
        };
    }

    /// <summary>
    ///     Permanently deletes an orphaned startup registration after re-verifying that its target
    ///     file is still missing.
    /// </summary>
    public static StartupDeleteResult Delete(StartupItem item)
    {
        if (!item.CanDelete || item.DeleteTarget is null)
            return StartupDeleteResult.Fail(Localizer.Get("StartupErrorCannotDelete"));

        // Re-check on disk right before deleting so a file on a reconnected drive or a newly
        // reinstalled program cannot be removed because of a stale scan.
        if (!StartupIdentity.IsMissingTarget(item.ImagePath))
            return StartupDeleteResult.Fail(Localizer.Get("StartupDeleteFileExistsNow"));

        try
        {
            if (item.DeleteTarget is not RegistryValueDeleteTarget && !StillMatchesRegistration(item))
                return StartupDeleteResult.Fail(Localizer.Get("StartupRegistrationChanged"));
            switch (item.DeleteTarget)
            {
                case RegistryValueDeleteTarget registryTarget:
                    return StartupRegistryScanner.Delete(registryTarget, item.Command, out var registryError)
                        ? StartupDeleteResult.Ok()
                        : StartupDeleteResult.Fail(registryError);

                case StartupFolderDeleteTarget folderTarget:
                    return StartupFolderScanner.Delete(folderTarget, out var folderError)
                        ? StartupDeleteResult.Ok()
                        : StartupDeleteResult.Fail(folderError);

                case ScheduledTaskDeleteTarget taskTarget:
                {
                    var result = WindowsScheduledTask.TryDelete(taskTarget.TaskPath);
                    return result switch
                    {
                        WindowsScheduledTask.DeleteResult.Success
                        or WindowsScheduledTask.DeleteResult.NotFound => StartupDeleteResult.Ok(),
                        WindowsScheduledTask.DeleteResult.AccessDenied => StartupDeleteResult.Fail(
                            string.Format(Localizer.Get("StartupErrorTaskAccessDenied"), taskTarget.TaskPath)
                        ),
                        _ => StartupDeleteResult.Fail(
                            string.Format(Localizer.Get("StartupErrorTaskDeleteFailed"), result, taskTarget.TaskPath)
                        ),
                    };
                }

                case ServiceDeleteTarget serviceTarget:
                    return ServiceRegistryScanner.Delete(serviceTarget.ServiceName);

                case ShellExtensionDeleteTarget shellTarget:
                    return ShellExtensionScanner.Delete(shellTarget, out var shellError)
                        ? StartupDeleteResult.Ok()
                        : StartupDeleteResult.Fail(shellError);

                default:
                    return StartupDeleteResult.Fail(Localizer.Get("StartupErrorUnsupportedType"));
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to delete orphaned startup entry {item.Name}");
            return StartupDeleteResult.Fail(ErrorInfo.Describe(ex));
        }
    }

    private static bool StillMatchesRegistration(StartupItem item)
    {
        List<RawStartupEntry> entries = item.DeleteTarget switch
        {
            StartupFolderDeleteTarget => StartupFolderScanner.Scan(),
            ScheduledTaskDeleteTarget taskTarget => ScheduledTaskScanner.ScanSingle(taskTarget.TaskPath) is { } taskEntry
                ? [taskEntry]
                : [],
            ServiceDeleteTarget serviceTarget => ServiceRegistryScanner.ScanSingle(serviceTarget.ServiceName, refresh: true) is { } serviceEntry
                ? [serviceEntry]
                : [],
            ShellExtensionDeleteTarget => ShellExtensionScanner.Scan(),
            _ => throw new InvalidOperationException(Localizer.Get("StartupErrorUnsupportedType")),
        };
        return entries.Any(entry => entry.Kind == item.Kind && entry.Name == item.Name
            && entry.Location == item.Location && entry.Command == item.Command
            && string.Equals(StartupIdentity.ExpandPath(entry.ImagePath), item.ImagePath, StringComparison.OrdinalIgnoreCase)
            && SameDeleteTarget(entry.DeleteTarget, item.DeleteTarget));
    }

    private static bool SameDeleteTarget(StartupDeleteTarget? current, StartupDeleteTarget? expected) =>
        current is ShellExtensionDeleteTarget a && expected is ShellExtensionDeleteTarget b
            ? a.IsExplorer == b.IsExplorer && a.Registrations.ToHashSet().SetEquals(b.Registrations)
                && a.Clsids.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(b.Clsids)
            : current == expected;

    /// <summary>
    ///     Executes a RunOnce command immediately and removes its registry value once launched.
    /// </summary>
    public static StartupRunOnceResult RunOnceAndDelete(StartupItem item)
    {
        if (!item.CanRunOnceAndDelete || item.DeleteTarget is not RegistryValueDeleteTarget registryTarget)
            return StartupRunOnceResult.Fail(Localizer.Get("StartupErrorCannotRunOnce"));

        if (!StartupRegistryScanner.TryReadValue(registryTarget, out var liveCommand))
            return StartupRunOnceResult.Fail(Localizer.Get("StartupRunOnceMissing"));
        if (!string.Equals(liveCommand, item.Command, StringComparison.Ordinal))
            return StartupRunOnceResult.Fail(Localizer.Get("StartupRegistryCommandChanged"));

        if (item.ImagePath.Length > 0 && Path.IsPathRooted(item.ImagePath) && !File.Exists(item.ImagePath))
            return StartupRunOnceResult.Fail(Localizer.Get("StartupRunOnceFileMissing"));

        try
        {
            var (rawFileName, arguments) = StartupIdentity.SplitCommandLine(liveCommand);
            var fileName = Environment.ExpandEnvironmentVariables(rawFileName).Trim();
            if (fileName.Length == 0)
                return StartupRunOnceResult.Fail(Localizer.Get("StartupErrorRunOnceEmpty"));

            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = true,
            };

            if (Path.IsPathRooted(fileName))
            {
                var directory = Path.GetDirectoryName(fileName);
                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                    startInfo.WorkingDirectory = directory;
            }

            using var process = Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to run RunOnce startup entry {item.Name}");
            return StartupRunOnceResult.Fail(ErrorInfo.Describe(ex));
        }

        if (!StartupRegistryScanner.Delete(registryTarget, liveCommand, out var deleteError))
        {
            return StartupRunOnceResult.Fail(
                string.Format(
                    Localizer.Get("StartupRunOnceDeleteFailedAfterRun"),
                    deleteError ?? ""
                )
            );
        }

        return StartupRunOnceResult.Ok();
    }
}
