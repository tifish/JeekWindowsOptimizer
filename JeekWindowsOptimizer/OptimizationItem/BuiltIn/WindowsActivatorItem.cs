using JeekTools;

namespace JeekWindowsOptimizer;

public class WindowsActivatorItem : OptimizationItem
{
    public override string GroupNameKey => "UpdatesAndMaintenance";
    public override string NameKey => "WindowsActivatorName";

    public override string DescriptionKey => "WindowsActivatorDescription";

    private static readonly string ActivatorDirectory = Path.Join(
        AppPaths.ProgramDir,
        @"Tools\Activator"
    );

    public static bool IsAvailable =>
        File.Exists(Path.Join(ActivatorDirectory, "Activate.cmd"))
        && File.Exists(Path.Join(ActivatorDirectory, "Activator.rar"))
        && File.Exists(Path.Join(ActivatorDirectory, "UnRAR.exe"));

    public WindowsActivatorItem()
    {
        ShouldTurnOffOnAccessProtection = true;
    }

    public override async Task Initialize()
    {
        IsOptimized = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            IsWindowsActivated
        );
    }

    private static bool IsWindowsActivated()
    {
        try
        {
            var result = PowerShellRunner.Run(
                "Get-CimInstance -ClassName SoftwareLicensingProduct -Filter 'PartialProductKey IS NOT NULL' -ErrorAction SilentlyContinue "
                + "| Where-Object { $_.LicenseStatus -eq 1 } | Select-Object -First 1 -ExpandProperty LicenseStatus",
                timeoutMs: 20_000);
            return result.Succeeded && result.StdOut.Trim() == "1";
        }
        catch
        {
            return false;
        }
    }

    protected override async Task<bool> IsOptimizedChanging(bool value)
    {
        if (!value)
            return false;

        await Executor.RunAndWait(Path.Join(ActivatorDirectory, "Activate.cmd"));

        return await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            IsWindowsActivated
        );
    }
}
