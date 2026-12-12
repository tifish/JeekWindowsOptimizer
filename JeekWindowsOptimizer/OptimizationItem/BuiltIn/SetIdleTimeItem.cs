using PowerManagerAPI;

namespace JeekWindowsOptimizer;

public class SetIdleTimeItem : OptimizationItem
{
    public override string GroupNameKey => "System";
    public override string NameKey => "SetIdleTimeName";
    public override string DescriptionKey => "SetIdleTimeDescription";

    public SetIdleTimeItem()
    {
        Category = OptimizationItemCategory.Personal;
    }

    public override async Task Initialize()
    {
        IsOptimized = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () =>
            {
                var plan = PowerManager.GetActivePlan();
                return GetSleepTime(plan) == 0 && GetHibernateTime(plan) == 0;
            }
        );
    }

    protected override Task<bool> IsOptimizedChanging(bool value)
    {
        return OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            () =>
            {
                if (!value)
                    return false;

                var plan = PowerManager.GetActivePlan();
                SetSleepTime(plan, 0);
                SetHibernateTime(plan, 0);
                return GetSleepTime(plan) == 0 && GetHibernateTime(plan) == 0;
            }
        );
    }

    public static int SleepTime
    {
        get => GetSleepTime(PowerManager.GetActivePlan());
        set => SetSleepTime(PowerManager.GetActivePlan(), value);
    }

    public static int HibernateTime
    {
        get => GetHibernateTime(PowerManager.GetActivePlan());
        set => SetHibernateTime(PowerManager.GetActivePlan(), value);
    }

    private static int GetSleepTime(Guid plan) =>
        (int)
            PowerManager.GetPlanSetting(
                plan,
                SettingSubgroup.SLEEP_SUBGROUP,
                Setting.STANDBYIDLE,
                PowerSource.AC
            );

    private static void SetSleepTime(Guid plan, int value) =>
        PowerManager.SetPlanSetting(
            plan,
            SettingSubgroup.SLEEP_SUBGROUP,
            Setting.STANDBYIDLE,
            PowerSource.AC,
            (uint)value
        );

    private static int GetHibernateTime(Guid plan) =>
        (int)
            PowerManager.GetPlanSetting(
                plan,
                SettingSubgroup.SLEEP_SUBGROUP,
                Setting.HIBERNATEIDLE,
                PowerSource.AC
            );

    private static void SetHibernateTime(Guid plan, int value) =>
        PowerManager.SetPlanSetting(
            plan,
            SettingSubgroup.SLEEP_SUBGROUP,
            Setting.HIBERNATEIDLE,
            PowerSource.AC,
            (uint)value
        );
}

