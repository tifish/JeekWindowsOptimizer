using JeekTools;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZLogger;

namespace JeekWindowsOptimizer;

public class DisableWindowsDefenderPUAProtectionItem : OptimizationItem
{
    private static readonly ILogger Log =
        LogManager.CreateLogger<DisableWindowsDefenderPUAProtectionItem>();

    private const string PolicyKeyPath = @"SOFTWARE\Policies\Microsoft\Windows Defender";
    private const string LegacyPolicyKeyPath = @"SOFTWARE\Policies\Microsoft\Windows Defender\MpEngine";
    private const string LocalKeyPath = @"SOFTWARE\Microsoft\Windows Defender";

    public override string GroupNameKey => "WindowsSecurity";
    public override string NameKey => "DisableWindowsDefenderPUAProtectionName";

    public override string DescriptionKey => "DisableWindowsDefenderPUAProtectionDescription";

    public DisableWindowsDefenderPUAProtectionItem()
    {
        Category = OptimizationItemCategory.Antivirus;
        ShouldTurnOffTamperProtection = true;
    }

    public override async Task Initialize()
    {
        var fromRegistry = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            ReadPuaProtectionFromRegistry
        );
        if (fromRegistry is { } value)
        {
            IsOptimized = value == 0;
            return;
        }

        var isOptimized = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            async () =>
            {
                var result = await PowerShellRunner.RunAsync(
                    "(Get-MpPreference).PUAProtection",
                    timeoutMs: 30_000
                );
                if (!result.Succeeded || !int.TryParse(result.StdOut.Trim(), out var parsed))
                    throw new InvalidOperationException(
                        $"Get-MpPreference failed: {result.StdErr.Trim()}"
                    );
                return parsed == 0;
            }
        );
        IsOptimized = isOptimized;
    }

    private static int? ReadPuaProtectionFromRegistry()
    {
        (string KeyPath, string ValueName)[] sources =
        [
            (PolicyKeyPath, "PUAProtection"),
            (LegacyPolicyKeyPath, "MpEnablePus"),
            (LocalKeyPath, "PUAProtection"),
        ];

        foreach (var (keyPath, valueName) in sources)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(keyPath);
                if (key?.GetValue(valueName) is int value)
                    return value;
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Failed to read {keyPath}\\{valueName}");
            }
        }

        return null;
    }

    private static void SyncPolicyOverride(bool disablePua)
    {
        try
        {
            using var policyKey = Registry.LocalMachine.OpenSubKey(PolicyKeyPath, writable: true);
            if (policyKey?.GetValue("PUAProtection") is not null)
            {
                if (disablePua)
                    policyKey.SetValue("PUAProtection", 0, RegistryValueKind.DWord);
                else
                    policyKey.DeleteValue("PUAProtection", throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to update policy key {PolicyKeyPath}\\PUAProtection");
        }

        try
        {
            using var legacyKey = Registry.LocalMachine.OpenSubKey(LegacyPolicyKeyPath, writable: true);
            if (legacyKey?.GetValue("MpEnablePus") is not null)
            {
                if (disablePua)
                    legacyKey.SetValue("MpEnablePus", 0, RegistryValueKind.DWord);
                else
                    legacyKey.DeleteValue("MpEnablePus", throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to update policy key {LegacyPolicyKeyPath}\\MpEnablePus");
        }
    }

    protected override async Task<bool> IsOptimizedChanging(bool value)
    {
        return await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            async () =>
            {
                try
                {
                    SyncPolicyOverride(value);

                    var target = value ? 0 : 1;
                    var result = await PowerShellRunner.RunAsync(
                        $"Set-MpPreference -PUAProtection {target}",
                        timeoutMs: 30_000
                    );
                    if (!result.Succeeded)
                    {
                        Log.ZLogError($"Failed to call Set-MpPreference: {result.StdErr.Trim()}");
                        return false;
                    }

                    var current = ReadPuaProtectionFromRegistry();
                    if (current is { } regValue)
                        return (regValue == 0) == value;

                    return true;
                }
                catch (Exception ex)
                {
                    Log.ZLogError(ex, $"Failed to call Set-MpPreference");
                    return false;
                }
            }
        );
    }
}
