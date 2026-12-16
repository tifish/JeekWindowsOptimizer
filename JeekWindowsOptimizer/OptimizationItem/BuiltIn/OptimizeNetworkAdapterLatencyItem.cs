namespace JeekWindowsOptimizer;

public sealed class OptimizeNetworkAdapterLatencyItem : OptimizationItem
{
    public override string GroupNameKey => "Network";
    public override string NameKey => "OptimizeNetworkAdapterLatencyName";
    public override string DescriptionKey => "OptimizeNetworkAdapterLatencyDescription";

    public override async Task Initialize()
    {
        IsOptimized = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () => NetworkAdapterLatencyManagement.AreAllOptimized()
        );
    }

    protected override Task<bool> IsOptimizedChanging(bool value)
    {
        return OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            () => NetworkAdapterLatencyManagement.Apply(value)
        );
    }
}
