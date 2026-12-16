using System.Text;
using JeekTools;
using JeekWindowsOptimizer.Views;
using Microsoft.Win32;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>
/// Isolated regression probe for MingYu / DAS EDR detection, Safe Mode Winmgmt stop ordering,
/// full artifact cleanup in isolated temp/HKCU fixtures, and negative controls.
/// Never touches real system files, services, or HKLM keys.
/// </summary>
internal static class DasEdrProbe
{
    private delegate void CheckFn(string name, bool passed, string detail = "");

    public static async Task<string> RunStatusAsync(MainViewModel vm)
    {
        var sb = new StringBuilder();
        var matches = vm.AntivirusGroups
            .SelectMany(g => g.Items)
            .Where(i => i.NameKey == "DASEDRName")
            .ToList();

        sb.AppendLine($"registeredCount={matches.Count}");
        if (matches.Count == 1)
        {
            var item = matches[0];
            sb.AppendLine($"type={item.GetType().Name}");
            sb.AppendLine($"group={item.GroupNameKey}");
            sb.AppendLine($"category={item.Category}");
            sb.AppendLine($"isOptimized={item.IsOptimized}");
        }

        sb.AppendLine($"isSafeMode={EnvironmentHelper.IsSafeMode()}");

        var report = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () => DasEdrCleaner.Detect()
        );
        sb.AppendLine($"hasAnyArtifact={report.HasAnyArtifact}");
        sb.AppendLine($"services={report.Services.Count}");
        sb.AppendLine($"safeBootKeys={report.SafeBootKeys.Count}");
        sb.AppendLine($"filesAndDirectories={report.FilesAndDirectories.Count}");
        foreach (var line in report.DescribeAllItems())
            sb.AppendLine("  " + line);

        return sb.ToString().TrimEnd();
    }

    public static Task<string> RunProbeAsync(MainViewModel vm)
    {
        var sb = new StringBuilder();
        var failures = new List<string>();

        void Check(string name, bool passed, string detail = "")
        {
            sb.AppendLine($"[{(passed ? "PASS" : "FAIL")}] {name}{(string.IsNullOrEmpty(detail) ? "" : ": " + detail)}");
            if (!passed)
                failures.Add($"{name}: {detail}");
        }

        // 1. UI registration & no duplicate DriverItem
        var matches = vm.AntivirusGroups
            .SelectMany(g => g.Items)
            .Where(i => i.NameKey == "DASEDRName")
            .ToList();
        Check("ui_single_das_item", matches.Count == 1, $"count={matches.Count}");
        Check(
            "ui_item_type_is_DasEdrItem",
            matches.Count == 1 && matches[0] is DasEdrItem,
            matches.Count == 1 ? matches[0].GetType().Name : "missing"
        );

        // 2. Normal mode cleanup (Winmgmt must NOT be stopped in normal mode)
        RunIsolatedCleanupTest(Check, isSafeMode: false);

        // 3. Safe Mode cleanup (Winmgmt MUST be stopped before deleting files)
        RunIsolatedCleanupTest(Check, isSafeMode: true);

        // 4. Negative controls (unrelated drivers/services must never be touched)
        RunNegativeControlTest(Check);

        sb.AppendLine(
            failures.Count == 0
                ? "RESULT: PASS"
                : $"RESULT: FAIL ({failures.Count} check(s) failed)"
        );
        return Task.FromResult(sb.ToString().TrimEnd());
    }

    private static void RunIsolatedCleanupTest(CheckFn check, bool isSafeMode)
    {
        var modeTag = isSafeMode ? "safemode" : "normal";
        var tempRoot = Path.Join(Path.GetTempPath(), $"JeekDasProbe_{modeTag}_{Guid.NewGuid():N}");
        var fakeWin = Path.Join(tempRoot, "Windows");
        var fakeDrivers = Path.Join(fakeWin, "System32", "drivers");
        var fakePf86 = Path.Join(tempRoot, "Program Files (x86)");
        var fakePf = Path.Join(tempRoot, "Program Files");
        var regTestSubKey = $@"Software\JeekWindowsOptimizer_DasProbe_{modeTag}_{Guid.NewGuid():N}";
        RegistryKey? testRoot = null;

        try
        {
            Directory.CreateDirectory(fakeDrivers);
            Directory.CreateDirectory(Path.Join(fakeWin, "dasec", "sub"));
            Directory.CreateDirectory(Path.Join(fakePf86, "DBAppSecurity", "agent"));
            Directory.CreateDirectory(Path.Join(fakePf, "DBAppSecurity"));

            var nfwFile = Path.Join(fakeDrivers, "nfw_1234.sys");
            var sysmonFile = Path.Join(fakeDrivers, "sysmon7.sys");
            var dasnfwFile = Path.Join(fakeDrivers, "dasnfw.sys");
            var shellExt = Path.Join(fakeWin, "ShellExt.dll");
            var shellExtBak = Path.Join(fakeWin, "ShellExt.dll.bak");
            var dasecInner = Path.Join(fakeWin, "dasec", "sub", "data.bin");
            var dbAppInner = Path.Join(fakePf86, "DBAppSecurity", "agent", "das.exe");

            File.WriteAllText(nfwFile, "nfw");
            File.WriteAllText(sysmonFile, "sysmon");
            File.WriteAllText(dasnfwFile, "dasnfw");
            File.WriteAllText(shellExt, "shellext");
            File.WriteAllText(shellExtBak, "shellextbak");
            File.WriteAllText(dasecInner, "dasec");
            File.WriteAllText(dbAppInner, "dbapp");
            // Mark read-only to verify attribute clearing.
            File.SetAttributes(dasecInner, FileAttributes.ReadOnly | FileAttributes.Hidden);

            testRoot = Registry.CurrentUser.CreateSubKey(regTestSubKey);
            using var fakeLm = testRoot.CreateSubKey("HKLM");
            foreach (var svc in DasEdrCleaner.DedicatedServiceNames)
                fakeLm.CreateSubKey($@"SYSTEM\CurrentControlSet\Services\{svc}").Dispose();
            fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\SafeBoot\Minimal\DASAgent").Dispose();
            fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\SafeBoot\Network\dasnfw").Dispose();

            var winmgmtStopped = false;
            var env = new DasEdrEnvironment
            {
                WindowsDirectory = fakeWin,
                ProgramFilesX86Directory = fakePf86,
                ProgramFilesDirectory = fakePf,
                LocalMachineRoot = fakeLm,
                IsIsolatedTest = true,
                StopWinmgmtOverride = () =>
                {
                    winmgmtStopped = true;
                    return true;
                },
            };

            var before = DasEdrCleaner.Detect(env);
            check(
                $"{modeTag}_detect_services",
                before.Services.Count == 3,
                $"services={before.Services.Count}"
            );
            check(
                $"{modeTag}_detect_safeboot",
                before.SafeBootKeys.Count == 2,
                $"safeBootKeys={before.SafeBootKeys.Count}"
            );
            check(
                $"{modeTag}_detect_files",
                before.FilesAndDirectories.Count == 8,
                $"files={before.FilesAndDirectories.Count}"
            );

            var result = DasEdrCleaner.Clean(isSafeMode, env);
            check(
                $"{modeTag}_winmgmt_behavior",
                winmgmtStopped == isSafeMode && result.WinmgmtStopAttempted == isSafeMode,
                $"winmgmtStopped={winmgmtStopped}, attempted={result.WinmgmtStopAttempted}"
            );
            if (isSafeMode)
            {
                var stopIdx = result.ExecutionStages.IndexOf("StopWinmgmt");
                var delIdx = result.ExecutionStages.IndexOf("DeleteFilesAndDirectories");
                check(
                    "safemode_stop_winmgmt_before_delete",
                    stopIdx >= 0 && delIdx > stopIdx,
                    $"stages=[{string.Join(" -> ", result.ExecutionStages)}]"
                );
            }

            check(
                $"{modeTag}_fully_cleaned",
                result.IsFullyCleaned,
                $"remaining=[{string.Join("; ", result.Remaining.DescribeAllItems())}]"
            );
        }
        finally
        {
            testRoot?.Dispose();
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(regTestSubKey, throwOnMissingSubKey: false);
            }
            catch { }
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch { }
        }
    }

    private static void RunNegativeControlTest(CheckFn check)
    {
        var tempRoot = Path.Join(Path.GetTempPath(), $"JeekDasNegProbe_{Guid.NewGuid():N}");
        var fakeWin = Path.Join(tempRoot, "Windows");
        var fakeDrivers = Path.Join(fakeWin, "System32", "drivers");
        var fakePf86 = Path.Join(tempRoot, "Program Files (x86)");
        var fakePf = Path.Join(tempRoot, "Program Files");
        var regTestSubKey = $@"Software\JeekWindowsOptimizer_DasNegProbe_{Guid.NewGuid():N}";
        RegistryKey? testRoot = null;

        try
        {
            Directory.CreateDirectory(fakeDrivers);
            Directory.CreateDirectory(fakePf86);
            Directory.CreateDirectory(fakePf);

            // Unrelated files and lookalike names (sysmon12.sys has 2 chars after sysmon, must NOT match sysmon?.sys).
            File.WriteAllText(Path.Join(fakeDrivers, "tcpip.sys"), "ms");
            File.WriteAllText(Path.Join(fakeDrivers, "sysmon12.sys"), "other");
            File.WriteAllText(Path.Join(fakeWin, "explorer.exe"), "ms");

            testRoot = Registry.CurrentUser.CreateSubKey(regTestSubKey);
            using var fakeLm = testRoot.CreateSubKey("HKLM");
            fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Services\Winmgmt").Dispose();

            var env = new DasEdrEnvironment
            {
                WindowsDirectory = fakeWin,
                ProgramFilesX86Directory = fakePf86,
                ProgramFilesDirectory = fakePf,
                LocalMachineRoot = fakeLm,
                IsIsolatedTest = true,
            };

            var report = DasEdrCleaner.Detect(env);
            check(
                "negative_control_zero_false_positives",
                !report.HasAnyArtifact,
                $"unexpected=[{string.Join("; ", report.DescribeAllItems())}]"
            );
        }
        finally
        {
            testRoot?.Dispose();
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(regTestSubKey, throwOnMissingSubKey: false);
            }
            catch { }
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch { }
        }
    }
}
