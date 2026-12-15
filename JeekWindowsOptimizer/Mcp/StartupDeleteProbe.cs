using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;
using JeekWindowsOptimizer.Startup;
using Microsoft.Win32;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>
///     End-to-end regression checks for deleting orphaned startup entries across all mechanisms
///     (Run, RunOnce, Startup folder, Scheduled Task, Service/Driver, Explorer/IE extensions) plus
///     the existing-file safety guard and ViewModel state transitions.
///     <para>
///         Every fixture uses a unique temporary name and is cleaned up in a finally block; no real
///         user startup entry or decision ledger entry is modified.
///     </para>
/// </summary>
internal static class StartupDeleteProbe
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunOncePath = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string ApprovedRoot = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    private const string ServicesPath = @"SYSTEM\CurrentControlSet\Services";
    private const string ExplorerPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer";
    private const string UserBlockedPath = @"Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Blocked";

    private delegate void CheckFn(string name, bool passed, string detail = "");

    public static async Task<string> RunAsync()
    {
        var report = new StringBuilder();
        var failures = 0;

        void Check(string name, bool passed, string detail = "")
        {
            if (!passed)
                failures++;
            report.Append(passed ? "PASS  " : "FAIL  ").Append(name);
            if (detail.Length > 0)
                report.Append("  [").Append(detail).Append(']');
            report.AppendLine();
        }

        var token = Guid.NewGuid().ToString("N")[..8];

        await Task.Run(() =>
        {
            RegistryRunAndRunOnceScenario(token, Check);
            ExistingFileSafetyScenario(token, Check);
            StartupFolderScenario(token, Check);
            ScheduledTaskScenario(token, Check);
            ServiceAndBootDriverScenario(token, Check);
            ServiceDeleteDiagnosticsScenario(token, Check);
            ShellExtensionScenario(token, Check);
        });

        await ViewModelScenarioAsync(Check);

        report.AppendLine();
        report.AppendLine(failures == 0 ? "All checks passed." : $"{failures} check(s) failed.");
        return report.ToString();
    }

    private static StartupItem Materialize(RawStartupEntry entry)
    {
        var expanded = StartupIdentity.ExpandPath(entry.ImagePath);
        return new StartupItem
        {
            Kind = entry.Kind,
            Key = StartupIdentity.ComputeKey(entry.Kind, entry.Location, entry.Name, entry.ImagePath),
            Name = entry.Name,
            Location = entry.Location,
            Command = entry.Command,
            ImagePath = expanded,
            HookPoints = entry.HookPoints,
            Handles = entry.Handles,
            IsOrphaned = StartupIdentity.IsMissingTarget(expanded),
            DeleteTarget = entry.DeleteTarget,
            CanToggle = entry.CanToggle,
            ReadOnlyReasonKey = entry.ReadOnlyReasonKey,
            RestoreState = entry.RestoreState,
            IsEnabled = entry.IsEnabled,
        };
    }

    private static void RegistryRunAndRunOnceScenario(string token, CheckFn check)
    {
        var runName = $"JeekDeleteProbeRun_{token}";
        var runOnceName = $"JeekDeleteProbeRunOnce_{token}";
        var missingExe = $@"C:\JeekDeleteProbeMissing_{token}\missing.exe";

        try
        {
            using (var runKey = Registry.CurrentUser.CreateSubKey(RunPath, writable: true))
                runKey!.SetValue(runName, $"\"{missingExe}\" --silent", RegistryValueKind.String);
            using (var approvedKey = Registry.CurrentUser.CreateSubKey($@"{ApprovedRoot}\Run", writable: true))
                approvedKey!.SetValue(runName, new byte[12], RegistryValueKind.Binary);
            using (var runOnceKey = Registry.CurrentUser.CreateSubKey(RunOncePath, writable: true))
                runOnceKey!.SetValue(runOnceName, missingExe, RegistryValueKind.String);

            var scanned = StartupRegistryScanner.Scan();
            var runRaw = scanned.FirstOrDefault(e => e.Kind == StartupItemKind.LogonRegistry && e.Name == runName);
            var runOnceRaw = scanned.FirstOrDefault(e => e.Kind == StartupItemKind.RunOnce && e.Name == runOnceName);

            check("orphaned HKCU Run entry is scanned and deletable",
                runRaw is not null && Materialize(runRaw) is { IsOrphaned: true, CanDelete: true });
            check("orphaned HKCU RunOnce entry is read-only to toggle yet deletable",
                runOnceRaw is not null && Materialize(runOnceRaw) is { CanToggle: false, IsOrphaned: true, CanDelete: true });

            if (runRaw is not null)
            {
                var result = StartupToggle.Delete(Materialize(runRaw));
                using var runKey = Registry.CurrentUser.OpenSubKey(RunPath);
                using var approvedKey = Registry.CurrentUser.OpenSubKey($@"{ApprovedRoot}\Run");
                check("deleting orphaned Run entry removes both Run and StartupApproved values",
                    result.Succeeded
                    && runKey?.GetValue(runName) is null
                    && approvedKey?.GetValue(runName) is null,
                    result.Error ?? "");
            }

            if (runOnceRaw is not null)
            {
                var result = StartupToggle.Delete(Materialize(runOnceRaw));
                using var runOnceKey = Registry.CurrentUser.OpenSubKey(RunOncePath);
                check("deleting orphaned RunOnce entry removes the registry value",
                    result.Succeeded && runOnceKey?.GetValue(runOnceName) is null,
                    result.Error ?? "");
            }
        }
        finally
        {
            DeleteRegistryValueQuietly(Registry.CurrentUser, RunPath, runName);
            DeleteRegistryValueQuietly(Registry.CurrentUser, $@"{ApprovedRoot}\Run", runName);
            DeleteRegistryValueQuietly(Registry.CurrentUser, RunOncePath, runOnceName);
        }
    }

    private static void ExistingFileSafetyScenario(string token, CheckFn check)
    {
        var valueName = $"JeekDeleteProbeGuard_{token}";
        var tempFile = Path.Combine(Path.GetTempPath(), $"JeekDeleteProbe_{token}.tmp");

        try
        {
            File.WriteAllText(tempFile, "probe");
            using (var runKey = Registry.CurrentUser.CreateSubKey(RunPath, writable: true))
                runKey!.SetValue(valueName, $"\"{tempFile}\"", RegistryValueKind.String);

            var raw = StartupRegistryScanner.Scan()
                .FirstOrDefault(e => e.Kind == StartupItemKind.LogonRegistry && e.Name == valueName);
            var existingItem = raw is not null ? Materialize(raw) : null;

            check("an entry whose target file exists is not deletable",
                existingItem is { IsOrphaned: false, CanDelete: false });

            if (existingItem is not null)
            {
                var refused = StartupToggle.Delete(existingItem);
                using var runKey = Registry.CurrentUser.OpenSubKey(RunPath);
                check("delete refuses an entry whose target file exists",
                    !refused.Succeeded && runKey?.GetValue(valueName) is not null);
            }

            // Simulate a file that was missing at scan time and reappeared before Delete ran.
            File.Delete(tempFile);
            var staleOrphan = raw is not null ? Materialize(raw) : null;
            check("stale scan sees missing file as deletable",
                staleOrphan is { IsOrphaned: true, CanDelete: true });

            File.WriteAllText(tempFile, "reappeared");
            if (staleOrphan is not null)
            {
                var raceResult = StartupToggle.Delete(staleOrphan);
                using var runKey = Registry.CurrentUser.OpenSubKey(RunPath);
                check("delete re-checks disk and aborts if the file reappeared",
                    !raceResult.Succeeded
                    && raceResult.Error == Localizer.Get("StartupDeleteFileExistsNow")
                    && runKey?.GetValue(valueName) is not null,
                    raceResult.Error ?? "");
            }
        }
        finally
        {
            DeleteRegistryValueQuietly(Registry.CurrentUser, RunPath, valueName);
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    private static void StartupFolderScenario(string token, CheckFn check)
    {
        var startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        var fileName = $"JeekDeleteProbe_{token}.lnk";
        var lnkPath = Path.Combine(startupDir, fileName);
        var missingExe = $@"C:\JeekDeleteProbeMissing_{token}\missing.exe";

        try
        {
            CreateShortcut(lnkPath, missingExe);
            using (var approved = Registry.CurrentUser.CreateSubKey($@"{ApprovedRoot}\StartupFolder", writable: true))
                approved!.SetValue(fileName, new byte[12], RegistryValueKind.Binary);

            var raw = StartupFolderScanner.Scan().FirstOrDefault(e => e.Name == fileName);
            var item = raw is not null ? Materialize(raw) : null;
            check("broken Startup folder shortcut is scanned as orphaned and deletable",
                item is { IsOrphaned: true, CanDelete: true },
                item?.ImagePath ?? "(not found)");

            if (item is not null)
            {
                var result = StartupToggle.Delete(item);
                using var approved = Registry.CurrentUser.OpenSubKey($@"{ApprovedRoot}\StartupFolder");
                check("deleting broken Startup folder shortcut removes file and StartupApproved value",
                    result.Succeeded && !File.Exists(lnkPath) && approved?.GetValue(fileName) is null,
                    result.Error ?? "");
            }
        }
        finally
        {
            try { if (File.Exists(lnkPath)) File.Delete(lnkPath); } catch { }
            DeleteRegistryValueQuietly(Registry.CurrentUser, $@"{ApprovedRoot}\StartupFolder", fileName);
        }
    }

    private static void ScheduledTaskScenario(string token, CheckFn check)
    {
        var taskName = $"JeekDeleteProbe_{token}";
        var taskPath = "\\" + taskName;
        var missingExe = $@"C:\JeekDeleteProbeMissing_{token}\missing.exe";

        try
        {
            CreateLogonTask(taskName, missingExe);
            var raw = ScheduledTaskScanner.Scan()
                .FirstOrDefault(e => string.Equals(e.Name, taskPath, StringComparison.OrdinalIgnoreCase));
            var item = raw is not null ? Materialize(raw) : null;

            check("orphaned scheduled task is scanned as deletable",
                item is { IsOrphaned: true, CanDelete: true },
                item?.ImagePath ?? "(not found)");

            if (item is not null)
            {
                var result = StartupToggle.Delete(item);
                check("deleting orphaned scheduled task removes it from Task Scheduler",
                    result.Succeeded && !WindowsScheduledTask.Exists(taskPath),
                    result.Error ?? "");
            }
        }
        finally
        {
            if (WindowsScheduledTask.Exists(taskPath))
                WindowsScheduledTask.TryDelete(taskPath);
        }
    }

    private static void ServiceAndBootDriverScenario(string token, CheckFn check)
    {
        var svcName = $"JeekDeleteProbeSvc_{token}";
        var bootDefaultName = $"JeekDeleteProbeBootDef_{token}";
        var bootSpacedName = $"JeekDeleteProbeBootSpc_{token}";
        var bootSys32Name = $"JeekDeleteProbeBootSys_{token}";
        var missingExe = $@"C:\JeekDeleteProbeMissing_{token}\missing.exe";
        var spacedNativeSys = $@"\??\C:\Program Files\JeekDeleteProbe Space {token}\rogue drv.sys";
        var expectedSpacedExpanded = $@"C:\Program Files\JeekDeleteProbe Space {token}\rogue drv.sys";
        var sys32RawSys = $@"\SystemRoot\System32\drivers\JeekDeleteProbeRogue_{token}.sys";

        try
        {
            using (var svcKey = Registry.LocalMachine.CreateSubKey($@"{ServicesPath}\{svcName}", writable: true))
            {
                svcKey!.SetValue("Type", 0x10, RegistryValueKind.DWord);
                svcKey.SetValue("Start", 3, RegistryValueKind.DWord);
                svcKey.SetValue("ImagePath", missingExe, RegistryValueKind.ExpandString);
            }
            StartupLocalState.RememberServiceStart(svcName, 2);

            // Hard red line #1: Boot driver with no explicit ImagePath (inferred System32\drivers\<name>.sys).
            using (var bootDefaultKey = Registry.LocalMachine.CreateSubKey($@"{ServicesPath}\{bootDefaultName}", writable: true))
            {
                bootDefaultKey!.SetValue("Type", 1, RegistryValueKind.DWord);
                bootDefaultKey.SetValue("Start", 0, RegistryValueKind.DWord);
            }

            // Deletable orphaned Boot driver outside System32\drivers\ with unquoted spaces + \??\ prefix.
            using (var bootSpacedKey = Registry.LocalMachine.CreateSubKey($@"{ServicesPath}\{bootSpacedName}", writable: true))
            {
                bootSpacedKey!.SetValue("Type", 1, RegistryValueKind.DWord);
                bootSpacedKey.SetValue("Start", 0, RegistryValueKind.DWord);
                bootSpacedKey.SetValue("ImagePath", spacedNativeSys, RegistryValueKind.ExpandString);
            }

            // Deletable orphaned System driver inside System32\drivers\ (requires high-risk confirmation).
            using (var bootSys32Key = Registry.LocalMachine.CreateSubKey($@"{ServicesPath}\{bootSys32Name}", writable: true))
            {
                bootSys32Key!.SetValue("Type", 1, RegistryValueKind.DWord);
                bootSys32Key.SetValue("Start", 1, RegistryValueKind.DWord);
                bootSys32Key.SetValue("Group", "FSFilter Activity Monitor", RegistryValueKind.String);
                bootSys32Key.SetValue("ImagePath", sys32RawSys, RegistryValueKind.ExpandString);
            }

            var scanned = ServiceRegistryScanner.Scan();
            var svcRaw = scanned.FirstOrDefault(e => e.Name == svcName);
            var bootDefaultRaw = scanned.FirstOrDefault(e => e.Name == bootDefaultName);
            var bootSpacedRaw = scanned.FirstOrDefault(e => e.Name == bootSpacedName);
            var bootSys32Raw = scanned.FirstOrDefault(e => e.Name == bootSys32Name);

            var svcItem = svcRaw is not null ? Materialize(svcRaw) : null;
            var bootDefaultItem = bootDefaultRaw is not null ? Materialize(bootDefaultRaw) : null;
            var bootSpacedItem = bootSpacedRaw is not null ? Materialize(bootSpacedRaw) : null;
            var bootSys32Item = bootSys32Raw is not null ? Materialize(bootSys32Raw) : null;

            check("orphaned service is scanned as deletable",
                svcItem is { IsOrphaned: true, CanDelete: true });
            check("boot driver without explicit ImagePath stays non-deletable even when orphaned",
                bootDefaultItem is
                {
                    IsOrphaned: true,
                    CanToggle: false,
                    CanDelete: false,
                    ReadOnlyReasonKey: "StartupStatusBootCritical"
                });

            if (bootSpacedItem is not null)
                bootSpacedItem.Decision = StartupDecision.Deny;
            check("spaced native ImagePath outside System32\\drivers is preserved whole and manually deletable without toggling",
                bootSpacedItem is
                {
                    IsOrphaned: true,
                    CanToggle: false,
                    NeedsEnforcement: false,
                    CanDelete: true,
                    ReadOnlyReasonKey: "StartupStatusBootCriticalOrphanDeletable",
                    DeleteTarget: ServiceDeleteTarget { RequiresHighRiskBootDriverConfirmation: false }
                }
                && string.Equals(bootSpacedItem.ImagePath, expectedSpacedExpanded, StringComparison.OrdinalIgnoreCase),
                bootSpacedItem?.ImagePath ?? "(null)");

            check("orphaned System driver inside System32\\drivers is deletable with high-risk confirmation metadata",
                bootSys32Item is
                {
                    IsOrphaned: true,
                    CanToggle: false,
                    CanDelete: true,
                    ReadOnlyReasonKey: "StartupStatusBootCriticalOrphanDeletable",
                    DeleteTarget: ServiceDeleteTarget
                    {
                        RequiresHighRiskBootDriverConfirmation: true,
                        BootDriverStartType: 1,
                        LoadOrderGroup: "FSFilter Activity Monitor"
                    }
                });

            if (bootSpacedItem is not null && bootSys32Item is not null)
            {
                var normalConfirm = MainViewModel.BuildDeleteConfirmMessage(bootSpacedItem);
                var highRiskConfirm = MainViewModel.BuildDeleteConfirmMessage(bootSys32Item);
                check("high-risk confirmation displays Start, Group, and raw ImagePath while outside-drivers uses normal confirmation",
                    !normalConfirm.Contains("FSFilter Activity Monitor", StringComparison.Ordinal)
                    && highRiskConfirm.Contains("System (1)", StringComparison.Ordinal)
                    && highRiskConfirm.Contains("FSFilter Activity Monitor", StringComparison.Ordinal)
                    && highRiskConfirm.Contains(sys32RawSys, StringComparison.OrdinalIgnoreCase),
                    highRiskConfirm);
            }

            if (svcItem is not null)
            {
                var result = StartupToggle.Delete(svcItem);
                using var probe = Registry.LocalMachine.OpenSubKey($@"{ServicesPath}\{svcName}");
                check("deleting orphaned service removes its registry key and forgets saved start mode",
                    result.Succeeded
                    && !result.PendingReboot
                    && probe is null
                    && StartupLocalState.RecallServiceStart(svcName) == 3,
                    result.Error ?? "");
            }

            if (bootDefaultItem is not null)
            {
                check("live guard rejects changing an unidentified boot driver without ImagePath",
                    !CanChangeStart(bootDefaultItem));
                var refused = StartupToggle.Delete(bootDefaultItem);
                using var probe = Registry.LocalMachine.OpenSubKey($@"{ServicesPath}\{bootDefaultName}");
                check("delete refuses a boot driver without explicit ImagePath and leaves its key intact",
                    !refused.Succeeded && probe is not null);
            }

            if (bootSpacedItem is not null)
            {
                check("live guard still rejects toggling a deletable unidentified boot orphan",
                    !CanChangeStart(bootSpacedItem));
                var deleted = StartupToggle.Delete(bootSpacedItem);
                using var probe = Registry.LocalMachine.OpenSubKey($@"{ServicesPath}\{bootSpacedName}");
                check("deleting an orphaned unidentified boot driver outside System32\\drivers succeeds",
                    deleted.Succeeded && probe is null,
                    deleted.Error ?? "");
            }

            if (bootSys32Item is not null)
            {
                var deleted = StartupToggle.Delete(bootSys32Item);
                using var probe = Registry.LocalMachine.OpenSubKey($@"{ServicesPath}\{bootSys32Name}");
                check("deleting an orphaned unidentified system driver inside System32\\drivers succeeds",
                    deleted.Succeeded && probe is null,
                    deleted.Error ?? "");
            }
        }
        finally
        {
            StartupLocalState.ForgetServiceStart(svcName);
            try { Registry.LocalMachine.DeleteSubKeyTree($@"{ServicesPath}\{svcName}", false); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree($@"{ServicesPath}\{bootDefaultName}", false); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree($@"{ServicesPath}\{bootSpacedName}", false); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree($@"{ServicesPath}\{bootSys32Name}", false); } catch { }
        }
    }

    private static void ServiceDeleteDiagnosticsScenario(string token, CheckFn check)
    {
        // 1. Structured FormatDeleteOutcome localization & error-code propagation checks.
        var pplOpenDenied = ServiceRegistryScanner.FormatDeleteOutcome(
            new WindowsService.ServiceDeleteResult(
                WindowsService.ServiceDeleteOutcome.AccessDenied,
                "OpenServiceW",
                WindowsService.ErrorAccessDenied,
                "Access is denied."
            ),
            launchProtected: 3
        );
        check("PPL LaunchProtected=3 access-denied message is localized with AntimalwareLight and Win32=5",
            !pplOpenDenied.Succeeded
            && pplOpenDenied.Error is not null
            && pplOpenDenied.Error.Contains("AntimalwareLight (3)", StringComparison.Ordinal)
            && pplOpenDenied.Error.Contains("OpenServiceW", StringComparison.Ordinal)
            && pplOpenDenied.Error.Contains("Win32=5", StringComparison.Ordinal),
            pplOpenDenied.Error ?? "");

        var plainDenied = ServiceRegistryScanner.FormatDeleteOutcome(
            new WindowsService.ServiceDeleteResult(
                WindowsService.ServiceDeleteOutcome.AccessDenied,
                "OpenServiceW",
                WindowsService.ErrorAccessDenied,
                "Access is denied."
            ),
            launchProtected: 0
        );
        check("non-PPL access-denied message is localized with PPL/self-protection guidance and Win32=5",
            !plainDenied.Succeeded
            && plainDenied.Error is not null
            && plainDenied.Error.Contains("Win32=5", StringComparison.Ordinal)
            && !plainDenied.Error.Contains("LaunchProtected=", StringComparison.Ordinal),
            plainDenied.Error ?? "");

        var markedFormatted = ServiceRegistryScanner.FormatDeleteOutcome(
            new WindowsService.ServiceDeleteResult(
                WindowsService.ServiceDeleteOutcome.MarkedForDelete,
                "DeleteService",
                WindowsService.ErrorServiceMarkedForDelete,
                "DeleteFlag=1"
            ),
            launchProtected: 0
        );
        check("1072 MarkedForDelete outcome reports PendingReboot success with localized warning",
            markedFormatted.Succeeded
            && markedFormatted.PendingReboot
            && markedFormatted.Warning is not null
            && markedFormatted.Warning.Contains("Win32=1072", StringComparison.Ordinal),
            markedFormatted.Warning ?? "");

        var otherFail = ServiceRegistryScanner.FormatDeleteOutcome(
            new WindowsService.ServiceDeleteResult(
                WindowsService.ServiceDeleteOutcome.Failed,
                "DeleteService",
                1075,
                "Dependency service does not exist"
            ),
            launchProtected: 0
        );
        check("generic delete failure propagates stage and Win32 code",
            !otherFail.Succeeded
            && otherFail.Error is not null
            && otherFail.Error.Contains("DeleteService", StringComparison.Ordinal)
            && otherFail.Error.Contains("Win32=1075", StringComparison.Ordinal),
            otherFail.Error ?? "");

        // 2. Real DeleteSubKeyTree AccessDenied (Win32=5) + LaunchProtected=3 on an isolated volatile key.
        var aclSvcName = $"JeekDeleteProbeAcl_{token}";
        var aclKeyPath = $@"{ServicesPath}\{aclSvcName}";
        RegistryAccessRule? denyRule = null;
        try
        {
            using (var key = Registry.LocalMachine.CreateSubKey(aclKeyPath, true, RegistryOptions.Volatile))
            {
                key.SetValue("Type", 0x10, RegistryValueKind.DWord);
                key.SetValue("Start", 3, RegistryValueKind.DWord);
                key.SetValue("LaunchProtected", 3, RegistryValueKind.DWord);
                key.SetValue("ImagePath", $@"C:\JeekDeleteProbeMissing_{token}\ppl.exe", RegistryValueKind.ExpandString);

                var currentSid = WindowsIdentity.GetCurrent().User;
                if (currentSid is not null)
                {
                    denyRule = new RegistryAccessRule(
                        currentSid,
                        RegistryRights.Delete | RegistryRights.SetValue,
                        InheritanceFlags.None,
                        PropagationFlags.None,
                        AccessControlType.Deny
                    );
                    var acl = key.GetAccessControl();
                    acl.AddAccessRule(denyRule);
                    key.SetAccessControl(acl);
                }
            }

            if (denyRule is not null)
            {
                var rawDelete = new WindowsService(aclSvcName).DeleteDetailed();
                check("registry-only RegDeleteTreeW access denied returns structured AccessDenied with Win32=5",
                    rawDelete.Outcome == WindowsService.ServiceDeleteOutcome.AccessDenied
                    && rawDelete.Stage == "RegDeleteTreeW"
                    && rawDelete.Win32Error == WindowsService.ErrorAccessDenied,
                    rawDelete.DescribeTechnical());

                var scannerDelete = ServiceRegistryScanner.Delete(aclSvcName);
                check("ServiceRegistryScanner.Delete detects LaunchProtected=3 and returns localized PPL error",
                    !scannerDelete.Succeeded
                    && scannerDelete.Error is not null
                    && scannerDelete.Error.Contains("AntimalwareLight (3)", StringComparison.Ordinal)
                    && scannerDelete.Error.Contains("Win32=5", StringComparison.Ordinal),
                    scannerDelete.Error ?? "");
            }
        }
        finally
        {
            if (denyRule is not null)
            {
                try
                {
                    using var key = Registry.LocalMachine.OpenSubKey(
                        aclKeyPath,
                        RegistryKeyPermissionCheck.ReadWriteSubTree,
                        RegistryRights.ReadPermissions | RegistryRights.ChangePermissions
                    );
                    if (key is not null)
                    {
                        var acl = key.GetAccessControl();
                        acl.RemoveAccessRule(denyRule);
                        key.SetAccessControl(acl);
                    }
                }
                catch { }
            }
            try { Registry.LocalMachine.DeleteSubKeyTree(aclKeyPath, false); } catch { }
        }

        // 3. Real SCM service held open by another handle -> DeleteFlag=1 & 1072 MarkedForDelete semantics.
        var pendingSvcName = $"JeekDeleteProbePending_{token}";
        var scm = OpenSCManagerW(null, null, ScManagerAllAccess);
        IntPtr createdHandle = IntPtr.Zero;
        IntPtr heldHandle = IntPtr.Zero;
        try
        {
            if (scm != IntPtr.Zero)
            {
                createdHandle = CreateServiceW(
                    scm,
                    pendingSvcName,
                    pendingSvcName,
                    ServiceAllAccess,
                    0x10,
                    3,
                    0,
                    $@"C:\JeekDeleteProbeMissing_{token}\pending.exe",
                    null,
                    IntPtr.Zero,
                    null,
                    null,
                    null
                );
            }

            if (createdHandle != IntPtr.Zero)
            {
                // Hold a second query handle open while deleting so SCM marks DeleteFlag=1 until closed.
                heldHandle = OpenServiceW(scm, pendingSvcName, 0x0004);
                CloseServiceHandle(createdHandle);
                createdHandle = IntPtr.Zero;

                var first = new WindowsService(pendingSvcName).DeleteDetailed();
                check("DeleteService with an open handle returns MarkedForDelete instead of generic failure",
                    first.Outcome == WindowsService.ServiceDeleteOutcome.MarkedForDelete
                    && WindowsService.HasDeleteFlag(pendingSvcName),
                    first.DescribeTechnical());

                var second = new WindowsService(pendingSvcName).DeleteDetailed();
                check("re-deleting an already marked service returns MarkedForDelete with Win32=1072",
                    second.Outcome == WindowsService.ServiceDeleteOutcome.MarkedForDelete
                    && second.Win32Error == WindowsService.ErrorServiceMarkedForDelete,
                    second.DescribeTechnical());

                var viaScanner = ServiceRegistryScanner.Delete(pendingSvcName);
                check("ServiceRegistryScanner.Delete surfaces 1072 as PendingReboot with localized warning",
                    viaScanner.Succeeded
                    && viaScanner.PendingReboot
                    && viaScanner.Warning is not null
                    && viaScanner.Warning.Contains("Win32=1072", StringComparison.Ordinal),
                    viaScanner.Warning ?? viaScanner.Error ?? "");
            }
            else
            {
                check("temporary SCM service created for 1072 MarkedForDelete check", false,
                    $"Win32={Marshal.GetLastWin32Error()}");
            }
        }
        finally
        {
            if (createdHandle != IntPtr.Zero)
            {
                DeleteService(createdHandle);
                CloseServiceHandle(createdHandle);
            }
            if (heldHandle != IntPtr.Zero)
                CloseServiceHandle(heldHandle);
            if (scm != IntPtr.Zero)
                CloseServiceHandle(scm);

            // Wait briefly for SCM to remove the key after closing the last handle.
            for (var i = 0; i < 20 && new WindowsService(pendingSvcName).Exists(); i++)
                Thread.Sleep(50);
            try { Registry.LocalMachine.DeleteSubKeyTree($@"{ServicesPath}\{pendingSvcName}", false); } catch { }
        }
    }

    internal static string RunDriverChecks()
    {
        var report = new StringBuilder();
        void Check(string label, bool ok) => report.AppendLine($"{(ok ? "PASS" : "FAIL")}  {label}");

        var vendor = new FileSignature(SignatureTrust.Valid, "Vendor", false, false);
        Check("valid third party", vendor.IsThirdParty);
        Check("Windows protected", !(vendor with { IsWindowsComponent = true }).IsThirdParty);
        Check("Microsoft protected", !(vendor with { IsMicrosoft = true }).IsThirdParty);
        Check("unknown signer protected", !(vendor with { SignerName = null }).IsThirdParty);
        Check("invalid protected", !(vendor with { Trust = SignatureTrust.Invalid }).IsThirdParty);
        Check("unsigned protected", !FileSignature.None.IsThirdParty);

        const string whql = "Microsoft Windows Hardware Compatibility Publisher";
        Check("nvlddmkm Windows platform name allowed", FileSignatureInfo.Classify(0, whql,
            "NVIDIA Corporation", "Copyright NVIDIA Corporation", "NVIDIA Windows Kernel Mode Driver")
            is { IsThirdParty: true, IsMicrosoft: false });
        Check("Windows OS product protected", !FileSignatureInfo.Classify(0, whql, "Vendor", null,
            "Windows® Operating System").IsThirdParty);
        Check("Windows company protected", !FileSignatureInfo.Classify(0, whql, "Windows", null, null).IsThirdParty);
        Check("WHQL Microsoft PE protected", !FileSignatureInfo.Classify(0, whql, "Microsoft Corporation",
            null, "Microsoft Gaming Filesystem Driver").IsThirdParty);
        Check("WHQL missing company protected", !FileSignatureInfo.Classify(0, whql, null, null, null).IsThirdParty);
        Check("Third Party unknown company protected", !FileSignatureInfo.Classify(0,
            "Microsoft Windows Third Party Component CA", "Unknown", null, null).IsThirdParty);
        Check("WHQL vendor allowed", FileSignatureInfo.Classify(0, whql, "Vendor", null, null).IsThirdParty);
        Check("WHQL conflicting copyright protected",
            !FileSignatureInfo.Classify(0, whql, "Vendor", "Copyright Microsoft", null).IsThirdParty);
        Check("direct signer conflicting product protected",
            !FileSignatureInfo.Classify(0, "Vendor", "Vendor", null, "Xbox").IsThirdParty);
        string[] infLines = ["[Version]", "Provider=%Vendor%", "[Strings]", "Vendor=\"Vendor\""];
        Check("INF vendor confirmed", ServiceRegistryScanner.MatchesVendorInf("Vendor", infLines));
        Check("INF mismatch protected", !ServiceRegistryScanner.MatchesVendorInf("Other", infLines));
        Check("INF Microsoft copyright protected",
            !ServiceRegistryScanner.MatchesVendorInf("Vendor", [.. infLines, "; Copyright Microsoft Corporation"]));
        Check("INF unresolved provider protected",
            !ServiceRegistryScanner.MatchesVendorInf("Vendor", ["[Version]", "Provider=%Missing%"]));
        Check("INF conflicting localized provider protected",
            !ServiceRegistryScanner.MatchesVendorInf("Vendor", [.. infLines, "[Strings.0409]", "Vendor=Other"]));
        Check("INF MSFT provider token protected", !ServiceRegistryScanner.MatchesVendorInf("Vendor",
            ["[Version]", "Provider=%MSFT%", "[Strings]", "MSFT=Vendor"]));
        string[] nvidia = ["; Copyright (C) NVIDIA Corporation", "[Version]", "Provider=%ManufacturerName%",
            "[Manufacturer]", "%Mfg%=Standard,NTamd64", "[SourceDisksNames]", "3426 = windows cd",
            "[Strings]", "ManufacturerName=\"NVIDIA\"", "[Strings.0409]", "Mfg=NVIDIA"];
        Check("oem16 NVIDIA Windows CD allowed", ServiceRegistryScanner.MatchesVendorInf("NVIDIA", nvidia));
        Check("INF localized Xbox manufacturer protected", !ServiceRegistryScanner.MatchesVendorInf("NVIDIA",
            [.. nvidia, "[Strings.0407]", "Mfg=Xbox"]));
        Check("INF MSFT manufacturer token protected", !ServiceRegistryScanner.MatchesVendorInf("NVIDIA",
            [.. nvidia, "MSFT=NVIDIA", "[Manufacturer]", "%MSFT%=Models"]));
        Check("INF copyright string protected", !ServiceRegistryScanner.MatchesVendorInf("NVIDIA",
            [.. nvidia, "Notice=\"© Microsoft Corporation\""]));
        Check("INF Xbox alias protected", !ServiceRegistryScanner.MatchesVendorInf("Xbox",
            ["; Copyright Microsoft Corporation", "[Version]", "Provider=%MSFT%", "[Strings]", "MSFT=\"Xbox\""]));

        // Driver ImagePath & ExpandPath boundary checks.
        var systemRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        var spacedRaw = @"\??\C:\Program Files\Rogue Vendor\evil drv.sys";
        Check("driver ImagePath preserves unquoted spaces",
            ServiceRegistryScanner.NormalizeDriverImagePath($"  \"{spacedRaw}\"  ") == spacedRaw
            && StartupIdentity.ExpandPath(spacedRaw) == @"C:\Program Files\Rogue Vendor\evil drv.sys"
            && StartupIdentity.IsValidWin32Path(StartupIdentity.ExpandPath(spacedRaw)));
        Check(@"\\?\ drive path expands to regular Win32 path",
            StartupIdentity.ExpandPath(@"\\?\C:\Program Files\App\drv.sys") == @"C:\Program Files\App\drv.sys"
            && StartupIdentity.IsValidWin32Path(StartupIdentity.ExpandPath(@"\\?\C:\Program Files\App\drv.sys")));
        Check(@"\\?\UNC and \??\UNC paths expand to regular UNC paths",
            StartupIdentity.ExpandPath(@"\\?\UNC\srv\share\drv.sys") == @"\\srv\share\drv.sys"
            && StartupIdentity.ExpandPath(@"\??\UNC\srv\share\drv.sys") == @"\\srv\share\drv.sys"
            && StartupIdentity.IsValidWin32Path(@"\\srv\share\drv.sys"));
        Check(@"\SystemRoot\ and system32\ driver paths resolve identically",
            string.Equals(
                StartupIdentity.ExpandPath(@"\SystemRoot\system32\drivers\probe.sys"),
                Path.GetFullPath(Path.Combine(systemRoot, @"system32\drivers\probe.sys")),
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                StartupIdentity.ExpandPath(@"system32\drivers\probe.sys"),
                Path.GetFullPath(Path.Combine(systemRoot, @"system32\drivers\probe.sys")),
                StringComparison.OrdinalIgnoreCase));
        foreach (var nonWin32 in new[]
        {
            @"\Device\HarddiskVolume1\Windows\System32\drivers\foo.sys",
            @"\Global??\C:\Windows\System32\drivers\foo.sys",
            @"\??\Volume{01234567-89ab-cdef-0123-456789abcdef}\foo.sys",
            @"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\foo.sys",
            @"\Windows\System32\drivers\foo.sys",
            @"C:drivers\foo.sys",
        })
        {
            var expanded = StartupIdentity.ExpandPath(nonWin32);
            Check($"non-Win32 path stays unexpanded and non-missing ({nonWin32})",
                expanded == nonWin32
                && !StartupIdentity.IsValidWin32Path(expanded)
                && !StartupIdentity.IsMissingTarget(expanded));
        }

        var name = $"JeekDriverProbe_{Guid.NewGuid():N}";
        var path = $@"{ServicesPath}\{name}";
        var fakeClassGuid = "{" + Guid.NewGuid().ToString("D") + "}";
        var fakeClassPath = $@"SYSTEM\CurrentControlSet\Control\Class\{fakeClassGuid}";
        var depSvcName = $"JeekDriverDepProbe_{Guid.NewGuid():N}";
        var depSvcPath = $@"{ServicesPath}\{depSvcName}";
        StartupItem Read() => Materialize(ServiceRegistryScanner.ScanSingle(name)
            ?? throw new InvalidOperationException("Missing driver fixture."));
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(path, true, RegistryOptions.Volatile);
            key.SetValue("Type", 1);
            key.SetValue("Start", 0);
            var unknown = Read();
            Check("default image, unknown owner", unknown is { IsOrphaned: true, CanToggle: false, CanDelete: false }
                && !CanChangeStart(unknown));
            key.SetValue("Start", 3);
            Check("manual driver unchanged", Read() is { CanToggle: true, CanDelete: true });
            key.SetValue("Start", 0);

            // Hard protection red lines vs deletable orphaned Boot/System driver checks.
            var missingSpaced = $@"\??\C:\Program Files\JeekDriverProbe Space {name}\rogue drv.sys";
            var missingInSys32 = $@"\SystemRoot\System32\drivers\JeekDriverProbe_{name}.sys";

            foreach (var invalidPath in new[]
            {
                @"\Device\HarddiskVolume1\JeekMissing\drv.sys",
                @"\Global??\C:\JeekMissing\drv.sys",
                @"\??\Volume{01234567-89ab-cdef-0123-456789abcdef}\drv.sys",
                @"\JeekMissing\drv.sys",
            })
            {
                key.SetValue("ImagePath", invalidPath);
                Check($"non-Win32 boot driver ImagePath protected ({invalidPath})",
                    Read() is { IsOrphaned: false, CanToggle: false, CanDelete: false });
            }

            // Explicit missing path outside System32\drivers -> deletable with caution, still non-toggleable.
            key.SetValue("ImagePath", missingSpaced);
            var deletableOutside = Read();
            Check("explicit spaced missing boot driver outside System32\\drivers is deletable",
                deletableOutside is
                {
                    IsOrphaned: true,
                    CanToggle: false,
                    CanDelete: true,
                    ReadOnlyReasonKey: "StartupStatusBootCriticalOrphanDeletable",
                    DeleteTarget: ServiceDeleteTarget { RequiresHighRiskBootDriverConfirmation: false }
                }
                && !CanChangeStart(deletableOutside));

            // Uninstalled OEM owner (absent from DriverDatabase and %SystemRoot%\INF) stays deletable.
            key.SetValue("Owners", new[] { "oem999998.inf" });
            Check("uninstalled OEM owner on missing boot driver remains deletable",
                Read() is { CanToggle: false, CanDelete: true, ReadOnlyReasonKey: "StartupStatusBootCriticalOrphanDeletable" });

            // Inbox owner blocks deletion (including stale live guard).
            key.SetValue("Owners", new[] { "disk.inf" });
            Check("inbox owner blocks orphaned boot driver deletion and live guard",
                Read() is { CanToggle: false, CanDelete: false, ReadOnlyReasonKey: "StartupStatusBootCritical" }
                && !StartupToggle.Delete(deletableOutside).Succeeded);
            key.DeleteValue("Owners");

            // Built-in Windows indirect metadata blocks deletion (DisplayName, Description, inbox INF).
            key.SetValue("DisplayName", @"@%SystemRoot%\system32\drivers\pci.sys,-1000", RegistryValueKind.ExpandString);
            Check("@%SystemRoot% DisplayName blocks orphaned boot driver deletion and live guard",
                Read() is { CanToggle: false, CanDelete: false, ReadOnlyReasonKey: "StartupStatusBootCritical" }
                && !StartupToggle.Delete(deletableOutside).Succeeded);
            key.DeleteValue("DisplayName");

            key.SetValue("Description", @"@system32\drivers\pci.sys,-1001", RegistryValueKind.String);
            Check("@system32 Description blocks orphaned boot driver deletion",
                Read() is { CanToggle: false, CanDelete: false });
            key.DeleteValue("Description");

            key.SetValue("DisplayName", "@disk.inf,%disk_ServiceDesc%;Disk Driver", RegistryValueKind.String);
            Check("inbox @disk.inf DisplayName blocks orphaned boot driver deletion",
                Read() is { CanToggle: false, CanDelete: false });
            key.DeleteValue("DisplayName");

            // Control\Class\{GUID}\UpperFilters / LowerFilters reference blocks deletion and live guard.
            using (var fakeClass = Registry.LocalMachine.CreateSubKey(fakeClassPath, true, RegistryOptions.Volatile))
            {
                fakeClass.SetValue("UpperFilters", new[] { name }, RegistryValueKind.MultiString);
                Check("UpperFilters reference blocks orphaned boot driver deletion and live guard",
                    Read() is { CanToggle: false, CanDelete: false, ReadOnlyReasonKey: "StartupStatusBootCritical" }
                    && !StartupToggle.Delete(deletableOutside).Succeeded);
                fakeClass.DeleteValue("UpperFilters");
                fakeClass.SetValue("LowerFilters", new[] { name }, RegistryValueKind.MultiString);
                Check("LowerFilters reference blocks orphaned boot driver deletion",
                    Read() is { CanToggle: false, CanDelete: false });
            }
            Registry.LocalMachine.DeleteSubKeyTree(fakeClassPath, false);

            // Active service DependOnService reference blocks deletion; disabled service does not.
            using (var depSvc = Registry.LocalMachine.CreateSubKey(depSvcPath, true, RegistryOptions.Volatile))
            {
                depSvc.SetValue("Type", 0x10, RegistryValueKind.DWord);
                depSvc.SetValue("Start", 2, RegistryValueKind.DWord);
                depSvc.SetValue("DependOnService", new[] { name }, RegistryValueKind.MultiString);
                Check("active DependOnService blocks orphaned boot driver deletion and live guard",
                    Read() is { CanToggle: false, CanDelete: false, ReadOnlyReasonKey: "StartupStatusBootCritical" }
                    && !StartupToggle.Delete(deletableOutside).Succeeded);
                depSvc.SetValue("Start", 4, RegistryValueKind.DWord);
                Check("disabled DependOnService does not block orphaned boot driver deletion",
                    Read() is { CanToggle: false, CanDelete: true });
            }
            Registry.LocalMachine.DeleteSubKeyTree(depSvcPath, false);

            // Missing driver inside System32\drivers requires high-risk confirmation.
            key.SetValue("ImagePath", missingInSys32);
            key.SetValue("Group", "Boot Bus Extender");
            Check("missing boot driver inside System32\\drivers flags high-risk confirmation",
                Read() is
                {
                    IsOrphaned: true,
                    CanToggle: false,
                    CanDelete: true,
                    ReadOnlyReasonKey: "StartupStatusBootCriticalOrphanDeletable",
                    DeleteTarget: ServiceDeleteTarget
                    {
                        RequiresHighRiskBootDriverConfirmation: true,
                        BootDriverStartType: 0,
                        LoadOrderGroup: "Boot Bus Extender"
                    }
                });
            key.DeleteValue("Group");
            key.DeleteValue("ImagePath");

            // Borrow only paths and owner names. All state changes target our volatile key.
            using var files = Registry.LocalMachine.OpenSubKey(@"SYSTEM\DriverDatabase\DriverInfFiles");
            var packages = files?.GetSubKeyNames() ?? [];
            foreach (var (source, allowed) in new[] { ("Xvdd", false), ("nvlddmkm", true), ("amdpsp", true), ("aehd", true), ("disk", false) })
            {
                using var installed = Registry.LocalMachine.OpenSubKey($@"{ServicesPath}\{source}");
                if (installed?.GetValue("ImagePath") is not string image
                    || !File.Exists(StartupIdentity.ExpandPath(ServiceRegistryScanner.NormalizeDriverImagePath(image))))
                {
                    report.AppendLine($"SKIP  {source} image unavailable.");
                    continue;
                }
                key.SetValue("ImagePath", image);
                var binary = Read();
                Check($"{source} boot image without package", !binary.IsOrphaned && binary.CanToggle == allowed
                    && CanChangeStart(binary) == allowed && !binary.CanDelete);
                key.SetValue("Start", 1);
                var system = Read();
                Check($"{source} system image without package", system.CanToggle == allowed && CanChangeStart(system) == allowed);
                key.SetValue("Start", 0);
                if (installed.GetValue("Owners") is string[] owners)
                {
                    key.SetValue("Owners", owners);
                    var registered = owners.All(inf => packages.Contains(inf, StringComparer.OrdinalIgnoreCase));
                    var canToggle = allowed && registered;
                    Check($"{source} boot image with owners (registered={registered})",
                        Read().CanToggle == canToggle && CanChangeStart(binary) == canToggle);
                    if (source == "Xvdd")
                    {
                        key.DeleteValue("ImagePath");
                        var orphan = Read();
                        Check("missing Xvdd with Xbox OEM owner protected",
                            orphan is { IsOrphaned: true, CanToggle: false, CanDelete: false }
                            && !CanChangeStart(orphan) && !StartupToggle.Delete(orphan).Succeeded);
                    }
                    key.DeleteValue("Owners");
                }
                key.DeleteValue("ImagePath", false);
            }

            foreach (var mode in new[] { 0, 1 })
            {
                StartupLocalState.RememberServiceStart(name, mode);
                StartupLocalState.RememberServiceStart(name, 4);
                StartupLocalState.Load();
                Check($"persist {mode} across repeated deny", StartupLocalState.RecallServiceStart(name) == mode);
            }
            StartupLocalState.ForgetServiceStart(name);

            var nvidiaInf = packages.FirstOrDefault(inf =>
            {
                if (!inf.StartsWith("oem", StringComparison.OrdinalIgnoreCase))
                    return false;
                using var file = files!.OpenSubKey(inf);
                return file?.GetValue("Active") is string id && id.StartsWith("nvppc.inf_", StringComparison.OrdinalIgnoreCase);
            });
            if (nvidiaInf is not null)
            {
                key.SetValue("Owners", new[] { nvidiaInf });
                Check($"missing NVIDIA image with {nvidiaInf}", Read() is { IsOrphaned: true, CanToggle: true, CanDelete: true });
            }
            var owner = nvidiaInf ?? packages.FirstOrDefault(inf =>
            {
                if (!inf.StartsWith("oem", StringComparison.OrdinalIgnoreCase))
                    return false;
                key.SetValue("Owners", new[] { inf });
                return Read().CanToggle;
            });
            if (owner is null)
                return report.AppendLine("SKIP  No installed third-party OEM package for orphan round-trip.").ToString();

            using var xbox = Registry.LocalMachine.OpenSubKey($@"{ServicesPath}\Xvdd");
            if (xbox?.GetValue("Owners") is string[] xboxOwners)
            {
                var stale = Read();
                key.SetValue("Owners", xboxOwners);
                Check("Xbox owner blocks stale toggle and deletion", stale.CanToggle && stale.CanDelete
                    && !StartupToggle.Apply(stale, false).Succeeded && key.GetValue("Start") is 0
                    && !StartupToggle.Delete(stale).Succeeded && Read() is { CanToggle: false, CanDelete: false });
            }

            foreach (var (type, original) in new[] { (1, 0), (2, 1), (8, 0) })
            {
                key.SetValue("Type", type);
                key.SetValue("Start", original);
                key.SetValue("Owners", new[] { owner });
                var item = Read();
                item.Decision = StartupDecision.Deny;
                Check($"type {type} third-party orphan", item.CanChoose && item.CanDelete && item.NeedsEnforcement);
                key.SetValue("Owners", new[] { owner, "disk.inf" });
                Check("mixed owners block stale toggle and deletion", !CanChangeStart(item)
                    && !StartupToggle.Delete(item).Succeeded && !Read().CanDelete);
                key.SetValue("Owners", new[] { owner });
                StartupLocalState.RememberServiceStart(name, 2);
                var deny = StartupToggle.Apply(item, false);
                Check($"disable {original} -> 4", deny.Succeeded && key.GetValue("Start") is 4);
                StartupLocalState.Load();
                var disabled = Read();
                Check("persist original mode", StartupLocalState.RecallServiceStart(name.ToUpperInvariant()) == original);
                key.DeleteValue("Owners");
                Check("restore guard", !Read().CanToggle && !StartupToggle.Apply(disabled, true).Succeeded
                    && key.GetValue("Start") is 4);
                key.SetValue("Owners", new[] { owner });
                var allow = StartupToggle.Apply(disabled, true);
                Check($"restore 4 -> {original}", allow.Succeeded && key.GetValue("Start") is int value
                    && value == original && StartupLocalState.RecallServiceStart(name) == 3);
            }
            var deleted = StartupToggle.Delete(Read());
            using var remaining = Registry.LocalMachine.OpenSubKey(path);
            Check("delete confirmed third-party boot orphan", deleted.Succeeded && remaining is null);
        }
        finally
        {
            Registry.LocalMachine.DeleteSubKeyTree(fakeClassPath, false);
            Registry.LocalMachine.DeleteSubKeyTree(depSvcPath, false);
            Registry.LocalMachine.DeleteSubKeyTree(path, false);
            StartupLocalState.ForgetServiceStart(name);
        }
        if (!report.ToString().Contains("FAIL", StringComparison.Ordinal))
            report.AppendLine("All checks passed.");
        return report.ToString();
    }

    private static bool CanChangeStart(StartupItem item)
    {
        try { ServiceRegistryScanner.ReadMutableStart(item, StartupLocalState.RecallServiceStart(item.Name)); return true; }
        catch (InvalidOperationException) { return false; }
    }

    private static void ShellExtensionScenario(string token, CheckFn check)
    {
        var clsid = Guid.NewGuid().ToString("B").ToUpperInvariant();
        var missingDll = $@"C:\JeekDeleteProbeMissing_{token}\missing.dll";
        var clsidKey = $@"Software\Classes\CLSID\{clsid}";
        var explorerHook = $@"{ExplorerPath}\ShellServiceObjects\{clsid}";
        var bhoHook = $@"{ExplorerPath}\Browser Helper Objects\{clsid}";

        try
        {
            using (var server = Registry.CurrentUser.CreateSubKey($@"{clsidKey}\InProcServer32", writable: true))
                server!.SetValue("", missingDll, RegistryValueKind.String);
            using (Registry.CurrentUser.CreateSubKey(explorerHook, writable: true)) { }
            using (Registry.CurrentUser.CreateSubKey(bhoHook, writable: true)) { }
            using (var blocked = Registry.CurrentUser.CreateSubKey(UserBlockedPath, writable: true))
                blocked!.SetValue(clsid, "", RegistryValueKind.String);

            var scanned = ShellExtensionScanner.Scan();
            var explorerRaw = scanned.FirstOrDefault(e =>
                e.Kind == StartupItemKind.ExplorerExtension
                && e.Handles.Contains(clsid, StringComparer.OrdinalIgnoreCase));
            var ieRaw = scanned.FirstOrDefault(e =>
                e.Kind == StartupItemKind.InternetExplorerExtension
                && e.Handles.Contains(clsid, StringComparer.OrdinalIgnoreCase));

            var explorerItem = explorerRaw is not null ? Materialize(explorerRaw) : null;
            var ieItem = ieRaw is not null ? Materialize(ieRaw) : null;

            check("orphaned Explorer and IE extensions are scanned as deletable",
                explorerItem is { IsOrphaned: true, CanDelete: true }
                && ieItem is { IsOrphaned: true, CanDelete: true });

            if (explorerItem is not null && ieItem is not null)
            {
                var expResult = StartupToggle.Delete(explorerItem);
                var ieResult = StartupToggle.Delete(ieItem);

                using var expProbe = Registry.CurrentUser.OpenSubKey(explorerHook);
                using var bhoProbe = Registry.CurrentUser.OpenSubKey(bhoHook);
                using var blockedProbe = Registry.CurrentUser.OpenSubKey(UserBlockedPath);

                var rescan = ShellExtensionScanner.Scan();
                var stillPresent = rescan.Any(e => e.Handles.Contains(clsid, StringComparer.OrdinalIgnoreCase));

                check("deleting orphaned Explorer and IE extensions removes their hooks and blocked entry",
                    expResult.Succeeded
                    && ieResult.Succeeded
                    && expProbe is null
                    && bhoProbe is null
                    && blockedProbe?.GetValue(clsid) is null
                    && !stillPresent,
                    $"{expResult.Error} {ieResult.Error}".Trim());
            }
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(explorerHook, false); } catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(bhoHook, false); } catch { }
            DeleteRegistryValueQuietly(Registry.CurrentUser, UserBlockedPath, clsid);
            try { Registry.CurrentUser.DeleteSubKeyTree(clsidKey, false); } catch { }
        }
    }

    private static async Task ViewModelScenarioAsync(CheckFn check)
    {
        using var release = new ManualResetEventSlim();
        var nextMode = 0; // 0=ok, 1=fail, 2=pending reboot
        var uiThreadCalls = 0;

        using var vm = new MainViewModel
        {
            StartupDeleteHandler = _ =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                    Interlocked.Increment(ref uiThreadCalls);
                if (!release.Wait(TimeSpan.FromSeconds(10)))
                    return StartupDeleteResult.Fail("Probe timed out.");
                return Interlocked.Exchange(ref nextMode, 0) switch
                {
                    1 => StartupDeleteResult.Fail("Simulated delete failure"),
                    2 => StartupDeleteResult.MarkedForDelete(Localizer.Get("StartupDeletePendingRebootWarning")),
                    _ => StartupDeleteResult.Ok(),
                };
            },
        };

        var orphan = new StartupItem
        {
            Kind = StartupItemKind.LogonRegistry,
            Key = "DeleteProbe|orphan",
            Name = "OrphanApp",
            Location = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
            ImagePath = @"C:\Missing\orphan.exe",
            IsOrphaned = true,
            DeleteTarget = new RegistryValueDeleteTarget(
                RegistryHive.CurrentUser,
                RegistryView.Registry64,
                RunPath,
                "OrphanApp",
                "Run"
            ),
            IsEnabled = true,
        };
        var healthy = new StartupItem
        {
            Kind = StartupItemKind.LogonRegistry,
            Key = "DeleteProbe|healthy",
            Name = "HealthyApp",
            Location = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
            ImagePath = @"C:\Windows\System32\cmd.exe",
            IsOrphaned = false,
            DeleteTarget = new RegistryValueDeleteTarget(
                RegistryHive.CurrentUser,
                RegistryView.Registry64,
                RunPath,
                "HealthyApp",
                "Run"
            ),
            IsEnabled = true,
        };

        vm.AllStartupGroups.Add(new StartupGroup(StartupItemKind.LogonRegistry, [orphan, healthy]));

        Task work = Task.CompletedTask;
        try
        {
            // Non-orphaned item must be ignored.
            var healthyDeleted = await vm.DeleteStartupItemAsync(healthy, confirm: false);
            check("ViewModel refuses deleting a non-orphaned item", !healthyDeleted && vm.StartupItems.Count() == 2);

            // In-flight delete state & failure path.
            nextMode = 1;
            work = vm.DeleteStartupItemAsync(orphan, confirm: false);
            check("deleting row shows deleting status and disables actions while in flight",
                orphan.IsDeleting
                && orphan.IsApplying
                && !orphan.CanDeleteNow
                && !orphan.CanChoose
                && orphan.StatusKey == "StartupStatusDeleting"
                && !vm.ScanStartupCommand.CanExecute(null));

            release.Set();
            var failedResult = await ((Task<bool>)work).WaitAsync(TimeSpan.FromSeconds(15));
            check("failed delete keeps item, reports formatted error, and restores controls",
                !failedResult
                && !orphan.IsDeleting
                && orphan.CanDeleteNow
                && orphan.ErrorMessage == "Simulated delete failure"
                && orphan.StatusText == Localizer.Get("StartupDeleteFailedShort")
                && orphan.ErrorText.StartsWith(string.Format(Localizer.Get("StartupDeleteFailed"), "Simulated delete failure"))
                && orphan.ErrorText.Contains(orphan.Key)
                && vm.StartupItems.Contains(orphan));

            // Pending-reboot (1072 / DeleteFlag=1) path keeps item with warning, not error.
            nextMode = 2;
            var pendingResult = await vm.DeleteStartupItemAsync(orphan, confirm: false);
            check("pending-reboot delete keeps item with warning pill and no error",
                pendingResult
                && vm.StartupItems.Contains(orphan)
                && orphan.ErrorMessage is null
                && orphan.WarningMessage == Localizer.Get("StartupDeletePendingRebootWarning")
                && orphan.IsStatusWarning
                && !orphan.IsStatusDanger);

            // Success path removes item and updates group & summary counts.
            var okResult = await vm.DeleteStartupItemAsync(orphan, confirm: false);
            check("successful delete removes item off UI thread and updates counts",
                okResult
                && uiThreadCalls == 0
                && !vm.StartupItems.Contains(orphan)
                && vm.AllStartupGroups.Count == 1
                && vm.AllStartupGroups[0].ItemCount == 1
                && vm.StartupTotalCount == 1);

            // Deleting the last item in a group removes the empty group too.
            var solo = new StartupItem
            {
                Kind = StartupItemKind.RunOnce,
                Key = "DeleteProbe|solo",
                Name = "SoloRunOnce",
                Location = @"HKCU\Software\Microsoft\Windows\CurrentVersion\RunOnce",
                ImagePath = @"C:\Missing\solo.exe",
                IsOrphaned = true,
                CanToggle = false,
                DeleteTarget = new RegistryValueDeleteTarget(
                    RegistryHive.CurrentUser,
                    RegistryView.Registry64,
                    RunOncePath,
                    "SoloRunOnce",
                    null
                ),
                IsEnabled = true,
            };
            vm.AllStartupGroups.Add(new StartupGroup(StartupItemKind.RunOnce, [solo]));
            var soloResult = await vm.DeleteStartupItemAsync(solo, confirm: false);
            check("deleting the last item in a group removes the empty group",
                soloResult
                && vm.AllStartupGroups.All(g => g.Kind != StartupItemKind.RunOnce)
                && vm.StartupGroups.All(g => g.Kind != StartupItemKind.RunOnce)
                && vm.StartupGroupNavItems.All(n => n.NameKey != "StartupKindRunOnce"));
        }
        finally
        {
            release.Set();
            try { await work; } catch { }
        }
    }

    private static void DeleteRegistryValueQuietly(RegistryKey root, string subKey, string valueName)
    {
        try
        {
            using var key = root.OpenSubKey(subKey, writable: true);
            key?.DeleteValue(valueName, throwOnMissingValue: false);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    private static void CreateShortcut(string lnkPath, string targetPath)
    {
        JeekTools.ShellLinkHelper.Create(lnkPath, targetPath);
    }

    private static void CreateLogonTask(string taskName, string exePath)
    {
        var escapedExe = System.Security.SecurityElement.Escape(exePath);
        var xml =
            $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                </LogonTrigger>
              </Triggers>
              <Actions Context="Author">
                <Exec>
                  <Command>{escapedExe}</Command>
                </Exec>
              </Actions>
            </Task>
            """;
        WindowsScheduledTask.RegisterTaskXml("\\" + taskName, xml);
    }

    private const uint ScManagerAllAccess = 0xF003F;
    private const uint ServiceAllAccess = 0xF01FF;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateServiceW(
        IntPtr hSCManager,
        string lpServiceName,
        string? lpDisplayName,
        uint dwDesiredAccess,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        string lpBinaryPathName,
        string? lpLoadOrderGroup,
        IntPtr lpdwTagId,
        string? lpDependencies,
        string? lpServiceStartName,
        string? lpPassword);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(IntPtr hService);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);
}
