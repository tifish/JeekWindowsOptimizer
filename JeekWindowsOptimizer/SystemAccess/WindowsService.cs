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
    private const int ErrorServiceMarkedForDelete = 1072;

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

    private bool ScmExists()
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
            return false;
        try
        {
            var svc = OpenServiceW(scm, _serviceName, ServiceQueryStatus);
            if (svc == IntPtr.Zero)
                return false;
            CloseServiceHandle(svc);
            return true;
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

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

    public bool Delete()
    {
        if (ScmExists())
        {
            ServiceRuntime.Stop(_serviceName, TimeSpan.FromSeconds(10));

            var markedDeleted = WithServiceHandle(
                ServiceDelete,
                svc => DeleteService(svc) || Marshal.GetLastWin32Error() == ErrorServiceMarkedForDelete
            );
            if (!markedDeleted)
                return false;

            // Give SCM a moment to remove the registry key once the last handle closes.
            for (var attempt = 0; attempt < 20; attempt++)
            {
                if (!Exists())
                    return true;
                Thread.Sleep(100);
            }

            return !Exists();
        }

        // Orphaned registry-only service key not registered in SCM.
        if (RegistryKeyExists(_serviceName))
        {
            try
            {
                Registry.LocalMachine.DeleteSubKeyTree(
                    ServiceRegistryPath(_serviceName),
                    throwOnMissingSubKey: false
                );
            }
            catch
            {
                // Ignore; reflected in Exists() check below.
            }
        }

        return !Exists();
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

    public bool SetStartMode(StartMode startMode)
    {
        var startValue = (uint)startMode;
        if (WithServiceHandle(ServiceChangeConfig, svc =>
                ChangeServiceConfigW(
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
                    null)))
        {
            return true;
        }

        return SetStartModeViaRegistry(startMode);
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

    private bool SetStartModeViaRegistry(StartMode startMode)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                ServiceRegistryPath(_serviceName),
                writable: true
            );
            if (key is null)
                return false;

            key.SetValue("Start", (int)startMode, RegistryValueKind.DWord);
            return GetStartModeFromRegistry() == startMode;
        }
        catch
        {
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

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceConfigW(
        IntPtr hService,
        IntPtr lpServiceConfig,
        uint cbBufSize,
        out uint pcbBytesNeeded);
}
