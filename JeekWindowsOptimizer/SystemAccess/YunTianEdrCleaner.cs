using System.Diagnostics;
using System.IO.Enumeration;
using System.Text.RegularExpressions;
using JeekTools;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZLogger;

namespace JeekWindowsOptimizer;

internal readonly record struct YunTianPnpDriverPackage(
    string PublishedName,
    string OriginalName,
    string Provider
);

internal readonly record struct YunTianScheduledTaskEntry(string TaskPath, string Xml);

internal readonly record struct YunTianRegistryKeyTarget(
    bool IsCurrentUser,
    string SubKeyPath,
    string DisplayPath
);

internal readonly record struct YunTianRegistryValueTarget(
    bool IsCurrentUser,
    string SubKeyPath,
    string ValueName,
    string DisplayPath
);

internal sealed class YunTianEnvironment
{
    public string WindowsDirectory { get; init; } =
        Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public RegistryKey? LocalMachineRoot { get; init; }
    public RegistryKey? CurrentUserRoot { get; init; }
    public bool IsIsolatedTest { get; init; }

    public Func<IReadOnlyList<VerifiedProcessCandidate>>? EnumerateProcessesOverride { get; init; }
    public Func<int, string, ProcessTerminationOutcome>? TerminateProcessOverride { get; init; }
    public Func<string, FileSignatureMetadata>? InspectFileOverride { get; init; }
    public Func<string, WindowsService.ServiceDeleteResult>? DeleteServiceOverride { get; init; }
    public Func<IReadOnlyList<YunTianPnpDriverPackage>>? EnumeratePnpDriversOverride { get; init; }
    public Func<string, bool>? RemovePnpDeviceOverride { get; init; }
    public Func<string, bool>? DeletePnpDriverOverride { get; init; }
    public Func<IReadOnlyList<YunTianScheduledTaskEntry>>? EnumerateScheduledTasksOverride { get; init; }
    public Func<string, bool>? DeleteScheduledTaskOverride { get; init; }

    public RegistryKey EffectiveLocalMachine => LocalMachineRoot ?? Registry.LocalMachine;
    public RegistryKey EffectiveCurrentUser => CurrentUserRoot ?? Registry.CurrentUser;
}

internal sealed class YunTianDetectionReport
{
    public List<VerifiedProcessCandidate> RunningProcesses { get; } = [];
    public List<string> Services { get; } = [];
    public List<string> PnpDeviceInstanceIds { get; } = [];
    public List<string> DriverStorePackages { get; } = [];
    public List<string> ScheduledTasks { get; } = [];
    public List<YunTianRegistryKeyTarget> RegistryKeys { get; } = [];
    public List<YunTianRegistryValueTarget> RegistryValues { get; } = [];
    public List<string> FilesAndDirectories { get; } = [];

    // Context-dependent targets identified in the initial scan (e.g. orphaned ProcMon service).
    public HashSet<string> ContextualServices { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool HasAnyArtifact =>
        RunningProcesses.Count > 0
        || Services.Count > 0
        || PnpDeviceInstanceIds.Count > 0
        || DriverStorePackages.Count > 0
        || ScheduledTasks.Count > 0
        || RegistryKeys.Count > 0
        || RegistryValues.Count > 0
        || FilesAndDirectories.Count > 0;

    public List<string> DescribeAllItems()
    {
        var items = new List<string>();
        foreach (var proc in RunningProcesses)
            items.Add($"[Process] PID {proc.ProcessId}: {proc.NormalizedExecutablePath}");
        foreach (var svc in Services)
            items.Add($"[Service] {svc}");
        foreach (var dev in PnpDeviceInstanceIds)
            items.Add($"[PnP Device] {dev}");
        foreach (var pkg in DriverStorePackages)
            items.Add($"[Driver Package] {pkg}");
        foreach (var task in ScheduledTasks)
            items.Add($"[Scheduled Task] {task}");
        foreach (var key in RegistryKeys)
            items.Add($"[Registry Key] {key.DisplayPath}");
        foreach (var val in RegistryValues)
            items.Add($"[Registry Value] {val.DisplayPath}");
        foreach (var path in FilesAndDirectories)
            items.Add($"[File/Directory] {path}");
        return items;
    }
}

internal sealed class YunTianCleanupResult
{
    public bool IsSafeMode { get; init; }
    public List<string> ExecutionStages { get; } = [];
    public List<string> TerminatedProcesses { get; } = [];
    public required YunTianDetectionReport Before { get; init; }
    public required YunTianDetectionReport Remaining { get; init; }
    public bool RequiresReboot { get; set; }
    public bool IsFullyCleaned => !Remaining.HasAnyArtifact;
}

/// <summary>
/// Comprehensive, anti-false-positive detection and removal engine for YunTian EDR
/// (normal mode and Safe Mode).
/// </summary>
internal static partial class YunTianEdrCleaner
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(YunTianEdrCleaner));

    internal const string UfsdIconClsid = "{2F0B3348-0AD1-4229-B825-38A88142F2BF}";
    private const string DisplayClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const string ServicesSubKey = @"SYSTEM\CurrentControlSet\Services";
    private const string FirewallRulesSubKey =
        @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";

    private static readonly string[] KnownYunTianSigners =
    [
        "NetSafety Software Company Limited",
        "SyncFuture Software Company Limited",
    ];

    private static readonly HashSet<string> KnownYunTianThumbprints = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        "9E5BC9374956D58023E84BAF205E9109F7C68632", // NetSafety Software Company Limited
        "9B3B490263583B2C0582D8755EDCDD0AC13AF9B3", // SyncFuture Software Company Limited
    };

    // Dedicated YunTian service/driver names that do not collide with Windows core components.
    private static readonly string[] DedicatedServiceNames =
    [
        "MANC",
        "YtSvc",
        "YtMiniFilter",
        "ytdisk",
        "sedisk",
        "xfsvc",
        "vgwdrv",
        "sgfp",
    ];

    // SafeBoot service entries that could relaunch YunTian inside Safe Mode.
    private static readonly string[] SafeBootServiceNames =
    [
        "Manc",
        "YtSvc",
        "YtMiniFilter",
        "ytdisk",
        "sedisk",
        "xfsvc",
    ];

    private static readonly string[] DedicatedEventLogNames =
    [
        "YtMiniFilter",
        "ytdisk",
        "sedisk",
        "MANC",
        "YtSvc",
    ];

    private static readonly string[] RunSubKeys =
    [
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\RunOnce",
    ];

    [GeneratedRegex(@"^MANC(\d{4}-\d{1,2}-\d{1,2}-\d{1,2}-\d{1,2}-\d{1,2})?\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex MancExecutableFileNameRegex();

    [GeneratedRegex(@"^oem\d+\.inf$", RegexOptions.IgnoreCase)]
    private static partial Regex PublishedOemInfRegex();

    [GeneratedRegex(@"<(Command|Arguments)>([^<]+)</\1>", RegexOptions.IgnoreCase)]
    private static partial Regex TaskXmlActionValueRegex();

    /// <summary>
    /// Strictly verifies whether a full executable path belongs to YunTian's dedicated directories
    /// (<c>SysWOW64\msres</c>, <c>System32\msres</c>) or dedicated <c>MANC*.exe</c> binaries.
    /// Hard-rejects protected core Windows system processes such as <c>System32\smss.exe</c> and
    /// <c>System32\svchost.exe</c>.
    /// </summary>
    public static bool IsYunTianExecutablePath(string? rawExecutablePath, string? windowsDirectory = null)
    {
        var winDir = string.IsNullOrWhiteSpace(windowsDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.Windows)
            : windowsDirectory;

        var normalized = ProcessPathGuard.NormalizePath(rawExecutablePath, winDir);
        if (string.IsNullOrEmpty(normalized))
            return false;

        if (ProcessPathGuard.IsProtectedSystemProcessPath(normalized, winDir))
            return false;

        var sysWow64Msres = Path.Join(winDir, "SysWOW64", "msres");
        var system32Msres = Path.Join(winDir, "System32", "msres");
        if (
            ProcessPathGuard.IsExecutableUnderDirectory(normalized, sysWow64Msres, winDir)
            || ProcessPathGuard.IsExecutableUnderDirectory(normalized, system32Msres, winDir)
        )
        {
            return true;
        }

        var sysWow64 = Path.Join(winDir, "SysWOW64");
        var system32 = Path.Join(winDir, "System32");
        if (
            ProcessPathGuard.IsExecutableInDirectoryMatching(
                normalized,
                sysWow64,
                name => MancExecutableFileNameRegex().IsMatch(name),
                winDir
            )
            || ProcessPathGuard.IsExecutableInDirectoryMatching(
                normalized,
                system32,
                name => MancExecutableFileNameRegex().IsMatch(name),
                winDir
            )
        )
        {
            return true;
        }

        return false;
    }

    public static bool IsYunTianSigned(FileSignatureMetadata metadata)
    {
        if (
            !string.IsNullOrWhiteSpace(metadata.CertificateThumbprint)
            && KnownYunTianThumbprints.Contains(metadata.CertificateThumbprint)
        )
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(metadata.SignerSubject))
        {
            foreach (var signer in KnownYunTianSigners)
            {
                if (metadata.SignerSubject.Contains(signer, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    public static bool IsVgwdrvDllMetadata(FileSignatureMetadata metadata)
    {
        if (
            metadata.CompanyName is not null
            && metadata.CompanyName.Contains("FlySkey", StringComparison.OrdinalIgnoreCase)
        )
        {
            return true;
        }

        if (
            metadata.FileDescription is not null
            && metadata.FileDescription.Contains("mirror video", StringComparison.OrdinalIgnoreCase)
        )
        {
            return true;
        }

        return false;
    }

    public static bool IsXfnetMetadata(FileSignatureMetadata metadata)
    {
        if (IsYunTianSigned(metadata))
            return true;

        return metadata.ProductName is not null
            && metadata.ProductName.Contains("yt xfnet", StringComparison.OrdinalIgnoreCase);
    }

    public static YunTianDetectionReport Detect(
        YunTianEnvironment? env = null,
        HashSet<string>? previouslyIdentifiedContextualServices = null
    )
    {
        env ??= new YunTianEnvironment();
        var report = new YunTianDetectionReport();

        DetectRunningProcesses(env, report);
        DetectPnpAndDriverStore(env, report);
        DetectRegistryArtifacts(env, report);
        DetectScheduledTasks(env, report);

        // First pass: high-confidence services & files.
        DetectServices(env, report, includeContextualProcMon: false, previouslyIdentifiedContextualServices);
        DetectFilesAndDirectories(env, report, includeContextualProcMon: false);

        var hasHighConfidenceEvidence =
            report.HasAnyArtifact
            || (previouslyIdentifiedContextualServices is { Count: > 0 });

        if (hasHighConfidenceEvidence)
        {
            DetectServices(env, report, includeContextualProcMon: true, previouslyIdentifiedContextualServices);
            DetectFilesAndDirectories(env, report, includeContextualProcMon: true);
        }

        return report;
    }

    /// <summary>
    /// Removes all verified YunTian EDR artifacts.
    /// In both normal mode and Safe Mode, strictly path-verified <c>msres</c> processes (including
    /// impersonated <c>SMSS.exe</c>, <c>svchost.exe</c>, <c>sysaid.exe</c>) are stopped FIRST,
    /// followed by SafeBoot keys, services/drivers, a second process verification pass, scheduled
    /// tasks, PnP virtual display device &amp; DriverStore package, registry/firewall remnants,
    /// and files/directories.
    /// </summary>
    public static YunTianCleanupResult Clean(bool isSafeMode, YunTianEnvironment? env = null)
    {
        env ??= new YunTianEnvironment();
        var before = Detect(env);
        var result = new YunTianCleanupResult
        {
            IsSafeMode = isSafeMode,
            Before = before,
            Remaining = before,
        };

        Log.ZLogInformation(
            $"Starting YunTian EDR cleanup (isSafeMode={isSafeMode}, artifactsBefore={before.DescribeAllItems().Count})."
        );

        // Stage 1: Stop msres and YunTian processes FIRST using strict full-path verification.
        result.ExecutionStages.Add("TerminateMsresAndYunTianProcesses:Pre");
        TerminateMatchingProcesses(env, result);

        // Stage 2: Delete SafeBoot keys so MANC/YunTian services cannot relaunch in Safe Mode.
        result.ExecutionStages.Add("RemoveSafeBootEntries");
        RemoveSafeBootKeys(env);

        // Stage 3: Stop and delete YunTian services and driver services.
        result.ExecutionStages.Add("StopAndDeleteServices");
        if (DeleteServices(env, before.Services))
            result.RequiresReboot = true;

        // Stage 4: Re-scan and terminate any msres/YunTian process respawned while services were stopping.
        result.ExecutionStages.Add("TerminateMsresAndYunTianProcesses:Post");
        TerminateMatchingProcesses(env, result);

        // Stage 5: Remove scheduled tasks referencing YunTian paths.
        result.ExecutionStages.Add("DeleteScheduledTasks");
        DeleteScheduledTasks(env, before.ScheduledTasks);

        // Stage 6: Remove PnP virtual display device (vgwdrv_hook) and uninstall DriverStore package (vgwdrv.inf).
        result.ExecutionStages.Add("RemovePnpDevicesAndDriverPackages");
        if (RemovePnpDevicesAndDriverPackages(env, before))
            result.RequiresReboot = true;

        // Stage 7: Clean remaining registry keys (CLSID, ShellIconOverlay, EventLog) & values (Firewall, Run, Approved).
        result.ExecutionStages.Add("CleanRegistryAndFirewall");
        CleanRegistryAndFirewall(env, before);

        // Stage 8: Delete msres directories and all verified YunTian files.
        result.ExecutionStages.Add("DeleteFilesAndDirectories");
        DeleteFilesAndDirectories(before.FilesAndDirectories);

        // Stage 9: Re-detect to confirm everything was removed or report exact survivors.
        result.ExecutionStages.Add("ReDetect");
        var remaining = Detect(env, before.ContextualServices);

        var finalResult = new YunTianCleanupResult
        {
            IsSafeMode = isSafeMode,
            Before = before,
            Remaining = remaining,
            RequiresReboot = result.RequiresReboot || remaining.Services.Count > 0,
        };
        finalResult.ExecutionStages.AddRange(result.ExecutionStages);
        finalResult.TerminatedProcesses.AddRange(result.TerminatedProcesses);

        Log.ZLogInformation(
            $"Finished YunTian EDR cleanup (isSafeMode={isSafeMode}, fullyCleaned={finalResult.IsFullyCleaned}, remaining={remaining.DescribeAllItems().Count})."
        );
        return finalResult;
    }

    /// <summary>
    /// Deletes SafeBoot\Minimal and SafeBoot\Network entries for YunTian before rebooting into Safe Mode.
    /// </summary>
    public static void RemoveSafeBootKeys(YunTianEnvironment? env = null)
    {
        env ??= new YunTianEnvironment();
        var lm = env.EffectiveLocalMachine;
        foreach (var branch in new[] { "Minimal", "Network" })
        {
            var parentPath = $@"SYSTEM\CurrentControlSet\Control\SafeBoot\{branch}";
            try
            {
                using var parent = lm.OpenSubKey(parentPath, writable: true);
                if (parent is null)
                    continue;

                foreach (var svc in SafeBootServiceNames)
                {
                    try
                    {
                        parent.DeleteSubKeyTree(svc, throwOnMissingSubKey: false);
                    }
                    catch (Exception ex)
                    {
                        Log.ZLogWarning(ex, $"Failed to delete SafeBoot key '{parentPath}\\{svc}'.");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Failed to open SafeBoot key '{parentPath}' for cleanup.");
            }
        }
    }

    public static bool TrySetBootToSafeMode(out string detail)
    {
        var (exitCode, output) = RunBcdEdit("/set {current} safeboot Minimal");
        detail = output.Trim();
        return exitCode == 0;
    }

    public static bool TrySetBootToNormalMode(out string detail)
    {
        var (exitCode, output) = RunBcdEdit("/deletevalue {current} safeboot");
        detail = output.Trim();
        // Exit code 0 means removed; if safeboot wasn't present, verify via /enum {current}.
        if (exitCode == 0)
            return true;

        var (enumCode, enumOutput) = RunBcdEdit("/enum {current}");
        if (enumCode == 0 && !enumOutput.Contains("safeboot", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static (int ExitCode, string Output) RunBcdEdit(string arguments)
    {
        try
        {
            var bcdEditPath = Path.Join(Environment.SystemDirectory, "bcdedit.exe");
            using var process = Process.Start(
                new ProcessStartInfo(bcdEditPath, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
            );
            if (process is null)
                return (-1, "Failed to start bcdedit.exe.");

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch { }
                return (-1, "bcdedit.exe timed out.");
            }

            var combined = (stdoutTask.GetAwaiter().GetResult() + "\n" + stderrTask.GetAwaiter().GetResult()).Trim();
            return (process.ExitCode, combined);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private static void DetectRunningProcesses(YunTianEnvironment env, YunTianDetectionReport report)
    {
        var candidates = env.EnumerateProcessesOverride is not null
            ? env.EnumerateProcessesOverride()
            : (env.IsIsolatedTest ? [] : ProcessPathGuard.EnumerateLiveProcessesWithVerifiedPaths());

        foreach (var proc in candidates)
        {
            if (IsYunTianExecutablePath(proc.NormalizedExecutablePath, env.WindowsDirectory))
                report.RunningProcesses.Add(proc);
        }
    }

    private static void TerminateMatchingProcesses(YunTianEnvironment env, YunTianCleanupResult result)
    {
        var candidates = env.EnumerateProcessesOverride is not null
            ? env.EnumerateProcessesOverride()
            : (env.IsIsolatedTest ? [] : ProcessPathGuard.EnumerateLiveProcessesWithVerifiedPaths());

        foreach (var proc in candidates)
        {
            if (!IsYunTianExecutablePath(proc.NormalizedExecutablePath, env.WindowsDirectory))
                continue;

            ProcessTerminationOutcome outcome;
            if (env.TerminateProcessOverride is not null)
            {
                outcome = env.TerminateProcessOverride(proc.ProcessId, proc.NormalizedExecutablePath);
            }
            else if (env.IsIsolatedTest)
            {
                outcome = new ProcessTerminationOutcome(proc.ProcessId, proc.NormalizedExecutablePath, false, "IsolatedTestNoOverride");
            }
            else
            {
                outcome = ProcessPathGuard.TerminateVerifiedProcess(
                    proc.ProcessId,
                    proc.NormalizedExecutablePath,
                    path => IsYunTianExecutablePath(path, env.WindowsDirectory),
                    env.WindowsDirectory
                );
            }

            if (outcome.Terminated)
            {
                var label = $"PID {proc.ProcessId}: {proc.NormalizedExecutablePath}";
                if (!result.TerminatedProcesses.Contains(label, StringComparer.OrdinalIgnoreCase))
                    result.TerminatedProcesses.Add(label);
                Log.ZLogInformation($"Terminated verified YunTian process {label}.");
            }
            else
            {
                Log.ZLogWarning(
                    $"Could not terminate YunTian process PID {proc.ProcessId} ({proc.NormalizedExecutablePath}): {outcome.FailureReason}."
                );
            }
        }
    }

    private static void DetectServices(
        YunTianEnvironment env,
        YunTianDetectionReport report,
        bool includeContextualProcMon,
        HashSet<string>? previouslyIdentifiedContextualServices
    )
    {
        var seen = new HashSet<string>(report.Services, StringComparer.OrdinalIgnoreCase);

        if (!includeContextualProcMon)
        {
            foreach (var name in DedicatedServiceNames)
            {
                if (!TryReadServiceImagePath(env, name, out var imagePath))
                    continue;

                // Extra safeguard for sgfp: never touch a Microsoft-signed file.
                if (name.Equals("sgfp", StringComparison.OrdinalIgnoreCase))
                {
                    var resolved = ResolveServiceBinaryPath(imagePath, env.WindowsDirectory);
                    if (!string.IsNullOrEmpty(resolved) && File.Exists(resolved))
                    {
                        var meta = InspectFile(env, resolved);
                        if (meta.IsMicrosoftSigned && !meta.IsMicrosoftWhqlSigned)
                            continue;
                    }
                }

                if (seen.Add(name))
                    report.Services.Add(name);
            }

            // sysaid: ONLY when ImagePath points inside msres directory (avoid colliding with third-party SysAid IT helpdesk).
            if (TryReadServiceImagePath(env, "sysaid", out var sysaidImage))
            {
                var resolved = ResolveServiceBinaryPath(sysaidImage, env.WindowsDirectory);
                if (IsInsideMsresDirectory(resolved, env.WindowsDirectory) && seen.Add("sysaid"))
                    report.Services.Add("sysaid");
            }

            // netft: ONLY when ImagePath is under msres OR target binary is signed by YunTian (never Microsoft Failover Clustering netft!).
            if (TryReadServiceImagePath(env, "netft", out var netftImage))
            {
                var resolved = ResolveServiceBinaryPath(netftImage, env.WindowsDirectory);
                var match = IsInsideMsresDirectory(resolved, env.WindowsDirectory);
                if (!match && !string.IsNullOrEmpty(resolved) && File.Exists(resolved))
                {
                    var meta = InspectFile(env, resolved);
                    match = IsYunTianSigned(meta) && !meta.IsMicrosoftSigned;
                }

                if (match && seen.Add("netft"))
                    report.Services.Add("netft");
            }

            // ProcMon with high-confidence YunTian signature on disk does not need extra context.
            if (TryReadServiceImagePath(env, "ProcMon", out var procMonImageHigh))
            {
                var resolved = ResolveServiceBinaryPath(procMonImageHigh, env.WindowsDirectory);
                if (
                    IsInsideMsresDirectory(resolved, env.WindowsDirectory)
                    || (
                        !string.IsNullOrEmpty(resolved)
                        && File.Exists(resolved)
                        && IsYunTianSigned(InspectFile(env, resolved))
                    )
                )
                {
                    if (seen.Add("ProcMon"))
                        report.Services.Add("ProcMon");
                }
            }
        }
        else
        {
            // Contextual check for orphaned ProcMon service referencing YunTian's legacy ProcMon.sys path.
            if (
                !seen.Contains("ProcMon")
                && TryReadServiceImagePath(env, "ProcMon", out var procMonImage)
            )
            {
                var resolved = ResolveServiceBinaryPath(procMonImage, env.WindowsDirectory);
                if (IsLegacyYunTianProcMonPath(resolved, env.WindowsDirectory))
                {
                    var safeToMatch = false;
                    if (File.Exists(resolved))
                    {
                        var meta = InspectFile(env, resolved);
                        safeToMatch = !meta.IsMicrosoftSigned;
                    }
                    else
                    {
                        // Missing binary orphan matching YunTian's legacy path while other YunTian evidence exists.
                        safeToMatch = true;
                    }

                    if (
                        safeToMatch
                        && (
                            previouslyIdentifiedContextualServices is null
                            || previouslyIdentifiedContextualServices.Contains("ProcMon")
                            || report.HasAnyArtifact
                        )
                    )
                    {
                        if (seen.Add("ProcMon"))
                        {
                            report.Services.Add("ProcMon");
                            report.ContextualServices.Add("ProcMon");
                        }
                    }
                }
            }
        }
    }

    private static bool TryReadServiceImagePath(YunTianEnvironment env, string serviceName, out string? imagePath)
    {
        imagePath = null;
        try
        {
            using var key = env.EffectiveLocalMachine.OpenSubKey($@"{ServicesSubKey}\{serviceName}");
            if (key is null)
                return false;

            // Ignore services already marked for deletion only if the caller checks live deletion?
            // No: if the service key still exists, report it so cleanup/re-detect knows it's still present.
            imagePath = key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveServiceBinaryPath(string? imagePath, string windowsDir)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            return string.Empty;

        var trimmed = imagePath.Trim();
        string exePart;
        if (trimmed.StartsWith('"'))
        {
            var endQuote = trimmed.IndexOf('"', 1);
            exePart = endQuote > 1 ? trimmed[1..endQuote] : trimmed.Trim('"');
        }
        else
        {
            // Split at first space after known binary extension (.exe / .sys / .dll) if arguments follow.
            var extIdx = FindBinaryExtensionEnd(trimmed);
            exePart = extIdx > 0 ? trimmed[..extIdx] : trimmed;
        }

        return ProcessPathGuard.NormalizePath(exePart, windowsDir);
    }

    private static int FindBinaryExtensionEnd(string value)
    {
        foreach (var ext in new[] { ".exe", ".sys", ".dll" })
        {
            var idx = value.IndexOf(ext, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var end = idx + ext.Length;
                if (end == value.Length || char.IsWhiteSpace(value[end]))
                    return end;
            }
        }

        return -1;
    }

    private static bool IsInsideMsresDirectory(string? normalizedPath, string windowsDir)
    {
        if (string.IsNullOrEmpty(normalizedPath))
            return false;

        return ProcessPathGuard.IsExecutableUnderDirectory(
                normalizedPath,
                Path.Join(windowsDir, "SysWOW64", "msres"),
                windowsDir
            )
            || ProcessPathGuard.IsExecutableUnderDirectory(
                normalizedPath,
                Path.Join(windowsDir, "System32", "msres"),
                windowsDir
            );
    }

    private static bool IsLegacyYunTianProcMonPath(string normalizedPath, string windowsDir)
    {
        if (string.IsNullOrEmpty(normalizedPath))
            return false;

        var candidates = new[]
        {
            ProcessPathGuard.NormalizePath(Path.Join(windowsDir, "System32", "ProcMon.sys"), windowsDir),
            ProcessPathGuard.NormalizePath(Path.Join(windowsDir, "System32", "drivers", "ProcMon.sys"), windowsDir),
            ProcessPathGuard.NormalizePath(Path.Join(windowsDir, "SysWOW64", "ProcMon.sys"), windowsDir),
            ProcessPathGuard.NormalizePath(Path.Join(windowsDir, "SysWOW64", "drivers", "ProcMon.sys"), windowsDir),
        };

        return candidates.Any(c => normalizedPath.Equals(c, StringComparison.OrdinalIgnoreCase));
    }

    private static bool DeleteServices(YunTianEnvironment env, List<string> services)
    {
        var touchedAny = false;
        foreach (var serviceName in services)
        {
            try
            {
                if (env.DeleteServiceOverride is not null)
                {
                    var res = env.DeleteServiceOverride(serviceName);
                    if (res.Succeeded)
                        touchedAny = true;
                }
                else if (env.IsIsolatedTest)
                {
                    using var parent = env.EffectiveLocalMachine.OpenSubKey(ServicesSubKey, writable: true);
                    parent?.DeleteSubKeyTree(serviceName, throwOnMissingSubKey: false);
                    touchedAny = true;
                }
                else
                {
                    var svc = new WindowsService(serviceName);
                    var res = svc.DeleteDetailed();
                    if (res.Succeeded)
                        touchedAny = true;
                    if (res.IsMarkedForDelete)
                    {
                        Log.ZLogInformation(
                            $"YunTian service '{serviceName}' marked for delete on reboot ({res.DescribeTechnical()})."
                        );
                    }
                    else if (!res.IsDeleted)
                    {
                        Log.ZLogWarning(
                            $"Could not delete YunTian service '{serviceName}': outcome={res.Outcome}, {res.DescribeTechnical()}."
                        );
                    }
                }
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Error deleting YunTian service '{serviceName}'.");
            }
        }

        return touchedAny;
    }

    private static void DetectPnpAndDriverStore(YunTianEnvironment env, YunTianDetectionReport report)
    {
        var lm = env.EffectiveLocalMachine;
        var seenDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Check Enum\ROOT\DISPLAY\* for HardwareID == vgwdrv_hook or Service == vgwdrv.
        try
        {
            using var rootDisplay = lm.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\ROOT\DISPLAY");
            if (rootDisplay is not null)
            {
                foreach (var childName in rootDisplay.GetSubKeyNames())
                {
                    using var child = rootDisplay.OpenSubKey(childName);
                    if (child is null)
                        continue;

                    var service = child.GetValue("Service") as string;
                    var hardwareIds = child.GetValue("HardwareID") as string[] ?? [];
                    var isVgwdrv =
                        string.Equals(service, "vgwdrv", StringComparison.OrdinalIgnoreCase)
                        || hardwareIds.Any(id =>
                            id.Equals("vgwdrv_hook", StringComparison.OrdinalIgnoreCase)
                            || id.Contains("vgwdrv", StringComparison.OrdinalIgnoreCase)
                        );

                    if (isVgwdrv)
                    {
                        var instanceId = $@"ROOT\DISPLAY\{childName}";
                        if (seenDevices.Add(instanceId))
                            report.PnpDeviceInstanceIds.Add(instanceId);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to scan Enum\\ROOT\\DISPLAY for vgwdrv.");
        }

        // 2. Check Control\Class\{DisplayClassGuid}\* for vgwdrv driver class entries and published oem*.inf.
        try
        {
            using var displayClass = lm.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{DisplayClassGuid}");
            if (displayClass is not null)
            {
                foreach (var subName in displayClass.GetSubKeyNames())
                {
                    if (subName.Length != 4 || !subName.All(char.IsDigit))
                        continue;

                    using var sub = displayClass.OpenSubKey(subName);
                    if (sub is null)
                        continue;

                    var matchingId = sub.GetValue("MatchingDeviceId") as string;
                    var driverDesc = sub.GetValue("DriverDesc") as string;
                    var provider = sub.GetValue("ProviderName") as string;
                    var infPath = sub.GetValue("InfPath") as string;

                    var isVgwdrv =
                        string.Equals(matchingId, "vgwdrv_hook", StringComparison.OrdinalIgnoreCase)
                        || (
                            !string.IsNullOrWhiteSpace(driverDesc)
                            && driverDesc.Contains("vgwdrv", StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(provider)
                            && provider.Contains("yt", StringComparison.OrdinalIgnoreCase)
                        );

                    if (isVgwdrv && !string.IsNullOrWhiteSpace(infPath) && PublishedOemInfRegex().IsMatch(infPath.Trim()))
                    {
                        var oemInf = infPath.Trim();
                        if (seenPackages.Add(oemInf))
                            report.DriverStorePackages.Add(oemInf);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to scan Display class registry for vgwdrv.");
        }

        // 3. Check DriverStore\FileRepository\vgwdrv.inf_* directory (fast, no subprocess).
        try
        {
            var repoDir = Path.Join(env.WindowsDirectory, "System32", "DriverStore", "FileRepository");
            if (Directory.Exists(repoDir))
            {
                foreach (var dir in Directory.EnumerateDirectories(repoDir, "vgwdrv.inf_*"))
                {
                    if (seenPackages.Add(dir))
                        report.DriverStorePackages.Add(dir);
                }
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to scan DriverStore FileRepository for vgwdrv.");
        }

        // 4. Optional override for enumerated PnP driver packages in isolated tests.
        if (env.EnumeratePnpDriversOverride is not null)
        {
            foreach (var pkg in env.EnumeratePnpDriversOverride())
            {
                if (IsYunTianDriverPackage(pkg) && seenPackages.Add(pkg.PublishedName))
                    report.DriverStorePackages.Add(pkg.PublishedName);
            }
        }
    }

    private static bool IsYunTianDriverPackage(YunTianPnpDriverPackage pkg)
    {
        if (!PublishedOemInfRegex().IsMatch(pkg.PublishedName))
            return false;

        if (!pkg.OriginalName.Equals("vgwdrv.inf", StringComparison.OrdinalIgnoreCase))
            return false;

        return string.IsNullOrWhiteSpace(pkg.Provider)
            || pkg.Provider.Contains("yt", StringComparison.OrdinalIgnoreCase)
            || pkg.Provider.Contains("FlySkey", StringComparison.OrdinalIgnoreCase);
    }

    private static bool RemovePnpDevicesAndDriverPackages(
        YunTianEnvironment env,
        YunTianDetectionReport before
    )
    {
        var removedAny = false;

        foreach (var instanceId in before.PnpDeviceInstanceIds)
        {
            try
            {
                bool ok;
                if (env.RemovePnpDeviceOverride is not null)
                {
                    ok = env.RemovePnpDeviceOverride(instanceId);
                }
                else if (env.IsIsolatedTest)
                {
                    ok = DeleteIsolatedPnpDeviceKey(env, instanceId);
                }
                else
                {
                    ok = RunPnpUtil($"/remove-device \"{instanceId}\"");
                }

                if (ok)
                    removedAny = true;
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Failed to remove PnP device '{instanceId}'.");
            }
        }

        var publishedToRemove = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in before.DriverStorePackages)
        {
            if (PublishedOemInfRegex().IsMatch(item))
                publishedToRemove.Add(item);
        }

        if (before.DriverStorePackages.Count > 0 || before.PnpDeviceInstanceIds.Count > 0)
        {
            foreach (var pkg in EnumerateYunTianPnpDrivers(env))
                publishedToRemove.Add(pkg.PublishedName);
        }

        foreach (var publishedInf in publishedToRemove)
        {
            try
            {
                bool ok;
                if (env.DeletePnpDriverOverride is not null)
                {
                    ok = env.DeletePnpDriverOverride(publishedInf);
                }
                else if (env.IsIsolatedTest)
                {
                    ok = DeleteIsolatedDriverPackage(env, publishedInf);
                }
                else
                {
                    ok = RunPnpUtil($"/delete-driver {publishedInf} /uninstall /force");
                }

                if (ok)
                    removedAny = true;
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Failed to uninstall driver package '{publishedInf}'.");
            }
        }

        return removedAny;
    }

    private static List<YunTianPnpDriverPackage> EnumerateYunTianPnpDrivers(YunTianEnvironment env)
    {
        var results = new List<YunTianPnpDriverPackage>();
        if (env.EnumeratePnpDriversOverride is not null)
        {
            results.AddRange(env.EnumeratePnpDriversOverride().Where(IsYunTianDriverPackage));
            return results;
        }

        if (env.IsIsolatedTest)
            return results;

        try
        {
            var output = CleanupCommand.Run("pnputil.exe", "/enum-drivers", CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            foreach (var pkg in DriverStoreCleanup.Parse(output))
            {
                var mapped = new YunTianPnpDriverPackage(pkg.Published, pkg.Original, pkg.Provider);
                if (IsYunTianDriverPackage(mapped))
                    results.Add(mapped);
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to enumerate DriverStore packages via pnputil.");
        }

        return results;
    }

    private static bool RunPnpUtil(string arguments)
    {
        try
        {
            var pnpUtilPath = Path.Join(Environment.SystemDirectory, "pnputil.exe");
            using var proc = Process.Start(
                new ProcessStartInfo(pnpUtilPath, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
            );
            if (proc is null)
                return false;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(30_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            _ = stdoutTask.GetAwaiter().GetResult();
            _ = stderrTask.GetAwaiter().GetResult();
            // 0 = success, 3010 = ERROR_SUCCESS_REBOOT_REQUIRED.
            return proc.ExitCode is 0 or 3010;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed running pnputil {arguments}.");
            return false;
        }
    }

    private static bool DeleteIsolatedPnpDeviceKey(YunTianEnvironment env, string instanceId)
    {
        var parts = instanceId.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
            return false;

        var parentPath = $@"SYSTEM\CurrentControlSet\Enum\{string.Join('\\', parts[..^1])}";
        using var parent = env.EffectiveLocalMachine.OpenSubKey(parentPath, writable: true);
        parent?.DeleteSubKeyTree(parts[^1], throwOnMissingSubKey: false);
        return true;
    }

    private static bool DeleteIsolatedDriverPackage(YunTianEnvironment env, string publishedInf)
    {
        // Clean matching isolated Class key, INF file, and DriverStore folder.
        var lm = env.EffectiveLocalMachine;
        using (var displayClass = lm.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{DisplayClassGuid}", writable: true))
        {
            if (displayClass is not null)
            {
                foreach (var subName in displayClass.GetSubKeyNames())
                {
                    using var sub = displayClass.OpenSubKey(subName);
                    var inf = sub?.GetValue("InfPath") as string;
                    if (string.Equals(inf?.Trim(), publishedInf, StringComparison.OrdinalIgnoreCase))
                        displayClass.DeleteSubKeyTree(subName, throwOnMissingSubKey: false);
                }
            }
        }

        var infFile = Path.Join(env.WindowsDirectory, "INF", publishedInf);
        TryDeleteFile(infFile);

        var repoDir = Path.Join(env.WindowsDirectory, "System32", "DriverStore", "FileRepository");
        if (Directory.Exists(repoDir))
        {
            foreach (var dir in Directory.EnumerateDirectories(repoDir, "vgwdrv.inf_*"))
                TryDeleteDirectory(dir);
        }

        return true;
    }

    private static void DetectRegistryArtifacts(YunTianEnvironment env, YunTianDetectionReport report)
    {
        var lm = env.EffectiveLocalMachine;
        var cu = env.EffectiveCurrentUser;

        // 1. SafeBoot\Minimal and SafeBoot\Network keys (Manc, YtSvc, YtMiniFilter, ytdisk, sedisk, xfsvc).
        foreach (var branch in new[] { "Minimal", "Network" })
        {
            foreach (var svc in SafeBootServiceNames)
            {
                var subPath = $@"SYSTEM\CurrentControlSet\Control\SafeBoot\{branch}\{svc}";
                using var key = lm.OpenSubKey(subPath);
                if (key is not null)
                    report.RegistryKeys.Add(new(false, subPath, $@"HKLM\{subPath}"));
            }
        }

        // 2. COM CLSID for ufsdicon32.dll (32-bit WOW6432Node & 64-bit) — verify InprocServer32 points to msres/ufsdicon/YTShellExt.
        var matchedUfsdClsid = false;
        foreach (
            var clsidPath in new[]
            {
                $@"SOFTWARE\Classes\WOW6432Node\CLSID\{UfsdIconClsid}",
                $@"SOFTWARE\Classes\CLSID\{UfsdIconClsid}",
            }
        )
        {
            using var inproc = lm.OpenSubKey($@"{clsidPath}\InprocServer32");
            if (inproc is null)
                continue;

            var serverPath = inproc.GetValue("") as string;
            if (IsYunTianComServerPath(serverPath, env.WindowsDirectory))
            {
                matchedUfsdClsid = true;
                report.RegistryKeys.Add(new(false, clsidPath, $@"HKLM\{clsidPath}"));
            }
        }

        // 3. ShellIconOverlayIdentifiers pointing to the YunTian CLSID.
        foreach (
            var overlayRoot in new[]
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers",
            }
        )
        {
            using var rootKey = lm.OpenSubKey(overlayRoot);
            if (rootKey is null)
                continue;

            foreach (var subName in rootKey.GetSubKeyNames())
            {
                using var sub = rootKey.OpenSubKey(subName);
                var clsidRef = sub?.GetValue("") as string;
                if (string.Equals(clsidRef?.Trim(), UfsdIconClsid, StringComparison.OrdinalIgnoreCase))
                {
                    var fullSub = $@"{overlayRoot}\{subName}";
                    report.RegistryKeys.Add(new(false, fullSub, $@"HKLM\{fullSub}"));
                }
            }
        }

        // 4. Shell Extensions\Approved referencing the verified YunTian CLSID.
        foreach (
            var approvedPath in new[]
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved",
            }
        )
        {
            using var approvedKey = lm.OpenSubKey(approvedPath);
            if (approvedKey is null)
                continue;

            var val = approvedKey.GetValue(UfsdIconClsid) as string;
            if (
                val is not null
                && (
                    matchedUfsdClsid
                    || val.Contains("ufsdicon", StringComparison.OrdinalIgnoreCase)
                    || val.Contains("YTShellExt", StringComparison.OrdinalIgnoreCase)
                    || val.Contains("YunTian", StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                report.RegistryValues.Add(
                    new(false, approvedPath, UfsdIconClsid, $@"HKLM\{approvedPath} -> {UfsdIconClsid}")
                );
            }
        }

        // 5. EventLog\System\vgwdrv (verify EventMessageFile references vgwdrv.sys) and dedicated YunTian EventLog keys.
        {
            const string vgwEventLog = @"SYSTEM\CurrentControlSet\Services\EventLog\System\vgwdrv";
            using var key = lm.OpenSubKey(vgwEventLog);
            if (key is not null)
            {
                var msgFile = key.GetValue("EventMessageFile", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                if (string.IsNullOrEmpty(msgFile) || msgFile.Contains("vgwdrv", StringComparison.OrdinalIgnoreCase))
                    report.RegistryKeys.Add(new(false, vgwEventLog, $@"HKLM\{vgwEventLog}"));
            }

            foreach (var name in DedicatedEventLogNames)
            {
                var subPath = $@"SYSTEM\CurrentControlSet\Services\EventLog\System\{name}";
                using var key2 = lm.OpenSubKey(subPath);
                if (key2 is not null)
                    report.RegistryKeys.Add(new(false, subPath, $@"HKLM\{subPath}"));
            }
        }

        // 6. Windows Firewall rules referencing msres\* or MANC*.exe (strict App= path check).
        try
        {
            using var fwKey = lm.OpenSubKey(FirewallRulesSubKey);
            if (fwKey is not null)
            {
                foreach (var valueName in fwKey.GetValueNames())
                {
                    if (fwKey.GetValue(valueName) is not string ruleText)
                        continue;

                    var appPath = ExtractFirewallRuleAppPath(ruleText);
                    if (
                        !string.IsNullOrEmpty(appPath)
                        && IsYunTianExecutablePath(appPath, env.WindowsDirectory)
                    )
                    {
                        report.RegistryValues.Add(
                            new(
                                false,
                                FirewallRulesSubKey,
                                valueName,
                                $@"HKLM\{FirewallRulesSubKey} -> {valueName} (App={appPath})"
                            )
                        );
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to scan FirewallRules registry key for YunTian entries.");
        }

        // 7. Standard Run / RunOnce startup entries pointing strictly into msres or MANC*.exe.
        ScanRunKeys(lm, isCurrentUser: false, env.WindowsDirectory, report);
        ScanRunKeys(cu, isCurrentUser: true, env.WindowsDirectory, report);
    }

    private static void ScanRunKeys(
        RegistryKey root,
        bool isCurrentUser,
        string windowsDir,
        YunTianDetectionReport report
    )
    {
        var hiveLabel = isCurrentUser ? "HKCU" : "HKLM";
        foreach (var subPath in RunSubKeys)
        {
            try
            {
                using var key = root.OpenSubKey(subPath);
                if (key is null)
                    continue;

                foreach (var valueName in key.GetValueNames())
                {
                    if (key.GetValue(valueName) is not string command)
                        continue;

                    var exePath = ResolveServiceBinaryPath(command, windowsDir);
                    if (IsYunTianExecutablePath(exePath, windowsDir))
                    {
                        report.RegistryValues.Add(
                            new(isCurrentUser, subPath, valueName, $@"{hiveLabel}\{subPath} -> {valueName}")
                        );
                    }
                }
            }
            catch
            {
                // Ignore inaccessible Run subkeys.
            }
        }
    }

    internal static string? ExtractFirewallRuleAppPath(string ruleText)
    {
        if (string.IsNullOrWhiteSpace(ruleText))
            return null;

        foreach (var segment in ruleText.Split('|'))
        {
            if (segment.StartsWith("App=", StringComparison.OrdinalIgnoreCase))
                return segment[4..].Trim();
        }

        return null;
    }

    private static bool IsYunTianComServerPath(string? serverPath, string windowsDir)
    {
        if (string.IsNullOrWhiteSpace(serverPath))
            return false;

        var normalized = ProcessPathGuard.NormalizePath(serverPath, windowsDir);
        if (IsInsideMsresDirectory(normalized, windowsDir))
            return true;

        var fileName = Path.GetFileName(normalized);
        return fileName.Equals("ufsdicon32.dll", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("YTShellExt", StringComparison.OrdinalIgnoreCase);
    }

    private static void CleanRegistryAndFirewall(YunTianEnvironment env, YunTianDetectionReport before)
    {
        foreach (var keyTarget in before.RegistryKeys)
        {
            try
            {
                var root = keyTarget.IsCurrentUser ? env.EffectiveCurrentUser : env.EffectiveLocalMachine;
                var lastSlash = keyTarget.SubKeyPath.LastIndexOf('\\');
                if (lastSlash <= 0)
                    continue;

                var parentPath = keyTarget.SubKeyPath[..lastSlash];
                var childName = keyTarget.SubKeyPath[(lastSlash + 1)..];
                using var parent = root.OpenSubKey(parentPath, writable: true);
                parent?.DeleteSubKeyTree(childName, throwOnMissingSubKey: false);
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Failed to delete registry key '{keyTarget.DisplayPath}'.");
            }
        }

        foreach (var valueTarget in before.RegistryValues)
        {
            try
            {
                var root = valueTarget.IsCurrentUser ? env.EffectiveCurrentUser : env.EffectiveLocalMachine;
                using var key = root.OpenSubKey(valueTarget.SubKeyPath, writable: true);
                key?.DeleteValue(valueTarget.ValueName, throwOnMissingValue: false);
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Failed to delete registry value '{valueTarget.DisplayPath}'.");
            }
        }
    }

    private static void DetectScheduledTasks(YunTianEnvironment env, YunTianDetectionReport report)
    {
        IReadOnlyList<YunTianScheduledTaskEntry> tasks;
        if (env.EnumerateScheduledTasksOverride is not null)
        {
            tasks = env.EnumerateScheduledTasksOverride();
        }
        else if (env.IsIsolatedTest)
        {
            tasks = [];
        }
        else
        {
            var comTasks = WindowsScheduledTask.EnumerateAllTasksWithXml();
            if (comTasks.Count > 0)
            {
                tasks = comTasks.Select(t => new YunTianScheduledTaskEntry(t.TaskPath, t.Xml)).ToList();
            }
            else
            {
                // In Safe Mode, Task Scheduler service may not be running; fall back to reading XML files directly.
                tasks = EnumerateTaskFilesFromDisk(env.WindowsDirectory);
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in tasks)
        {
            if (IsYunTianScheduledTaskXml(task.Xml, env.WindowsDirectory) && seen.Add(task.TaskPath))
                report.ScheduledTasks.Add(task.TaskPath);
        }
    }

    internal static bool IsYunTianScheduledTaskXml(string xml, string windowsDir)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return false;

        // Fast pre-filter before regex extraction.
        if (
            !xml.Contains("msres", StringComparison.OrdinalIgnoreCase)
            && !xml.Contains("MANC", StringComparison.OrdinalIgnoreCase)
        )
        {
            return false;
        }

        foreach (Match match in TaskXmlActionValueRegex().Matches(xml))
        {
            var raw = match.Groups[2].Value.Trim();
            var exePath = ResolveServiceBinaryPath(raw, windowsDir);
            if (IsYunTianExecutablePath(exePath, windowsDir))
                return true;
        }

        return false;
    }

    private static List<YunTianScheduledTaskEntry> EnumerateTaskFilesFromDisk(string windowsDir)
    {
        var results = new List<YunTianScheduledTaskEntry>();
        var tasksRoot = Path.Join(windowsDir, "System32", "Tasks");
        if (!Directory.Exists(tasksRoot))
            return results;

        try
        {
            foreach (var file in Directory.EnumerateFiles(tasksRoot, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Length == 0 || fi.Length > 256 * 1024)
                        continue;

                    var xml = File.ReadAllText(file);
                    var relative = Path.GetRelativePath(tasksRoot, file);
                    var taskPath = "\\" + relative.Replace('/', '\\');
                    results.Add(new YunTianScheduledTaskEntry(taskPath, xml));
                }
                catch
                {
                    // Skip unreadable task files.
                }
            }
        }
        catch
        {
            // Ignore task directory enumeration failures.
        }

        return results;
    }

    private static void DeleteScheduledTasks(YunTianEnvironment env, List<string> taskPaths)
    {
        foreach (var taskPath in taskPaths)
        {
            try
            {
                if (env.DeleteScheduledTaskOverride is not null)
                {
                    env.DeleteScheduledTaskOverride(taskPath);
                    continue;
                }

                if (env.IsIsolatedTest)
                    continue;

                var delResult = WindowsScheduledTask.TryDelete(taskPath);
                if (delResult is WindowsScheduledTask.DeleteResult.Failed)
                {
                    // In Safe Mode, Task Scheduler service may be stopped: remove the backing task file if present.
                    var relative = taskPath.TrimStart('\\');
                    var diskPath = Path.Join(env.WindowsDirectory, "System32", "Tasks", relative);
                    TryDeleteFile(diskPath);
                }
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Failed to delete YunTian scheduled task '{taskPath}'.");
            }
        }
    }

    private static void DetectFilesAndDirectories(
        YunTianEnvironment env,
        YunTianDetectionReport report,
        bool includeContextualProcMon
    )
    {
        var winDir = env.WindowsDirectory;
        var sys32 = Path.Join(winDir, "System32");
        var sys32Drivers = Path.Join(sys32, "drivers");
        var sysWow64 = Path.Join(winDir, "SysWOW64");
        var sysWow64Drivers = Path.Join(sysWow64, "drivers");
        var seen = new HashSet<string>(report.FilesAndDirectories, StringComparer.OrdinalIgnoreCase);

        void AddIfExists(string path)
        {
            if ((File.Exists(path) || Directory.Exists(path)) && seen.Add(path))
                report.FilesAndDirectories.Add(path);
        }

        if (!includeContextualProcMon)
        {
            // 1. Dedicated YunTian directories (msres).
            AddIfExists(Path.Join(sysWow64, "msres"));
            AddIfExists(Path.Join(sys32, "msres"));

            // 2. Dedicated YunTian driver/config/executable files (exact & wildcard).
            var dedicatedExactFiles = new[]
            {
                Path.Join(winDir, "sedisk.sys"),
                Path.Join(sys32, "sedisk.sys"),
                Path.Join(sys32Drivers, "sedisk.sys"),
                Path.Join(sysWow64, "sedisk.sys"),
                Path.Join(sysWow64Drivers, "sedisk.sys"),
                Path.Join(sys32, "vgwdrv.sys"),
                Path.Join(sys32Drivers, "vgwdrv.sys"),
                Path.Join(sysWow64, "vgwdrv.sys"),
                Path.Join(sysWow64Drivers, "vgwdrv.sys"),
                Path.Join(sysWow64, "YTSetup.ini"),
                Path.Join(sys32, "YTSetup.ini"),
                Path.Join(sysWow64, "YTDiskID.ini"),
                Path.Join(sys32, "YTDiskID.ini"),
            };
            foreach (var f in dedicatedExactFiles)
                AddIfExists(f);

            // Wildcards for ytdisk*.sys and *YtMiniFilter*.sys (covers timestamp-prefixed e.g. "(2020-6-17-16-42-27)YtMiniFilter.sys").
            foreach (var dir in new[] { sys32, sys32Drivers, sysWow64, sysWow64Drivers })
            {
                AddMatchingFiles(dir, "ytdisk*.sys", _ => true, seen, report);
                AddMatchingFiles(dir, "*YtMiniFilter*.sys", _ => true, seen, report);
            }

            // MANC.exe & timestamp-suffixed MANC2020-11-19-3-17-18.exe (plus any YunTian-signed MANC*.exe).
            foreach (var dir in new[] { sysWow64, sys32 })
            {
                AddMatchingFiles(
                    dir,
                    "MANC*.exe",
                    path =>
                        MancExecutableFileNameRegex().IsMatch(Path.GetFileName(path))
                        || IsYunTianSigned(InspectFile(env, path)),
                    seen,
                    report
                );
            }

            // vgwdrv.dll (WHQL-signed FlySkey mirror video driver).
            foreach (var path in new[] { Path.Join(sys32, "vgwdrv.dll"), Path.Join(sysWow64, "vgwdrv.dll") })
            {
                if (!File.Exists(path))
                    continue;
                var meta = InspectFile(env, path);
                if (IsVgwdrvDllMetadata(meta) || IsYunTianSigned(meta) || !meta.IsMicrosoftSigned)
                {
                    if (seen.Add(path))
                        report.FilesAndDirectories.Add(path);
                }
            }

            // 3. Signature-verified / metadata-verified files that could otherwise collide with Windows or third-party binaries!
            //    netft*.sys (NEVER touch Microsoft Failover Cluster netft.sys!)
            foreach (var dir in new[] { sys32Drivers, sysWow64Drivers })
            {
                AddMatchingFiles(
                    dir,
                    "netft*.sys",
                    path =>
                    {
                        var meta = InspectFile(env, path);
                        return IsYunTianSigned(meta) && !meta.IsMicrosoftSigned;
                    },
                    seen,
                    report
                );

                // sgfp*.sys (NetSafety signed; never touch Microsoft signed)
                AddMatchingFiles(
                    dir,
                    "sgfp*.sys",
                    path =>
                    {
                        var meta = InspectFile(env, path);
                        return IsYunTianSigned(meta) && !meta.IsMicrosoftSigned;
                    },
                    seen,
                    report
                );
            }

            // msnet.dll, MSSF64.dll, MsgTrack.dll (MUST match YunTian signer/thumbprint; handles expired MsgTrack cert!)
            foreach (var dir in new[] { sys32, sysWow64 })
            {
                foreach (var name in new[] { "msnet.dll", "MSSF64.dll", "MsgTrack.dll" })
                {
                    var path = Path.Join(dir, name);
                    if (!File.Exists(path))
                        continue;

                    var meta = InspectFile(env, path);
                    if (IsYunTianSigned(meta) && !meta.IsMicrosoftSigned && seen.Add(path))
                        report.FilesAndDirectories.Add(path);
                }

                // xfnet*.dll (covers xfnet.dll & xfnet2020-11-19-3-18-4.dll; verified by SyncFuture/NetSafety signer or ProductName "yt xfnet")
                AddMatchingFiles(
                    dir,
                    "xfnet*.dll",
                    path =>
                    {
                        var meta = InspectFile(env, path);
                        return IsXfnetMetadata(meta) && !meta.IsMicrosoftSigned;
                    },
                    seen,
                    report
                );
            }

            // High-confidence ProcMon.sys explicitly signed by YunTian.
            foreach (var path in GetLegacyProcMonPaths(winDir))
            {
                if (!File.Exists(path))
                    continue;
                var meta = InspectFile(env, path);
                if (IsYunTianSigned(meta) && !meta.IsMicrosoftSigned && seen.Add(path))
                    report.FilesAndDirectories.Add(path);
            }
        }
        else
        {
            // Contextual non-Microsoft ProcMon.sys when other YunTian artifacts are confirmed.
            foreach (var path in GetLegacyProcMonPaths(winDir))
            {
                if (!File.Exists(path) || seen.Contains(path))
                    continue;
                var meta = InspectFile(env, path);
                if (!meta.IsMicrosoftSigned && seen.Add(path))
                    report.FilesAndDirectories.Add(path);
            }
        }
    }

    private static string[] GetLegacyProcMonPaths(string winDir) =>
    [
        Path.Join(winDir, "System32", "ProcMon.sys"),
        Path.Join(winDir, "System32", "drivers", "ProcMon.sys"),
        Path.Join(winDir, "SysWOW64", "ProcMon.sys"),
        Path.Join(winDir, "SysWOW64", "drivers", "ProcMon.sys"),
    ];

    private static void AddMatchingFiles(
        string directory,
        string searchPattern,
        Func<string, bool> predicate,
        HashSet<string> seen,
        YunTianDetectionReport report
    )
    {
        if (!Directory.Exists(directory))
            return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, searchPattern))
            {
                try
                {
                    if (predicate(file) && seen.Add(file))
                        report.FilesAndDirectories.Add(file);
                }
                catch
                {
                    // Skip unreadable file.
                }
            }
        }
        catch
        {
            // Ignore inaccessible directory.
        }
    }

    private static FileSignatureMetadata InspectFile(YunTianEnvironment env, string path)
    {
        return env.InspectFileOverride is not null
            ? env.InspectFileOverride(path)
            : AuthenticodeInspector.Inspect(path);
    }

    private static void DeleteFilesAndDirectories(List<string> paths)
    {
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
                TryDeleteDirectory(path);
            else if (File.Exists(path))
                TryDeleteFile(path);
        }
    }

    private static bool TryDeleteFile(string path)
    {
        if (!File.Exists(path))
            return true;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
                return true;
            }
            catch (FileNotFoundException)
            {
                return true;
            }
            catch (Exception ex) when (attempt < 2)
            {
                Log.ZLogDebug(ex, $"Retrying delete for YunTian file '{path}' (attempt {attempt + 1}).");
                Thread.Sleep(150 * (attempt + 1));
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Failed to delete YunTian file '{path}'.");
                return false;
            }
        }

        return !File.Exists(path);
    }

    private static bool TryDeleteDirectory(string dirPath)
    {
        if (!Directory.Exists(dirPath))
            return true;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                ClearAttributesRecursive(dirPath);
                Directory.Delete(dirPath, recursive: true);
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                return true;
            }
            catch (Exception ex) when (attempt < 2)
            {
                Log.ZLogDebug(ex, $"Retrying delete for YunTian directory '{dirPath}' (attempt {attempt + 1}).");
                Thread.Sleep(200 * (attempt + 1));
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Failed to delete YunTian directory '{dirPath}'.");
                return false;
            }
        }

        return !Directory.Exists(dirPath);
    }

    private static void ClearAttributesRecursive(string dirPath)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                catch { }
            }

            foreach (var subDir in Directory.EnumerateDirectories(dirPath, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.SetAttributes(subDir, FileAttributes.Directory);
                }
                catch { }
            }

            File.SetAttributes(dirPath, FileAttributes.Directory);
        }
        catch { }
    }
}
