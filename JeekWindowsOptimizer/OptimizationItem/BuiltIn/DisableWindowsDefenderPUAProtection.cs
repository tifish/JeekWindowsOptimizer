using JeekTools;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZLogger;

namespace JeekWindowsOptimizer;

public class DisableWindowsDefenderPUAProtectionItem : OptimizationItem
{
    private static readonly ILogger Log =
        LogManager.CreateLogger<DisableWindowsDefenderPUAProtectionItem>();

    public override string GroupNameKey => "System";
    public override string NameKey => "DisableWindowsDefenderPUAProtectionName";

    public override string DescriptionKey => "DisableWindowsDefenderPUAProtectionDescription";

    public DisableWindowsDefenderPUAProtectionItem()
    {
        Category = OptimizationItemCategory.Antivirus;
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
            OptimizationExecutionAffinity.ExclusiveBackground,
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
            (@"SOFTWARE\Policies\Microsoft\Windows Defender", "PUAProtection"),
            (@"SOFTWARE\Policies\Microsoft\Windows Defender\MpEngine", "MpEnablePus"),
            (@"SOFTWARE\Microsoft\Windows Defender", "PUAProtection"),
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

    protected override async Task<bool> IsOptimizedChanging(bool value)
    {
        return await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            async () =>
            {
                try
                {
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
