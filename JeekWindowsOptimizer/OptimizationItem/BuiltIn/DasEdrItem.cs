using Avalonia.Controls;
using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using MsBox.Avalonia;
using MsBox.Avalonia.Dto;
using MsBox.Avalonia.Enums;
using ZLogger;

namespace JeekWindowsOptimizer;

public sealed class DasEdrItem : OptimizationItem
{
    private static readonly ILogger Log = LogManager.CreateLogger<DasEdrItem>();

    public override string GroupNameKey => "ThirdParty";
    public override string NameKey => "DASEDRName";
    public override string DescriptionKey => "DASEDRDescription";

    public DasEdrItem()
    {
        Category = OptimizationItemCategory.Antivirus;
    }

    public override async Task Initialize()
    {
        IsOptimized = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () => !DasEdrCleaner.Detect().HasAnyArtifact
        );
    }

    public override void PrepareForSafeModeReboot()
    {
        DasEdrCleaner.RemoveSafeBootKeys();
    }

    protected override async Task<bool> IsOptimizedChanging(bool value)
    {
        ClearDeferredSafeModeFlags();

        if (!value)
            return false;

        var isSafeMode = EnvironmentHelper.IsSafeMode();
        var cleanup = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            () => DasEdrCleaner.Clean(isSafeMode)
        );

        if (cleanup.IsFullyCleaned)
        {
            if (isSafeMode)
            {
                if (InBatching)
                    ShouldReturnToNormalMode = true;
                else
                    await PromptReturnToNormalModeAsync();
            }
            else
            {
                ShouldReboot = cleanup.RequiresReboot;
            }

            return true;
        }

        var details = BuildFailureDetails(cleanup.Remaining);

        if (!isSafeMode)
        {
            if (InBatching)
            {
                ShouldRebootToSafeMode = true;
                SafeModeRebootReason = $"[{Name}]{details}";
                return false;
            }

            var choice = await ShowMessageBoxAsync(
                Localizer.Get("DasSafeModePrompt") + details,
                ButtonEnum.YesNo,
                Icon.Question
            );

            if (choice == ButtonResult.Yes)
            {
                var (configured, bcdDetail) = await OptimizationExecutionScheduler.RunAsync(
                    OptimizationExecutionAffinity.ExclusiveBackground,
                    () =>
                    {
                        DasEdrCleaner.RemoveSafeBootKeys();
                        var ok = SafeModeBootHelper.TrySetBootToSafeMode(out var detail);
                        return (ok, detail);
                    }
                );

                if (configured)
                {
                    Log.ZLogInformation($"Configured Safe Mode boot for DAS EDR removal; rebooting now.");
                    EnvironmentHelper.RebootSystem();
                }
                else
                {
                    Log.ZLogWarning($"Failed to configure Safe Mode boot: {bcdDetail}");
                    await ShowMessageBoxAsync(
                        string.Format(Localizer.Get("YunTianSafeModeConfigFailed"), bcdDetail),
                        ButtonEnum.Ok,
                        Icon.Error
                    );
                }
            }
        }
        else if (!InBatching)
        {
            await ShowMessageBoxAsync(
                Localizer.Get("DasSafeModeDeleteFailedHint") + details,
                ButtonEnum.Ok,
                Icon.Info
            );
        }

        return false;
    }

    private static async Task PromptReturnToNormalModeAsync()
    {
        var choice = await ShowMessageBoxAsync(
            Localizer.Get("DasSafeModeCleanedPrompt"),
            ButtonEnum.YesNo,
            Icon.Success
        );

        if (choice != ButtonResult.Yes)
            return;

        var (restored, bcdDetail) = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            () =>
            {
                var ok = SafeModeBootHelper.TrySetBootToNormalMode(out var detail);
                return (ok, detail);
            }
        );

        if (restored)
        {
            Log.ZLogInformation($"Restored normal boot mode after DAS EDR Safe Mode cleanup; rebooting now.");
            EnvironmentHelper.RebootSystem();
        }
        else
        {
            Log.ZLogWarning($"Failed to clear Safe Mode boot flag: {bcdDetail}");
            await ShowMessageBoxAsync(
                string.Format(Localizer.Get("YunTianNormalModeConfigFailed"), bcdDetail),
                ButtonEnum.Ok,
                Icon.Error
            );
        }
    }

    private static Task<ButtonResult> ShowMessageBoxAsync(
        string message,
        ButtonEnum buttons,
        Icon icon
    )
    {
        return OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Ui,
            () =>
                MessageBoxManager
                    .GetMessageBoxStandard(
                        new MessageBoxStandardParams
                        {
                            ContentTitle = MessageTitle,
                            ContentMessage = message,
                            ButtonDefinitions = buttons,
                            Icon = icon,
                            WindowStartupLocation = WindowStartupLocation.CenterScreen,
                            Topmost = true,
                            FontFamily = Localizer.Get("DefaultFontName"),
                        }
                    )
                    .ShowAsync()
        );
    }

    private static string BuildFailureDetails(DasEdrDetectionReport remaining)
    {
        var items = remaining.DescribeAllItems();
        if (items.Count == 0)
            return string.Empty;

        const int maxListed = 25;
        var lines = items.Take(maxListed).Select(item => $"  • {item}").ToList();
        if (items.Count > maxListed)
            lines.Add($"  • ... (+{items.Count - maxListed} more)");

        return "\n\n" + string.Join("\n", lines);
    }
}
