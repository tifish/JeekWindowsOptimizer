using System.Runtime.InteropServices;

namespace JeekWindowsOptimizer;

public static class Battery
{
    private const byte BatteryFlagNoSystemBattery = 128;
    private const byte BatteryFlagUnknown = 255;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus lpSystemPowerStatus);

    public static Task<bool> HasBatteryAsync()
    {
        return OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            HasBattery
        );
    }

    public static bool HasBattery()
    {
        if (!GetSystemPowerStatus(out var status))
            return false;

        return (status.BatteryFlag & BatteryFlagNoSystemBattery) == 0
            && status.BatteryFlag != BatteryFlagUnknown;
    }
}
