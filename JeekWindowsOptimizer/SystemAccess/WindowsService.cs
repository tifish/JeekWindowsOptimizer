using System.ComponentModel;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Microsoft.Win32;

namespace JeekWindowsOptimizer;

/// <summary>
/// AOT-safe Windows service controller using Win32 Service Control Manager (advapi32.dll)
/// and Registry directly, without System.Management/WMI.
/// </summary>
public class WindowsService(string serviceName)
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryConfig = 0x0001;
    private const uint ServiceChangeConfig = 0x0002;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceStop = 0x0020;
    private const uint ServiceDelete = 0x00010000;

    private const uint ServiceNoChange = 0xFFFFFFFF;
    private const uint ServiceControlStop = 0x00000001;
    private static readonly IntPtr HKeyLocalMachine = new(unchecked((int)0x80000002));
    private const int ErrorSuccess = 0;
    private const int ErrorFileNotFound = 2;
    internal const int ErrorAccessDenied = 5;
    internal const int ErrorServiceDoesNotExist = 1060;
    internal const int ErrorServiceMarkedForDelete = 1072;

    public enum ServiceDeleteOutcome
    {
        Deleted,
        MarkedForDelete,
        AccessDenied,
        Failed,
    }

    public readonly record struct ServiceDeleteResult(
        ServiceDeleteOutcome Outcome,
        string? Stage = null,
        int? Win32Error = null,
        string? Detail = null
    )
    {
        public bool IsDeleted => Outcome == ServiceDeleteOutcome.Deleted;
        public bool IsMarkedForDelete => Outcome == ServiceDeleteOutcome.MarkedForDelete;
        public bool Succeeded =>
            Outcome is ServiceDeleteOutcome.Deleted or ServiceDeleteOutcome.MarkedForDelete;

        public string DescribeTechnical()
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrEmpty(Stage))
                parts.Add(Stage);
            if (Win32Error is int code)
                parts.Add($"Win32={code}");
            if (!string.IsNullOrWhiteSpace(Detail))
                parts.Add(Detail);
            return string.Join(", ", parts);
        }
    }

    private enum ScmProbeStatus
    {
        Exists,
        NotFound,
        AccessDenied,
        Error,
    }

    private readonly string _serviceName = serviceName;

    public static List<string> FindNamesByPrefix(string prefix)
    {
        if (string.IsNullOrEmpty(prefix))
            return [];

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var servicesKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services"
            );
            if (servicesKey is not null)
            {
                foreach (var name in servicesKey.GetSubKeyNames())
                {
                    if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        names.Add(name);
                }
            }
        }
        catch
        {
            // Fall through to SCM enumeration.
        }

        if (names.Count == 0)
        {
            try
            {
                foreach (var sc in ServiceController.GetServices())
                {
                    using (sc)
                    {
                        if (sc.ServiceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            names.Add(sc.ServiceName);
                    }
                }
            }
            catch
            {
                // Ignore SCM enumeration failures.
            }
        }

        var list = names.ToList();
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    private static string ServiceRegistryPath(string name) =>
        $@"SYSTEM\CurrentControlSet\Services\{name}";

    private static bool RegistryKeyExists(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey(ServiceRegistryPath(name));
        return key is not null;
    }

    private (ScmProbeStatus Status, string? Stage, int Win32Error) ProbeScm()
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            return (
                err == ErrorAccessDenied ? ScmProbeStatus.AccessDenied : ScmProbeStatus.Error,
                nameof(OpenSCManagerW),
                err
            );
        }
        try
        {
            var svc = OpenServiceW(scm, _serviceName, ServiceQueryStatus);
            if (svc != IntPtr.Zero)
            {
                CloseServiceHandle(svc);
                return (ScmProbeStatus.Exists, null, 0);
            }

            var err = Marshal.GetLastWin32Error();
            return err switch
            {
                ErrorServiceDoesNotExist => (ScmProbeStatus.NotFound, nameof(OpenServiceW), err),
                ErrorAccessDenied => (ScmProbeStatus.AccessDenied, nameof(OpenServiceW), err),
                _ => (ScmProbeStatus.Error, nameof(OpenServiceW), err),
            };
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    private bool ScmExists()
    {
        var (status, _, _) = ProbeScm();
        return status is ScmProbeStatus.Exists or ScmProbeStatus.AccessDenied;
    }

    internal static bool HasDeleteFlag(string serviceName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ServiceRegistryPath(serviceName));
            return key?.GetValue("DeleteFlag") is int flag && flag != 0;
        }
        catch
        {
            return false;
        }
    }

    private static string FormatWin32Message(int errorCode) =>
        new Win32Exception(errorCode).Message;

    public bool Exists() => RegistryKeyExists(_serviceName) || ScmExists();

    public bool Start()
    {
        return WithServiceHandle(ServiceStart | ServiceQueryStatus, svc =>
        {
            if (StartServiceW(svc, 0, IntPtr.Zero))
                return true;
            // ERROR_SERVICE_ALREADY_RUNNING = 1056
            return Marshal.GetLastWin32Error() == 1056;
        });
    }

    public bool Stop()
    {
        if (!ScmExists())
            return true;

        return WithServiceHandle(ServiceStop | ServiceQueryStatus, svc =>
        {
            if (ControlService(svc, ServiceControlStop, out _))
                return true;
            // ERROR_SERVICE_NOT_ACTIVE = 1062
            return Marshal.GetLastWin32Error() == 1062;
        });
    }

    public bool Delete() => DeleteDetailed().IsDeleted;

    public ServiceDeleteResult DeleteDetailed()
    {
        var (probeStatus, probeStage, probeError) = ProbeScm();

        if (probeStatus == ScmProbeStatus.AccessDenied)
        {
            return new ServiceDeleteResult(
                ServiceDeleteOutcome.AccessDenied,
                probeStage,
                probeError,
                FormatWin32Message(probeError)
            );
        }

        if (probeStatus == ScmProbeStatus.Error)
        {
            return new ServiceDeleteResult(
                ServiceDeleteOutcome.Failed,
                probeStage,
                probeError,
                FormatWin32Message(probeError)
            );
        }

        if (probeStatus == ScmProbeStatus.Exists)
        {
            ServiceRuntime.Stop(_serviceName, TimeSpan.FromSeconds(10));

            var scm = OpenSCManagerW(null, null, ScManagerConnect);
            if (scm == IntPtr.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                return new ServiceDeleteResult(
                    err == ErrorAccessDenied ? ServiceDeleteOutcome.AccessDenied : ServiceDeleteOutcome.Failed,
                    nameof(OpenSCManagerW),
                    err,
                    FormatWin32Message(err)
                );
            }

            bool deleteOk = false;
            int deleteErr = 0;
            bool vanishedBeforeOpen = false;
            try
            {
                var svc = OpenServiceW(scm, _serviceName, ServiceDelete);
                if (svc == IntPtr.Zero)
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err == ErrorServiceDoesNotExist)
                    {
                        vanishedBeforeOpen = true;
                    }
                    else
                    {
                        return new ServiceDeleteResult(
                            err == ErrorAccessDenied ? ServiceDeleteOutcome.AccessDenied : ServiceDeleteOutcome.Failed,
                            nameof(OpenServiceW),
                            err,
                            FormatWin32Message(err)
                        );
                    }
                }
                else
                {
                    try
                    {
                        deleteOk = DeleteService(svc);
                        deleteErr = deleteOk ? 0 : Marshal.GetLastWin32Error();
                    }
                    finally
                    {
                        CloseServiceHandle(svc);
                    }
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }

            if (vanishedBeforeOpen)
            {
                if (!RegistryKeyExists(_serviceName))
                    return new ServiceDeleteResult(ServiceDeleteOutcome.Deleted);
            }
            else
            {
                if (!deleteOk && deleteErr != ErrorServiceMarkedForDelete)
                {
                    return new ServiceDeleteResult(
                        deleteErr == ErrorAccessDenied
                            ? ServiceDeleteOutcome.AccessDenied
                            : ServiceDeleteOutcome.Failed,
                        nameof(DeleteService),
                        deleteErr,
                        FormatWin32Message(deleteErr)
                    );
                }

                // Give SCM a moment to remove the registry key once the last handle closes.
                for (var attempt = 0; attempt < 20; attempt++)
                {
                    if (!Exists())
                        return new ServiceDeleteResult(ServiceDeleteOutcome.Deleted);
                    Thread.Sleep(100);
                }

                if (!Exists())
                    return new ServiceDeleteResult(ServiceDeleteOutcome.Deleted);

                var hasDeleteFlag = HasDeleteFlag(_serviceName);
                var reportedError = deleteErr != 0
                    ? deleteErr
                    : (hasDeleteFlag ? ErrorServiceMarkedForDelete : (int?)null);
                var detail = hasDeleteFlag
                    ? "DeleteFlag=1"
                    : FormatWin32Message(ErrorServiceMarkedForDelete);
                return new ServiceDeleteResult(
                    ServiceDeleteOutcome.MarkedForDelete,
                    nameof(DeleteService),
                    reportedError,
                    detail
                );
            }
        }

        // Orphaned registry-only service key (OpenServiceW returned ERROR_SERVICE_DOES_NOT_EXIST = 1060).
        // Use RegDeleteTreeW directly: .NET's RegistryKey.DeleteSubKeyTree(path, throwOnMissingSubKey: false)
        // silently swallows ERROR_ACCESS_DENIED when the key cannot be opened for write.
        if (!RegistryKeyExists(_serviceName))
            return new ServiceDeleteResult(ServiceDeleteOutcome.Deleted);

        var regErr = RegDeleteTreeW(HKeyLocalMachine, ServiceRegistryPath(_serviceName));
        if (regErr is ErrorSuccess or ErrorFileNotFound)
        {
            return RegistryKeyExists(_serviceName)
                ? new ServiceDeleteResult(
                    ServiceDeleteOutcome.Failed,
                    nameof(RegDeleteTreeW),
                    null,
                    "Registry key still exists after RegDeleteTreeW."
                )
                : new ServiceDeleteResult(ServiceDeleteOutcome.Deleted);
        }

        return new ServiceDeleteResult(
            regErr == ErrorAccessDenied ? ServiceDeleteOutcome.AccessDenied : ServiceDeleteOutcome.Failed,
            nameof(RegDeleteTreeW),
            regErr,
            FormatWin32Message(regErr)
        );
    }

    public enum StartMode
    {
        Boot = 0,
        System = 1,
        Automatic = 2,
        Manual = 3,
        Disabled = 4,
    }

    public StartMode GetStartMode()
    {
        var fromRegistry = GetStartModeFromRegistry();
        if (fromRegistry.HasValue)
            return fromRegistry.Value;

        if (TryGetStartModeFromScm(out var scmMode))
            return scmMode;

        throw new InvalidOperationException(
            $"Cannot read start mode for service '{_serviceName}'."
        );
    }

    public bool SetStartMode(StartMode startMode) => SetStartModeDetailed(startMode, out _);

    public bool SetStartModeDetailed(StartMode startMode, out string? failureDetail)
    {
        failureDetail = null;
        var startValue = (uint)startMode;
        string? scmStage = null;
        int? scmError = null;

        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            scmStage = nameof(OpenSCManagerW);
            scmError = Marshal.GetLastWin32Error();
        }
        else
        {
            try
            {
                var svc = OpenServiceW(scm, _serviceName, ServiceChangeConfig);
                if (svc == IntPtr.Zero)
                {
                    scmStage = nameof(OpenServiceW);
                    scmError = Marshal.GetLastWin32Error();
                }
                else
                {
                    try
                    {
                        if (ChangeServiceConfigW(
                            svc,
                            ServiceNoChange,
                            startValue,
                            ServiceNoChange,
                            null,
                            null,
                            IntPtr.Zero,
                            null,
                            null,
                            null,
                            null))
                        {
                            return true;
                        }

                        scmStage = nameof(ChangeServiceConfigW);
                        scmError = Marshal.GetLastWin32Error();
                    }
                    finally
                    {
                        CloseServiceHandle(svc);
                    }
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        if (SetStartModeViaRegistry(startMode, out var regError))
            return true;

        var parts = new List<string>(2);
        if (scmStage is not null && scmError is int code)
            parts.Add($"{scmStage}, Win32={code} ({FormatWin32Message(code)})");
        if (!string.IsNullOrWhiteSpace(regError))
            parts.Add($"Registry: {regError}");
        failureDetail = string.Join("; ", parts);
        return false;
    }

    private bool WithServiceHandle(uint access, Func<IntPtr, bool> action)
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
            return false;
        try
        {
            var svc = OpenServiceW(scm, _serviceName, access);
            if (svc == IntPtr.Zero)
                return false;
            try
            {
                return action(svc);
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    private bool TryGetStartModeFromScm(out StartMode mode)
    {
        mode = StartMode.Manual;
        var found = false;
        var resolvedMode = StartMode.Manual;

        WithServiceHandle(ServiceQueryConfig, svc =>
        {
            QueryServiceConfigW(svc, IntPtr.Zero, 0, out var bytesNeeded);
            if (bytesNeeded == 0)
                return false;

            var buffer = Marshal.AllocHGlobal((int)bytesNeeded);
            try
            {
                if (!QueryServiceConfigW(svc, buffer, bytesNeeded, out _))
                    return false;

                // QUERY_SERVICE_CONFIGW: dwServiceType (offset 0), dwStartType (offset 4)
                var startType = Marshal.ReadInt32(buffer, 4);
                if (startType is >= 0 and <= 4)
                {
                    resolvedMode = (StartMode)startType;
                    found = true;
                    return true;
                }
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        });

        mode = resolvedMode;
        return found;
    }

    internal StartMode? GetStartModeFromRegistry()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ServiceRegistryPath(_serviceName));
            if (key?.GetValue("Start") is int start and >= 0 and <= 4)
                return (StartMode)start;
        }
        catch
        {
            // Ignore.
        }

        return null;
    }

    private bool SetStartModeViaRegistry(StartMode startMode, out string? error)
    {
        error = null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                ServiceRegistryPath(_serviceName),
                writable: true
            );
            if (key is null)
            {
                error = "Service registry key not found.";
                return false;
            }

            key.SetValue("Start", (int)startMode, RegistryValueKind.DWord);
            if (GetStartModeFromRegistry() == startMode)
                return true;

            error = "Registry Start value did not match after write.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr hService, uint dwControl, out ServiceStatus lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(IntPtr hService);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfigW(
        IntPtr hService,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        string? lpBinaryPathName,
        string? lpLoadOrderGroup,
        IntPtr lpdwTagId,
        string? lpDependencies,
        string? lpServiceStartName,
        string? lpPassword,
        string? lpDisplayName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegDeleteTreeW(IntPtr hKey, string lpSubKey);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfigW(
        IntPtr hService,
        IntPtr lpServiceConfig,
        uint cbBufSize,
        out uint pcbBytesNeeded);
}
