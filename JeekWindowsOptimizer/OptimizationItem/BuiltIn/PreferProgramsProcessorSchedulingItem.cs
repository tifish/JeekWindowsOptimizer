using JeekTools;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZLogger;

namespace JeekWindowsOptimizer;

public sealed class PreferProgramsProcessorSchedulingItem : OptimizationItem
{
    private static readonly ILogger Log =
        LogManager.CreateLogger<PreferProgramsProcessorSchedulingItem>();

    internal const string PriorityControlSubKey =
        @"SYSTEM\CurrentControlSet\Control\PriorityControl";
    internal const string ValueName = "Win32PrioritySeparation";
    private const string ProductOptionsSubKey =
        @"SYSTEM\CurrentControlSet\Control\ProductOptions";
    internal const int ExplicitProgramsValue = 38; // 0x26: Short (2), Variable (1), 3x boost (2)
    internal const int DefaultValue = 2; // 0x02: SKU-default length (0), SKU-default type (0), 3x boost (2)

    public override string GroupNameKey => "Performance";
    public override string NameKey => "PreferProgramsProcessorSchedulingName";
    public override string DescriptionKey => "PreferProgramsProcessorSchedulingDescription";

    /// <summary>
    ///     Bit layout of Win32PrioritySeparation:
    ///     bits 5..4: quantum length (0 = SKU default [short on client, long on server], 1 = long, 2 = short)
    ///     bits 3..2: quantum type (0 = SKU default [variable on client, fixed on server], 1 = variable, 2 = fixed)
    ///     bits 1..0: foreground boost (2 = 3x boost)
    /// </summary>
    internal static bool IsOptimizedValue(int? rawValue, bool isClientWindows)
    {
        var v = rawValue ?? DefaultValue;
        var quantumLength = (v >> 4) & 3;
        var quantumType = (v >> 2) & 3;
        var foregroundBoost = v & 3;

        var isShort = quantumLength == 2 || (quantumLength == 0 && isClientWindows);
        var isVariable = quantumType == 1 || (quantumType == 0 && isClientWindows);
        return isShort && isVariable && foregroundBoost == 2;
    }

    internal static bool IsClientWindows()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ProductOptionsSubKey);
            var productType = key?.GetValue("ProductType") as string;
            return string.Equals(productType, "WinNT", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to read ProductType; assuming client Windows");
            return true;
        }
    }

    private static int? ReadRawValue()
    {
        using var key = Registry.LocalMachine.OpenSubKey(PriorityControlSubKey);
        return key?.GetValue(ValueName) is int value ? value : null;
    }

    public override async Task Initialize()
    {
        IsOptimized = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () => IsOptimizedValue(ReadRawValue(), IsClientWindows())
        );
    }

    protected override async Task<bool> IsOptimizedChanging(bool value)
    {
        return await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () =>
            {
                try
                {
                    using var key = Registry.LocalMachine.CreateSubKey(PriorityControlSubKey);
                    if (key is null)
                        return false;

                    var target = value ? ExplicitProgramsValue : DefaultValue;
                    key.SetValue(ValueName, target, RegistryValueKind.DWord);

                    if (value)
                        return ReadRawValue() == ExplicitProgramsValue;

                    // On client Windows, default value 2 still resolves to foreground-prioritized scheduling,
                    // so returning false keeps the toggle in the optimized state.
                    return !IsOptimizedValue(DefaultValue, IsClientWindows());
                }
                catch (Exception ex)
                {
                    Log.ZLogError(ex, $"Failed to write Win32PrioritySeparation");
                    return false;
                }
            }
        );
    }
}
