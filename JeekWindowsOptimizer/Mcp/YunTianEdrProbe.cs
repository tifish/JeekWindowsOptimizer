using System.Diagnostics;
using System.Text;
using JeekTools;
using JeekWindowsOptimizer.Views;
using Microsoft.Win32;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>
/// Isolated regression probe for YunTian EDR detection, anti-false-positive path guards,
/// real isolated process termination via QueryFullProcessImageNameW, Win32 Authenticode
/// inspection, and full Safe Mode cleanup covering all artifacts from Yuntian-handoff.zip.
/// Never touches real system binaries, services, or HKLM keys.
/// </summary>
internal static class YunTianEdrProbe
{
    private delegate void CheckFn(string name, bool passed, string detail = "");

    public static async Task<string> RunStatusAsync(MainViewModel vm)
    {
        var sb = new StringBuilder();
        var matches = vm.AntivirusGroups
            .SelectMany(g => g.Items)
            .Where(i => i.NameKey == "YunTianEDRName")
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
            () => YunTianEdrCleaner.Detect()
        );
        sb.AppendLine($"hasAnyArtifact={report.HasAnyArtifact}");
        sb.AppendLine($"processes={report.RunningProcesses.Count}");
        sb.AppendLine($"services={report.Services.Count}");
        sb.AppendLine($"pnpDevices={report.PnpDeviceInstanceIds.Count}");
        sb.AppendLine($"driverPackages={report.DriverStorePackages.Count}");
        sb.AppendLine($"scheduledTasks={report.ScheduledTasks.Count}");
        sb.AppendLine($"registryKeys={report.RegistryKeys.Count}");
        sb.AppendLine($"registryValues={report.RegistryValues.Count}");
        sb.AppendLine($"filesAndDirectories={report.FilesAndDirectories.Count}");
        foreach (var line in report.DescribeAllItems())
            sb.AppendLine("  " + line);

        return sb.ToString().TrimEnd();
    }

    public static async Task<string> RunProbeAsync(MainViewModel vm)
    {
        var sb = new StringBuilder();
        var failures = 0;

        void Check(string name, bool passed, string detail = "")
        {
            if (!passed)
                failures++;
            var status = passed ? "PASS" : "FAIL";
            sb.AppendLine(string.IsNullOrEmpty(detail) ? $"[{status}] {name}" : $"[{status}] {name}: {detail}");
        }

        // 1. UI registration uniqueness & type check.
        var registered = vm.AntivirusGroups
            .SelectMany(g => g.Items)
            .Where(i => i.NameKey == "YunTianEDRName")
            .ToList();
        Check(
            "ui_registration_unique_builtin",
            registered.Count == 1 && registered[0] is YunTianEdrItem && registered[0].GroupNameKey == "ThirdParty",
            $"count={registered.Count}, type={registered.FirstOrDefault()?.GetType().Name}"
        );

        await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () =>
            {
                RunPathGuardChecks(Check);
                RunRealIsolatedProcessTerminationChecks(Check);
                RunAuthenticodeRealBinaryChecks(Check);
                RunHandoffIsolatedCleanupChecks(Check);
                RunAntiFalsePositiveNegativeControlChecks(Check);
            }
        );

        sb.AppendLine(failures == 0 ? "RESULT: PASS" : $"RESULT: FAIL ({failures} failures)");
        return sb.ToString().TrimEnd();
    }

    private static void RunPathGuardChecks(CheckFn check)
    {
        const string win = @"C:\Windows";

        // Must match: impersonated core names & tools inside msres + MANC*.exe.
        var shouldMatch = new[]
        {
            @"C:\Windows\SysWOW64\msres\SMSS.exe",
            @"C:\Windows\SysWOW64\msres\svchost.exe",
            @"C:\Windows\SysWOW64\msres\sysaid.exe",
            @"C:\Windows\SysWOW64\msres\UpdateClient\UpdateC.exe",
            @"C:\Windows\System32\msres\svchost.exe",
            @"C:\Windows\SysWOW64\MANC.exe",
            @"C:\Windows\SysWOW64\MANC2020-11-19-3-17-18.exe",
            @"\\?\C:\Windows\SysWOW64\msres\svchost.exe",
            @"\??\C:\Windows\SysWOW64\msres\SMSS.exe",
            @"\SystemRoot\SysWOW64\msres\sysaid.exe",
        };
        foreach (var path in shouldMatch)
        {
            check(
                $"path_match_{Path.GetFileName(path)}_{Math.Abs(path.GetHashCode()) % 1000}",
                YunTianEdrCleaner.IsYunTianExecutablePath(path, win)
                    && !ProcessPathGuard.IsProtectedSystemProcessPath(path, win),
                path
            );
        }

        // Must NEVER match: real Windows core binaries or boundary-prefix lookalikes.
        var mustNotMatch = new[]
        {
            @"C:\Windows\System32\smss.exe",
            @"C:\Windows\System32\svchost.exe",
            @"C:\Windows\SysWOW64\svchost.exe",
            @"C:\Windows\System32\csrss.exe",
            @"C:\Windows\System32\winlogon.exe",
            @"C:\Windows\System32\services.exe",
            @"C:\Windows\System32\lsass.exe",
            @"C:\Windows\SysWOW64\msres_backup\svchost.exe",
            @"C:\Windows\SysWOW64\msres2\SMSS.exe",
            @"C:\Program Files\SysAid\sysaid.exe",
            @"C:\Windows\SysWOW64\MANC_unrelated.exe",
            "svchost.exe",
            "SMSS.exe",
            "",
        };
        foreach (var path in mustNotMatch)
        {
            check(
                $"path_reject_{(string.IsNullOrEmpty(path) ? "empty" : Path.GetFileName(path))}_{Math.Abs(path.GetHashCode()) % 1000}",
                !YunTianEdrCleaner.IsYunTianExecutablePath(path, win),
                path
            );
        }

        check(
            "protected_system_core_guard_smss_svchost",
            ProcessPathGuard.IsProtectedSystemProcessPath(@"C:\Windows\System32\smss.exe", win)
                && ProcessPathGuard.IsProtectedSystemProcessPath(@"C:\Windows\System32\svchost.exe", win)
                && ProcessPathGuard.IsProtectedSystemProcessPath(@"C:\Windows\SysWOW64\svchost.exe", win)
                && !ProcessPathGuard.IsProtectedSystemProcessPath(@"C:\Windows\SysWOW64\msres\SMSS.exe", win)
                && !ProcessPathGuard.IsProtectedSystemProcessPath(@"C:\Windows\SysWOW64\msres\svchost.exe", win)
        );
    }

    private static void RunRealIsolatedProcessTerminationChecks(CheckFn check)
    {
        var tempRoot = Path.Join(Path.GetTempPath(), $"JeekYunTianProcProbe_{Guid.NewGuid():N}");
        var fakeWin = Path.Join(tempRoot, "Windows");
        var fakeSys32 = Path.Join(fakeWin, "System32");
        var fakeMsres = Path.Join(fakeWin, "SysWOW64", "msres");
        var spawned = new List<Process>();

        try
        {
            Directory.CreateDirectory(fakeSys32);
            Directory.CreateDirectory(fakeMsres);

            var pingSource = Path.Join(Environment.SystemDirectory, "ping.exe");
            if (!File.Exists(pingSource))
            {
                check("real_proc_source_ping_exists", false, pingSource);
                return;
            }

            var fakeMsresSmss = Path.Join(fakeMsres, "SMSS.exe");
            var fakeMsresSvchost = Path.Join(fakeMsres, "svchost.exe");
            var fakeMsresSysaid = Path.Join(fakeMsres, "sysaid.exe");
            var fakeSystem32Svchost = Path.Join(fakeSys32, "svchost.exe");

            File.Copy(pingSource, fakeMsresSmss, overwrite: true);
            File.Copy(pingSource, fakeMsresSvchost, overwrite: true);
            File.Copy(pingSource, fakeMsresSysaid, overwrite: true);
            File.Copy(pingSource, fakeSystem32Svchost, overwrite: true);

            Process StartSleeper(string exePath)
            {
                var p = Process.Start(
                    new ProcessStartInfo(exePath, "127.0.0.1 -n 60")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    }
                )!;
                spawned.Add(p);
                return p;
            }

            var pSmss = StartSleeper(fakeMsresSmss);
            var pSvchost = StartSleeper(fakeMsresSvchost);
            var pSysaid = StartSleeper(fakeMsresSysaid);
            var pControlSys32 = StartSleeper(fakeSystem32Svchost);

            Thread.Sleep(250);

            // Real QueryFullProcessImageNameW enumeration across live processes.
            var liveAll = ProcessPathGuard.EnumerateLiveProcessesWithVerifiedPaths();
            var matched = liveAll
                .Where(c => YunTianEdrCleaner.IsYunTianExecutablePath(c.NormalizedExecutablePath, fakeWin))
                .ToList();
            var matchedPids = matched.Select(m => m.ProcessId).ToHashSet();

            check(
                "real_proc_detects_all_three_msres_exes",
                matchedPids.Contains(pSmss.Id)
                    && matchedPids.Contains(pSvchost.Id)
                    && matchedPids.Contains(pSysaid.Id),
                $"matchedCount={matched.Count}"
            );
            check(
                "real_proc_excludes_control_system32_svchost_and_real_system_procs",
                !matchedPids.Contains(pControlSys32.Id) && matched.Count == 3,
                $"matchedPids=[{string.Join(",", matchedPids)}], controlPid={pControlSys32.Id}"
            );

            // Attempt to kill control System32\svchost.exe directly via guard: MUST be refused!
            var refused = ProcessPathGuard.TerminateVerifiedProcess(
                pControlSys32.Id,
                ProcessPathGuard.NormalizePath(fakeSystem32Svchost, fakeWin),
                path => YunTianEdrCleaner.IsYunTianExecutablePath(path, fakeWin),
                fakeWin
            );
            check(
                "real_proc_refuses_protected_system32_svchost",
                !refused.Terminated && !pControlSys32.HasExited,
                $"reason={refused.FailureReason}, controlAlive={!pControlSys32.HasExited}"
            );

            // Terminate the 3 verified msres processes.
            var outcomes = matched
                .Select(m =>
                    ProcessPathGuard.TerminateVerifiedProcess(
                        m.ProcessId,
                        m.NormalizedExecutablePath,
                        path => YunTianEdrCleaner.IsYunTianExecutablePath(path, fakeWin),
                        fakeWin
                    )
                )
                .ToList();

            check(
                "real_proc_terminates_msres_only_and_keeps_control_alive",
                outcomes.All(o => o.Terminated)
                    && pSmss.HasExited
                    && pSvchost.HasExited
                    && pSysaid.HasExited
                    && !pControlSys32.HasExited,
                $"terminated={outcomes.Count(o => o.Terminated)}/3, controlAlive={!pControlSys32.HasExited}"
            );
        }
        finally
        {
            foreach (var p in spawned)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(2_000);
                    }
                }
                catch { }
                finally
                {
                    try { p.Dispose(); } catch { }
                }
            }

            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch { }
        }
    }

    private static void RunAuthenticodeRealBinaryChecks(CheckFn check)
    {
        // Sysinternals procexp64.exe ships in bin\Tools and has an embedded Microsoft signature.
        var procexp = Path.Join(AppPaths.ProgramDir, "Tools", "SysinternalsSuite", "procexp64.exe");
        if (File.Exists(procexp))
        {
            var meta = AuthenticodeInspector.Inspect(procexp);
            check(
                "authenticode_real_microsoft_embedded_signature",
                meta.IsMicrosoftSigned
                    && !YunTianEdrCleaner.IsYunTianSigned(meta)
                    && meta.CertificateThumbprint is { Length: 40 },
                $"signer={meta.SignerSubject}, thumb={meta.CertificateThumbprint}"
            );
        }
        else
        {
            var svchost = Path.Join(Environment.SystemDirectory, "svchost.exe");
            var meta = AuthenticodeInspector.Inspect(svchost);
            check(
                "authenticode_real_svchost_version_metadata",
                !YunTianEdrCleaner.IsYunTianSigned(meta)
                    && (meta.CompanyName?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ?? false),
                $"company={meta.CompanyName}, signer={meta.SignerSubject}"
            );
        }
    }

    private static void RunHandoffIsolatedCleanupChecks(CheckFn check)
    {
        var tempRoot = Path.Join(Path.GetTempPath(), $"JeekYunTianHandoffProbe_{Guid.NewGuid():N}");
        var fakeWin = Path.Join(tempRoot, "Windows");
        var regTestSubKey = $@"Software\JeekWindowsOptimizer_YunTianProbe_{Guid.NewGuid():N}";
        RegistryKey? testRoot = null;

        try
        {
            var sys32 = Path.Join(fakeWin, "System32");
            var sys32Drivers = Path.Join(sys32, "drivers");
            var sysWow64 = Path.Join(fakeWin, "SysWOW64");
            var sysWow64Drivers = Path.Join(sysWow64, "drivers");
            var msres = Path.Join(sysWow64, "msres");
            var driverStorePkgDir = Path.Join(sys32, "DriverStore", "FileRepository", "vgwdrv.inf_amd64_f0015ef7e1140352");
            var infDir = Path.Join(fakeWin, "INF");
            var genericLogDir = Path.Join(tempRoot, "log");

            Directory.CreateDirectory(sys32Drivers);
            Directory.CreateDirectory(sysWow64Drivers);
            Directory.CreateDirectory(Path.Join(msres, "LOG"));
            Directory.CreateDirectory(Path.Join(msres, "sysinfo"));
            Directory.CreateDirectory(driverStorePkgDir);
            Directory.CreateDirectory(infDir);
            Directory.CreateDirectory(genericLogDir);

            // Populate msres files (from user screenshot, including read-only file).
            foreach (
                var f in new[]
                {
                    "SMSS.exe",
                    "svchost.exe",
                    "sysaid.exe",
                    "MFrame.dll",
                    "msch64.dll",
                    "viewRect64.dll",
                    "YTFunDll64.dll",
                    "zip.dll",
                    "LOCAL.DAT",
                    "Mutex.DAT",
                    "SysData.DAT",
                    "sys_config.ytf",
                    "YTSysConfig.ytf",
                    "YTSysConfigBak.ytf",
                }
            )
            {
                File.WriteAllText(Path.Join(msres, f), "fixture");
            }
            File.SetAttributes(Path.Join(msres, "YTSysConfig.ytf"), FileAttributes.ReadOnly | FileAttributes.Hidden);
            File.WriteAllText(Path.Join(msres, "LOG", "test.log"), "log");

            // Populate all F01-F17 handoff files.
            var netftPath = Path.Join(sys32Drivers, "netft.sys");
            var sgfpPath = Path.Join(sys32Drivers, "sgfp.sys");
            var ytMiniPath = Path.Join(sysWow64Drivers, "(2020-6-17-16-42-27)YtMiniFilter.sys");
            var vgwdrvDllPath = Path.Join(sys32, "vgwdrv.dll");
            var msnetPath = Path.Join(sys32, "msnet.dll");
            var mssf64Path = Path.Join(sys32, "MSSF64.dll");
            var msgTrackPath = Path.Join(sysWow64, "MsgTrack.dll");
            var xfnetPath = Path.Join(sysWow64, "xfnet.dll");
            var xfnetDatedPath = Path.Join(sysWow64, "xfnet2020-11-19-3-18-4.dll");
            var mancDatedPath = Path.Join(sysWow64, "MANC2020-11-19-3-17-18.exe");
            var ytSetupPath = Path.Join(sysWow64, "YTSetup.ini");
            var ytDiskIdPath = Path.Join(sysWow64, "YTDiskID.ini");
            var oemInfPath = Path.Join(infDir, "oem15.inf");

            foreach (
                var f in new[]
                {
                    netftPath,
                    sgfpPath,
                    ytMiniPath,
                    vgwdrvDllPath,
                    msnetPath,
                    mssf64Path,
                    msgTrackPath,
                    xfnetPath,
                    xfnetDatedPath,
                    mancDatedPath,
                    ytSetupPath,
                    ytDiskIdPath,
                    oemInfPath,
                    Path.Join(driverStorePkgDir, "vgwdrv.inf"),
                    Path.Join(driverStorePkgDir, "vgwdrv.sys"),
                    Path.Join(driverStorePkgDir, "vgwdrv.dll"),
                    Path.Join(driverStorePkgDir, "vgwdrvX64.cat"),
                }
            )
            {
                File.WriteAllText(f, "fixture");
            }

            // Generic C:\log analog should NOT be deleted.
            var genericLogFile = Path.Join(genericLogDir, "unrelated.log");
            File.WriteAllText(genericLogFile, "keep");

            // Populate isolated HKCU registry tree mirroring HKLM & HKCU artifacts from handoff.
            testRoot = Registry.CurrentUser.CreateSubKey(regTestSubKey);
            using var fakeLm = testRoot.CreateSubKey("HKLM");
            using var fakeCu = testRoot.CreateSubKey("HKCU");

            // SafeBoot keys with literal "(默认)" value name as seen in handoff.
            using (var k = fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\SafeBoot\Minimal\Manc"))
                k.SetValue("(默认)", "Service");
            using (var k = fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\SafeBoot\Network\Manc"))
                k.SetValue("(默认)", "Service");

            // COM CLSID + ShellIconOverlayIdentifiers + Approved.
            using (var k = fakeLm.CreateSubKey($@"SOFTWARE\Classes\WOW6432Node\CLSID\{YunTianEdrCleaner.UfsdIconClsid}\InprocServer32"))
                k.SetValue("", Path.Join(msres, "ufsdicon32.dll"));
            using (var k = fakeLm.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers\YtOverlay"))
                k.SetValue("", YunTianEdrCleaner.UfsdIconClsid);
            using (var k = fakeLm.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved"))
                k.SetValue(YunTianEdrCleaner.UfsdIconClsid, "YTShellExt");

            // EventLog\System\vgwdrv.
            using (var k = fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Services\EventLog\System\vgwdrv"))
                k.SetValue("EventMessageFile", @"%SystemRoot%\System32\IoLogMsg.dll;%SystemRoot%\System32\drivers\vgwdrv.sys");

            // PnP virtual display device & Display Class key.
            using (var k = fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Enum\ROOT\DISPLAY\0000"))
            {
                k.SetValue("HardwareID", new[] { "vgwdrv_hook" }, RegistryValueKind.MultiString);
                k.SetValue("Service", "vgwdrv");
            }
            using (var k = fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000"))
            {
                k.SetValue("InfPath", "oem15.inf");
                k.SetValue("DriverDesc", "vgwdrv driver");
                k.SetValue("ProviderName", "yt Corp.");
                k.SetValue("MatchingDeviceId", "vgwdrv_hook");
            }

            // FirewallRules: 2 YunTian rules + 1 legitimate System32\svchost.exe control rule.
            using (var k = fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules"))
            {
                k.SetValue("YT_Rule_UDP", $"Action=Block|Active=TRUE|Dir=In|Protocol=17|Profile=Domain|App={Path.Join(msres, "svchost.exe")}");
                k.SetValue("YT_Rule_TCP", $"Action=Block|Active=TRUE|Dir=In|Protocol=6|Profile=Domain|App={Path.Join(msres, "svchost.exe")}");
                k.SetValue("Legit_Rule", $"Action=Allow|Active=TRUE|Dir=In|Protocol=6|App={Path.Join(sys32, "svchost.exe")}");
            }

            // Run keys: 1 YunTian entry + 1 legitimate control entry.
            using (var k = fakeLm.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"))
            {
                k.SetValue("YTAgent", $"\"{Path.Join(msres, "svchost.exe")}\" /bg");
                k.SetValue("LegitApp", @"C:\Program Files\Legit\app.exe");
            }

            // Services: MANC, vgwdrv, orphaned ProcMon, msres-backed sysaid, plus non-YunTian control service.
            using (var k = fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Services\MANC"))
                k.SetValue("ImagePath", Path.Join(sysWow64, "MANC.exe"));
            using (var k = fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Services\vgwdrv"))
                k.SetValue("ImagePath", @"\SystemRoot\System32\drivers\vgwdrv.sys");
            using (var k = fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Services\ProcMon"))
                k.SetValue("ImagePath", $@"\??\{Path.Join(sys32, "ProcMon.sys")}");
            using (var k = fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Services\sysaid"))
                k.SetValue("ImagePath", Path.Join(msres, "sysaid.exe"));

            // Simulated running processes & scheduled tasks & action timeline.
            var actionLog = new List<string>();
            var simProcs = new List<VerifiedProcessCandidate>
            {
                new(50001, "SMSS.exe", ProcessPathGuard.NormalizePath(Path.Join(msres, "SMSS.exe"), fakeWin)),
                new(50002, "svchost.exe", ProcessPathGuard.NormalizePath(Path.Join(msres, "svchost.exe"), fakeWin)),
                new(50003, "sysaid.exe", ProcessPathGuard.NormalizePath(Path.Join(msres, "sysaid.exe"), fakeWin)),
                new(50004, "smss.exe", ProcessPathGuard.NormalizePath(Path.Join(sys32, "smss.exe"), fakeWin)),
                new(50005, "svchost.exe", ProcessPathGuard.NormalizePath(Path.Join(sys32, "svchost.exe"), fakeWin)),
            };
            var simTasks = new List<YunTianScheduledTaskEntry>
            {
                new(@"\YunTianUpdate", $"<Task><Actions><Exec><Command>{Path.Join(msres, "UpdateClient", "UpdateC.exe")}</Command></Exec></Actions></Task>"),
                new(@"\Microsoft\LegitTask", $"<Task><Actions><Exec><Command>{Path.Join(sys32, "svchost.exe")}</Command></Exec></Actions></Task>"),
            };
            var simPnpDrivers = new List<YunTianPnpDriverPackage>
            {
                new("oem15.inf", "vgwdrv.inf", "yt Corp."),
            };

            var metaMap = new Dictionary<string, FileSignatureMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                [netftPath] = new("NetSafety Software Company Limited", "9E5BC9374956D58023E84BAF205E9109F7C68632", "", "", ""),
                [sgfpPath] = new("NetSafety Software Company Limited", "9E5BC9374956D58023E84BAF205E9109F7C68632", "TODO", "TODO", "TODO"),
                [vgwdrvDllPath] = new("Microsoft Windows Hardware Compatibility Publisher", "87D211E3FD93E25CF5DAE60B9089772E86A310EB", "FlySkey Corporation", "video driver", "mirror video"),
                [msnetPath] = new("NetSafety Software Company Limited", "9E5BC9374956D58023E84BAF205E9109F7C68632", "", "msnet", "msnet"),
                [mssf64Path] = new("NetSafety Software Company Limited", "9E5BC9374956D58023E84BAF205E9109F7C68632", null, null, null),
                [msgTrackPath] = new("NetSafety Software Company Limited", "9E5BC9374956D58023E84BAF205E9109F7C68632", "", "MsgTrackDll Dynamic Link Library", "MsgTrackDll DLL"),
                [xfnetPath] = new("SyncFuture Software Company Limited", "9B3B490263583B2C0582D8755EDCDD0AC13AF9B3", "MicreSoft Corporation", "yt xfnet", "XFNET"),
                [xfnetDatedPath] = new("SyncFuture Software Company Limited", "9B3B490263583B2C0582D8755EDCDD0AC13AF9B3", "MicreSoft Corporation", "yt xfnet", "XFNET"),
                [mancDatedPath] = new("NetSafety Software Company Limited", "9E5BC9374956D58023E84BAF205E9109F7C68632", null, null, null),
            };

            var env = new YunTianEnvironment
            {
                WindowsDirectory = fakeWin,
                LocalMachineRoot = fakeLm,
                CurrentUserRoot = fakeCu,
                IsIsolatedTest = true,
                EnumerateProcessesOverride = () => [.. simProcs],
                TerminateProcessOverride = (pid, path) =>
                {
                    actionLog.Add($"kill:{Path.GetFileName(path)}");
                    simProcs.RemoveAll(p => p.ProcessId == pid);
                    return new ProcessTerminationOutcome(pid, path, true);
                },
                InspectFileOverride = path => metaMap.TryGetValue(path, out var m) ? m : default,
                DeleteServiceOverride = name =>
                {
                    actionLog.Add($"delete_service:{name}");
                    using var parent = fakeLm.OpenSubKey(@"SYSTEM\CurrentControlSet\Services", writable: true);
                    parent?.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
                    return new WindowsService.ServiceDeleteResult(WindowsService.ServiceDeleteOutcome.Deleted);
                },
                EnumeratePnpDriversOverride = () => [.. simPnpDrivers],
                RemovePnpDeviceOverride = instanceId =>
                {
                    actionLog.Add($"remove_pnp:{instanceId}");
                    using var parent = fakeLm.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\ROOT\DISPLAY", writable: true);
                    parent?.DeleteSubKeyTree("0000", throwOnMissingSubKey: false);
                    return true;
                },
                DeletePnpDriverOverride = publishedInf =>
                {
                    actionLog.Add($"delete_driver:{publishedInf}");
                    simPnpDrivers.RemoveAll(p => p.PublishedName.Equals(publishedInf, StringComparison.OrdinalIgnoreCase));
                    using var cls = fakeLm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}", writable: true);
                    cls?.DeleteSubKeyTree("0000", throwOnMissingSubKey: false);
                    if (File.Exists(oemInfPath))
                        File.Delete(oemInfPath);
                    if (Directory.Exists(driverStorePkgDir))
                        Directory.Delete(driverStorePkgDir, true);
                    return true;
                },
                EnumerateScheduledTasksOverride = () => [.. simTasks],
                DeleteScheduledTaskOverride = taskPath =>
                {
                    actionLog.Add($"delete_task:{taskPath}");
                    simTasks.RemoveAll(t => t.TaskPath.Equals(taskPath, StringComparison.OrdinalIgnoreCase));
                    return true;
                },
            };

            // Detect before cleanup.
            var before = YunTianEdrCleaner.Detect(env);
            check("handoff_detect_processes_exact_3", before.RunningProcesses.Count == 3, $"count={before.RunningProcesses.Count}");
            check(
                "handoff_detect_services_4",
                before.Services.Count == 4
                    && before.Services.Contains("MANC")
                    && before.Services.Contains("vgwdrv")
                    && before.Services.Contains("ProcMon")
                    && before.Services.Contains("sysaid"),
                $"services=[{string.Join(", ", before.Services)}]"
            );
            check("handoff_detect_pnp_device", before.PnpDeviceInstanceIds.Contains(@"ROOT\DISPLAY\0000"), string.Join(",", before.PnpDeviceInstanceIds));
            check("handoff_detect_driver_package", before.DriverStorePackages.Contains("oem15.inf"), string.Join(",", before.DriverStorePackages));
            check("handoff_detect_scheduled_task_only_yuntian", before.ScheduledTasks.Count == 1 && before.ScheduledTasks[0] == @"\YunTianUpdate", string.Join(",", before.ScheduledTasks));
            check("handoff_detect_registry_keys_safeboot_clsid_overlay_eventlog", before.RegistryKeys.Count == 5, $"count={before.RegistryKeys.Count}");
            check("handoff_detect_registry_values_firewall_approved_run", before.RegistryValues.Count == 4, $"count={before.RegistryValues.Count}");
            check("handoff_detect_files_all_13_targets", before.FilesAndDirectories.Count == 13, $"count={before.FilesAndDirectories.Count}");

            // Run Safe Mode cleanup.
            var cleanup = YunTianEdrCleaner.Clean(isSafeMode: true, env);

            check(
                "handoff_cleanup_stops_msres_processes_first",
                cleanup.ExecutionStages.FirstOrDefault() == "TerminateMsresAndYunTianProcesses:Pre"
                    && actionLog.Count >= 4
                    && actionLog[0].StartsWith("kill:", StringComparison.Ordinal)
                    && actionLog[1].StartsWith("kill:", StringComparison.Ordinal)
                    && actionLog[2].StartsWith("kill:", StringComparison.Ordinal)
                    && actionLog[3].StartsWith("delete_service:", StringComparison.Ordinal),
                $"actions=[{string.Join(", ", actionLog.Take(6))}]"
            );
            check(
                "handoff_cleanup_fully_cleaned",
                cleanup.IsFullyCleaned && !cleanup.Remaining.HasAnyArtifact,
                $"remaining=[{string.Join("; ", cleanup.Remaining.DescribeAllItems())}]"
            );
            check(
                "handoff_cleanup_preserved_system_procs_control",
                simProcs.Count == 2 && simProcs.All(p => p.ProcessId is 50004 or 50005),
                $"remainingProcs={simProcs.Count}"
            );
            check(
                "handoff_cleanup_preserved_legit_firewall_run_task_and_log",
                (fakeLm.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules")?.GetValue("Legit_Rule") is string)
                    && (fakeLm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run")?.GetValue("LegitApp") is string)
                    && simTasks.Count == 1
                    && simTasks[0].TaskPath == @"\Microsoft\LegitTask"
                    && File.Exists(genericLogFile),
                "legitimate controls intact"
            );
        }
        finally
        {
            testRoot?.Dispose();
            try { Registry.CurrentUser.DeleteSubKeyTree(regTestSubKey, throwOnMissingSubKey: false); } catch { }
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch { }
        }
    }

    private static void RunAntiFalsePositiveNegativeControlChecks(CheckFn check)
    {
        var tempRoot = Path.Join(Path.GetTempPath(), $"JeekYunTianNegProbe_{Guid.NewGuid():N}");
        var fakeWin = Path.Join(tempRoot, "Windows");
        var regTestSubKey = $@"Software\JeekWindowsOptimizer_YunTianNegProbe_{Guid.NewGuid():N}";
        RegistryKey? testRoot = null;

        try
        {
            var sys32 = Path.Join(fakeWin, "System32");
            var sys32Drivers = Path.Join(sys32, "drivers");
            var sysWow64 = Path.Join(fakeWin, "SysWOW64");
            Directory.CreateDirectory(sys32Drivers);
            Directory.CreateDirectory(sysWow64);

            // Legitimate Microsoft Failover Cluster netft.sys + unsigned lookalike msnet.dll / MSSF64.dll / Microsoft ProcMon.sys.
            var msNetft = Path.Join(sys32Drivers, "netft.sys");
            var unknownMsnet = Path.Join(sys32, "msnet.dll");
            var unknownMssf = Path.Join(sys32, "MSSF64.dll");
            var unknownMsgTrack = Path.Join(sysWow64, "MsgTrack.dll");
            var unknownXfnet = Path.Join(sysWow64, "xfnet.dll");
            var msProcMon = Path.Join(sys32Drivers, "ProcMon.sys");

            foreach (var f in new[] { msNetft, unknownMsnet, unknownMssf, unknownMsgTrack, unknownXfnet, msProcMon })
                File.WriteAllText(f, "control");

            testRoot = Registry.CurrentUser.CreateSubKey(regTestSubKey);
            using var fakeLm = testRoot.CreateSubKey("HKLM");
            using var fakeCu = testRoot.CreateSubKey("HKCU");

            // Legitimate services with lookalike names.
            using (var k = fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Services\netft"))
                k.SetValue("ImagePath", @"\SystemRoot\System32\drivers\netft.sys");
            using (var k = fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Services\sysaid"))
                k.SetValue("ImagePath", @"C:\Program Files\SysAid\sysaid.exe");
            using (var k = fakeLm.CreateSubKey(@"SYSTEM\CurrentControlSet\Services\ProcMon"))
                k.SetValue("ImagePath", $@"\??\{Path.Join(sys32, "ProcMon.sys")}"); // Orphan with NO other YunTian evidence.

            var env = new YunTianEnvironment
            {
                WindowsDirectory = fakeWin,
                LocalMachineRoot = fakeLm,
                CurrentUserRoot = fakeCu,
                IsIsolatedTest = true,
                InspectFileOverride = path =>
                {
                    if (path.Equals(msNetft, StringComparison.OrdinalIgnoreCase) || path.Equals(msProcMon, StringComparison.OrdinalIgnoreCase))
                        return new FileSignatureMetadata("Microsoft Corporation", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "Microsoft Corporation", "Windows", "Cluster Driver");
                    return default; // Unsigned / unknown files must NOT be misclassified as YunTian.
                },
            };

            var report = YunTianEdrCleaner.Detect(env);
            check(
                "negative_control_zero_false_positives",
                !report.HasAnyArtifact,
                $"unexpected=[{string.Join("; ", report.DescribeAllItems())}]"
            );
        }
        finally
        {
            testRoot?.Dispose();
            try { Registry.CurrentUser.DeleteSubKeyTree(regTestSubKey, throwOnMissingSubKey: false); } catch { }
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch { }
        }
    }
}
