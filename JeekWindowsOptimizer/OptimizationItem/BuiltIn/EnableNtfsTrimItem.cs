using System.Diagnostics;
using Microsoft.Win32;

namespace JeekWindowsOptimizer;

/// <summary>
/// Ensures NTFS TRIM (Delete Notify) is enabled so Windows sends TRIM commands to SSDs.
/// Windows stores this setting in <c>DisableDeleteNotification</c> under
/// <c>HKLM\SYSTEM\CurrentControlSet\Control\FileSystem</c> and enables TRIM by default
/// when the value is <c>0</c> or absent.
/// </summary>
public sealed class EnableNtfsTrimItem : OptimizationItem
{
    internal const string FileSystemSubKeyPath = @"SYSTEM\CurrentControlSet\Control\FileSystem";
    internal const string DisableDeleteNotificationValueName = "DisableDeleteNotification";
    internal const string LegacyDisableDeleteNotifyValueName = "DisableDeleteNotify";

    public override string GroupNameKey => "Storage";
    public override string NameKey => "EnableNtfsTrimName";
    public override string DescriptionKey => "EnableNtfsTrimDescription";

    public override async Task Initialize()
    {
        IsOptimized = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () => IsTrimEnabled(Registry.LocalMachine, FileSystemSubKeyPath)
        );
    }

    protected override Task<bool> IsOptimizedChanging(bool value)
    {
        return OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () => ApplyTrimSetting(value)
        );
    }

    internal static bool IsTrimEnabled(RegistryKey root, string subKeyPath)
    {
        using var key = root.OpenSubKey(subKeyPath, writable: false);
        if (key is null)
            return true;

        if (key.GetValue(DisableDeleteNotificationValueName) is int currentValue)
            return currentValue == 0;

        if (key.GetValue(LegacyDisableDeleteNotifyValueName) is int legacyValue)
            return legacyValue == 0;

        return true;
    }

    internal static void ApplyRegistryState(RegistryKey root, string subKeyPath, bool enabled)
    {
        using var key = root.CreateSubKey(subKeyPath, writable: true);
        if (key is null)
            return;

        var target = enabled ? 0 : 1;
        key.SetValue(DisableDeleteNotificationValueName, target, RegistryValueKind.DWord);

        // Clear any legacy DisableDeleteNotify override that would conflict with enabling TRIM.
        if (enabled && key.GetValue(LegacyDisableDeleteNotifyValueName) is int legacy && legacy != 0)
            key.SetValue(LegacyDisableDeleteNotifyValueName, 0, RegistryValueKind.DWord);
    }

    private static bool ApplyTrimSetting(bool enabled)
    {
        var fsutilSucceeded = TryRunFsutil($"behavior set disableDeleteNotify NTFS {(enabled ? 0 : 1)}");
        if (!fsutilSucceeded)
        {
            ApplyRegistryState(Registry.LocalMachine, FileSystemSubKeyPath, enabled);
        }
        else if (enabled)
        {
            using var key = Registry.LocalMachine.OpenSubKey(FileSystemSubKeyPath, writable: true);
            if (key?.GetValue(LegacyDisableDeleteNotifyValueName) is int legacy && legacy != 0)
                key.SetValue(LegacyDisableDeleteNotifyValueName, 0, RegistryValueKind.DWord);
        }

        return IsTrimEnabled(Registry.LocalMachine, FileSystemSubKeyPath) == enabled;
    }

    internal static bool TryRunFsutil(string arguments)
    {
        try
        {
            var fsutilPath = Path.Combine(Environment.SystemDirectory, "fsutil.exe");
            using var process = Process.Start(
                new ProcessStartInfo(fsutilPath, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
            );
            if (process is null)
                return false;

            if (!process.WaitForExit(10_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best effort cleanup on timeout.
                }

                return false;
            }

            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
