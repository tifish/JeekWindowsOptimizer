using System.Text;
using Microsoft.Win32;

namespace JeekWindowsOptimizer.Mcp;

internal static class VbsProbe
{
    private const string SyntheticProbeKeyPrefix =
        @"Software\JeekWindowsOptimizer\DebugProbe\Vbs";

    public static async Task<string> DescribeStatusAsync(MainViewModel vm)
    {
        var status = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            VirtualizationBasedSecurity.GetStatus
        );

        var sb = new StringBuilder();
        sb.AppendLine($"bcdQuerySucceeded={status.BcdQuerySucceeded}");
        sb.AppendLine($"hypervisorLaunchType={status.HypervisorLaunchType ?? "unset"}");
        sb.AppendLine($"isHypervisorLaunchOff={status.IsHypervisorLaunchOff}");
        sb.AppendLine($"runtimeCheckRequired={status.NeedsRuntimeCheck}");
        sb.AppendLine($"runtimeVbsStatus={status.RuntimeVbsStatus?.ToString() ?? "unknown"}");
        sb.AppendLine($"hypervisorPresent={status.HypervisorPresent?.ToString() ?? "unknown"}");
        sb.AppendLine($"controlVbsEnabled={FormatNullableInt(status.ControlVbsEnabled)}");
        sb.AppendLine($"policyVbsEnabled={FormatNullableInt(status.PolicyVbsEnabled)}");
        sb.AppendLine($"controlLsaCfgFlags={FormatNullableInt(status.ControlLsaCfgFlags)}");
        sb.AppendLine($"policyLsaCfgFlags={FormatNullableInt(status.PolicyLsaCfgFlags)}");
        sb.AppendLine($"hvciEnabled={FormatNullableInt(status.HvciEnabled)}");
        sb.AppendLine($"isDisabled={status.IsDisabled}");

        var found = FindDisableVbsItem(vm);
        if (found is { } entry)
        {
            sb.AppendLine(
                $"item=[{entry.Category}] {entry.Item.GroupNameKey}/{entry.Item.NameKey}: "
                    + $"optimized={entry.Item.IsOptimized} checked={entry.Item.IsChecked} "
                    + $"shouldReboot={entry.Item.ShouldReboot} path={entry.Path}"
            );
            sb.AppendLine($"itemName={entry.Item.Name}");
        }
        else
        {
            sb.AppendLine("item=missing");
        }

        return sb.ToString();
    }

    public static async Task<string> RunProbeAsync(MainViewModel vm)
    {
        var sb = new StringBuilder();
        var failures = new List<string>();

        var liveStatus = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            VirtualizationBasedSecurity.GetStatus
        );

        var found = FindDisableVbsItem(vm);
        Check(found is not null, "DisableVbsItem is not registered in MainViewModel", failures);
        if (found is { } entry)
        {
            Check(
                entry.Category == "Personal"
                    && entry.Item.Category == OptimizationItemCategory.Personal,
                $"DisableVbsItem should be in Personal category, got {entry.Category}/{entry.Item.Category}",
                failures
            );
            Check(
                entry.Item.GroupNameKey == "Kernel",
                $"DisableVbsItem should be in Kernel group, got {entry.Item.GroupNameKey}",
                failures
            );
            Check(entry.Item.ShouldReboot, "DisableVbsItem should set ShouldReboot=true", failures);
            Check(
                !string.IsNullOrWhiteSpace(entry.Item.Name)
                    && entry.Item.Name != entry.Item.NameKey,
                $"DisableVbsItem Name localization missing: {entry.Item.Name}",
                failures
            );
            Check(
                !string.IsNullOrWhiteSpace(entry.Item.Description)
                    && entry.Item.Description != entry.Item.DescriptionKey,
                $"DisableVbsItem Description localization missing: {entry.Item.Description}",
                failures
            );
            Check(
                entry.Item.IsOptimized == liveStatus.IsDisabled,
                $"DisableVbsItem.IsOptimized ({entry.Item.IsOptimized}) != live status ({liveStatus.IsDisabled})",
                failures
            );
            sb.AppendLine(
                $"live_registration: [{entry.Category}] {entry.Item.GroupNameKey}/{entry.Item.NameKey} optimized={entry.Item.IsOptimized} liveDisabled={liveStatus.IsDisabled}"
            );
        }

        await RunSyntheticProbeAsync(sb, failures);

        sb.AppendLine();
        sb.AppendLine(
            failures.Count == 0
                ? "RESULT: PASS"
                : $"RESULT: FAIL ({failures.Count} failure(s): {string.Join("; ", failures)})"
        );
        return sb.ToString();
    }

    private static Task RunSyntheticProbeAsync(StringBuilder sb, List<string> failures)
    {
        return OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            () =>
            {
                // 1. BCD parser checks.
                Check(
                    VirtualizationBasedSecurity.ParseHypervisorLaunchType("") is null,
                    "empty bcd output should parse as null",
                    failures
                );
                Check(
                    VirtualizationBasedSecurity.ParseHypervisorLaunchType(
                        "Windows 启动加载器\r\n-------------------\r\nidentifier              {current}\r\nnx                      OptIn\r\n"
                    ) is null,
                    "bcd output without hypervisorlaunchtype should parse as null",
                    failures
                );
                Check(
                    string.Equals(
                        VirtualizationBasedSecurity.ParseHypervisorLaunchType(
                            "Windows 启动加载器\r\nidentifier              {current}\r\nhypervisorlaunchtype    Off\r\n"
                        ),
                        "Off",
                        StringComparison.Ordinal
                    ),
                    "bcd output with hypervisorlaunchtype Off should parse as Off",
                    failures
                );
                Check(
                    string.Equals(
                        VirtualizationBasedSecurity.ParseHypervisorLaunchType(
                            "  HYPERVISORLAUNCHTYPE\tAuto  \n"
                        ),
                        "Auto",
                        StringComparison.Ordinal
                    ),
                    "bcd parser should handle mixed case and tabs",
                    failures
                );

                // 2. Isolated HKCU + mock BCD apply / partial / failure / revert checks.
                var probePath = $@"{SyntheticProbeKeyPrefix}\{Guid.NewGuid():N}";
                using var hkcu = RegistryKey.OpenBaseKey(
                    RegistryHive.CurrentUser,
                    RegistryView.Registry64
                );

                try
                {
                    string? mockBcdValue = null;
                    var mockBcdQueryOk = true;
                    (bool, string?) MockQuery() => (mockBcdQueryOk, mockBcdValue);
                    bool MockSet(bool off)
                    {
                        mockBcdValue = off ? "Off" : "Auto";
                        return true;
                    }

                    // Initial empty state -> not disabled.
                    var initial = VirtualizationBasedSecurity.GetStatus(
                        RegistryHive.CurrentUser,
                        probePath,
                        MockQuery
                    );
                    Check(!initial.IsDisabled, "empty synthetic state should not be disabled", failures);

                    // BCD write failure must abort before writing registry keys.
                    var failResult = VirtualizationBasedSecurity.SetDisabled(
                        true,
                        RegistryHive.CurrentUser,
                        probePath,
                        MockQuery,
                        _ => false
                    );
                    Check(!failResult, "SetDisabled(true) must return false when bcdedit fails", failures);
                    var afterFail = VirtualizationBasedSecurity.GetStatus(
                        RegistryHive.CurrentUser,
                        probePath,
                        MockQuery
                    );
                    Check(
                        afterFail.ControlVbsEnabled is null
                            && afterFail.PolicyVbsEnabled is null
                            && afterFail.ControlLsaCfgFlags is null
                            && afterFail.PolicyLsaCfgFlags is null
                            && afterFail.HvciEnabled is null,
                        "failed bcdedit must not partially write registry values",
                        failures
                    );

                    // Pre-seed HVCI = 1 (unoptimized in DisableKernelMemoryIntegrityProtection)
                    // to verify DisableVbs neither depends on nor alters HVCI.
                    using (var hvciKey = hkcu.CreateSubKey($@"{probePath}\{VirtualizationBasedSecurity.HvciKeyPath}"))
                    {
                        hvciKey.SetValue(
                            VirtualizationBasedSecurity.HvciEnabledValueName,
                            1,
                            RegistryValueKind.DWord
                        );
                    }

                    // Optimize -> 4 VBS/LSA registry values = 0, BCD = Off, HVCI stays 1.
                    Check(
                        VirtualizationBasedSecurity.SetDisabled(
                            true,
                            RegistryHive.CurrentUser,
                            probePath,
                            MockQuery,
                            MockSet
                        ),
                        "SetDisabled(true) returned false on synthetic fixture",
                        failures
                    );
                    var afterOptimize = VirtualizationBasedSecurity.GetStatus(
                        RegistryHive.CurrentUser,
                        probePath,
                        MockQuery
                    );
                    Check(
                        afterOptimize.IsDisabled
                            && afterOptimize.HypervisorLaunchType == "Off"
                            && afterOptimize.ControlVbsEnabled == 0
                            && afterOptimize.PolicyVbsEnabled == 0
                            && afterOptimize.ControlLsaCfgFlags == 0
                            && afterOptimize.PolicyLsaCfgFlags == 0
                            && afterOptimize.HvciEnabled == 1,
                        "synthetic state should be disabled after SetDisabled(true) while preserving HVCI=1",
                        failures
                    );

                    // Only a missing BCD option with all four registry values disabled can use CIM.
                    var runtimeCalls = 0;
                    VirtualizationBasedSecurityStatus ReadWithRuntime(int? vbs, bool? hypervisor) =>
                        VirtualizationBasedSecurity.GetStatus(
                            RegistryHive.CurrentUser,
                            probePath,
                            MockQuery,
                            () =>
                            {
                                runtimeCalls++;
                                return (vbs, hypervisor);
                            }
                        );

                    Check(ReadWithRuntime(2, true).IsDisabled, "Off must allow a pending reboot", failures);
                    mockBcdValue = "Auto";
                    Check(!ReadWithRuntime(0, false).IsDisabled, "Auto must override runtime state", failures);
                    mockBcdValue = null;
                    mockBcdQueryOk = false;
                    Check(!ReadWithRuntime(0, false).IsDisabled, "BCD failure must not use CIM", failures);
                    Check(runtimeCalls == 0, "Unexpected runtime query for explicit or failed BCD", failures);
                    mockBcdQueryOk = true;
                    var fallback = ReadWithRuntime(0, false);
                    Check(fallback.IsDisabled && runtimeCalls == 1, "Unset BCD with both services off", failures);
                    Check(!(fallback with { PolicyLsaCfgFlags = 1 }).IsDisabled, "LSA policy enabled", failures);
                    Check(!(fallback with { ControlVbsEnabled = null }).IsDisabled, "Missing VBS setting", failures);
                    Check(!ReadWithRuntime(1, false).IsDisabled, "VBS enabled but not running", failures);
                    Check(!ReadWithRuntime(2, false).IsDisabled, "VBS running", failures);
                    Check(!ReadWithRuntime(0, true).IsDisabled, "Hypervisor present", failures);
                    Check(!ReadWithRuntime(null, false).IsDisabled, "Unknown VBS state", failures);
                    Check(!ReadWithRuntime(0, null).IsDisabled, "Unknown hypervisor state", failures);

                    // Revert -> BCD = Auto, 4 DeviceGuard/LSA values removed, HVCI still preserved as 1.
                    Check(
                        VirtualizationBasedSecurity.SetDisabled(
                            false,
                            RegistryHive.CurrentUser,
                            probePath,
                            MockQuery,
                            MockSet
                        ),
                        "SetDisabled(false) returned false on synthetic fixture",
                        failures
                    );
                    var afterRevert = VirtualizationBasedSecurity.GetStatus(
                        RegistryHive.CurrentUser,
                        probePath,
                        MockQuery
                    );
                    Check(
                        !afterRevert.IsDisabled
                            && afterRevert.HypervisorLaunchType == "Auto"
                            && afterRevert.ControlVbsEnabled is null
                            && afterRevert.PolicyVbsEnabled is null
                            && afterRevert.ControlLsaCfgFlags is null
                            && afterRevert.PolicyLsaCfgFlags is null
                            && afterRevert.HvciEnabled == 1,
                        "SetDisabled(false) should restore BCD=Auto, remove VBS/LSA keys, and preserve HVCI=1",
                        failures
                    );

                    // Also verify HVCI=0 (optimized in DisableKernelMemoryIntegrityProtection) stays 0 across optimize + revert.
                    using (var hvciKey = hkcu.CreateSubKey($@"{probePath}\{VirtualizationBasedSecurity.HvciKeyPath}"))
                    {
                        hvciKey.SetValue(
                            VirtualizationBasedSecurity.HvciEnabledValueName,
                            0,
                            RegistryValueKind.DWord
                        );
                    }
                    Check(
                        VirtualizationBasedSecurity.SetDisabled(
                            true,
                            RegistryHive.CurrentUser,
                            probePath,
                            MockQuery,
                            MockSet
                        )
                            && VirtualizationBasedSecurity.GetStatus(
                                RegistryHive.CurrentUser,
                                probePath,
                                MockQuery
                            ).HvciEnabled == 0
                            && VirtualizationBasedSecurity.SetDisabled(
                                false,
                                RegistryHive.CurrentUser,
                                probePath,
                                MockQuery,
                                MockSet
                            )
                            && VirtualizationBasedSecurity.GetStatus(
                                RegistryHive.CurrentUser,
                                probePath,
                                MockQuery
                            ).HvciEnabled == 0,
                        "SetDisabled(true/false) must preserve HVCI=0 when DisableKernelMemoryIntegrityProtection is optimized",
                        failures
                    );

                    sb.AppendLine(
                        "synthetic_vbs_probe: checked BCD parsing, query failures, unset BCD runtime checks, explicit Off/Auto, registry requirements, optimize, revert and HVCI preservation."
                    );
                }
                finally
                {
                    hkcu.DeleteSubKeyTree(probePath, throwOnMissingSubKey: false);
                }
            }
        );
    }

    private static (string Category, DisableVbsItem Item, string Path)? FindDisableVbsItem(
        MainViewModel vm
    )
    {
        var categories = new (string Name, string CollectionProp, List<OptimizationGroup> Groups)[]
        {
            ("Optimizing", "OptimizingGroups", vm.OptimizingGroups),
            ("Antivirus", "AntivirusGroups", vm.AntivirusGroups),
            ("Personal", "PersonalGroups", vm.PersonalGroups),
        };

        foreach (var (category, prop, groups) in categories)
        {
            for (var gi = 0; gi < groups.Count; gi++)
            {
                var group = groups[gi];
                for (var ii = 0; ii < group.Items.Count; ii++)
                {
                    if (group.Items[ii] is DisableVbsItem item)
                        return (category, item, $"MainVm.{prop}[{gi}].Items[{ii}]");
                }
            }
        }

        return null;
    }

    private static string FormatNullableInt(int? value) => value?.ToString() ?? "unset";

    private static void Check(bool condition, string message, List<string> failures)
    {
        if (!condition)
            failures.Add(message);
    }
}
