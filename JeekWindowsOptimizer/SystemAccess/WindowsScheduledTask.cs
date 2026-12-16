using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Security.AccessControl;
using System.Security.Principal;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
/// AOT-safe Task Scheduler 2.0 COM helper via source-generated <see cref="GeneratedComInterfaceAttribute"/>.
/// Locale-independent (does not parse schtasks text output).
/// </summary>
public static partial class WindowsScheduledTask
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(WindowsScheduledTask));

    private static readonly StrategyBasedComWrappers ComWrappers = new();
    private static readonly Guid ClsidTaskScheduler = new("0f87369f-a4e5-4cfc-bd3e-73e6154572dd");
    private static readonly Guid IidTaskService = new("2faba4c7-4da9-4013-9697-20cc3fd40f85");
    private const uint ClsctxInprocServer = 1;
    private const uint CoInitMultithreaded = 0x0;
    private const int CoENotInitialized = unchecked((int)0x800401F0);
    private const int HResultAccessDenied = unchecked((int)0x80070005);
    private const int HResultFileNotFound = unchecked((int)0x80070002);
    private const int HResultPathNotFound = unchecked((int)0x80070003);

    public enum SetEnabledResult
    {
        Success,
        NotFound,
        AccessDenied,
        Failed,
    }

    public enum DeleteResult
    {
        Success,
        NotFound,
        AccessDenied,
        Failed,
    }

    public static bool IsWildcardPattern(string taskPath) =>
        !string.IsNullOrWhiteSpace(taskPath) && taskPath.IndexOfAny(['*', '?']) >= 0;

    public static List<string> FindMatchingTasks(string taskPathPattern)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(taskPathPattern))
            return results;

        var normalized = NormalizeTaskPath(taskPathPattern);
        if (!IsWildcardPattern(normalized))
        {
            if (Exists(normalized))
                results.Add(normalized);
            return results;
        }

        var segments = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return results;

        // Walk starting from the longest literal folder prefix so we never scan the whole tree.
        var prefixCount = 0;
        while (
            prefixCount < segments.Length - 1
            && segments[prefixCount] != "**"
            && !IsWildcardPattern(segments[prefixCount])
        )
        {
            prefixCount++;
        }

        var prefixPath = prefixCount == 0
            ? "\\"
            : "\\" + string.Join('\\', segments[..prefixCount]);

        try
        {
            using var scope = CreateConnectedService();
            var folderHr = scope.Service.GetFolder(prefixPath, out var startFolder);
            if (IsMissingHr(folderHr) || startFolder is null)
                return results;
            if (folderHr < 0)
                Marshal.ThrowExceptionForHR(folderHr);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            MatchFolderSegments(startFolder, segments, prefixCount, results, seen, depth: 0);
        }
        catch (Exception ex) when (IsTaskMissing(ex))
        {
            return results;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to enumerate scheduled tasks matching {taskPathPattern}");
        }

        return results;
    }

    internal static bool MatchesTaskPathPattern(string fullTaskPath, string pattern)
    {
        if (string.IsNullOrWhiteSpace(fullTaskPath) || string.IsNullOrWhiteSpace(pattern))
            return false;

        var pathSegments = NormalizeTaskPath(fullTaskPath)
            .Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var patternSegments = NormalizeTaskPath(pattern)
            .Split('\\', StringSplitOptions.RemoveEmptyEntries);

        if (pathSegments.Length == 0 || patternSegments.Length == 0)
            return false;

        return MatchSegments(pathSegments, 0, patternSegments, 0);
    }

    private static bool MatchSegments(
        string[] pathSegments,
        int pathIndex,
        string[] patternSegments,
        int patternIndex
    )
    {
        while (patternIndex < patternSegments.Length)
        {
            var pat = patternSegments[patternIndex];
            if (pat == "**")
            {
                // "**" matches zero or more intermediate folder segments (not the final task name).
                if (patternIndex == patternSegments.Length - 1)
                    return false;

                for (var nextPath = pathIndex; nextPath < pathSegments.Length; nextPath++)
                {
                    if (MatchSegments(pathSegments, nextPath, patternSegments, patternIndex + 1))
                        return true;
                }

                return false;
            }

            if (pathIndex >= pathSegments.Length)
                return false;

            // Keep folder segments aligned with folder segments and the last segment with the task name.
            var patIsLast = patternIndex == patternSegments.Length - 1;
            var pathIsLast = pathIndex == pathSegments.Length - 1;
            if (patIsLast != pathIsLast)
                return false;

            if (!FileSystemName.MatchesSimpleExpression(pat, pathSegments[pathIndex], ignoreCase: true))
                return false;

            pathIndex++;
            patternIndex++;
        }

        return pathIndex == pathSegments.Length;
    }

    private static void MatchFolderSegments(
        ITaskFolder folder,
        string[] segments,
        int segIndex,
        List<string> results,
        HashSet<string> seen,
        int depth
    )
    {
        if (depth > 12 || segIndex >= segments.Length)
            return;

        var currentSeg = segments[segIndex];
        if (segIndex == segments.Length - 1)
        {
            if (folder.GetTasks(1, out var tasks) < 0 || tasks is null || tasks.get_Count(out var count) < 0)
                return;

            for (var i = 1; i <= count; i++)
            {
                if (tasks.get_Item(RawVariant.FromInt32(i), out var task) < 0 || task is null)
                    continue;

                if (task.get_Name(out var taskName) < 0 || string.IsNullOrEmpty(taskName))
                    continue;

                if (!FileSystemName.MatchesSimpleExpression(currentSeg, taskName, ignoreCase: true))
                    continue;

                if (task.get_Path(out var taskPath) < 0 || string.IsNullOrWhiteSpace(taskPath))
                    continue;

                if (seen.Add(taskPath))
                    results.Add(taskPath);
            }

            return;
        }

        if (currentSeg == "**")
        {
            // Zero-level match: apply the remaining pattern directly in the current folder.
            MatchFolderSegments(folder, segments, segIndex + 1, results, seen, depth);

            // Recursive match: descend into all immediate subfolders while keeping "**" active.
            if (folder.GetFolders(0, out var subFolders) < 0 || subFolders is null || subFolders.get_Count(out var count) < 0)
                return;

            for (var i = 1; i <= count; i++)
            {
                if (subFolders.get_Item(RawVariant.FromInt32(i), out var child) < 0 || child is null)
                    continue;

                MatchFolderSegments(child, segments, segIndex, results, seen, depth + 1);
            }

            return;
        }

        if (!IsWildcardPattern(currentSeg))
        {
            if (folder.GetFolder(currentSeg, out var directChild) >= 0 && directChild is not null)
                MatchFolderSegments(directChild, segments, segIndex + 1, results, seen, depth + 1);
            return;
        }

        if (folder.GetFolders(0, out var folders) < 0 || folders is null || folders.get_Count(out var folderCount) < 0)
            return;

        for (var i = 1; i <= folderCount; i++)
        {
            if (folders.get_Item(RawVariant.FromInt32(i), out var child) < 0 || child is null)
                continue;

            if (child.get_Name(out var childName) < 0 || string.IsNullOrEmpty(childName))
                continue;

            if (FileSystemName.MatchesSimpleExpression(currentSeg, childName, ignoreCase: true))
                MatchFolderSegments(child, segments, segIndex + 1, results, seen, depth + 1);
        }
    }

    private static string NormalizeTaskPath(string path)
    {
        var normalized = path.Replace('/', '\\').Trim();
        return normalized.StartsWith('\\') ? normalized : "\\" + normalized;
    }

    public static List<(string TaskPath, string Xml)> EnumerateAllTasksWithXml()
    {
        var results = new List<(string TaskPath, string Xml)>();
        try
        {
            using var scope = CreateConnectedService();
            var rootHr = scope.Service.GetFolder("\\", out var rootFolder);
            if (rootHr < 0 || rootFolder is null)
                return results;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectFolderTasksWithXml(rootFolder, results, seen, depth: 0);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to enumerate scheduled tasks with XML.");
        }

        return results;
    }

    private static void CollectFolderTasksWithXml(
        ITaskFolder folder,
        List<(string TaskPath, string Xml)> results,
        HashSet<string> seen,
        int depth
    )
    {
        if (depth > 12)
            return;

        if (folder.GetTasks(1, out var tasks) >= 0 && tasks is not null && tasks.get_Count(out var count) >= 0)
        {
            for (var i = 1; i <= count; i++)
            {
                if (tasks.get_Item(RawVariant.FromInt32(i), out var task) < 0 || task is null)
                    continue;

                if (task.get_Path(out var taskPath) < 0 || string.IsNullOrWhiteSpace(taskPath))
                    continue;

                if (!seen.Add(taskPath))
                    continue;

                if (task.get_Xml(out var xml) >= 0 && !string.IsNullOrEmpty(xml))
                    results.Add((taskPath, xml));
            }
        }

        if (folder.GetFolders(0, out var folders) >= 0 && folders is not null && folders.get_Count(out var folderCount) >= 0)
        {
            for (var i = 1; i <= folderCount; i++)
            {
                if (folders.get_Item(RawVariant.FromInt32(i), out var child) < 0 || child is null)
                    continue;

                CollectFolderTasksWithXml(child, results, seen, depth + 1);
            }
        }
    }

    public static bool Exists(string fullTaskPath)
    {
        return TryGetTask(fullTaskPath, out _);
    }

    public static bool IsDisabled(string fullTaskPath)
    {
        return TryGetEnabled(fullTaskPath, out var enabled) && !enabled;
    }

    public static bool IsEnabled(string fullTaskPath)
    {
        return TryGetEnabled(fullTaskPath, out var enabled) && enabled;
    }

    /// <summary>
    /// Returns false when the current process clearly cannot change the task
    /// (e.g. DACL grants admins only read/execute). Used to skip protected tasks.
    /// </summary>
    public static bool CanModify(string fullTaskPath)
    {
        try
        {
            using var scope = CreateConnectedService();
            if (!TryGetTask(scope.Service, fullTaskPath, out var task) || task is null)
                return false;

            var hr = task.get_Xml(out var xml);
            if (hr < 0 || string.IsNullOrEmpty(xml))
                return true;

            return CanModifyFromXml(xml);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to inspect permissions for scheduled task {fullTaskPath}");
            return true;
        }
    }

    internal static bool CanModifyFromXml(string? xml)
    {
        if (string.IsNullOrEmpty(xml))
            return true;

        // Look for an SDDL SecurityDescriptor in the task XML.
        // Example that blocks admins from writing:
        // D:PAI(A;;FRFX;;;BA)(A;;GA;;;SY)...
        const string marker = "<SecurityDescriptor>";
        var start = xml.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return true;

        start += marker.Length;
        var end = xml.IndexOf("</SecurityDescriptor>", start, StringComparison.OrdinalIgnoreCase);
        if (end < 0)
            return true;

        var sddl = xml[start..end].Trim();
        if (string.IsNullOrEmpty(sddl))
            return true;

        return SddlAllowsCurrentUserWrite(sddl);
    }

    public static SetEnabledResult TrySetEnabled(string fullTaskPath, bool enabled)
    {
        try
        {
            using var scope = CreateConnectedService();
            if (!TryGetTask(scope.Service, fullTaskPath, out var task) || task is null)
                return SetEnabledResult.NotFound;

            var putHr = task.put_Enabled(enabled ? (short)-1 : (short)0);
            if (putHr == HResultAccessDenied)
                return SetEnabledResult.AccessDenied;
            if (putHr < 0)
                return SetEnabledResult.Failed;

            var getHr = task.get_Enabled(out var current);
            if (getHr < 0)
                return SetEnabledResult.Failed;

            return (current != 0) == enabled
                ? SetEnabledResult.Success
                : SetEnabledResult.Failed;
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            return SetEnabledResult.AccessDenied;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to set Enabled={enabled} on scheduled task {fullTaskPath}");
            return SetEnabledResult.Failed;
        }
    }

    public static DeleteResult TryDelete(string fullTaskPath)
    {
        if (string.IsNullOrWhiteSpace(fullTaskPath))
            return DeleteResult.NotFound;

        try
        {
            using var scope = CreateConnectedService();
            SplitTaskPath(fullTaskPath, out var folderPath, out var taskName);
            var folderHr = scope.Service.GetFolder(folderPath, out var folder);
            if (IsMissingHr(folderHr) || folder is null)
                return DeleteResult.NotFound;
            if (folderHr == HResultAccessDenied)
                return DeleteResult.AccessDenied;
            if (folderHr < 0)
                Marshal.ThrowExceptionForHR(folderHr);

            var deleteHr = folder.DeleteTask(taskName, 0);
            if (IsMissingHr(deleteHr))
                return DeleteResult.NotFound;
            if (deleteHr == HResultAccessDenied)
                return DeleteResult.AccessDenied;
            if (deleteHr < 0)
                Marshal.ThrowExceptionForHR(deleteHr);

            return DeleteResult.Success;
        }
        catch (Exception ex) when (IsTaskMissing(ex))
        {
            return DeleteResult.NotFound;
        }
        catch (Exception ex) when (IsAccessDenied(ex))
        {
            return DeleteResult.AccessDenied;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to delete scheduled task {fullTaskPath}");
            return DeleteResult.Failed;
        }
    }

    internal static void RegisterTaskXml(string fullTaskPath, string xmlText)
    {
        using var scope = CreateConnectedService();
        SplitTaskPath(fullTaskPath, out var folderPath, out var taskName);
        var folder = EnsureFolder(scope.Service, folderPath);

        // TASK_CREATE_OR_UPDATE = 6, TASK_LOGON_INTERACTIVE_TOKEN = 3.
        var regHr = folder.RegisterTask(
            taskName,
            xmlText,
            flags: 6,
            userId: default,
            password: default,
            logonType: 3,
            sddl: default,
            out _
        );
        if (regHr < 0)
            Marshal.ThrowExceptionForHR(regHr);
    }

    internal static bool TryDeleteFolder(string fullFolderPath)
    {
        if (string.IsNullOrWhiteSpace(fullFolderPath))
            return false;

        try
        {
            using var scope = CreateConnectedService();
            SplitTaskPath(fullFolderPath.TrimEnd('\\'), out var parentPath, out var folderName);
            if (string.IsNullOrWhiteSpace(folderName))
                return false;

            var parentHr = scope.Service.GetFolder(parentPath, out var parent);
            if (IsMissingHr(parentHr) || parent is null)
                return true;
            if (parentHr < 0)
                return false;

            var delHr = parent.DeleteFolder(folderName, 0);
            return delHr >= 0 || IsMissingHr(delHr);
        }
        catch
        {
            return false;
        }
    }

    private static ITaskFolder EnsureFolder(ITaskService service, string folderPath)
    {
        var folderHr = service.GetFolder(folderPath, out var existing);
        if (folderHr >= 0 && existing is not null)
            return existing;

        var rootHr = service.GetFolder("\\", out var current);
        if (rootHr < 0 || current is null)
            throw Marshal.GetExceptionForHR(rootHr < 0 ? rootHr : unchecked((int)0x80004005))
                ?? new COMException("Failed to open Task Scheduler root folder.", rootHr);

        foreach (var segment in folderPath.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var nextHr = current.GetFolder(segment, out var next);
            if (nextHr >= 0 && next is not null)
            {
                current = next;
                continue;
            }

            var createHr = current.CreateFolder(segment, default, out var created);
            if (createHr < 0 || created is null)
                throw Marshal.GetExceptionForHR(createHr < 0 ? createHr : unchecked((int)0x80004005))
                    ?? new COMException($"Failed to create Task Scheduler folder '{segment}'.", createHr);
            current = created;
        }

        return current;
    }

    internal readonly struct ComServiceScope(ITaskService service, bool shouldUninitializeCom) : IDisposable
    {
        public ITaskService Service { get; } = service;

        public void Dispose()
        {
            if (shouldUninitializeCom)
                CoUninitialize();
        }
    }

    internal static ComServiceScope CreateConnectedService()
    {
        var uninitCom = false;
        var hr = CoCreateInstance(
            in ClsidTaskScheduler,
            nint.Zero,
            ClsctxInprocServer,
            in IidTaskService,
            out var punk
        );
        if (hr == CoENotInitialized)
        {
            var initHr = CoInitializeEx(nint.Zero, CoInitMultithreaded);
            // S_OK (0) or S_FALSE (1) must be paired with CoUninitialize.
            uninitCom = initHr is 0 or 1;
            hr = CoCreateInstance(
                in ClsidTaskScheduler,
                nint.Zero,
                ClsctxInprocServer,
                in IidTaskService,
                out punk
            );
        }

        try
        {
            if (hr < 0 || punk == nint.Zero)
                Marshal.ThrowExceptionForHR(hr < 0 ? hr : unchecked((int)0x80004005));

            ITaskService service;
            try
            {
                service = (ITaskService)ComWrappers.GetOrCreateObjectForComInstance(
                    punk,
                    CreateObjectFlags.UniqueInstance
                );
            }
            finally
            {
                Marshal.Release(punk);
            }

            var connectHr = service.Connect(default, default, default, default);
            if (connectHr < 0)
                Marshal.ThrowExceptionForHR(connectHr);

            return new ComServiceScope(service, uninitCom);
        }
        catch
        {
            if (uninitCom)
                CoUninitialize();
            throw;
        }
    }

    private static bool SddlAllowsCurrentUserWrite(string sddl)
    {
        try
        {
            var security = new RawSecurityDescriptor(sddl);
            if (security.DiscretionaryAcl is null)
                return true;

            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);

            // Collect allow/deny write-ish rights for SIDs the current user belongs to.
            var allowed = false;
            foreach (var ace in security.DiscretionaryAcl)
            {
                if (ace is not CommonAce common)
                    continue;

                var matchesCurrentUser =
                    (identity.User is not null && identity.User.Equals(common.SecurityIdentifier))
                    || principal.IsInRole(common.SecurityIdentifier);
                if (!matchesCurrentUser)
                    continue;

                // Only write/modify rights (never read/execute bits like FRFX).
                const int writeMask =
                    unchecked((int)0x40000000) // GENERIC_WRITE
                    | unchecked((int)0x10000000) // GENERIC_ALL
                    | 0x00000002 // FILE_WRITE_DATA
                    | 0x00000004 // FILE_APPEND_DATA
                    | 0x00000010 // FILE_WRITE_EA
                    | 0x00000100 // FILE_WRITE_ATTRIBUTES
                    | 0x00040000 // WRITE_DAC
                    | 0x00080000; // WRITE_OWNER

                var hasWrite = (common.AccessMask & writeMask) != 0;
                if (!hasWrite)
                    continue;

                if (common.AceType == AceType.AccessDenied)
                    return false;
                if (common.AceType == AceType.AccessAllowed)
                    allowed = true;
            }

            // If BA only has FRFX (read/execute), allowed stays false.
            return allowed;
        }
        catch
        {
            return true;
        }
    }

    private static bool IsMissingHr(int hr) =>
        hr is HResultFileNotFound or HResultPathNotFound;

    private static bool IsAccessDenied(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            if (e is UnauthorizedAccessException)
                return true;
            if (e is COMException com && com.HResult == HResultAccessDenied)
                return true;
            if (
                e.Message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains("拒绝访问", StringComparison.Ordinal)
            )
                return true;
        }

        return false;
    }

    private static bool TryGetEnabled(string fullTaskPath, out bool enabled)
    {
        enabled = false;
        try
        {
            using var scope = CreateConnectedService();
            if (!TryGetTask(scope.Service, fullTaskPath, out var task) || task is null)
                return false;

            var hr = task.get_Enabled(out var raw);
            if (hr < 0)
                return false;
            enabled = raw != 0;
            return true;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to read Enabled on scheduled task {fullTaskPath}");
            return false;
        }
    }

    private static bool TryGetTask(string fullTaskPath, out IRegisteredTask? task)
    {
        task = null;
        if (string.IsNullOrWhiteSpace(fullTaskPath))
            return false;

        try
        {
            using var scope = CreateConnectedService();
            return TryGetTask(scope.Service, fullTaskPath, out task);
        }
        catch (Exception ex) when (IsTaskMissing(ex))
        {
            task = null;
            return false;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to open scheduled task {fullTaskPath}");
            task = null;
            return false;
        }
    }

    internal static bool TryGetTask(ITaskService service, string fullTaskPath, out IRegisteredTask? task)
    {
        task = null;
        if (string.IsNullOrWhiteSpace(fullTaskPath))
            return false;

        try
        {
            SplitTaskPath(fullTaskPath, out var folderPath, out var taskName);
            var folderHr = service.GetFolder(folderPath, out var folder);
            if (IsMissingHr(folderHr) || folder is null)
                return false;
            if (folderHr < 0)
                Marshal.ThrowExceptionForHR(folderHr);

            var taskHr = folder.GetTask(taskName, out task);
            if (IsMissingHr(taskHr))
                return false;
            if (taskHr < 0)
                Marshal.ThrowExceptionForHR(taskHr);

            return task is not null;
        }
        catch (Exception ex) when (IsTaskMissing(ex))
        {
            task = null;
            return false;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to open scheduled task {fullTaskPath}");
            task = null;
            return false;
        }
    }

    private static bool IsTaskMissing(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            if (e is COMException com && IsMissingHr(com.HResult))
                return true;

            if (
                e.Message.Contains("cannot find the file", StringComparison.OrdinalIgnoreCase)
                || e.Message.Contains("找不到", StringComparison.Ordinal)
            )
                return true;
        }

        return false;
    }

    private static void SplitTaskPath(string fullTaskPath, out string folderPath, out string taskName)
    {
        var path = fullTaskPath.Replace('/', '\\').Trim();
        if (!path.StartsWith('\\'))
            path = "\\" + path;

        var lastSlash = path.LastIndexOf('\\');
        if (lastSlash <= 0)
        {
            folderPath = "\\";
            taskName = path.TrimStart('\\');
            return;
        }

        folderPath = path[..lastSlash];
        if (string.IsNullOrEmpty(folderPath))
            folderPath = "\\";
        taskName = path[(lastSlash + 1)..];
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv
    );

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [GeneratedComInterface]
    [Guid("00020400-0000-0000-C000-000000000046")]
    internal partial interface IComDispatch
    {
        [PreserveSig]
        int GetTypeInfoCount(out uint pctinfo);

        [PreserveSig]
        int GetTypeInfo(uint iTInfo, uint lcid, out nint ppTInfo);

        [PreserveSig]
        int GetIDsOfNames(ref Guid riid, nint rgszNames, uint cNames, uint lcid, nint rgDispId);

        [PreserveSig]
        int Invoke(
            int dispIdMember,
            ref Guid riid,
            uint lcid,
            ushort wFlags,
            nint pDispParams,
            nint pVarResult,
            nint pExcepInfo,
            out uint puArgErr
        );
    }

    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct RawVariant
    {
        public readonly ushort Vt;
        public readonly ushort WReserved1;
        public readonly ushort WReserved2;
        public readonly ushort WReserved3;
        public readonly nint Data1;
        public readonly nint Data2;

        private const ushort VtI4 = 3;

        private RawVariant(ushort vt, nint data1)
        {
            Vt = vt;
            Data1 = data1;
        }

        public static RawVariant FromInt32(int value) => new(VtI4, value);
    }

    [GeneratedComInterface]
    [Guid("2faba4c7-4da9-4013-9697-20cc3fd40f85")]
    internal partial interface ITaskService : IComDispatch
    {
        [PreserveSig]
        int GetFolder([MarshalAs(UnmanagedType.BStr)] string? path, out ITaskFolder? ppFolder);

        [PreserveSig]
        int GetRunningTasks(int flags, out nint ppRunningTasks);

        [PreserveSig]
        int NewTask(uint flags, out nint ppDefinition);

        [PreserveSig]
        int Connect(RawVariant serverName, RawVariant user, RawVariant domain, RawVariant password);
    }

    [GeneratedComInterface]
    [Guid("8cfac062-a080-4c15-9a88-aa7c2af80dfc")]
    internal partial interface ITaskFolder : IComDispatch
    {
        [PreserveSig]
        int get_Name([MarshalAs(UnmanagedType.BStr)] out string? pName);

        [PreserveSig]
        int get_Path([MarshalAs(UnmanagedType.BStr)] out string? pPath);

        [PreserveSig]
        int GetFolder([MarshalAs(UnmanagedType.BStr)] string path, out ITaskFolder? ppFolder);

        [PreserveSig]
        int GetFolders(int flags, out ITaskFolderCollection? ppFolders);

        [PreserveSig]
        int CreateFolder(
            [MarshalAs(UnmanagedType.BStr)] string subFolderName,
            RawVariant sddl,
            out ITaskFolder? ppFolder
        );

        [PreserveSig]
        int DeleteFolder([MarshalAs(UnmanagedType.BStr)] string subFolderName, int flags);

        [PreserveSig]
        int GetTask([MarshalAs(UnmanagedType.BStr)] string path, out IRegisteredTask? ppTask);

        [PreserveSig]
        int GetTasks(int flags, out IRegisteredTaskCollection? ppTasks);

        [PreserveSig]
        int DeleteTask([MarshalAs(UnmanagedType.BStr)] string name, int flags);

        [PreserveSig]
        int RegisterTask(
            [MarshalAs(UnmanagedType.BStr)] string? path,
            [MarshalAs(UnmanagedType.BStr)] string xmlText,
            int flags,
            RawVariant userId,
            RawVariant password,
            int logonType,
            RawVariant sddl,
            out IRegisteredTask? ppTask
        );
    }

    [GeneratedComInterface]
    [Guid("79184a66-8664-423f-97f1-637356a5d812")]
    internal partial interface ITaskFolderCollection : IComDispatch
    {
        [PreserveSig]
        int get_Count(out int pCount);

        [PreserveSig]
        int get_Item(RawVariant index, out ITaskFolder? ppFolder);

        [PreserveSig]
        int get__NewEnum(out nint ppEnum);
    }

    [GeneratedComInterface]
    [Guid("86627eb4-42a7-41e4-a4d9-ac33a72f2d52")]
    internal partial interface IRegisteredTaskCollection : IComDispatch
    {
        [PreserveSig]
        int get_Count(out int pCount);

        [PreserveSig]
        int get_Item(RawVariant index, out IRegisteredTask? ppRegisteredTask);

        [PreserveSig]
        int get__NewEnum(out nint ppEnum);
    }

    [GeneratedComInterface]
    [Guid("9c86f320-dee3-4dd1-b972-a303f26b061e")]
    internal partial interface IRegisteredTask : IComDispatch
    {
        [PreserveSig]
        int get_Name([MarshalAs(UnmanagedType.BStr)] out string? pName);

        [PreserveSig]
        int get_Path([MarshalAs(UnmanagedType.BStr)] out string? pPath);

        [PreserveSig]
        int get_State(out int pState);

        [PreserveSig]
        int get_Enabled(out short pEnabled);

        [PreserveSig]
        int put_Enabled(short enabled);

        [PreserveSig]
        int Run(RawVariant @params, out nint ppRunningTask);

        [PreserveSig]
        int RunEx(
            RawVariant @params,
            int flags,
            int sessionID,
            [MarshalAs(UnmanagedType.BStr)] string? user,
            out nint ppRunningTask
        );

        [PreserveSig]
        int GetInstances(int flags, out nint ppRunningTasks);

        [PreserveSig]
        int get_LastRunTime(out double pLastRunTime);

        [PreserveSig]
        int get_LastTaskResult(out int pLastTaskResult);

        [PreserveSig]
        int get_NumberOfMissedRuns(out int pNumberOfMissedRuns);

        [PreserveSig]
        int get_NextRunTime(out double pNextRunTime);

        [PreserveSig]
        int get_Definition(out nint ppDefinition);

        [PreserveSig]
        int get_Xml([MarshalAs(UnmanagedType.BStr)] out string? pXml);
    }
}
