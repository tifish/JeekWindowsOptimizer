using System.Diagnostics;
using System.Runtime.InteropServices;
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

/// <summary>
///     Detects running processes and registered Windows services that reference or hold open handles
///     inside a file or directory, combining Windows Restart Manager (<c>RmStartSession</c> /
///     <c>RmRegisterResources</c> / <c>RmGetList</c>), process executable path matching
///     (<c>QueryFullProcessImageNameW</c>), and <c>HKLM\SYSTEM\CurrentControlSet\Services</c> inspection.
/// </summary>
internal static partial class FileLockDetector
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint FileReadData = 0x00000001;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorMoreData = 234;

    private const int MaxCandidateFilesToProbe = 512;
    private const int MaxLockedFilesForRm = 32;
    private const int DirectoryProbeBudgetMs = 450;

    private static readonly Lock ServiceCacheLock = new();
    private static long _serviceCacheTick;
    private static List<(string Name, string DisplayName, string ExpandedImagePath)> _cachedServices = [];
    private const long ServiceCacheTtlMs = 15_000;

    /// <summary>
    ///     Detects running processes whose executable sits inside <paramref name="path" /> or that hold
    ///     open file handles reported by Windows Restart Manager.
    /// </summary>
    public static List<LockingProcessInfo> DetectLockingProcesses(
        string path,
        bool includeCurrentProcess = false,
        CancellationToken cancellationToken = default
    )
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

        var results = new Dictionary<int, LockingProcessInfo>();
        var currentPid = Environment.ProcessId;

        // 1. Running processes whose executable image sits inside this path.
        DetectProcessesByExecutablePath(normalized, results, includeCurrentProcess, currentPid, cancellationToken);

        // 2. Restart Manager lock detection on the file or locked files inside the directory.
        var filesToQuery = CollectFilesForRestartManager(normalized, cancellationToken);
        if (filesToQuery.Count > 0)
            QueryRestartManager(filesToQuery, results, includeCurrentProcess, currentPid);

        return results.Values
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

    /// <summary>Queries Restart Manager directly for a known set of file paths.</summary>
    internal static List<LockingProcessInfo> QueryRestartManagerForFiles(
        IReadOnlyList<string> filePaths,
        bool includeCurrentProcess = true
    )
    {
        var results = new Dictionary<int, LockingProcessInfo>();
        if (filePaths.Count > 0)
            QueryRestartManager(filePaths, results, includeCurrentProcess, Environment.ProcessId);
        return results.Values.ToList();
    }

    private static void DetectProcessesByExecutablePath(
        string normalizedPath,
        Dictionary<int, LockingProcessInfo> results,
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

                if (IsPathSameOrDescendant(exePath, normalizedPath))
                {
                    var name = SafeProcessName(proc, exePath);
                    results.TryAdd(
                        pid,
                        new LockingProcessInfo(
                            pid,
                            name,
                            name,
                            exePath,
                            "ProcessImage",
                            exePath
                        )
                    );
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

    private static List<string> CollectFilesForRestartManager(string normalizedPath, CancellationToken cancellationToken)
    {
        var result = new List<string>();
        try
        {
            if (File.Exists(normalizedPath))
            {
                result.Add(normalizedPath);
                return result;
            }

            if (!Directory.Exists(normalizedPath) || FileSystemCleaner.IsReparsePoint(normalizedPath))
                return result;
        }
        catch
        {
            return result;
        }

        // BFS directory walk with tight file count & wall-clock budget.
        // Fast-probe each file for sharing conflicts using CreateFileW(FILE_READ_DATA, dwShareMode=0),
        // which does not modify timestamps and immediately catches files held open by any process.
        var deadline = Environment.TickCount64 + DirectoryProbeBudgetMs;
        var queue = new Queue<string>();
        queue.Enqueue(normalizedPath);
        var probed = 0;

        while (queue.Count > 0 && probed < MaxCandidateFilesToProbe && result.Count < MaxLockedFilesForRm)
        {
            if (cancellationToken.IsCancellationRequested || Environment.TickCount64 >= deadline)
                break;

            var dir = queue.Dequeue();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(dir);
            }
            catch
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (cancellationToken.IsCancellationRequested
                    || probed >= MaxCandidateFilesToProbe
                    || result.Count >= MaxLockedFilesForRm
                    || Environment.TickCount64 >= deadline)
                    break;

                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(entry);
                }
                catch
                {
                    continue;
                }

                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    continue;

                if ((attrs & FileAttributes.Directory) != 0)
                {
                    if (queue.Count < 256)
                        queue.Enqueue(entry);
                    continue;
                }

                probed++;
                if (IsFileLikelyLocked(entry))
                    result.Add(entry);
            }
        }

        return result;
    }

    private static bool IsFileLikelyLocked(string filePath)
    {
        var extPath = FastFileOperations.ToExtendedPath(filePath);
        using var handle = CreateFileW(
            extPath,
            FileReadData,
            0, // Exclusive share mode: fails with ERROR_SHARING_VIOLATION if ANY handle is open.
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint,
            IntPtr.Zero
        );

        if (!handle.IsInvalid)
            return false;

        var err = Marshal.GetLastWin32Error();
        return err is ErrorSharingViolation or ErrorLockViolation;
    }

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

    [LibraryImport("kernel32.dll", EntryPoint = "OpenProcess", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId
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
}
