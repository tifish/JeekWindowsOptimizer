using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace JeekWindowsOptimizer.Mcp;

internal static class NetworkAndPerformanceProbe
{
    private const string SyntheticRegistryPrefix =
        @"Software\JeekWindowsOptimizer\DebugProbe\NetworkPerformanceReg";
    private const string SyntheticNicPrefix =
        @"Software\JeekWindowsOptimizer\DebugProbe\NetworkLatency";

    private const string SystemProfileSubKey =
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
    private const string PrefetchParamsSubKey =
        @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters";
    private const string MemoryManagementSubKey =
        @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
    private const string ActionCenterTaskPattern = @"\SoftLanding\**\ActionCenterDeferralTask*";

    private static readonly string[] TrackedNameKeys =
    [
        "DisableNetworkThrottlingName",
        "OptimizeNetworkAdapterLatencyName",
        "DisableEthernetPowerSavingName",
        "DisablePrefetcherName",
        "DisableActionCenterDeferralTaskName",
        "DisablePagingExecutiveName",
    ];

    public static async Task<string> DescribeStatusAsync(MainViewModel vm)
    {
        var sb = new StringBuilder();
        var items = FindTrackedItems(vm);

        sb.AppendLine($"registeredItems={items.Count}/{TrackedNameKeys.Length}");
        foreach (var (category, item) in items)
        {
            sb.AppendLine(
                $"[{category}] {item.GroupNameKey}/{item.NameKey}: "
                    + $"optimized={item.IsOptimized} checked={item.IsChecked} "
                    + $"shouldReboot={item.ShouldReboot} name=\"{item.Name}\""
            );
        }

        var (networkThrottling, prefetcher, pagingExec, matchedTasks, nicStatuses) =
            await OptimizationExecutionScheduler.RunAsync(
                OptimizationExecutionAffinity.Background,
                () => (
                    ReadDword(Registry.LocalMachine, SystemProfileSubKey, "NetworkThrottlingIndex"),
                    ReadDword(Registry.LocalMachine, PrefetchParamsSubKey, "EnablePrefetcher"),
                    ReadDword(Registry.LocalMachine, MemoryManagementSubKey, "DisablePagingExecutive"),
                    InspectTasks(ActionCenterTaskPattern),
                    NetworkAdapterLatencyManagement.GetTunablePhysicalAdapterStatuses()
                )
            );

        sb.AppendLine();
        sb.AppendLine("registry:");
        sb.AppendLine($"  NetworkThrottlingIndex={FormatDword(networkThrottling)}");
        sb.AppendLine($"  EnablePrefetcher={FormatDword(prefetcher)}");
        sb.AppendLine($"  DisablePagingExecutive={FormatDword(pagingExec)}");

        sb.AppendLine();
        sb.AppendLine($"actionCenterDeferralTasks={matchedTasks.Count}");
        foreach (var (path, canModify, enabled) in matchedTasks)
        {
            sb.AppendLine($"  {path}: canModify={canModify} enabled={enabled}");
        }

        sb.AppendLine();
        sb.AppendLine($"tunablePhysicalNetworkAdapters={nicStatuses.Count}");
        foreach (var adapter in nicStatuses)
        {
            sb.AppendLine(
                $"  [{adapter.SubKeyName}] {adapter.DriverDesc} (ifType={adapter.IfType}, guid={adapter.NetCfgInstanceId ?? "n/a"}): optimized={adapter.IsOptimized}"
            );
            foreach (var p in adapter.Params)
            {
                sb.AppendLine(
                    $"    param {p.Keyword}: current={p.CurrentValue} target={p.TargetValue} revert={p.RevertValue} optimized={p.IsOptimized}"
                );
            }
        }

        return sb.ToString();
    }

    public static async Task<string> RunProbeAsync(
        MainViewModel vm,
        bool includeLiveToggle,
        bool includeLiveNicToggle
    )
    {
        var sb = new StringBuilder();
        var failures = new List<string>();

        void Check(bool condition, string message)
        {
            if (condition)
                sb.AppendLine($"[PASS] {message}");
            else
            {
                failures.Add(message);
                sb.AppendLine($"[FAIL] {message}");
            }
        }

        VerifyRegisteredItems(vm, Check);

        await RunIsolatedRegistryProbeAsync(Check);
        await RunIsolatedBuiltInLogicProbeAsync(Check);
        await RunIsolatedScheduledTaskProbeAsync(Check);
        await RunIsolatedNicLatencyProbeAsync(Check);

        if (includeLiveToggle)
            await RunLiveNonNicToggleProbeAsync(vm, Check);

        if (includeLiveNicToggle)
            await RunLiveNicToggleProbeAsync(vm, Check);

        sb.AppendLine();
        sb.AppendLine(
            failures.Count == 0
                ? "RESULT: PASS"
                : $"RESULT: FAIL ({failures.Count} failure(s): {string.Join("; ", failures)})"
        );
        return sb.ToString();
    }

    private static void VerifyRegisteredItems(
        MainViewModel vm,
        Action<bool, string> check
    )
    {
        var byKey = FindTrackedItems(vm)
            .ToDictionary(x => x.Item.NameKey, x => x, StringComparer.Ordinal);

        void AssertItem(
            string key,
            string expectedCategory,
            string expectedGroup,
            bool expectedReboot,
            bool required
        )
        {
            if (!byKey.TryGetValue(key, out var entry))
            {
                if (required)
                    check(false, $"item {key} is registered");
                return;
            }

            var item = entry.Item;
            check(
                entry.Category == expectedCategory
                    && item.GroupNameKey == expectedGroup
                    && item.ShouldReboot == expectedReboot
                    && !string.IsNullOrWhiteSpace(item.Name)
                    && !string.IsNullOrWhiteSpace(item.Description),
                $"item {key} => [{expectedCategory}] {expectedGroup} shouldReboot={expectedReboot} localized"
            );
        }

        AssertItem("DisableNetworkThrottlingName", "Optimizing", "Network", true, required: true);
        AssertItem("DisablePrefetcherName", "Optimizing", "Storage", true, required: true);
        AssertItem("DisablePagingExecutiveName", "Personal", "Kernel", true, required: true);

        var hasTunableNic = NetworkAdapterLatencyManagement.HasTunablePhysicalAdapters();
        AssertItem(
            "OptimizeNetworkAdapterLatencyName",
            "Optimizing",
            "Network",
            false,
            required: hasTunableNic
        );

        var hasWiredNic = EthernetPowerManagement.HasPhysicalWiredAdapters();
        AssertItem(
            "DisableEthernetPowerSavingName",
            "Optimizing",
            "Network",
            true,
            required: hasWiredNic
        );

        var hasActionCenterTask = WindowsScheduledTask.FindMatchingTasks(ActionCenterTaskPattern).Count > 0;
        AssertItem(
            "DisableActionCenterDeferralTaskName",
            "Optimizing",
            "ScheduledTasks",
            false,
            required: hasActionCenterTask
        );

        // Verify newly added / adjusted optimization items across all categories.
        var allByKey = new (string Category, List<OptimizationGroup> Groups)[]
            {
                ("Optimizing", vm.OptimizingGroups),
                ("Antivirus", vm.AntivirusGroups),
                ("Personal", vm.PersonalGroups),
            }
            .SelectMany(c => c.Groups.SelectMany(g => g.Items.Select(i => (c.Category, Item: i))))
            .ToDictionary(x => x.Item.NameKey, x => x, StringComparer.Ordinal);

        void AssertAnyItem(string key, string expectedCategory, string expectedGroup)
        {
            if (!allByKey.TryGetValue(key, out var entry))
            {
                check(false, $"item {key} is registered");
                return;
            }
            check(
                entry.Category == expectedCategory
                    && entry.Item.GroupNameKey == expectedGroup
                    && !string.IsNullOrWhiteSpace(entry.Item.Name)
                    && !string.IsNullOrWhiteSpace(entry.Item.Description),
                $"item {key} => [{expectedCategory}] {expectedGroup} localized"
            );
        }

        AssertAnyItem("DisableDiagnosticPolicyServiceName", "Personal", "Services");
        AssertAnyItem("DisablePowerThrottlingName", "Personal", "Power");
        AssertAnyItem("PreferProgramsProcessorSchedulingName", "Optimizing", "Performance");
        AssertAnyItem("ExcludeWUDriversInQualityUpdateName", "Optimizing", "UpdatesAndMaintenance");
        AssertAnyItem("EnableLongPathsName", "Optimizing", "Storage");
        AssertAnyItem("DisableSystemDriveBitLockerName", "Personal", "Storage");
    }

    private static async Task RunIsolatedBuiltInLogicProbeAsync(Action<bool, string> check)
    {
        // 1. PreferProgramsProcessorSchedulingItem bit-field evaluation (client vs server).
        check(
            PreferProgramsProcessorSchedulingItem.IsOptimizedValue(2, isClientWindows: true),
            "Win32PrioritySeparation=2 on client Windows => optimized"
        );
        check(
            PreferProgramsProcessorSchedulingItem.IsOptimizedValue(38, isClientWindows: true),
            "Win32PrioritySeparation=38 (0x26) on client Windows => optimized"
        );
        check(
            !PreferProgramsProcessorSchedulingItem.IsOptimizedValue(24, isClientWindows: true),
            "Win32PrioritySeparation=24 (0x18) on client Windows => not optimized"
        );
        check(
            !PreferProgramsProcessorSchedulingItem.IsOptimizedValue(2, isClientWindows: false),
            "Win32PrioritySeparation=2 on Server Windows => not optimized"
        );
        check(
            PreferProgramsProcessorSchedulingItem.IsOptimizedValue(38, isClientWindows: false),
            "Win32PrioritySeparation=38 (0x26) on Server Windows => optimized"
        );
        check(
            !PreferProgramsProcessorSchedulingItem.IsOptimizedValue(24, isClientWindows: false),
            "Win32PrioritySeparation=24 (0x18) on Server Windows => not optimized"
        );

        // 2. DisableSystemDriveBitLockerItem CIM parsing, status classification, and synthetic toggle (never runs manage-bde).
        check(
            DisableSystemDriveBitLockerItem.ParseConversionStatus("0\r\n") == 0
                && DisableSystemDriveBitLockerItem.ParseConversionStatus("NOT_SUPPORTED") == 0
                && DisableSystemDriveBitLockerItem.ParseConversionStatus("NOT_FOUND") == 0
                && DisableSystemDriveBitLockerItem.ParseConversionStatus("") == 0
                && DisableSystemDriveBitLockerItem.ParseConversionStatus("1") == 1
                && DisableSystemDriveBitLockerItem.ParseConversionStatus("3") == 3
                && DisableSystemDriveBitLockerItem.ParseConversionStatus("garbage") is null,
            "BitLocker ConversionStatus parser handles numeric, unsupported/missing, and invalid outputs"
        );
        check(
            DisableSystemDriveBitLockerItem.IsOptimizedStatus(0)
                && DisableSystemDriveBitLockerItem.IsOptimizedStatus(3)
                && !DisableSystemDriveBitLockerItem.IsOptimizedStatus(1)
                && !DisableSystemDriveBitLockerItem.IsOptimizedStatus(2)
                && !DisableSystemDriveBitLockerItem.IsOptimizedStatus(4)
                && !DisableSystemDriveBitLockerItem.IsOptimizedStatus(5)
                && !DisableSystemDriveBitLockerItem.IsOptimizedStatus(null),
            "BitLocker IsOptimizedStatus returns true only for 0 (decrypted) and 3 (decrypting)"
        );

        var decryptCalled = 0;
        var controlPanelOpened = 0;
        var syntheticBitLocker = new DisableSystemDriveBitLockerItem(
            () => Task.FromResult<int?>(1),
            () => { decryptCalled++; return Task.FromResult(true); },
            () => controlPanelOpened++
        );
        check(
            syntheticBitLocker.Category == OptimizationItemCategory.Personal,
            "DisableSystemDriveBitLockerItem defaults to Personal category"
        );
        await syntheticBitLocker.Initialize();
        check(!syntheticBitLocker.IsOptimized, "synthetic BitLocker status=1 initializes as not optimized");
        var turnedOn = await syntheticBitLocker.SetIsOptimized(true);
        check(turnedOn && syntheticBitLocker.IsOptimized && decryptCalled == 1,
            "synthetic BitLocker optimize calls decrypt handler and flips to optimized");
        var turnedOff = await syntheticBitLocker.SetIsOptimized(false);
        check(!turnedOff && syntheticBitLocker.IsOptimized && controlPanelOpened == 1,
            "synthetic BitLocker unoptimize opens Control Panel and returns false without flipping");
    }

    private static Task RunIsolatedRegistryProbeAsync(Action<bool, string> check)
    {
        return OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () =>
            {
                var subKey = $@"{SyntheticRegistryPrefix}\{Guid.NewGuid():N}";
                var fullKeyPath = $@"HKEY_CURRENT_USER\{subKey}";
                try
                {
                    // 1. NetworkThrottlingIndex: default 10, optimized -1 (0xFFFFFFFF REG_DWORD).
                    var netThrottle = new OptimizationRegistryIntValue(
                        fullKeyPath,
                        "NetworkThrottlingIndex",
                        defaultValue: 10,
                        optimizingValue: -1,
                        deleteDefaultValue: false
                    );
                    check(!netThrottle.IsOptimized, "synthetic NetworkThrottlingIndex missing => false");

                    netThrottle.IsOptimized = true;
                    using (var key = Registry.CurrentUser.OpenSubKey(subKey, writable: false))
                    {
                        var kind = key?.GetValueKind("NetworkThrottlingIndex");
                        var raw = key?.GetValue("NetworkThrottlingIndex");
                        check(
                            kind == RegistryValueKind.DWord
                                && raw is int iv
                                && unchecked((uint)iv) == 0xFFFFFFFFu
                                && netThrottle.IsOptimized,
                            "synthetic NetworkThrottlingIndex optimize => REG_DWORD 0xFFFFFFFF (-1)"
                        );
                    }

                    netThrottle.IsOptimized = false;
                    check(
                        !netThrottle.IsOptimized
                            && ReadDword(Registry.CurrentUser, subKey, "NetworkThrottlingIndex") == 10,
                        "synthetic NetworkThrottlingIndex revert => 10"
                    );

                    // 2. EnablePrefetcher: default 3, optimized 0.
                    var prefetcher = new OptimizationRegistryIntValue(
                        fullKeyPath,
                        "EnablePrefetcher",
                        defaultValue: 3,
                        optimizingValue: 0,
                        deleteDefaultValue: false
                    );
                    check(!prefetcher.IsOptimized, "synthetic EnablePrefetcher missing => false");
                    prefetcher.IsOptimized = true;
                    check(
                        prefetcher.IsOptimized
                            && ReadDword(Registry.CurrentUser, subKey, "EnablePrefetcher") == 0,
                        "synthetic EnablePrefetcher optimize => 0"
                    );
                    prefetcher.IsOptimized = false;
                    check(
                        !prefetcher.IsOptimized
                            && ReadDword(Registry.CurrentUser, subKey, "EnablePrefetcher") == 3,
                        "synthetic EnablePrefetcher revert => 3"
                    );

                    // 3. DisablePagingExecutive: default 0, optimized 1.
                    var pagingExec = new OptimizationRegistryIntValue(
                        fullKeyPath,
                        "DisablePagingExecutive",
                        defaultValue: 0,
                        optimizingValue: 1,
                        deleteDefaultValue: false
                    );
                    check(!pagingExec.IsOptimized, "synthetic DisablePagingExecutive missing => false");
                    pagingExec.IsOptimized = true;
                    check(
                        pagingExec.IsOptimized
                            && ReadDword(Registry.CurrentUser, subKey, "DisablePagingExecutive") == 1,
                        "synthetic DisablePagingExecutive optimize => 1"
                    );
                    pagingExec.IsOptimized = false;
                    check(
                        !pagingExec.IsOptimized
                            && ReadDword(Registry.CurrentUser, subKey, "DisablePagingExecutive") == 0,
                        "synthetic DisablePagingExecutive revert => 0"
                    );
                }
                finally
                {
                    Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
                }
            }
        );
    }

    private static async Task RunIsolatedScheduledTaskProbeAsync(Action<bool, string> check)
    {
        // Pure pattern-matching checks.
        check(
            WindowsScheduledTask.MatchesTaskPathPattern(
                @"\SoftLanding\S-1-5-21-1103372358-2321389200-430811056-1001\ActionCenterDeferralTask-{9f3661df-e523-4a52-8386-721964ed3fe8}",
                ActionCenterTaskPattern
            ),
            "wildcard pattern matches SID + GUID ActionCenterDeferralTask"
        );
        check(
            WindowsScheduledTask.MatchesTaskPathPattern(
                @"\SoftLanding\ActionCenterDeferralTask",
                ActionCenterTaskPattern
            ),
            "wildcard pattern matches direct child ActionCenterDeferralTask (depth 0)"
        );
        check(
            !WindowsScheduledTask.MatchesTaskPathPattern(
                @"\SoftLanding\S-1-5-21-1103372358-1001\SoftLandingCreativeManagementTask",
                ActionCenterTaskPattern
            ),
            "wildcard pattern excludes unrelated SoftLandingCreativeManagementTask"
        );

        // SDDL checks: current user SID with FA (without BA) must be modifiable; another SID must not.
        using (var identity = WindowsIdentity.GetCurrent())
        {
            var mySid = identity.User?.Value;
            if (!string.IsNullOrEmpty(mySid))
            {
                var ownXml =
                    $"<Task><RegistrationInfo><SecurityDescriptor>D:P(A;;FA;;;SY)(A;CI;0x80010000;;;WD)(A;;FA;;;{mySid})</SecurityDescriptor></RegistrationInfo></Task>";
                var otherXml =
                    "<Task><RegistrationInfo><SecurityDescriptor>D:P(A;;FA;;;SY)(A;CI;0x80010000;;;WD)(A;;FA;;;S-1-5-21-1-2-3-9999)</SecurityDescriptor></RegistrationInfo></Task>";
                check(
                    WindowsScheduledTask.CanModifyFromXml(ownXml),
                    "SDDL with current user SID FA (no BA) => CanModifyFromXml true"
                );
                check(
                    !WindowsScheduledTask.CanModifyFromXml(otherXml),
                    "SDDL with other user SID FA (no BA) => CanModifyFromXml false"
                );
            }
        }

        // Isolated synthetic Task Scheduler round-trip under \JeekWindowsOptimizerDebugProbe\.
        var runId = Guid.NewGuid().ToString("N");
        var rootFolder = @"\JeekWindowsOptimizerDebugProbe";
        var runFolder = $@"{rootFolder}\{runId}";
        var sidFolder = $@"{runFolder}\S-1-5-21-999-1001";
        var taskPath = $@"{sidFolder}\ActionCenterDeferralTask-{{{Guid.NewGuid():D}}}";
        var pattern = $@"{runFolder}\**\ActionCenterDeferralTask*";

        const string sampleTaskXml = """
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Settings>
                <Enabled>true</Enabled>
                <AllowStartOnDemand>true</AllowStartOnDemand>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>cmd.exe</Command>
                  <Arguments>/c exit 0</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;

        try
        {
            await OptimizationExecutionScheduler.RunAsync(
                OptimizationExecutionAffinity.Background,
                () => WindowsScheduledTask.RegisterTaskXml(taskPath, sampleTaskXml)
            );

            var syntheticItem = new ScheduledTaskItem(
                "ScheduledTasks",
                "SyntheticActionCenterTaskName",
                "SyntheticActionCenterTaskDescription",
                OptimizationItemCategory.Default
            );
            syntheticItem.AddTask(pattern, defaultEnabled: true);

            var exists = await syntheticItem.AnyTaskExists();
            var resolved = syntheticItem.GetResolvedTaskPaths();
            check(
                exists && resolved.Count == 1 && resolved[0].Equals(taskPath, StringComparison.OrdinalIgnoreCase),
                "synthetic wildcard ScheduledTaskItem discovered temp task"
            );

            await syntheticItem.Initialize();
            check(!syntheticItem.IsOptimized, "synthetic ActionCenterDeferralTask initial => not optimized");

            var disabledOk = await syntheticItem.SetIsOptimized(true);
            check(
                disabledOk && syntheticItem.IsOptimized && WindowsScheduledTask.IsDisabled(taskPath),
                "synthetic ActionCenterDeferralTask optimize => disabled"
            );

            var restoredOk = await syntheticItem.SetIsOptimized(false);
            check(
                restoredOk && !syntheticItem.IsOptimized && WindowsScheduledTask.IsEnabled(taskPath),
                "synthetic ActionCenterDeferralTask revert => re-enabled"
            );
        }
        finally
        {
            await OptimizationExecutionScheduler.RunAsync(
                OptimizationExecutionAffinity.Background,
                () =>
                {
                    WindowsScheduledTask.TryDelete(taskPath);
                    WindowsScheduledTask.TryDeleteFolder(sidFolder);
                    WindowsScheduledTask.TryDeleteFolder(runFolder);
                    WindowsScheduledTask.TryDeleteFolder(rootFolder);
                }
            );
        }
    }

    private static Task RunIsolatedNicLatencyProbeAsync(Action<bool, string> check)
    {
        return OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            () =>
            {
                var probePath = $@"{SyntheticNicPrefix}\{Guid.NewGuid():N}";
                using var hkcu = RegistryKey.OpenBaseKey(
                    RegistryHive.CurrentUser,
                    RegistryView.Registry64
                );

                try
                {
                    // 0000: Physical Realtek wired NIC with enum *NumRssQueues=[1,2,4], *FlowControl=[0,3],
                    // *InterruptModeration=[0,1], *RSS=[0,1], and unrelated *WakeOnMagicPacket.
                    CreateSyntheticNic(
                        hkcu,
                        $@"{probePath}\0000",
                        driverDesc: "Synthetic Realtek 2.5GbE",
                        characteristics: 0x84,
                        ifType: 6,
                        enumParams:
                        [
                            ("*RSS", "1", "1", ["0", "1"]),
                            ("*NumRssQueues", "2", "2", ["1", "2", "4"]),
                            ("*FlowControl", "3", "3", ["0", "3"]),
                            ("*InterruptModeration", "1", "1", ["0", "1"]),
                            ("*WakeOnMagicPacket", "1", "1", ["0", "1"]),
                        ],
                        intParams: []
                    );

                    // 0001: Physical Intel wired NIC with int-range *NumRssQueues (1..8), disabled *RSS,
                    // *FlowControl, *InterruptModeration, *RscIPv4, *RscIPv6.
                    CreateSyntheticNic(
                        hkcu,
                        $@"{probePath}\0001",
                        driverDesc: "Synthetic Intel I226-V",
                        characteristics: 0x4,
                        ifType: 6,
                        enumParams:
                        [
                            ("*RSS", "0", "1", ["0", "1"]),
                            ("*FlowControl", "3", "3", ["0", "1", "2", "3"]),
                            ("*InterruptModeration", "1", "1", ["0", "1"]),
                            ("*RscIPv4", "1", "1", ["0", "1"]),
                            ("*RscIPv6", "1", "1", ["0", "1"]),
                        ],
                        intParams: [("*NumRssQueues", "2", "2", "1", "8")]
                    );

                    // 0002: Physical Wi-Fi NIC with NO latency params — MUST be skipped.
                    CreateSyntheticNic(
                        hkcu,
                        $@"{probePath}\0002",
                        driverDesc: "Synthetic Wi-Fi No Latency Params",
                        characteristics: 0x84,
                        ifType: 71,
                        enumParams: [("BandSelection", "0", "0", ["0", "1", "2"])],
                        intParams: []
                    );

                    // 0003: Physical Wi-Fi NIC exposing *RscIPv4 — MUST be tuned on *RscIPv4 only.
                    CreateSyntheticNic(
                        hkcu,
                        $@"{probePath}\0003",
                        driverDesc: "Synthetic Wi-Fi With RSC",
                        characteristics: 0x84,
                        ifType: 71,
                        enumParams: [("*RscIPv4", "1", "1", ["0", "1"])],
                        intParams: []
                    );

                    // 0004: Virtual VPN Wintun adapter — MUST be skipped.
                    CreateSyntheticNic(
                        hkcu,
                        $@"{probePath}\0004",
                        driverDesc: "Synthetic Wintun VPN",
                        characteristics: 0x1,
                        ifType: 53,
                        enumParams: [("*FlowControl", "3", "3", ["0", "3"])],
                        intParams: []
                    );

                    // 0005: Hidden virtual switch adapter — MUST be skipped.
                    CreateSyntheticNic(
                        hkcu,
                        $@"{probePath}\0005",
                        driverDesc: "Synthetic Hyper-V Virtual",
                        characteristics: 0x9,
                        ifType: 6,
                        enumParams: [("*FlowControl", "3", "3", ["0", "3"])],
                        intParams: []
                    );

                    // 0006: Loopback adapter — MUST be skipped.
                    CreateSyntheticNic(
                        hkcu,
                        $@"{probePath}\0006",
                        driverDesc: "Synthetic Loopback",
                        characteristics: 0x4,
                        ifType: 24,
                        enumParams: [("*FlowControl", "3", "3", ["0", "3"])],
                        intParams: []
                    );

                    var before = NetworkAdapterLatencyManagement.GetTunablePhysicalAdapterStatuses(
                        RegistryHive.CurrentUser,
                        probePath
                    );
                    check(
                        before.Count == 3
                            && before[0].SubKeyName == "0000"
                            && before[1].SubKeyName == "0001"
                            && before[2].SubKeyName == "0003",
                        $"synthetic NIC probe detected exact 3 tunable physical adapters (got {before.Count})"
                    );
                    check(
                        !NetworkAdapterLatencyManagement.AreAllOptimized(RegistryHive.CurrentUser, probePath),
                        "synthetic NIC probe initial AreAllOptimized => false"
                    );

                    var applyOk = NetworkAdapterLatencyManagement.Apply(
                        optimize: true,
                        hive: RegistryHive.CurrentUser,
                        classKeyPath: probePath,
                        restartAdapters: false
                    );
                    check(
                        applyOk
                            && NetworkAdapterLatencyManagement.AreAllOptimized(
                                RegistryHive.CurrentUser,
                                probePath
                            ),
                        "synthetic NIC probe Apply(true) => AreAllOptimized true"
                    );

                    using (var k0 = hkcu.OpenSubKey($@"{probePath}\0000"))
                    {
                        check(
                            k0?.GetValue("*NumRssQueues")?.ToString() == "4"
                                && k0?.GetValue("*FlowControl")?.ToString() == "0"
                                && k0?.GetValue("*InterruptModeration")?.ToString() == "0"
                                && k0?.GetValue("*RSS")?.ToString() == "1"
                                && k0?.GetValue("*WakeOnMagicPacket")?.ToString() == "1",
                            "synthetic Realtek 0000 tuned to max RSS=4, FlowControl=0, InterruptModeration=0, WOL preserved"
                        );
                    }

                    using (var k1 = hkcu.OpenSubKey($@"{probePath}\0001"))
                    {
                        check(
                            k1?.GetValue("*NumRssQueues")?.ToString() == "8"
                                && k1?.GetValue("*RSS")?.ToString() == "1"
                                && k1?.GetValue("*FlowControl")?.ToString() == "0"
                                && k1?.GetValue("*InterruptModeration")?.ToString() == "0"
                                && k1?.GetValue("*RscIPv4")?.ToString() == "0"
                                && k1?.GetValue("*RscIPv6")?.ToString() == "0",
                            "synthetic Intel 0001 tuned to int-max RSS=8, RSS=1, FlowControl=0, IM=0, RscIPv4/6=0"
                        );
                    }

                    using (var k3 = hkcu.OpenSubKey($@"{probePath}\0003"))
                    using (var k4 = hkcu.OpenSubKey($@"{probePath}\0004"))
                    using (var k5 = hkcu.OpenSubKey($@"{probePath}\0005"))
                    using (var k6 = hkcu.OpenSubKey($@"{probePath}\0006"))
                    {
                        check(
                            k3?.GetValue("*RscIPv4")?.ToString() == "0"
                                && k4?.GetValue("*FlowControl")?.ToString() == "3"
                                && k5?.GetValue("*FlowControl")?.ToString() == "3"
                                && k6?.GetValue("*FlowControl")?.ToString() == "3",
                            "synthetic Wi-Fi RSC tuned and virtual/VPN/hidden/loopback adapters untouched"
                        );
                    }

                    var revertOk = NetworkAdapterLatencyManagement.Apply(
                        optimize: false,
                        hive: RegistryHive.CurrentUser,
                        classKeyPath: probePath,
                        restartAdapters: false
                    );
                    check(
                        revertOk
                            && !NetworkAdapterLatencyManagement.AreAllOptimized(
                                RegistryHive.CurrentUser,
                                probePath
                            ),
                        "synthetic NIC probe Apply(false) => AreAllOptimized false"
                    );

                    using (var k0 = hkcu.OpenSubKey($@"{probePath}\0000"))
                    using (var k1 = hkcu.OpenSubKey($@"{probePath}\0001"))
                    using (var k3 = hkcu.OpenSubKey($@"{probePath}\0003"))
                    {
                        check(
                            k0?.GetValue("*NumRssQueues")?.ToString() == "2"
                                && k0?.GetValue("*FlowControl")?.ToString() == "3"
                                && k0?.GetValue("*InterruptModeration")?.ToString() == "1"
                                && k1?.GetValue("*NumRssQueues")?.ToString() == "2"
                                && k1?.GetValue("*RscIPv4")?.ToString() == "1"
                                && k1?.GetValue("*RscIPv6")?.ToString() == "1"
                                && k3?.GetValue("*RscIPv4")?.ToString() == "1",
                            "synthetic NIC probe revert restored driver defaults on all tuned adapters"
                        );
                    }
                }
                finally
                {
                    hkcu.DeleteSubKeyTree(probePath, throwOnMissingSubKey: false);
                }
            }
        );
    }

    private static async Task RunLiveNonNicToggleProbeAsync(
        MainViewModel vm,
        Action<bool, string> check
    )
    {
        var byKey = FindTrackedItems(vm)
            .ToDictionary(x => x.Item.NameKey, x => x.Item, StringComparer.Ordinal);

        var origNetThrottle = ReadDword(Registry.LocalMachine, SystemProfileSubKey, "NetworkThrottlingIndex");
        var origPrefetcher = ReadDword(Registry.LocalMachine, PrefetchParamsSubKey, "EnablePrefetcher");
        var origPagingExec = ReadDword(Registry.LocalMachine, MemoryManagementSubKey, "DisablePagingExecutive");
        var origTaskStates = InspectTasks(ActionCenterTaskPattern);

        try
        {
            foreach (
                var key in new[]
                {
                    "DisableNetworkThrottlingName",
                    "DisablePrefetcherName",
                    "DisablePagingExecutiveName",
                    "DisableActionCenterDeferralTaskName",
                }
            )
            {
                if (!byKey.TryGetValue(key, out var item))
                    continue;

                var initial = item.IsOptimized;
                var first = !initial;
                var firstOk = await item.SetIsOptimized(first);
                check(
                    firstOk && item.IsOptimized == first,
                    $"live toggle {key}: {initial} -> {first}"
                );

                var secondOk = await item.SetIsOptimized(initial);
                check(
                    secondOk && item.IsOptimized == initial,
                    $"live toggle {key}: {first} -> {initial}"
                );
            }
        }
        finally
        {
            await OptimizationExecutionScheduler.RunAsync(
                OptimizationExecutionAffinity.Background,
                () =>
                {
                    RestoreDword(Registry.LocalMachine, SystemProfileSubKey, "NetworkThrottlingIndex", origNetThrottle);
                    RestoreDword(Registry.LocalMachine, PrefetchParamsSubKey, "EnablePrefetcher", origPrefetcher);
                    RestoreDword(Registry.LocalMachine, MemoryManagementSubKey, "DisablePagingExecutive", origPagingExec);

                    foreach (var (path, canModify, enabled) in origTaskStates)
                    {
                        if (canModify)
                            WindowsScheduledTask.TrySetEnabled(path, enabled);
                    }
                }
            );

            foreach (
                var key in new[]
                {
                    "DisableNetworkThrottlingName",
                    "DisablePrefetcherName",
                    "DisablePagingExecutiveName",
                    "DisableActionCenterDeferralTaskName",
                }
            )
            {
                if (byKey.TryGetValue(key, out var item))
                    await item.Initialize();
            }
        }
    }

    private static async Task RunLiveNicToggleProbeAsync(
        MainViewModel vm,
        Action<bool, string> check
    )
    {
        var item = FindTrackedItems(vm)
            .Select(x => x.Item)
            .OfType<OptimizeNetworkAdapterLatencyItem>()
            .FirstOrDefault();
        if (item is null)
        {
            check(false, "live NIC toggle: OptimizeNetworkAdapterLatencyItem is not registered");
            return;
        }

        // Snapshot exact raw registry values (including absent values) before touching the NIC.
        var snapshot = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () => CaptureLiveNicSnapshot()
        );

        try
        {
            var initial = item.IsOptimized;
            var first = !initial;
            var firstOk = await item.SetIsOptimized(first);
            check(
                firstOk && item.IsOptimized == first,
                $"live NIC toggle {item.NameKey}: {initial} -> {first}"
            );

            var secondOk = await item.SetIsOptimized(initial);
            check(
                secondOk && item.IsOptimized == initial,
                $"live NIC toggle {item.NameKey}: {first} -> {initial}"
            );
        }
        finally
        {
            await OptimizationExecutionScheduler.RunAsync(
                OptimizationExecutionAffinity.ExclusiveBackground,
                () => RestoreLiveNicSnapshot(snapshot)
            );
            await item.Initialize();
        }
    }

    private static List<(string SubKeyName, string DriverDesc, string? NetCfgInstanceId, List<(string Keyword, string? RawValue)> Values)>
        CaptureLiveNicSnapshot()
    {
        var result = new List<(string, string, string?, List<(string, string?)>)>();
        var statuses = NetworkAdapterLatencyManagement.GetTunablePhysicalAdapterStatuses();
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var classKey = baseKey.OpenSubKey(
            NetworkAdapterLatencyManagement.DefaultNetworkAdapterClassPath,
            writable: false
        );
        if (classKey is null)
            return result;

        foreach (var adapter in statuses)
        {
            using var adapterKey = classKey.OpenSubKey(adapter.SubKeyName, writable: false);
            if (adapterKey is null)
                continue;

            var values = new List<(string, string?)>();
            foreach (var p in adapter.Params)
                values.Add((p.Keyword, adapterKey.GetValue(p.Keyword)?.ToString()));
            result.Add((adapter.SubKeyName, adapter.DriverDesc, adapter.NetCfgInstanceId, values));
        }

        return result;
    }

    private static void RestoreLiveNicSnapshot(
        List<(string SubKeyName, string DriverDesc, string? NetCfgInstanceId, List<(string Keyword, string? RawValue)> Values)> snapshot
    )
    {
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var classKey = baseKey.OpenSubKey(
            NetworkAdapterLatencyManagement.DefaultNetworkAdapterClassPath,
            writable: false
        );
        if (classKey is null)
            return;

        foreach (var (subKeyName, driverDesc, netCfgInstanceId, values) in snapshot)
        {
            using var adapterKey = classKey.OpenSubKey(subKeyName, writable: true);
            if (adapterKey is null)
                continue;

            var changed = false;
            foreach (var (keyword, rawValue) in values)
            {
                var current = adapterKey.GetValue(keyword)?.ToString();
                if (string.Equals(current, rawValue, StringComparison.Ordinal))
                    continue;

                if (rawValue is null)
                    adapterKey.DeleteValue(keyword, throwOnMissingValue: false);
                else
                    adapterKey.SetValue(keyword, rawValue, RegistryValueKind.String);
                changed = true;
            }

            if (changed)
                NetworkAdapterLatencyManagement.RestartAdapter(subKeyName, netCfgInstanceId, driverDesc);
        }
    }

    private static void CreateSyntheticNic(
        RegistryKey hkcu,
        string path,
        string driverDesc,
        int characteristics,
        int ifType,
        (string Keyword, string Current, string Default, string[] EnumKeys)[] enumParams,
        (string Keyword, string Current, string Default, string Min, string Max)[] intParams
    )
    {
        using var adapterKey = hkcu.CreateSubKey(path);
        adapterKey.SetValue("DriverDesc", driverDesc, RegistryValueKind.String);
        adapterKey.SetValue("Characteristics", characteristics, RegistryValueKind.DWord);
        adapterKey.SetValue("*IfType", ifType, RegistryValueKind.DWord);

        foreach (var (keyword, current, def, enumKeys) in enumParams)
        {
            adapterKey.SetValue(keyword, current, RegistryValueKind.String);
            using var paramKey = adapterKey.CreateSubKey($@"Ndi\params\{keyword}");
            paramKey.SetValue("type", "enum", RegistryValueKind.String);
            paramKey.SetValue("default", def, RegistryValueKind.String);
            using var enumKey = paramKey.CreateSubKey("enum");
            foreach (var option in enumKeys)
                enumKey.SetValue(option, $"Option {option}", RegistryValueKind.String);
        }

        foreach (var (keyword, current, def, min, max) in intParams)
        {
            adapterKey.SetValue(keyword, current, RegistryValueKind.String);
            using var paramKey = adapterKey.CreateSubKey($@"Ndi\params\{keyword}");
            paramKey.SetValue("type", "int", RegistryValueKind.String);
            paramKey.SetValue("default", def, RegistryValueKind.String);
            paramKey.SetValue("min", min, RegistryValueKind.String);
            paramKey.SetValue("max", max, RegistryValueKind.String);
            paramKey.SetValue("step", "1", RegistryValueKind.String);
        }
    }

    private static List<(string Path, bool CanModify, bool Enabled)> InspectTasks(string pattern)
    {
        var result = new List<(string, bool, bool)>();
        foreach (var path in WindowsScheduledTask.FindMatchingTasks(pattern))
        {
            result.Add(
                (path, WindowsScheduledTask.CanModify(path), WindowsScheduledTask.IsEnabled(path))
            );
        }
        return result;
    }

    private static int? ReadDword(RegistryKey root, string subKeyPath, string valueName)
    {
        using var key = root.OpenSubKey(subKeyPath, writable: false);
        return key?.GetValue(valueName) is int value ? value : null;
    }

    private static void RestoreDword(
        RegistryKey root,
        string subKeyPath,
        string valueName,
        int? originalValue
    )
    {
        using var key = root.OpenSubKey(subKeyPath, writable: true);
        if (key is null)
            return;

        if (originalValue is int value)
            key.SetValue(valueName, value, RegistryValueKind.DWord);
        else
            key.DeleteValue(valueName, throwOnMissingValue: false);
    }

    private static string FormatDword(int? value) =>
        value is int iv ? $"{iv} (0x{unchecked((uint)iv):X8})" : "(missing)";

    private static List<(string Category, OptimizationItem Item)> FindTrackedItems(MainViewModel vm)
    {
        var expected = new HashSet<string>(TrackedNameKeys, StringComparer.Ordinal);
        var result = new List<(string Category, OptimizationItem Item)>();
        var categories = new (string Name, List<OptimizationGroup> Groups)[]
        {
            ("Optimizing", vm.OptimizingGroups),
            ("Antivirus", vm.AntivirusGroups),
            ("Personal", vm.PersonalGroups),
        };

        foreach (var (name, groups) in categories)
        {
            foreach (var group in groups)
            {
                foreach (var item in group.Items)
                {
                    if (expected.Contains(item.NameKey))
                        result.Add((name, item));
                }
            }
        }

        return result;
    }
}
