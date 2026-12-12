using System.Diagnostics;
using Microsoft.Win32;

namespace JeekWindowsOptimizer;

public readonly record struct VirtualizationBasedSecurityStatus(
    bool BcdQuerySucceeded,
    string? HypervisorLaunchType,
    int? ControlVbsEnabled,
    int? PolicyVbsEnabled,
    int? ControlLsaCfgFlags,
    int? PolicyLsaCfgFlags,
    int? HvciEnabled
)
{
    public int? RuntimeVbsStatus { get; init; }
    public bool? HypervisorPresent { get; init; }

    public bool IsHypervisorLaunchOff =>
        string.Equals(HypervisorLaunchType, "Off", StringComparison.OrdinalIgnoreCase);

    private bool RegistryDisabled =>
        ControlVbsEnabled == 0
        && PolicyVbsEnabled == 0
        && ControlLsaCfgFlags == 0
        && PolicyLsaCfgFlags == 0;

    internal bool NeedsRuntimeCheck =>
        BcdQuerySucceeded && HypervisorLaunchType is null && RegistryDisabled;

    // An explicit Off takes effect on reboot. Only an absent option needs live confirmation.
    public bool IsDisabled =>
        (BcdQuerySucceeded && IsHypervisorLaunchOff && RegistryDisabled)
        || (NeedsRuntimeCheck && RuntimeVbsStatus == 0 && HypervisorPresent == false);
}

/// <summary>
/// Inspects and toggles Windows Virtualization-Based Security (VBS), Credential Guard,
/// and the boot-time Windows hypervisor (<c>bcdedit hypervisorlaunchtype</c>).
/// Disabling these keeps the host OS bare-metal while still allowing hardware
/// virtualization (AMD SVM / Intel VT-x) in BIOS for Type-2 hypervisors like VMware
/// or VirtualBox. Memory Integrity (HVCI) is reported for diagnostics only and is
/// left untouched so <c>DisableKernelMemoryIntegrityProtection</c> retains full
/// ownership of its own setting across optimize and revert.
/// </summary>
public static class VirtualizationBasedSecurity
{
    public const string ControlDeviceGuardKeyPath =
        @"SYSTEM\CurrentControlSet\Control\DeviceGuard";
    public const string PolicyDeviceGuardKeyPath =
        @"SOFTWARE\Policies\Microsoft\Windows\DeviceGuard";
    public const string ControlLsaKeyPath =
        @"SYSTEM\CurrentControlSet\Control\Lsa";
    public const string HvciKeyPath =
        @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity";

    public const string EnableVbsValueName = "EnableVirtualizationBasedSecurity";
    public const string LsaCfgFlagsValueName = "LsaCfgFlags";
    public const string HvciEnabledValueName = "Enabled";

    private const int BcdTimeoutMs = 15_000;

    public static VirtualizationBasedSecurityStatus GetStatus()
    {
        return GetStatus(RegistryHive.LocalMachine, "", QueryHypervisorLaunchType, QueryRuntime);
    }

    internal static VirtualizationBasedSecurityStatus GetStatus(
        RegistryHive hive,
        string keyPrefix,
        Func<(bool Succeeded, string? LaunchType)> bcdQuery,
        Func<(int? VbsStatus, bool? HypervisorPresent)>? runtimeQuery = null
    )
    {
        var (bcdOk, launchType) = bcdQuery();

        using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        var controlVbs = ReadDword(baseKey, CombinePath(keyPrefix, ControlDeviceGuardKeyPath), EnableVbsValueName);
        var policyVbs = ReadDword(baseKey, CombinePath(keyPrefix, PolicyDeviceGuardKeyPath), EnableVbsValueName);
        var controlLsa = ReadDword(baseKey, CombinePath(keyPrefix, ControlLsaKeyPath), LsaCfgFlagsValueName);
        var policyLsa = ReadDword(baseKey, CombinePath(keyPrefix, PolicyDeviceGuardKeyPath), LsaCfgFlagsValueName);
        var hvci = ReadDword(baseKey, CombinePath(keyPrefix, HvciKeyPath), HvciEnabledValueName);

        var status = new VirtualizationBasedSecurityStatus(
            bcdOk,
            launchType,
            controlVbs,
            policyVbs,
            controlLsa,
            policyLsa,
            hvci
        );
        if (!status.NeedsRuntimeCheck || runtimeQuery is null)
            return status;

        var (vbs, hypervisor) = runtimeQuery();
        return status with { RuntimeVbsStatus = vbs, HypervisorPresent = hypervisor };
    }

    private static (int? VbsStatus, bool? HypervisorPresent) QueryRuntime()
    {
        try
        {
            var result = PowerShellRunner.Run(
                """
                $ErrorActionPreference = 'Stop'
                $vbs = (Get-CimInstance -Namespace root\Microsoft\Windows\DeviceGuard -ClassName Win32_DeviceGuard).VirtualizationBasedSecurityStatus
                $hypervisor = (Get-CimInstance -ClassName Win32_ComputerSystem -Property HypervisorPresent).HypervisorPresent
                "$vbs|$hypervisor"
                """,
                timeoutMs: 10_000
            );
            var fields = result.StdOut.Trim().Split('|');
            if (result.Succeeded && fields.Length == 2
                && int.TryParse(fields[0], out var vbs)
                && bool.TryParse(fields[1], out var hypervisor))
                return (vbs, hypervisor);
        }
        catch (Exception)
        {
            // CIM or PowerShell may be unavailable. Unknown state must not count as disabled.
        }

        return (null, null);
    }

    public static bool SetDisabled(bool disable)
    {
        return SetDisabled(
            disable,
            RegistryHive.LocalMachine,
            "",
            QueryHypervisorLaunchType,
            SetHypervisorLaunchType
        );
    }

    internal static bool SetDisabled(
        bool disable,
        RegistryHive hive,
        string keyPrefix,
        Func<(bool Succeeded, string? LaunchType)> bcdQuery,
        Func<bool, bool> bcdSetOff
    )
    {
        if (!bcdSetOff(disable))
            return false;

        using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);

        if (disable)
        {
            WriteDword(baseKey, CombinePath(keyPrefix, ControlDeviceGuardKeyPath), EnableVbsValueName, 0);
            WriteDword(baseKey, CombinePath(keyPrefix, PolicyDeviceGuardKeyPath), EnableVbsValueName, 0);
            WriteDword(baseKey, CombinePath(keyPrefix, ControlLsaKeyPath), LsaCfgFlagsValueName, 0);
            WriteDword(baseKey, CombinePath(keyPrefix, PolicyDeviceGuardKeyPath), LsaCfgFlagsValueName, 0);
        }
        else
        {
            DeleteValue(baseKey, CombinePath(keyPrefix, ControlDeviceGuardKeyPath), EnableVbsValueName);
            DeleteValue(baseKey, CombinePath(keyPrefix, PolicyDeviceGuardKeyPath), EnableVbsValueName);
            DeleteValue(baseKey, CombinePath(keyPrefix, ControlLsaKeyPath), LsaCfgFlagsValueName);
            DeleteValue(baseKey, CombinePath(keyPrefix, PolicyDeviceGuardKeyPath), LsaCfgFlagsValueName);
        }

        var status = GetStatus(hive, keyPrefix, bcdQuery);
        return status.IsDisabled == disable;
    }

    internal static string? ParseHypervisorLaunchType(string bcdOutput)
    {
        if (string.IsNullOrEmpty(bcdOutput))
            return null;

        using var reader = new StringReader(bcdOutput);
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (
                parts.Length >= 2
                && parts[0].Equals("hypervisorlaunchtype", StringComparison.OrdinalIgnoreCase)
            )
            {
                return parts[1];
            }
        }

        return null;
    }

    private static (bool Succeeded, string? LaunchType) QueryHypervisorLaunchType()
    {
        var (exitCode, stdout) = RunBcdEdit("/enum {current}");
        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            return (false, null);

        return (true, ParseHypervisorLaunchType(stdout));
    }

    private static bool SetHypervisorLaunchType(bool off)
    {
        var args = off
            ? "/set {current} hypervisorlaunchtype off"
            : "/set {current} hypervisorlaunchtype auto";
        var (exitCode, _) = RunBcdEdit(args);
        return exitCode == 0;
    }

    private static (int ExitCode, string StdOut) RunBcdEdit(string arguments)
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
                return (-1, "");

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(BcdTimeoutMs))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(2_000);
                }
                catch
                {
                    // Best-effort cleanup on timeout.
                }

                try { Task.WhenAll(stdoutTask, stderrTask).Wait(1_000); } catch { }
                return (-1, "");
            }

            var stdout = stdoutTask.GetAwaiter().GetResult();
            _ = stderrTask.GetAwaiter().GetResult();
            return (process.ExitCode, stdout);
        }
        catch
        {
            return (-1, "");
        }
    }

    private static string CombinePath(string keyPrefix, string subPath)
    {
        return string.IsNullOrEmpty(keyPrefix) ? subPath : $@"{keyPrefix}\{subPath}";
    }

    private static int? ReadDword(RegistryKey baseKey, string subPath, string valueName)
    {
        using var key = baseKey.OpenSubKey(subPath, writable: false);
        var raw = key?.GetValue(valueName);
        return raw switch
        {
            int intValue => intValue,
            long longValue => unchecked((int)longValue),
            _ => null,
        };
    }

    private static void WriteDword(RegistryKey baseKey, string subPath, string valueName, int value)
    {
        using var key = baseKey.CreateSubKey(subPath, writable: true);
        key.SetValue(valueName, value, RegistryValueKind.DWord);
    }

    private static void DeleteValue(RegistryKey baseKey, string subPath, string valueName)
    {
        using var key = baseKey.OpenSubKey(subPath, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }
}
