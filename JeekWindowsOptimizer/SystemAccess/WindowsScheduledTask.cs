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
        var folderHr = scope.Service.GetFolder(folderPath, out var folder);
        if (folderHr < 0 || folder is null)
        {
            Marshal.ThrowExceptionForHR(folderHr < 0 ? folderHr : unchecked((int)0x80004005));
            return;
        }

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

                if (!principal.IsInRole(common.SecurityIdentifier))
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
