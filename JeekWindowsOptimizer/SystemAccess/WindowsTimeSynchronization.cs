using System.Diagnostics;
using System.Runtime.InteropServices;
using DotNetRun;
using Microsoft.Win32;

namespace JeekWindowsOptimizer;

public readonly record struct WindowsTimeSynchronizationStatus(
    bool ServiceExists,
    string ServiceStartMode,
    int TriggerCount,
    string Type,
    int NtpClientEnabled,
    bool IsEnabled
);

public static class WindowsTimeSynchronization
{
    public const string ServiceName = "W32Time";

    private const string TypeNoSync = "NoSync";
    private const string TypeNtp = "NTP";
    private const string TypeNt5Ds = "NT5DS";
    private const string TypeAllSync = "AllSync";
    private const string TriggerInfoPath =
        @"SYSTEM\CurrentControlSet\Services\W32Time\TriggerInfo";
    private const int NetSetupDomainName = 3;

    private static readonly RegistryValue TypeValue = new(
        @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\W32Time\Parameters",
        "Type"
    );

    private static readonly RegistryValue NtpClientEnabledValue = new(
        @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\W32Time\TimeProviders\NtpClient",
        "Enabled"
    );

    public static WindowsTimeSynchronizationStatus GetStatus()
    {
        using var service = new WindowsService(ServiceName);
        var exists = service.Exists();
        var startMode = "Missing";
        if (exists)
        {
            try
            {
                startMode = service.GetStartMode().ToString();
            }
            catch
            {
                startMode = "Unknown";
            }
        }

        var type = TypeValue.GetValue("") ?? "";
        var ntpClientEnabled = NtpClientEnabledValue.GetValue(1);
        var isEnabled =
            exists
            && string.Equals(startMode, nameof(WindowsService.StartMode.Automatic), StringComparison.Ordinal)
            && IsSyncType(type)
            && ntpClientEnabled != 0;

        return new WindowsTimeSynchronizationStatus(
            exists,
            startMode,
            CountTriggers(),
            type,
            ntpClientEnabled,
            isEnabled
        );
    }

    public static bool SetEnabled(bool enabled)
    {
        using var service = new WindowsService(ServiceName);
        if (!service.Exists())
            return false;

        WindowsService.StartMode? currentStartMode = null;
        try
        {
            currentStartMode = service.GetStartMode();
        }
        catch
        {
            // Fall through and attempt to set the target start mode anyway.
        }

        if (enabled)
        {
            if (currentStartMode != WindowsService.StartMode.Automatic)
                service.SetStartMode(WindowsService.StartMode.Automatic);

            var type = TypeValue.GetValue("") ?? "";
            if (!IsSyncType(type))
                TypeValue.SetValue(IsDomainJoined() ? TypeNt5Ds : TypeNtp);

            if (NtpClientEnabledValue.GetValue(1) == 0)
                NtpClientEnabledValue.SetValue(1);

            service.Start();
            RunW32Time("/config /update");
            RunW32Time("/resync /force /nowait");
            return GetStatus().IsEnabled;
        }

        TypeValue.SetValue(TypeNoSync);
        if (currentStartMode != WindowsService.StartMode.Manual)
            service.SetStartMode(WindowsService.StartMode.Manual);
        RunW32Time("/config /update");
        service.Stop();

        var status = GetStatus();
        return !status.IsEnabled
            && string.Equals(status.ServiceStartMode, nameof(WindowsService.StartMode.Manual), StringComparison.Ordinal);
    }

    private static bool IsSyncType(string type)
    {
        if (string.IsNullOrEmpty(type))
            return true;

        return type.Equals(TypeNtp, StringComparison.OrdinalIgnoreCase)
            || type.Equals(TypeNt5Ds, StringComparison.OrdinalIgnoreCase)
            || type.Equals(TypeAllSync, StringComparison.OrdinalIgnoreCase);
    }

    private static int CountTriggers()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(TriggerInfoPath);
            return key?.GetSubKeyNames().Length ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsDomainJoined()
    {
        IntPtr nameBuffer = IntPtr.Zero;
        try
        {
            if (NetGetJoinInformation(null, out nameBuffer, out int status) == 0)
                return status == NetSetupDomainName;
        }
        catch
        {
            // Workgroup default: NTP.
        }
        finally
        {
            if (nameBuffer != IntPtr.Zero)
                NetApiBufferFree(nameBuffer);
        }

        return false;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetGetJoinInformation(string? lpServer, out IntPtr lpNameBuffer, out int bufferType);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    private static void RunW32Time(string arguments)
    {
        try
        {
            var w32tmPath = Path.Join(Environment.SystemDirectory, "w32tm.exe");
            using var process = Process.Start(
                new ProcessStartInfo(w32tmPath, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }
            );
            if (process is not null && !process.WaitForExit(15_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch
        {
            // Best-effort.
        }
    }
}
