using Microsoft.Win32;

namespace JeekWindowsOptimizer;

/// <summary>
/// Disables NTFS LastAccessTime updates (<c>DisableLastAccess = 1</c>).
/// On Windows 10 1803+, <c>NtfsDisableLastAccessUpdate</c> is a bitfield:
/// bit0 = disable updates, bit1 = system managed, bit31 = flags initialized.
/// Writing plain <c>1</c> is rewritten at boot to system-managed
/// <c>0x80000003</c>, so status checks that require exact <c>1</c> fail after reboot.
/// We apply <c>fsutil behavior set disableLastAccess 1</c> (writing <c>0x80000001</c>:
/// user managed, disabled, flags initialized, effective immediately) with a direct
/// registry fallback, and verify the low two bits equal <c>1</c> (DisableLastAccess = 1).
/// </summary>
public class DisableNtfsLastAccessUpdateItem : OptimizationItem
{
    internal const string FileSystemSubKeyPath = @"SYSTEM\CurrentControlSet\Control\FileSystem";
    internal const string ValueName = "NtfsDisableLastAccessUpdate";

    private const int DisableBit = 0x1;
    private const int SystemManagedBit = 0x2;
    private const int ModeMask = DisableBit | SystemManagedBit;
    private const int FlagsInitializedBit = unchecked((int)0x80000000);

    /// <summary>User managed, Last Access updates disabled, flags initialized (DisableLastAccess = 1).</summary>
    internal const int OptimizedValue = FlagsInitializedBit | DisableBit; // 0x80000001

    /// <summary>System managed default style (DisableLastAccess = 2).</summary>
    internal const int UnoptimizedValue = FlagsInitializedBit | SystemManagedBit; // 0x80000002

    public override string GroupNameKey => "Storage";
    public override string NameKey => "DisableNtfsLastAccessUpdateName";
    public override string DescriptionKey => "DisableNtfsLastAccessUpdateDescription";

    public override async Task Initialize()
    {
        IsOptimized = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () => IsLastAccessDisabled(Registry.LocalMachine, FileSystemSubKeyPath)
        );
    }

    protected override Task<bool> IsOptimizedChanging(bool value)
    {
        return OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () =>
            {
                var fsutilSucceeded = EnableNtfsTrimItem.TryRunFsutil(
                    value ? "behavior set disableLastAccess 1" : "behavior set disableLastAccess 2"
                );
                if (!fsutilSucceeded)
                    ApplyRegistryState(Registry.LocalMachine, FileSystemSubKeyPath, value);

                return IsLastAccessDisabled(Registry.LocalMachine, FileSystemSubKeyPath) == value;
            }
        );
    }

    internal static bool IsLastAccessDisabled(RegistryKey root, string subKeyPath)
    {
        using var key = root.OpenSubKey(subKeyPath, writable: false);
        if (key?.GetValue(ValueName) is not int current)
            return false;

        return (current & ModeMask) == DisableBit;
    }

    internal static void ApplyRegistryState(RegistryKey root, string subKeyPath, bool disabled)
    {
        using var key = root.CreateSubKey(subKeyPath, writable: true);
        key?.SetValue(ValueName, disabled ? OptimizedValue : UnoptimizedValue, RegistryValueKind.DWord);
    }
}
