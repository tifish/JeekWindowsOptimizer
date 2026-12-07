namespace JeekWindowsOptimizer;

public class DisableVbsItem : OptimizationItem
{
    public override string GroupNameKey => "Kernel";
    public override string NameKey => "DisableVbsName";
    public override string DescriptionKey => "DisableVbsDescription";

    public DisableVbsItem()
    {
        Category = OptimizationItemCategory.Personal;
        ShouldReboot = true;
    }

    public override async Task Initialize()
    {
        IsOptimized = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () => VirtualizationBasedSecurity.GetStatus().IsDisabled
        );
    }

    protected override Task<bool> IsOptimizedChanging(bool value)
    {
        return OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () => VirtualizationBasedSecurity.SetDisabled(value)
        );
    }
}
