using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Jeek.Avalonia.Localization;
using JeekWindowsOptimizer.Startup;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace JeekWindowsOptimizer;

internal readonly record struct LockingProcessInfo(
    int ProcessId,
    string ProcessName,
    string ApplicationName,
    string? ExecutablePath,
    string Source,
    string? LockedSamplePath
);

internal readonly record struct RegisteredServiceMatch(
    string ServiceName,
    string DisplayName,
    string ImagePath,
    bool IsRunning
);

internal enum DirectoryLockProcessKind
{
    Normal = 0,
    Explorer = 1,
    StoppableService = 2,
    CriticalSystem = 3,
    ProtectedProcess = 4,
    CriticalService = 5,
}

internal sealed record DirectoryLockServiceInfo(
    string ServiceName,
    string DisplayName,
    bool AcceptsStop,
    bool IsSharedProcess
);

internal sealed record DirectoryLockProcess(
    int ProcessId,
    string ProcessName,
    string DisplayName,
    string? ExecutablePath,
    IReadOnlyList<DirectoryLockServiceInfo> Services,
    IReadOnlyList<string> SamplePaths,
    int TotalLockedHandleCount,
    bool IsCritical,
    bool IsProtected,
    bool IsExplorer,
    bool CanTerminate,
    string? CannotTerminateReasonKey,
    DirectoryLockProcessKind Kind,
    string DetectionSource
);

internal sealed record ProcessTerminationResult(
    bool Succeeded,
    bool ExplorerRestarted = false,
    bool ServiceStopped = false,
    bool AlreadyExited = false,
    string? ErrorMessage = null
);

/// <summary>
///     Native AOT-safe directory/file lock detector and process terminator:
///     1. Primary pre-migration scan: <c>NtQuerySystemInformation(SystemExtendedHandleInformation)</c>
///        with <c>SeDebugPrivilege</c>, filtering File objects by <c>GetFileType == FILE_TYPE_DISK</c>
///        with per-handle timeout protection, matching normalized final paths against target directory
///        prefixes (catches open files, directory handles, and process working-directory locks).
///     2. Supplementary attribution: Windows Restart Manager (<c>rstrtmgr.dll</c>) for precise
///        in-migration file sharing-violation attribution, plus <c>QueryFullProcessImageNameW</c>
///        and SCM active-service mapping (<c>EnumServicesStatusExW</c>).
/// </summary>
internal static partial class FileLockDetector
{
    private const uint ProcessTerminate = 0x0001;
    private const uint ProcessDupHandle = 0x0040;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint DuplicateSameAccess = 0x00000002;
    private const uint FileTypeDisk = 0x0001;
    private const uint FileNameNormalized = 0x00000000;
    private const uint VolumeNameDos = 0x00000000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileShareAll = 0x00000007;
    private const uint OpenExisting = 3;

    private const int SystemExtendedHandleInformation = 64;
    private const int ProcessProtectionInformation = 61;
    private const int FileProcessIdsUsingFileInformation = 47;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusBufferOverflow = unchecked((int)0x80000005);

    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;

    private const uint ScManagerEnumerateService = 0x0004;
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceWin32 = 0x00000030;
    private const uint ServiceWin32ShareProcess = 0x00000020;
    private const uint ServiceActive = 0x00000001;
    private const uint ServiceAcceptStop = 0x00000001;

    private const int ErrorAccessDenied = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorDirNotEmpty = 145;
    private const int ErrorMoreData = 234;
    private const int ErrorUserMappedFile = 1224;

    private const int MaxLockedFilesForRm = 32;
    private const int MaxSamplePathsPerProcess = 5;
    private const int DefaultPerHandleTimeoutMs = 60;
    private const int DefaultTotalBudgetMs = 5000;
    private const int MaxHandleSnapshotBytes = 256 * 1024 * 1024;
    private const int MaxFallbackTreeEntries = 15_000;
    private const int MaxFallbackTreeBudgetMs = 1500;

    private static readonly HashSet<string> CriticalProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle",
        "System",
        "Registry",
        "MemCompression",
        "Secure System",
        "smss",
        "csrss",
        "wininit",
        "winlogon",
        "lsass",
        "lsaiso",
        "services",
        "fontdrvhost",
        "ntoskrnl",
        "dwm",
        "sihost",
    };

    private static readonly HashSet<string> CriticalServiceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "RpcSs",
        "RpcEptMapper",
        "DcomLaunch",
        "LSM",
        "SamSs",
        "PlugPlay",
        "Power",
        "BrokerInfrastructure",
        "SystemEventsBroker",
        "EventLog",
        "BFE",
        "mpssvc",
        "ProfSvc",
        "UserManager",
        "WinDefend",
        "SecurityHealthService",
        "WdNisSvc",
        "MDCoreSvc",
        "CryptSvc",
        "Schedule",
        "TrustedInstaller",
        "Winmgmt",
        "Netman",
        "nsi",
        "Dhcp",
        "Dnscache",
        "LanmanServer",
        "LanmanWorkstation",
        "Appinfo",
        "StateRepository",
    };

    private static int _debugPrivilegeAttempted;
    private static readonly Lock ServiceCacheLock = new();
    private static long _serviceCacheTick;
    private static List<(string Name, string DisplayName, string ExpandedImagePath)> _cachedServices = [];
    private const long ServiceCacheTtlMs = 15_000;

    /// <summary>
    ///     Primary pre-migration directory lock scan for one path.
    /// </summary>
    public static List<DirectoryLockProcess> DetectDirectoryLocks(
        string path,
        bool includeCurrentProcess = false,
        CancellationToken cancellationToken = default,
        int perHandleTimeoutMs = DefaultPerHandleTimeoutMs,
        int totalBudgetMs = DefaultTotalBudgetMs
    ) => string.IsNullOrWhiteSpace(path)
        ? []
        : DetectDirectoryLocks([path], includeCurrentProcess, cancellationToken, perHandleTimeoutMs, totalBudgetMs);

    /// <summary>
    ///     Primary pre-migration directory lock scan across one or more target directories in a single
    ///     system handle-table pass. Aggregates results per process with service mapping, safety
    ///     classification, and representative locked paths.
    /// </summary>
    public static List<DirectoryLockProcess> DetectDirectoryLocks(
        IReadOnlyList<string> paths,
        bool includeCurrentProcess = false,
        CancellationToken cancellationToken = default,
        int perHandleTimeoutMs = DefaultPerHandleTimeoutMs,
        int totalBudgetMs = DefaultTotalBudgetMs
    )
    {
        var prefixes = BuildNormalizedTargetPrefixes(paths);
        if (prefixes.Count == 0)
            return [];

        EnsureDebugPrivilege();

        var currentPid = Environment.ProcessId;
        var aggregated = new Dictionary<int, ProcessLockAccumulator>();
        var deadline = Environment.TickCount64 + Math.Max(500, totalBudgetMs);

        // 1. Primary: SystemExtendedHandleInformation prefix scan (catches files, dir handles, CWD locks).
        ScanSystemHandleTable(
            prefixes,
            aggregated,
            includeCurrentProcess,
            currentPid,
            Math.Clamp(perHandleTimeoutMs, 30, 2000),
            deadline,
            cancellationToken
        );

        // 2. Executable image path match (catches running executables inside the directory even if handle dup failed).
        DetectProcessesByExecutablePath(prefixes, aggregated, includeCurrentProcess, currentPid, cancellationToken);

        // 3. Direct kernel FileProcessIdsUsingFileInformation query on each target path (catches
        //    PPL / elevated / System locks on files, directories, and junctions without PROCESS_DUP_HANDLE).
        if (!cancellationToken.IsCancellationRequested)
        {
            foreach (var prefix in prefixes)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;
                CollectFileProcessIdsForPath(prefix, aggregated, includeCurrentProcess, currentPid, openReparsePoint: false);
                if (DirectoryJunction.Exists(prefix))
                    CollectFileProcessIdsForPath(prefix, aggregated, includeCurrentProcess, currentPid, openReparsePoint: true);
            }
        }

        // 4. If any target is a single file, also consult Restart Manager as a fast supplementary check.
        var directFiles = prefixes.Where(File.Exists).Take(MaxLockedFilesForRm).ToList();
        if (directFiles.Count > 0 && !cancellationToken.IsCancellationRequested)
        {
            var rmMatches = QueryRestartManagerForFiles(directFiles, includeCurrentProcess);
            foreach (var m in rmMatches)
            {
                var acc = GetOrCreateAccumulator(aggregated, m.ProcessId);
                acc.AddSource("RestartManager");
                if (!string.IsNullOrWhiteSpace(m.ApplicationName))
                    acc.HintDisplayName ??= m.ApplicationName;
                if (!string.IsNullOrWhiteSpace(m.ExecutablePath))
                    acc.ExecutablePath ??= m.ExecutablePath;
                if (!string.IsNullOrWhiteSpace(m.LockedSamplePath))
                    acc.AddPath(m.LockedSamplePath);
            }
        }

        // 5. Fallback for directories when handle-table duplication missed an inaccessible process
        //    (e.g. PPL antivirus such as MsMpEng.exe, System PID 4, or elevated process): walk subdirectories
        //    and files with a bounded NtQueryInformationFile(FileProcessIdsUsingFileInformation) pass.
        if (aggregated.Count == 0 && !cancellationToken.IsCancellationRequested)
        {
            var existingDirs = prefixes.Where(Directory.Exists).ToList();
            if (existingDirs.Count > 0)
            {
                var remainingMs = (int)Math.Clamp(deadline - Environment.TickCount64, 400, MaxFallbackTreeBudgetMs);
                var fallbackDeadline = Environment.TickCount64 + remainingMs;
                foreach (var dir in existingDirs)
                {
                    if (cancellationToken.IsCancellationRequested || Environment.TickCount64 >= fallbackDeadline)
                        break;
                    ScanDirectoryTreeWithFileProcessIds(
                        dir,
                        aggregated,
                        includeCurrentProcess,
                        currentPid,
                        fallbackDeadline,
                        cancellationToken
                    );
                }
            }
        }

        if (aggregated.Count == 0)
            return [];

        // 6. Map active Windows services by PID and classify every matched process.
        var servicesByPid = EnumerateActiveServicesByPid();
        var results = new List<DirectoryLockProcess>(aggregated.Count);
        foreach (var (pid, acc) in aggregated)
        {
            results.Add(BuildLockProcess(pid, acc, servicesByPid, currentPid));
        }

        return results
            .OrderByDescending(p => p.CanTerminate)
            .ThenBy(p => p.IsExplorer ? 1 : 0)
            .ThenBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.ProcessId)
            .ToList();
    }

    /// <summary>
    ///     Compatibility entry point used by <see cref="DiskPathGuard" /> and
    ///     <see cref="DirectoryJunctionRelocator" />.
    /// </summary>
    public static List<LockingProcessInfo> DetectLockingProcesses(
        string path,
        bool includeCurrentProcess = false,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(path))
            return [];

        var detailed = DetectDirectoryLocks(path, includeCurrentProcess, cancellationToken);
        return detailed
            .Select(p => new LockingProcessInfo(
                p.ProcessId,
                p.ProcessName,
                p.DisplayName,
                p.ExecutablePath,
                p.DetectionSource,
                p.SamplePaths.FirstOrDefault()
            ))
            .OrderBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.ProcessId)
            .ToList();
    }

    /// <summary>
    ///     Finds Windows services registered under <c>HKLM\SYSTEM\CurrentControlSet\Services</c>
    ///     whose executable image path points to or inside <paramref name="path" />.
    /// </summary>
    public static List<RegisteredServiceMatch> DetectRegisteredServices(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return [];

        string normalized;
        try
        {
            normalized = DirectoryJunction.NormalizeDisplayPath(path);
        }
        catch
        {
            return [];
        }

        var services = GetCachedServices();
        var matches = new List<RegisteredServiceMatch>();
        foreach (var svc in services)
        {
            if (IsPathSameOrDescendant(svc.ExpandedImagePath, normalized))
            {
                var running = false;
                try
                {
                    running = ServiceRuntime.IsRunning(svc.Name);
                }
                catch
                {
                    // Best effort.
                }

                matches.Add(new RegisteredServiceMatch(svc.Name, svc.DisplayName, svc.ExpandedImagePath, running));
            }
        }

        return matches;
    }

    /// <summary>Queries Restart Manager directly for a single locked file path.</summary>
    internal static List<LockingProcessInfo> QueryRestartManagerForFile(
        string filePath,
        bool includeCurrentProcess = false
    ) => string.IsNullOrWhiteSpace(filePath)
        ? []
        : QueryRestartManagerForFiles([filePath], includeCurrentProcess);

    /// <summary>Queries Restart Manager directly for a known set of file paths.</summary>
    internal static List<LockingProcessInfo> QueryRestartManagerForFiles(
        IReadOnlyList<string> filePaths,
        bool includeCurrentProcess = true
    )
    {
        var results = new Dictionary<int, LockingProcessInfo>();
        if (filePaths.Count > 0)
            QueryRestartManager(filePaths, results, includeCurrentProcess, Environment.ProcessId);
        return results.Values
            .OrderBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.ProcessId)
            .ToList();
    }

    /// <summary>Returns true when <paramref name="ex" /> indicates a file sharing, lock, or access-denied failure.</summary>
    internal static bool IsLikelyLockException(Exception ex)
    {
        var current = ex;
        for (var depth = 0; depth < 4 && current is not null; depth++, current = current.InnerException)
        {
            if (current is Win32Exception win32Ex
                && win32Ex.NativeErrorCode is ErrorSharingViolation or ErrorLockViolation or ErrorAccessDenied or ErrorDirNotEmpty or ErrorUserMappedFile)
                return true;

            var win32 = current.HResult & 0xFFFF;
            if (win32 is ErrorSharingViolation or ErrorLockViolation or ErrorAccessDenied or ErrorDirNotEmpty or ErrorUserMappedFile)
                return true;

            if (current is IOException or UnauthorizedAccessException)
                return true;
        }
        return false;
    }

    /// <summary>
    ///     Enriches a migration error message with precise locking-process attribution via Restart Manager
    ///     (for specific files), kernel <c>FileProcessIdsUsingFileInformation</c>, and handle-table prefix scan
    ///     (for directories, CWD locks, and child file locks) when the exception is a lock/sharing/access-denied failure.
    /// </summary>
    internal static string AppendFileLockAttribution(
        string baseMessage,
        string? fileOrDirPath,
        Exception ex,
        bool includeCurrentProcess = false
    ) => string.IsNullOrWhiteSpace(fileOrDirPath)
        ? CleanExtendedPathsInMessage(baseMessage)
        : AppendFileLockAttribution(baseMessage, [fileOrDirPath], ex, includeCurrentProcess);

    /// <summary>
    ///     Multi-path overload for operations such as <c>Directory.Move(src, dst)</c> where either the source,
    ///     junction anchor, or staging path may be locked.
    /// </summary>
    internal static string AppendFileLockAttribution(
        string baseMessage,
        IReadOnlyList<string?> fileOrDirPaths,
        Exception ex,
        bool includeCurrentProcess = false
    )
    {
        var cleanBase = CleanExtendedPathsInMessage(baseMessage);
        if (fileOrDirPaths.Count == 0 || !IsLikelyLockException(ex))
            return cleanBase;

        var template = Localizer.Get("DirectoryLockErrorAttribution");
        if (string.IsNullOrWhiteSpace(template) || template == "DirectoryLockErrorAttribution")
            template = "Locked by: {0}";

        var markerPrefix = template.Split("{0}", 2, StringSplitOptions.None)[0];
        if (!string.IsNullOrEmpty(markerPrefix)
            && cleanBase.Contains($"({markerPrefix}", StringComparison.OrdinalIgnoreCase))
            return cleanBase;

        try
        {
            var normalizedPaths = new List<string>(fileOrDirPaths.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in fileOrDirPaths)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                try
                {
                    var norm = DirectoryJunction.NormalizeDisplayPath(FastFileOperations.StripExtendedPrefix(raw));
                    if (seen.Add(norm))
                        normalizedPaths.Add(norm);
                }
                catch
                {
                    // Skip invalid candidate path.
                }
            }

            if (normalizedPaths.Count == 0)
                return cleanBase;

            var formattedProcesses = DescribeLockingProcessesForPaths(normalizedPaths, includeCurrentProcess);
            if (string.IsNullOrWhiteSpace(formattedProcesses))
                return cleanBase;

            return $"{cleanBase} ({string.Format(template, formattedProcesses)})";
        }
        catch
        {
            return cleanBase;
        }
    }

    private static string CleanExtendedPathsInMessage(string message) =>
        string.IsNullOrEmpty(message)
            ? message
            : message.Replace(@"\\?\UNC\", @"\\", StringComparison.Ordinal)
                     .Replace(@"\\?\", "", StringComparison.Ordinal);

    internal static string? DescribeLockingProcessesForPath(string normalizedPath, bool includeCurrentProcess = false) =>
        string.IsNullOrWhiteSpace(normalizedPath)
            ? null
            : DescribeLockingProcessesForPaths([normalizedPath], includeCurrentProcess);

    internal static string? DescribeLockingProcessesForPaths(
        IReadOnlyList<string> normalizedPaths,
        bool includeCurrentProcess = false
    )
    {
        if (normalizedPaths.Count == 0)
            return null;

        // Fast path for a single existing file: Restart Manager + direct FileProcessIdsUsingFileInformation,
        // falling back to full handle-table scan when needed.
        if (normalizedPaths.Count == 1 && File.Exists(normalizedPaths[0]))
        {
            var filePath = normalizedPaths[0];
            var singleAggregated = new Dictionary<int, ProcessLockAccumulator>();
            var currentPid = Environment.ProcessId;

            var rmLocks = QueryRestartManagerForFile(filePath, includeCurrentProcess);
            foreach (var m in rmLocks)
            {
                var acc = GetOrCreateAccumulator(singleAggregated, m.ProcessId);
                acc.AddSource("RestartManager");
                if (!string.IsNullOrWhiteSpace(m.ApplicationName))
                    acc.HintDisplayName ??= m.ApplicationName;
                if (!string.IsNullOrWhiteSpace(m.ExecutablePath))
                    acc.ExecutablePath ??= m.ExecutablePath;
                acc.AddPath(m.LockedSamplePath ?? filePath);
            }

            CollectFileProcessIdsForPath(filePath, singleAggregated, includeCurrentProcess, currentPid, openReparsePoint: false);

            if (singleAggregated.Count > 0)
            {
                var servicesByPid = EnumerateActiveServicesByPid();
                var resolved = singleAggregated
                    .Select(kvp => BuildLockProcess(kvp.Key, kvp.Value, servicesByPid, currentPid))
                    .OrderBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(p => p.ProcessId)
                    .ToList();
                return FormatDirectoryLockSummary(resolved, normalizedPaths);
            }

            // Fallback to handle scan if RM + FileProcessIds returned nothing.
            var handleLocks = DetectDirectoryLocks(filePath, includeCurrentProcess, totalBudgetMs: 3500);
            if (handleLocks.Count > 0)
                return FormatDirectoryLockSummary(handleLocks, normalizedPaths);
            return null;
        }

        var existingPaths = normalizedPaths
            .Where(p => Directory.Exists(p) || File.Exists(p) || DirectoryJunction.Exists(p))
            .ToList();
        if (existingPaths.Count == 0)
            return null;

        var dirLocks = DetectDirectoryLocks(existingPaths, includeCurrentProcess, totalBudgetMs: DefaultTotalBudgetMs);
        if (dirLocks.Count > 0)
            return FormatDirectoryLockSummary(dirLocks, existingPaths);

        return null;
    }

    private static string FormatDirectoryLockSummary(
        IReadOnlyList<DirectoryLockProcess> locks,
        IReadOnlyList<string>? targetRoots = null
    )
    {
        var items = locks.Take(5).Select(p => FormatSingleLockEntry(p, targetRoots));
        var joined = string.Join("; ", items);
        return locks.Count > 5 ? $"{joined} (+{locks.Count - 5})" : joined;
    }

    private static string FormatSingleLockEntry(DirectoryLockProcess proc, IReadOnlyList<string>? targetRoots)
    {
        var details = new List<string>(3);
        var hasDistinctDisplay = !string.IsNullOrWhiteSpace(proc.DisplayName)
            && !string.Equals(proc.DisplayName, proc.ProcessName, StringComparison.OrdinalIgnoreCase);

        if (hasDistinctDisplay)
            details.Add(proc.ProcessName);
        details.Add($"PID {proc.ProcessId}");

        if (proc.Services.Count > 0)
        {
            var svcNames = string.Join("/", proc.Services.Take(2).Select(s => s.ServiceName));
            if (proc.Services.Count > 2)
                svcNames += $"+{proc.Services.Count - 2}";
            details.Add($"svc: {svcNames}");
        }

        if (proc.SamplePaths.Count > 0)
        {
            var sample = FormatRepresentativeLockedPath(proc.SamplePaths[0], targetRoots);
            if (!string.IsNullOrEmpty(sample))
                details.Add(sample);
        }

        var header = hasDistinctDisplay ? proc.DisplayName : proc.ProcessName;
        return $"{header} ({string.Join(", ", details)})";
    }

    private static string FormatRepresentativeLockedPath(string lockedPath, IReadOnlyList<string>? targetRoots)
    {
        var cleaned = FastFileOperations.StripExtendedPrefix(lockedPath);
        if (string.IsNullOrWhiteSpace(cleaned))
            return "";

        if (targetRoots is not null)
        {
            foreach (var root in targetRoots)
            {
                if (string.IsNullOrWhiteSpace(root))
                    continue;
                if (cleaned.Equals(root, StringComparison.OrdinalIgnoreCase))
                {
                    var leaf = Path.GetFileName(cleaned);
                    return string.IsNullOrEmpty(leaf) ? cleaned : leaf;
                }
                var prefix = root.EndsWith('\\') ? root : root + "\\";
                if (cleaned.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var rel = cleaned[prefix.Length..];
                    return TruncateMiddlePath(rel, 64);
                }
            }
        }

        return TruncateMiddlePath(cleaned, 64);
    }

    private static string TruncateMiddlePath(string path, int maxLen)
    {
        if (path.Length <= maxLen)
            return path;
        var tailLen = Math.Max(16, maxLen - 2);
        return "…" + path[^tailLen..];
    }

    /// <summary>
    ///     Safely terminates a non-critical locking process, stops a stoppable Windows service via SCM
    ///     (to prevent immediate respawn), or terminates and restarts <c>explorer.exe</c>.
    /// </summary>
    public static Task<ProcessTerminationResult> TerminateLockingProcessAsync(
        DirectoryLockProcess target,
        CancellationToken cancellationToken = default
    ) => Task.Run(() => TerminateLockingProcessCore(target, cancellationToken), CancellationToken.None);

    private static ProcessTerminationResult TerminateLockingProcessCore(
        DirectoryLockProcess target,
        CancellationToken cancellationToken
    )
    {
        if (!target.CanTerminate || target.IsCritical || target.ProcessId <= 4 || target.ProcessId == Environment.ProcessId)
        {
            var reason = !string.IsNullOrWhiteSpace(target.CannotTerminateReasonKey)
                ? Localizer.Get(target.CannotTerminateReasonKey)
                : Localizer.Get("DirectoryLockReasonCritical");
            return new ProcessTerminationResult(false, ErrorMessage: reason);
        }

        // 1. Stoppable Windows service: stop cleanly through SCM first so recovery doesn't respawn it immediately.
        if (target.Kind == DirectoryLockProcessKind.StoppableService && target.Services.Count > 0)
        {
            var stoppedAll = true;
            string? lastError = null;
            foreach (var svc in target.Services)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var controller = new ServiceController(svc.ServiceName);
                    if (controller.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending))
                    {
                        if (!controller.CanStop)
                        {
                            stoppedAll = false;
                            lastError = string.Format(Localizer.Get("DirectoryLockServiceStopFailed"), svc.ServiceName);
                            continue;
                        }
                        controller.Stop();
                    }
                    controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(6));
                }
                catch (Exception ex)
                {
                    stoppedAll = false;
                    lastError = $"{svc.ServiceName}: {ex.Message}";
                }
            }

            if (stoppedAll)
            {
                WaitForProcessExitBestEffort(target.ProcessId, 2000);
                return new ProcessTerminationResult(true, ServiceStopped: true);
            }

            return new ProcessTerminationResult(
                false,
                ErrorMessage: lastError ?? Localizer.Get("DirectoryLockTerminateFailedGeneric")
            );
        }

        // 2. Normal process or explorer.exe
        try
        {
            using var proc = Process.GetProcessById(target.ProcessId);

            // Guard against PID reuse between scan and kill.
            var liveName = SafeProcessName(proc, TryGetProcessImagePath(target.ProcessId));
            if (!string.IsNullOrWhiteSpace(target.ProcessName)
                && !string.Equals(liveName, target.ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                return new ProcessTerminationResult(true, AlreadyExited: true);
            }

            // Re-check OS critical flag right before terminating.
            if (IsOsProcessCritical(target.ProcessId))
            {
                return new ProcessTerminationResult(false, ErrorMessage: Localizer.Get("DirectoryLockReasonCritical"));
            }

            proc.Kill(entireProcessTree: false);
            proc.WaitForExit(3500);
        }
        catch (ArgumentException)
        {
            // Process already exited.
            return new ProcessTerminationResult(true, AlreadyExited: true);
        }
        catch (Win32Exception ex)
        {
            var msg = ex.NativeErrorCode == ErrorAccessDenied
                ? Localizer.Get("DirectoryLockTerminateAccessDenied")
                : ex.Message;
            return new ProcessTerminationResult(false, ErrorMessage: msg);
        }
        catch (InvalidOperationException)
        {
            return new ProcessTerminationResult(true, AlreadyExited: true);
        }
        catch (Exception ex)
        {
            return new ProcessTerminationResult(false, ErrorMessage: ex.Message);
        }

        if (target.IsExplorer)
        {
            var restarted = EnsureExplorerRestarted(cancellationToken);
            return new ProcessTerminationResult(true, ExplorerRestarted: restarted);
        }

        return new ProcessTerminationResult(true);
    }

    private static void WaitForProcessExitBestEffort(int pid, int timeoutMs)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.WaitForExit(timeoutMs);
        }
        catch
        {
            // Already exited or inaccessible.
        }
    }

    private static bool EnsureExplorerRestarted(CancellationToken cancellationToken)
    {
        // Windows Winlogon (AutoRestartShell) often restarts explorer.exe automatically within ~500-1000ms.
        for (var i = 0; i < 8; i++)
        {
            if (cancellationToken.IsCancellationRequested)
                break;
            Thread.Sleep(150);
            if (IsAnyExplorerRunning())
                return true;
        }

        try
        {
            var explorerExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!File.Exists(explorerExe))
                return false;

            using var started = Process.Start(new ProcessStartInfo
            {
                FileName = explorerExe,
                WorkingDirectory = Environment.SystemDirectory,
                UseShellExecute = false,
            });
            Thread.Sleep(350);
            return started is not null || IsAnyExplorerRunning();
        }
        catch
        {
            return false;
        }
    }

    private static bool IsAnyExplorerRunning()
    {
        var procs = Process.GetProcessesByName("explorer");
        try
        {
            return procs.Length > 0;
        }
        finally
        {
            foreach (var p in procs)
            {
                try { p.Dispose(); }
                catch { }
            }
        }
    }

    // ==================== Primary Handle Table Prefix Scanner ====================

    private static List<string> BuildNormalizedTargetPrefixes(IReadOnlyList<string> rawPaths)
    {
        var prefixes = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddNormalized(string? p)
        {
            if (string.IsNullOrWhiteSpace(p))
                return;
            try
            {
                var norm = DirectoryJunction.NormalizeDisplayPath(FastFileOperations.StripExtendedPrefix(p));
                if (seen.Add(norm))
                    prefixes.Add(norm);
            }
            catch
            {
                // Ignore invalid path.
            }
        }

        foreach (var raw in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            AddNormalized(raw);

            // Also resolve final DOS path (handles junctions / 8.3 short names / parent symlinks).
            try
            {
                var resolved = TryResolveFinalPath(raw);
                if (!string.IsNullOrWhiteSpace(resolved))
                    AddNormalized(resolved);
            }
            catch
            {
                // Best effort.
            }
        }

        return prefixes;
    }

    private static unsafe string? TryResolveFinalPath(string path)
    {
        var extPath = FastFileOperations.ToExtendedPath(path);
        using var handle = CreateFileW(
            extPath,
            0,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics,
            IntPtr.Zero
        );
        if (handle.IsInvalid)
            return null;

        return TryGetFinalPathFromHandle(handle.DangerousGetHandle());
    }

    private static unsafe void ScanSystemHandleTable(
        IReadOnlyList<string> targetPrefixes,
        Dictionary<int, ProcessLockAccumulator> aggregated,
        bool includeCurrentProcess,
        int currentPid,
        int perHandleTimeoutMs,
        long deadlineTick,
        CancellationToken cancellationToken
    )
    {
        // Open a probe directory handle in our own process so we can identify the exact
        // kernel ObjectTypeIndex for "File" objects directly from the snapshot.
        using var probeHandle = CreateFileW(
            Environment.SystemDirectory,
            0,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics,
            IntPtr.Zero
        );
        var probeHandleRaw = probeHandle.IsInvalid ? UIntPtr.Zero : (UIntPtr)(ulong)probeHandle.DangerousGetHandle();

        var buffer = QueryExtendedHandleSnapshot(out var entryCount);
        if (buffer == IntPtr.Zero || entryCount == 0)
            return;

        Dictionary<int, List<UIntPtr>> handlesByPid;
        try
        {
            var entries = (SystemHandleTableEntryInfoEx*)((byte*)buffer + sizeof(SystemHandleInformationExHeader));

            // Determine kernel File ObjectTypeIndex via our probe handle.
            ushort fileTypeIndex = 0;
            var foundFileTypeIndex = false;
            if (probeHandleRaw != UIntPtr.Zero)
            {
                var curPidPtr = (UIntPtr)(uint)currentPid;
                for (nuint i = 0; i < entryCount; i++)
                {
                    if (entries[i].UniqueProcessId == curPidPtr && entries[i].HandleValue == probeHandleRaw)
                    {
                        fileTypeIndex = entries[i].ObjectTypeIndex;
                        foundFileTypeIndex = true;
                        break;
                    }
                }
            }

            // Close probe handle now that we have the snapshot.
            probeHandle.Dispose();

            if (!foundFileTypeIndex)
                return;

            // Group File handles by PID, deduplicating identical kernel FILE_OBJECT pointers per PID.
            handlesByPid = new Dictionary<int, List<UIntPtr>>(256);
            var seenObjectsByPid = new Dictionary<int, HashSet<nint>>(256);

            for (nuint i = 0; i < entryCount; i++)
            {
                if (entries[i].ObjectTypeIndex != fileTypeIndex)
                    continue;

                var pidU = entries[i].UniqueProcessId;
                if (pidU == UIntPtr.Zero || pidU > (UIntPtr)int.MaxValue)
                    continue;

                var pid = (int)pidU;
                if (pid == currentPid)
                {
                    if (!includeCurrentProcess)
                        continue;
                    if (entries[i].HandleValue == probeHandleRaw)
                        continue;
                }

                if (!handlesByPid.TryGetValue(pid, out var list))
                {
                    list = new List<UIntPtr>(16);
                    handlesByPid[pid] = list;
                    seenObjectsByPid[pid] = new HashSet<nint>();
                }

                var objPtr = entries[i].Object;
                if (objPtr != IntPtr.Zero && !seenObjectsByPid[pid].Add(objPtr))
                    continue;

                list.Add(entries[i].HandleValue);
            }
        }
        finally
        {
            NativeMemory.Free((void*)buffer);
        }

        if (handlesByPid.Count == 0)
            return;

        var currentProcessHandle = GetCurrentProcess();
        var workerCount = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

        Parallel.ForEach(
            handlesByPid,
            new ParallelOptions { MaxDegreeOfParallelism = workerCount },
            () => new TimeoutProtectedHandleResolver(perHandleTimeoutMs),
            (entry, loopState, resolver) =>
            {
                if (cancellationToken.IsCancellationRequested || Environment.TickCount64 >= deadlineTick)
                {
                    loopState.Stop();
                    return resolver;
                }

                var pid = entry.Key;
                var rawHandles = entry.Value;

                if (pid == currentPid)
                {
                    // Current process: inspect handles directly without OpenProcess/DuplicateHandle.
                    resolver.ResolveHandles(
                        rawHandles,
                        ownsHandles: false,
                        targetPrefixes,
                        matchedPath =>
                        {
                            lock (aggregated)
                            {
                                var acc = GetOrCreateAccumulator(aggregated, pid);
                                acc.AddSource("HandleTable");
                                acc.AddPath(matchedPath);
                            }
                        },
                        deadlineTick,
                        cancellationToken
                    );
                    return resolver;
                }

                using var procHandle = OpenProcess(ProcessDupHandle, false, (uint)pid);
                if (procHandle.IsInvalid)
                    return resolver;

                var duplicated = new List<UIntPtr>(rawHandles.Count);
                foreach (var h in rawHandles)
                {
                    if (DuplicateHandle(
                        procHandle.DangerousGetHandle(),
                        (IntPtr)(nuint)h,
                        currentProcessHandle,
                        out var dupHandle,
                        0,
                        false,
                        DuplicateSameAccess))
                    {
                        if (dupHandle != IntPtr.Zero && dupHandle != new IntPtr(-1))
                            duplicated.Add((UIntPtr)(ulong)dupHandle);
                    }
                }

                if (duplicated.Count == 0)
                    return resolver;

                resolver.ResolveHandles(
                    duplicated,
                    ownsHandles: true,
                    targetPrefixes,
                    matchedPath =>
                    {
                        lock (aggregated)
                        {
                            var acc = GetOrCreateAccumulator(aggregated, pid);
                            acc.AddSource("HandleTable");
                            acc.AddPath(matchedPath);
                        }
                    },
                    deadlineTick,
                    cancellationToken
                );
                return resolver;
            },
            resolver => resolver.Dispose()
        );
    }

    private static unsafe void CollectFileProcessIdsForPath(
        string normalizedPath,
        Dictionary<int, ProcessLockAccumulator> aggregated,
        bool includeCurrentProcess,
        int currentPid,
        bool openReparsePoint
    )
    {
        var extPath = FastFileOperations.ToExtendedPath(normalizedPath);
        var flags = FileFlagBackupSemantics | (openReparsePoint ? FileFlagOpenReparsePoint : 0u);
        using var handle = CreateFileW(
            extPath,
            FileReadAttributes,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            flags,
            IntPtr.Zero
        );
        if (handle.IsInvalid)
            return;

        // Fast stack buffer covers ~60 concurrent PIDs without heap allocation.
        byte* stackBuf = stackalloc byte[512];
        var status = NtQueryInformationFile(
            handle,
            out _,
            stackBuf,
            512,
            FileProcessIdsUsingFileInformation
        );
        if (status == 0)
        {
            ParseFileProcessIdsBuffer(stackBuf, 512, normalizedPath, aggregated, includeCurrentProcess, currentPid);
            return;
        }

        if (status is not (StatusInfoLengthMismatch or StatusBufferOverflow))
            return;

        for (var bufSize = 4096; bufSize <= 65536; bufSize *= 4)
        {
            var heapBuf = NativeMemory.Alloc((nuint)bufSize);
            try
            {
                status = NtQueryInformationFile(
                    handle,
                    out _,
                    heapBuf,
                    (uint)bufSize,
                    FileProcessIdsUsingFileInformation
                );
                if (status == 0)
                {
                    ParseFileProcessIdsBuffer((byte*)heapBuf, bufSize, normalizedPath, aggregated, includeCurrentProcess, currentPid);
                    return;
                }
                if (status is not (StatusInfoLengthMismatch or StatusBufferOverflow))
                    return;
            }
            finally
            {
                NativeMemory.Free(heapBuf);
            }
        }
    }

    private static unsafe void ParseFileProcessIdsBuffer(
        byte* buffer,
        int bufferSize,
        string lockedPath,
        Dictionary<int, ProcessLockAccumulator> aggregated,
        bool includeCurrentProcess,
        int currentPid
    )
    {
        if (bufferSize < sizeof(UIntPtr))
            return;

        var count = *(uint*)buffer;
        if (count == 0)
            return;

        var maxSlots = (uint)((bufferSize - sizeof(UIntPtr)) / sizeof(UIntPtr));
        if (count > maxSlots)
            count = maxSlots;

        var pidSlots = (UIntPtr*)(buffer + sizeof(UIntPtr));
        for (uint i = 0; i < count; i++)
        {
            var pidU = pidSlots[i];
            if (pidU == UIntPtr.Zero || pidU > (UIntPtr)int.MaxValue)
                continue;
            var pid = (int)pidU;
            if (!includeCurrentProcess && pid == currentPid)
                continue;

            var acc = GetOrCreateAccumulator(aggregated, pid);
            acc.AddSource("FileProcessIds");
            acc.AddPath(lockedPath);
        }
    }

    /// <summary>
    ///     Bounded breadth-first fallback that queries <c>NtQueryInformationFile(FileProcessIdsUsingFileInformation)</c>
    ///     on subdirectories first (for CWD / Explorer / directory locks) and then files. Works even for PPL
    ///     (e.g. MsMpEng.exe), elevated, and System processes where <c>OpenProcess(PROCESS_DUP_HANDLE)</c> is denied.
    /// </summary>
    private static void ScanDirectoryTreeWithFileProcessIds(
        string rootDir,
        Dictionary<int, ProcessLockAccumulator> aggregated,
        bool includeCurrentProcess,
        int currentPid,
        long deadlineTick,
        CancellationToken cancellationToken
    )
    {
        var enumOptions = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };

        var dirQueue = new Queue<string>();
        var filesToInspect = new List<string>(256);
        dirQueue.Enqueue(rootDir);
        var checkedCount = 0;

        // Pass 1: BFS subdirectories first (typically far fewer than files; catches CWD & folder handles fast).
        while (dirQueue.Count > 0
            && checkedCount < MaxFallbackTreeEntries
            && !cancellationToken.IsCancellationRequested
            && Environment.TickCount64 < deadlineTick)
        {
            var dir = dirQueue.Dequeue();
            try
            {
                foreach (var subDir in Directory.EnumerateDirectories(dir, "*", enumOptions))
                {
                    if (cancellationToken.IsCancellationRequested || Environment.TickCount64 >= deadlineTick)
                        return;
                    checkedCount++;
                    CollectFileProcessIdsForPath(subDir, aggregated, includeCurrentProcess, currentPid, openReparsePoint: false);
                    dirQueue.Enqueue(subDir);
                    if (checkedCount >= MaxFallbackTreeEntries)
                        break;
                }

                if (filesToInspect.Count < MaxFallbackTreeEntries)
                {
                    foreach (var file in Directory.EnumerateFiles(dir, "*", enumOptions))
                    {
                        filesToInspect.Add(file);
                        if (filesToInspect.Count >= MaxFallbackTreeEntries)
                            break;
                    }
                }
            }
            catch
            {
                // Best effort; ignore transient/inaccessible subdirectories.
            }
        }

        // Pass 2: Inspect files if subdirectories alone did not reveal a locking process.
        if (aggregated.Count > 0)
            return;

        foreach (var file in filesToInspect)
        {
            if (cancellationToken.IsCancellationRequested || Environment.TickCount64 >= deadlineTick)
                return;
            CollectFileProcessIdsForPath(file, aggregated, includeCurrentProcess, currentPid, openReparsePoint: false);
            if (aggregated.Count >= 5)
                return;
        }
    }

    private static unsafe IntPtr QueryExtendedHandleSnapshot(out nuint entryCount)
    {
        entryCount = 0;
        var bufferSize = 2 * 1024 * 1024; // 2 MiB initial buffer

        for (var attempt = 0; attempt < 10; attempt++)
        {
            var ptr = NativeMemory.Alloc((nuint)bufferSize);
            try
            {
                var status = NtQuerySystemInformation(
                    SystemExtendedHandleInformation,
                    (IntPtr)ptr,
                    (uint)bufferSize,
                    out var returnLength
                );

                if (status == 0)
                {
                    var header = (SystemHandleInformationExHeader*)ptr;
                    var count = header->NumberOfHandles;
                    var maxPossible = (nuint)(bufferSize - sizeof(SystemHandleInformationExHeader))
                        / (nuint)sizeof(SystemHandleTableEntryInfoEx);
                    entryCount = count <= maxPossible ? count : maxPossible;
                    return (IntPtr)ptr;
                }

                NativeMemory.Free(ptr);
                ptr = null;

                if (status != StatusInfoLengthMismatch)
                    return IntPtr.Zero;

                var needed = returnLength > 0 ? (long)returnLength + (1024 * 1024) : (long)bufferSize * 2;
                if (needed > MaxHandleSnapshotBytes)
                    return IntPtr.Zero;
                bufferSize = (int)Math.Max(needed, bufferSize * 2L);
            }
            catch
            {
                if (ptr != null)
                    NativeMemory.Free(ptr);
                return IntPtr.Zero;
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>
    ///     Reusable single background worker that resolves <c>GetFileType == FILE_TYPE_DISK</c> and
    ///     <c>GetFinalPathNameByHandleW</c> at native speed with zero per-handle context switches,
    ///     while guaranteeing that any individual hung handle is abandoned after <c>perHandleTimeoutMs</c>
    ///     without deadlocking the scan.
    /// </summary>
    private sealed class TimeoutProtectedHandleResolver(int perHandleTimeoutMs) : IDisposable
    {
        private readonly int _perHandleTimeoutMs = perHandleTimeoutMs;
        private WorkerSlot? _worker;

        public void ResolveHandles(
            IReadOnlyList<UIntPtr> handles,
            bool ownsHandles,
            IReadOnlyList<string> targetPrefixes,
            Action<string> onMatch,
            long deadlineTick,
            CancellationToken cancellationToken
        )
        {
            var nextIndexBox = new int[1];
            nextIndexBox[0] = -1;

            while (Volatile.Read(ref nextIndexBox[0]) + 1 < handles.Count
                && !cancellationToken.IsCancellationRequested
                && Environment.TickCount64 < deadlineTick)
            {
                var worker = _worker ??= new WorkerSlot();
                var job = new BatchJob(handles, nextIndexBox, ownsHandles, targetPrefixes, onMatch);
                worker.StartJob(job);

                var abandoned = false;
                while (!job.DoneEvent.Wait(10))
                {
                    if (cancellationToken.IsCancellationRequested || Environment.TickCount64 >= deadlineTick)
                    {
                        // Abandon worker so we don't block cancellation; drain unclaimed handles atomically.
                        job.AbortFlag = 1;
                        _worker = null;
                        DrainUnclaimedHandles(handles, nextIndexBox, ownsHandles);
                        return;
                    }

                    var elapsedSinceBeat = Environment.TickCount64 - Volatile.Read(ref job.LastBeatTick);
                    if (elapsedSinceBeat >= _perHandleTimeoutMs)
                    {
                        // This specific handle is blocked in kernel mode (e.g. hung pipe/driver).
                        // Abandon the stuck thread and let a fresh worker continue from the next unclaimed index.
                        job.AbortFlag = 1;
                        _worker = null;
                        abandoned = true;
                        break;
                    }
                }

                if (!abandoned)
                    return;
            }

            DrainUnclaimedHandles(handles, nextIndexBox, ownsHandles);
        }

        private static void DrainUnclaimedHandles(IReadOnlyList<UIntPtr> handles, int[] nextIndexBox, bool ownsHandles)
        {
            if (!ownsHandles)
                return;
            while (true)
            {
                var idx = Interlocked.Increment(ref nextIndexBox[0]);
                if (idx >= handles.Count)
                    return;
                var h = (IntPtr)(nuint)handles[idx];
                if (h != IntPtr.Zero && h != new IntPtr(-1))
                    CloseHandle(h);
            }
        }

        public void Dispose()
        {
            _worker?.Shutdown();
            _worker = null;
        }

        private sealed class BatchJob(
            IReadOnlyList<UIntPtr> handles,
            int[] nextIndexBox,
            bool ownsHandles,
            IReadOnlyList<string> targetPrefixes,
            Action<string> onMatch
        )
        {
            public readonly IReadOnlyList<UIntPtr> Handles = handles;
            private readonly int[] _nextIndexBox = nextIndexBox;
            public readonly bool OwnsHandles = ownsHandles;
            public readonly IReadOnlyList<string> TargetPrefixes = targetPrefixes;
            public readonly Action<string> OnMatch = onMatch;
            public readonly ManualResetEventSlim DoneEvent = new(false);
            public long LastBeatTick = Environment.TickCount64;
            public volatile int AbortFlag;

            public int ClaimNextIndex() => Interlocked.Increment(ref _nextIndexBox[0]);
        }

        private sealed class WorkerSlot
        {
            private readonly AutoResetEvent _workAvailable = new(false);
            private readonly Thread _thread;
            private volatile BatchJob? _currentJob;
            private volatile bool _shutdown;

            public WorkerSlot()
            {
                _thread = new Thread(RunLoop)
                {
                    IsBackground = true,
                    Name = "HandlePathResolver",
                };
                _thread.Start();
            }

            public void StartJob(BatchJob job)
            {
                _currentJob = job;
                _workAvailable.Set();
            }

            public void Shutdown()
            {
                _shutdown = true;
                _workAvailable.Set();
            }

            private void RunLoop()
            {
                var pathBuffer = new ushort[1024];
                while (true)
                {
                    _workAvailable.WaitOne();
                    if (_shutdown)
                        return;

                    var job = _currentJob;
                    _currentJob = null;
                    if (job is null)
                        continue;

                    try
                    {
                        var handles = job.Handles;
                        while (job.AbortFlag == 0)
                        {
                            var i = job.ClaimNextIndex();
                            if (i >= handles.Count)
                                break;

                            Volatile.Write(ref job.LastBeatTick, Environment.TickCount64);

                            var h = (IntPtr)(nuint)handles[i];
                            try
                            {
                                // Filter strictly to disk files/directories; skips pipes, consoles, sockets.
                                if (GetFileType(h) != FileTypeDisk)
                                    continue;

                                var finalPath = TryGetFinalPathFromHandle(h, ref pathBuffer);
                                if (string.IsNullOrEmpty(finalPath))
                                    continue;

                                var stripped = FastFileOperations.StripExtendedPrefix(finalPath);
                                if (stripped.Length == 0)
                                    continue;

                                var normalized = stripped.Length > 3
                                    ? stripped.TrimEnd('\\', '/')
                                    : stripped;

                                if (job.AbortFlag != 0)
                                    return;

                                for (var p = 0; p < job.TargetPrefixes.Count; p++)
                                {
                                    if (IsPathSameOrDescendant(normalized, job.TargetPrefixes[p]))
                                    {
                                        job.OnMatch(normalized);
                                        break;
                                    }
                                }
                            }
                            finally
                            {
                                if (job.OwnsHandles && h != IntPtr.Zero && h != new IntPtr(-1))
                                    CloseHandle(h);
                            }
                        }
                    }
                    finally
                    {
                        job.DoneEvent.Set();
                    }
                }
            }
        }
    }

    private static unsafe string? TryGetFinalPathFromHandle(IntPtr handle)
    {
        var buf = new ushort[1024];
        return TryGetFinalPathFromHandle(handle, ref buf);
    }

    private static unsafe string? TryGetFinalPathFromHandle(IntPtr handle, ref ushort[] buffer)
    {
        fixed (ushort* ptr = buffer)
        {
            var len = GetFinalPathNameByHandleW(handle, ptr, (uint)buffer.Length, FileNameNormalized | VolumeNameDos);
            if (len == 0)
                return null;
            if (len < buffer.Length)
                return new string((char*)ptr, 0, (int)len);

            if (len > 32768)
                return null;

            buffer = new ushort[len + 16];
        }

        fixed (ushort* ptr = buffer)
        {
            var len = GetFinalPathNameByHandleW(handle, ptr, (uint)buffer.Length, FileNameNormalized | VolumeNameDos);
            if (len == 0 || len >= buffer.Length)
                return null;
            return new string((char*)ptr, 0, (int)len);
        }
    }

    // ==================== Process Aggregation, Services & Safety Classification ====================

    private sealed class ProcessLockAccumulator
    {
        private readonly List<string> _samplePaths = [];
        private readonly HashSet<string> _seenPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _sources = new(StringComparer.OrdinalIgnoreCase);

        public string? ExecutablePath { get; set; }
        public string? HintDisplayName { get; set; }
        public int TotalCount { get; private set; }
        public IReadOnlyList<string> SamplePaths => _samplePaths;
        public string CombinedSource => _sources.Count == 0 ? "HandleTable" : string.Join("+", _sources);

        public void AddSource(string source) => _sources.Add(source);

        public void AddPath(string path)
        {
            TotalCount++;
            if (_seenPaths.Add(path) && _samplePaths.Count < MaxSamplePathsPerProcess)
                _samplePaths.Add(path);
        }
    }

    private static ProcessLockAccumulator GetOrCreateAccumulator(
        Dictionary<int, ProcessLockAccumulator> map,
        int pid
    )
    {
        if (!map.TryGetValue(pid, out var acc))
        {
            acc = new ProcessLockAccumulator();
            map[pid] = acc;
        }
        return acc;
    }

    private static DirectoryLockProcess BuildLockProcess(
        int pid,
        ProcessLockAccumulator acc,
        Dictionary<int, List<DirectoryLockServiceInfo>> servicesByPid,
        int currentPid
    )
    {
        var exePath = acc.ExecutablePath ?? TryGetProcessImagePath(pid);
        var procName = TryGetProcessName(pid, exePath, acc.HintDisplayName ?? "");
        var services = servicesByPid.TryGetValue(pid, out var svcList)
            ? (IReadOnlyList<DirectoryLockServiceInfo>)svcList
            : [];

        var displayName = ResolveFriendlyDisplayName(procName, exePath, acc.HintDisplayName, services);

        var isSelf = pid == currentPid;
        var isCriticalName = pid <= 4 || CriticalProcessNames.Contains(procName);
        var isOsCritical = !isSelf && pid > 4 && IsOsProcessCritical(pid);
        var isProtected = !isSelf && pid > 4 && IsProcessProtected(pid);
        var canOpenTerminate = !isSelf && pid > 4 && CanOpenProcessForTerminate(pid);
        var isExplorer = string.Equals(procName, "explorer", StringComparison.OrdinalIgnoreCase);

        var isCritical = isCriticalName || isOsCritical;
        var hasCriticalService = services.Any(s => CriticalServiceNames.Contains(s.ServiceName));
        var isSvchost = string.Equals(procName, "svchost", StringComparison.OrdinalIgnoreCase);
        var allServicesStoppable = services.Count > 0 && services.All(s => s.AcceptsStop) && !hasCriticalService;

        bool canTerminate;
        string? cannotReasonKey = null;
        DirectoryLockProcessKind kind;

        if (isSelf)
        {
            canTerminate = false;
            cannotReasonKey = "DirectoryLockReasonCurrentProcess";
            kind = DirectoryLockProcessKind.ProtectedProcess;
        }
        else if (isCritical)
        {
            canTerminate = false;
            cannotReasonKey = "DirectoryLockReasonCritical";
            kind = DirectoryLockProcessKind.CriticalSystem;
        }
        else if (services.Count > 0)
        {
            if (hasCriticalService || (isSvchost && services.Count > 1) || !allServicesStoppable)
            {
                canTerminate = false;
                cannotReasonKey = hasCriticalService
                    ? "DirectoryLockReasonCriticalService"
                    : "DirectoryLockReasonUnstoppableService";
                kind = DirectoryLockProcessKind.CriticalService;
            }
            else
            {
                canTerminate = true;
                kind = DirectoryLockProcessKind.StoppableService;
            }
        }
        else if (isProtected || !canOpenTerminate)
        {
            isProtected = true;
            canTerminate = false;
            cannotReasonKey = "DirectoryLockReasonProtected";
            kind = DirectoryLockProcessKind.ProtectedProcess;
        }
        else if (isExplorer)
        {
            canTerminate = true;
            kind = DirectoryLockProcessKind.Explorer;
        }
        else
        {
            canTerminate = true;
            kind = DirectoryLockProcessKind.Normal;
        }

        return new DirectoryLockProcess(
            ProcessId: pid,
            ProcessName: procName,
            DisplayName: displayName,
            ExecutablePath: exePath,
            Services: services,
            SamplePaths: acc.SamplePaths.ToList(),
            TotalLockedHandleCount: Math.Max(acc.TotalCount, acc.SamplePaths.Count),
            IsCritical: isCritical,
            IsProtected: isProtected,
            IsExplorer: isExplorer,
            CanTerminate: canTerminate,
            CannotTerminateReasonKey: cannotReasonKey,
            Kind: kind,
            DetectionSource: acc.CombinedSource
        );
    }

    private static string ResolveFriendlyDisplayName(
        string procName,
        string? exePath,
        string? hintDisplayName,
        IReadOnlyList<DirectoryLockServiceInfo> services
    )
    {
        if (services.Count == 1 && !string.IsNullOrWhiteSpace(services[0].DisplayName))
            return services[0].DisplayName;

        if (!string.IsNullOrWhiteSpace(hintDisplayName))
            return hintDisplayName;

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrWhiteSpace(info.FileDescription))
                    return info.FileDescription.Trim();
            }
            catch
            {
                // Ignore unreadable version resource.
            }
        }

        return procName;
    }

    private static bool IsOsProcessCritical(int pid)
    {
        try
        {
            using var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
            if (handle.IsInvalid)
                return false;
            return IsProcessCritical(handle, out var isCritical) && isCritical;
        }
        catch
        {
            return false;
        }
    }

    private static unsafe bool IsProcessProtected(int pid)
    {
        try
        {
            using var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
            if (handle.IsInvalid)
                return false;
            byte protection = 0;
            var status = NtQueryInformationProcess(
                handle.DangerousGetHandle(),
                ProcessProtectionInformation,
                &protection,
                1,
                out _
            );
            // PS_PROTECTION.Type occupies low 3 bits; 0 = PsProtectedTypeNone.
            return status == 0 && (protection & 0x07) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool CanOpenProcessForTerminate(int pid)
    {
        try
        {
            using var handle = OpenProcess(ProcessTerminate, false, (uint)pid);
            return !handle.IsInvalid;
        }
        catch
        {
            return false;
        }
    }

    private static unsafe Dictionary<int, List<DirectoryLockServiceInfo>> EnumerateActiveServicesByPid()
    {
        var map = new Dictionary<int, List<DirectoryLockServiceInfo>>();
        var scm = OpenSCManagerW(null, null, ScManagerConnect | ScManagerEnumerateService);
        if (scm == IntPtr.Zero)
            return map;

        try
        {
            uint bytesNeeded = 0;
            uint servicesReturned = 0;
            uint resumeHandle = 0;

            EnumServicesStatusExW(
                scm,
                0, // SC_ENUM_PROCESS_INFO
                ServiceWin32,
                ServiceActive,
                IntPtr.Zero,
                0,
                out bytesNeeded,
                out servicesReturned,
                ref resumeHandle,
                null
            );

            if (bytesNeeded == 0)
                return map;

            var bufSize = bytesNeeded + 4096;
            var buffer = NativeMemory.Alloc(bufSize);
            try
            {
                resumeHandle = 0;
                if (!EnumServicesStatusExW(
                    scm,
                    0,
                    ServiceWin32,
                    ServiceActive,
                    (IntPtr)buffer,
                    bufSize,
                    out _,
                    out servicesReturned,
                    ref resumeHandle,
                    null))
                {
                    return map;
                }

                var entries = (EnumServiceStatusProcess*)buffer;
                for (uint i = 0; i < servicesReturned; i++)
                {
                    var pid = (int)entries[i].ServiceStatusProcess.dwProcessId;
                    if (pid <= 0)
                        continue;

                    var svcName = Marshal.PtrToStringUni(entries[i].lpServiceName) ?? "";
                    var dispName = Marshal.PtrToStringUni(entries[i].lpDisplayName) ?? svcName;
                    if (string.IsNullOrWhiteSpace(svcName))
                        continue;

                    var acceptsStop = (entries[i].ServiceStatusProcess.dwControlsAccepted & ServiceAcceptStop) != 0;
                    var isShared = (entries[i].ServiceStatusProcess.dwServiceType & ServiceWin32ShareProcess) != 0;

                    if (!map.TryGetValue(pid, out var list))
                    {
                        list = [];
                        map[pid] = list;
                    }

                    list.Add(new DirectoryLockServiceInfo(svcName, dispName, acceptsStop, isShared));
                }
            }
            finally
            {
                NativeMemory.Free(buffer);
            }
        }
        catch
        {
            // Best effort.
        }
        finally
        {
            CloseServiceHandle(scm);
        }

        return map;
    }

    private static void DetectProcessesByExecutablePath(
        IReadOnlyList<string> targetPrefixes,
        Dictionary<int, ProcessLockAccumulator> aggregated,
        bool includeCurrentProcess,
        int currentPid,
        CancellationToken cancellationToken
    )
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return;
        }

        try
        {
            foreach (var proc in processes)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;

                var pid = proc.Id;
                if (pid <= 4 || (!includeCurrentProcess && pid == currentPid))
                    continue;

                var exePath = TryGetProcessImagePath(pid);
                if (string.IsNullOrEmpty(exePath))
                    continue;

                for (var i = 0; i < targetPrefixes.Count; i++)
                {
                    if (IsPathSameOrDescendant(exePath, targetPrefixes[i]))
                    {
                        var acc = GetOrCreateAccumulator(aggregated, pid);
                        acc.AddSource("ProcessImage");
                        acc.ExecutablePath ??= exePath;
                        acc.AddPath(exePath);
                        break;
                    }
                }
            }
        }
        finally
        {
            foreach (var proc in processes)
            {
                try { proc.Dispose(); }
                catch { }
            }
        }
    }

    // ==================== Restart Manager API (In-Migration File Attribution) ====================

    private static unsafe void QueryRestartManager(
        IReadOnlyList<string> files,
        Dictionary<int, LockingProcessInfo> results,
        bool includeCurrentProcess,
        int currentPid
    )
    {
        ushort* sessionKey = stackalloc ushort[64];
        sessionKey[0] = 0;
        var startErr = RmStartSession(out var sessionHandle, 0, sessionKey);
        if (startErr != 0)
            return;

        try
        {
            var count = Math.Min(files.Count, MaxLockedFilesForRm);
            var ptrs = new IntPtr[count];
            try
            {
                for (var i = 0; i < count; i++)
                    ptrs[i] = Marshal.StringToHGlobalUni(files[i]);

                fixed (IntPtr* pFiles = ptrs)
                {
                    var regErr = RmRegisterResources(
                        sessionHandle,
                        (uint)count,
                        pFiles,
                        0,
                        IntPtr.Zero,
                        0,
                        null
                    );
                    if (regErr != 0)
                        return;
                }
            }
            finally
            {
                for (var i = 0; i < count; i++)
                    if (ptrs[i] != IntPtr.Zero)
                        Marshal.FreeHGlobal(ptrs[i]);
            }

            uint needed = 0;
            uint procCount = 0;
            var listErr = RmGetList(sessionHandle, out needed, ref procCount, null, out _);
            if (listErr != ErrorMoreData || needed == 0)
                return;

            var infos = new RmProcessInfo[needed + 4];
            procCount = (uint)infos.Length;
            fixed (RmProcessInfo* pInfos = infos)
            {
                listErr = RmGetList(sessionHandle, out needed, ref procCount, pInfos, out _);
                if (listErr != 0)
                    return;

                var sampleFile = files[0];
                for (var i = 0; i < procCount; i++)
                {
                    var pid = pInfos[i].Process.dwProcessId;
                    if (pid <= 4 || (!includeCurrentProcess && pid == currentPid))
                        continue;

                    var appName = ReadFixedString(pInfos[i].strAppName, 256);
                    var svcName = ReadFixedString(pInfos[i].strServiceShortName, 64);
                    var exePath = TryGetProcessImagePath(pid);
                    var procName = TryGetProcessName(pid, exePath, appName);
                    var displayApp = !string.IsNullOrWhiteSpace(appName)
                        ? appName
                        : (!string.IsNullOrWhiteSpace(svcName) ? svcName : procName);

                    results[pid] = new LockingProcessInfo(
                        pid,
                        procName,
                        displayApp,
                        exePath,
                        "RestartManager",
                        sampleFile
                    );
                }
            }
        }
        finally
        {
            RmEndSession(sessionHandle);
        }
    }

    // ==================== Privilege & Process Helpers ====================

    private static void EnsureDebugPrivilege()
    {
        if (Interlocked.Exchange(ref _debugPrivilegeAttempted, 1) != 0)
            return;

        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token))
                return;
            try
            {
                if (!LookupPrivilegeValueW(null, "SeDebugPrivilege", out var luid))
                    return;

                var tp = new TokenPrivileges
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = SePrivilegeEnabled,
                };
                AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
            finally
            {
                CloseHandle(token);
            }
        }
        catch
        {
            // Best effort; non-elevated runs still scan same-user handles.
        }
    }

    internal static unsafe string? TryGetProcessImagePath(int pid)
    {
        using var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (handle.IsInvalid)
            return null;

        var buf = new ushort[1024];
        uint size = (uint)buf.Length;
        fixed (ushort* ptr = buf)
        {
            if (!QueryFullProcessImageNameW(handle, 0, ptr, ref size) || size == 0)
                return null;
            return new string((char*)ptr, 0, (int)size);
        }
    }

    private static string SafeProcessName(Process proc, string? exePath)
    {
        try
        {
            return proc.ProcessName;
        }
        catch
        {
            return string.IsNullOrEmpty(exePath) ? $"PID {proc.Id}" : Path.GetFileNameWithoutExtension(exePath);
        }
    }

    private static string TryGetProcessName(int pid, string? exePath, string appName)
    {
        if (pid == 4)
            return "System";
        if (pid == 0)
            return "Idle";
        if (!string.IsNullOrEmpty(exePath))
            return Path.GetFileNameWithoutExtension(exePath);
        try
        {
            using var proc = Process.GetProcessById(pid);
            return proc.ProcessName;
        }
        catch
        {
            return string.IsNullOrWhiteSpace(appName) ? $"PID {pid}" : appName;
        }
    }

    private static unsafe string ReadFixedString(ushort* ptr, int maxChars)
    {
        var len = 0;
        while (len < maxChars && ptr[len] != 0)
            len++;
        return len == 0 ? "" : new string((char*)ptr, 0, len);
    }

    private static List<(string Name, string DisplayName, string ExpandedImagePath)> GetCachedServices()
    {
        var now = Environment.TickCount64;
        lock (ServiceCacheLock)
        {
            if (_cachedServices.Count > 0 && now - _serviceCacheTick < ServiceCacheTtlMs)
                return _cachedServices;
        }

        var scanned = new List<(string Name, string DisplayName, string ExpandedImagePath)>();
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (root is not null)
            {
                foreach (var name in root.GetSubKeyNames())
                {
                    try
                    {
                        using var key = root.OpenSubKey(name);
                        if (key?.GetValue("Type") is not int type)
                            continue;
                        // Win32 services (OwnProcess=0x10, ShareProcess=0x20, UserOwn=0x50, UserShare=0x60)
                        var isService = (type & 0x30) != 0;
                        if (!isService)
                            continue;

                        var rawCmd = key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                        if (string.IsNullOrWhiteSpace(rawCmd))
                            continue;

                        var extracted = StartupIdentity.ExtractImagePath(rawCmd);
                        var expanded = StartupIdentity.ExpandPath(extracted);
                        if (string.IsNullOrWhiteSpace(expanded) || !Path.IsPathFullyQualified(expanded))
                            continue;

                        var display = key.GetValue("DisplayName") as string;
                        var displayName = !string.IsNullOrWhiteSpace(display) && display[0] != '@'
                            ? display.Trim()
                            : name;

                        scanned.Add((name, displayName, DirectoryJunction.NormalizeDisplayPath(expanded)));
                    }
                    catch
                    {
                        // Skip unreadable service subkeys.
                    }
                }
            }
        }
        catch
        {
            // Ignore registry failure.
        }

        lock (ServiceCacheLock)
        {
            _cachedServices = scanned;
            _serviceCacheTick = Environment.TickCount64;
            return _cachedServices;
        }
    }

    internal static bool IsPathSameOrDescendant(string candidate, string root)
    {
        if (candidate.Equals(root, StringComparison.OrdinalIgnoreCase))
            return true;
        var prefix = root.EndsWith('\\') ? root : root + "\\";
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    // ==================== Native Structs & P/Invokes ====================

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemHandleInformationExHeader
    {
        public UIntPtr NumberOfHandles;
        public UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemHandleTableEntryInfoEx
    {
        public IntPtr Object;
        public UIntPtr UniqueProcessId;
        public UIntPtr HandleValue;
        public uint GrantedAccess;
        public ushort CreatorBackTraceIndex;
        public ushort ObjectTypeIndex;
        public uint HandleAttributes;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnumServiceStatusProcess
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public ServiceStatusProcess ServiceStatusProcess;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int dwProcessId;
        public uint ProcessStartTimeLow;
        public uint ProcessStartTimeHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct RmProcessInfo
    {
        public RmUniqueProcess Process;
        public fixed ushort strAppName[256];
        public fixed ushort strServiceShortName[64];
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        public int bRestartable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public IntPtr Information;
    }

    [LibraryImport("ntdll.dll", EntryPoint = "NtQueryInformationFile")]
    private static unsafe partial int NtQueryInformationFile(
        SafeFileHandle fileHandle,
        out IoStatusBlock ioStatusBlock,
        void* fileInformation,
        uint length,
        int fileInformationClass
    );

    [LibraryImport("ntdll.dll", EntryPoint = "NtQuerySystemInformation")]
    private static partial int NtQuerySystemInformation(
        int systemInformationClass,
        IntPtr systemInformation,
        uint systemInformationLength,
        out uint returnLength
    );

    [LibraryImport("ntdll.dll", EntryPoint = "NtQueryInformationProcess")]
    private static unsafe partial int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        void* processInformation,
        uint processInformationLength,
        out uint returnLength
    );

    [LibraryImport("rstrtmgr.dll", EntryPoint = "RmStartSession")]
    private static unsafe partial int RmStartSession(out uint pSessionHandle, int dwSessionFlags, ushort* strSessionKey);

    [LibraryImport("rstrtmgr.dll", EntryPoint = "RmRegisterResources")]
    private static unsafe partial int RmRegisterResources(
        uint dwSessionHandle,
        uint nFiles,
        IntPtr* rgsFileNames,
        uint nApplications,
        IntPtr rgApplications,
        uint nServices,
        IntPtr* rgsServiceNames
    );

    [LibraryImport("rstrtmgr.dll", EntryPoint = "RmGetList")]
    private static unsafe partial int RmGetList(
        uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        RmProcessInfo* rgAffectedApps,
        out uint lpdwRebootReasons
    );

    [LibraryImport("rstrtmgr.dll", EntryPoint = "RmEndSession")]
    private static partial int RmEndSession(uint dwSessionHandle);

    [LibraryImport("kernel32.dll", EntryPoint = "GetCurrentProcess")]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll", EntryPoint = "OpenProcess", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId
    );

    [LibraryImport("kernel32.dll", EntryPoint = "DuplicateHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandle(
        IntPtr hSourceProcessHandle,
        IntPtr hSourceHandle,
        IntPtr hTargetProcessHandle,
        out IntPtr lpTargetHandle,
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwOptions
    );

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr hObject);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileType", SetLastError = true)]
    private static partial uint GetFileType(IntPtr hFile);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static unsafe partial uint GetFinalPathNameByHandleW(
        IntPtr hFile,
        ushort* lpszFilePath,
        uint cchFilePath,
        uint dwFlags
    );

    [LibraryImport("kernel32.dll", EntryPoint = "IsProcessCritical", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsProcessCritical(
        SafeProcessHandle hProcess,
        [MarshalAs(UnmanagedType.Bool)] out bool critical
    );

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(
        SafeProcessHandle hProcess,
        uint dwFlags,
        ushort* lpExeName,
        ref uint lpdwSize
    );

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile
    );

    [LibraryImport("advapi32.dll", EntryPoint = "OpenProcessToken", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(
        IntPtr processHandle,
        uint desiredAccess,
        out IntPtr tokenHandle
    );

    [LibraryImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupPrivilegeValueW(
        string? lpSystemName,
        string lpName,
        out Luid lpLuid
    );

    [LibraryImport("advapi32.dll", EntryPoint = "AdjustTokenPrivileges", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivileges(
        IntPtr tokenHandle,
        [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
        ref TokenPrivileges newState,
        uint bufferLength,
        IntPtr previousState,
        IntPtr returnLength
    );

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr OpenSCManagerW(
        string? lpMachineName,
        string? lpDatabaseName,
        uint dwDesiredAccess
    );

    [LibraryImport("advapi32.dll", EntryPoint = "EnumServicesStatusExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumServicesStatusExW(
        IntPtr hSCManager,
        int infoLevel,
        uint dwServiceType,
        uint dwServiceState,
        IntPtr lpServices,
        uint cbBufSize,
        out uint pcbBytesNeeded,
        out uint lpServicesReturned,
        ref uint lpResumeHandle,
        string? pszGroupName
    );

    [LibraryImport("advapi32.dll", EntryPoint = "CloseServiceHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(IntPtr hSCObject);
}
