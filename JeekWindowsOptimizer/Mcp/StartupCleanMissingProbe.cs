using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekTools;
using JeekWindowsOptimizer.Startup;
using JeekWindowsOptimizer.Views;
using Microsoft.Win32;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>
///     Comprehensive isolated regression probe for "Clean missing startup entries":
///     1. Command-line / path resolution and conservative anti-false-positive rules (quotes, spaces,
///        env vars, PATHEXT, PATH, launchers, .lnk shortcuts, UWP/Store, URI/shell commands, UNC,
///        device paths, relative paths).
///     2. End-to-end HKCU temporary startup fixtures (Run + StartupApproved + RunOnce + Startup folder
///        .lnk + valid &amp; UWP control entries): scan, filter, batch clean cancel, batch clean confirm,
///        result summary, and post-clean verification. Never touches real user startup entries.
///     3. Confirmation dialog layout and interaction verification across light/dark themes, EN/ZH
///        locales, single/batch/scrollable/high-risk-driver scenarios, and Cancel/Confirm click flows.
/// </summary>
internal static class StartupCleanMissingProbe
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunOncePath = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string ApprovedRoot = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";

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
            CommandResolutionUnitScenario(token, Check);
            ShortcutResolutionScenario(token, Check);
        });

        await HkcuEndToEndBatchCleanScenarioAsync(token, Check);
        await PartialFailureAndRebootSummaryScenarioAsync(Check);
        await ConfirmDialogLayoutAndInteractionScenarioAsync(Check);

        report.AppendLine();
        report.AppendLine(failures == 0 ? "All checks passed." : $"{failures} check(s) failed.");
        return report.ToString();
    }

    private static bool IsCommandMissing(string command, out string expanded)
    {
        var extracted = StartupIdentity.ExtractImagePath(command);
        expanded = StartupIdentity.ExpandPath(extracted);
        return StartupIdentity.IsMissingTarget(expanded);
    }

    private static void CommandResolutionUnitScenario(string token, CheckFn check)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"Jeek CleanMissing Unit {token}");
        var existingExe = Path.Combine(tempDir, "valid tool.exe");
        var existingNoExtTarget = Path.Combine(tempDir, "my app.exe");
        var missingQuotedExe = $@"C:\JeekCleanMissing_{token}\Sub Dir\missing app.exe";
        var missingSpacedExe = $@"C:\Program Files\JeekCleanMissing Space {token}\old helper.exe";
        var missingDll = $@"C:\Program Files\JeekCleanMissing Space {token}\old ext.dll";
        var missingPs1 = $@"C:\JeekCleanMissing_{token}\jobs\startup task.ps1";

        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(existingExe, "stub");
            File.WriteAllText(existingNoExtTarget, "stub");

            // 1. Valid local commands (must NEVER be flagged as missing)
            check("quoted existing path with spaces and args is NOT missing",
                !IsCommandMissing($"\"{existingExe}\" --minimized /silent", out var p1), p1);

            check("unquoted existing path with spaces and args is NOT missing",
                !IsCommandMissing($"{existingExe} --minimized", out var p2), p2);

            check("unquoted existing path with spaces omitting .exe is NOT missing",
                !IsCommandMissing($"{Path.Combine(tempDir, "my app")} --flag", out var p3)
                && p3.EndsWith("my app.exe", StringComparison.OrdinalIgnoreCase), p3);

            check("quoted existing path omitting .exe resolves via PATHEXT and is NOT missing",
                !IsCommandMissing($"\"{Path.Combine(tempDir, "my app")}\" --flag", out var p4)
                && p4.EndsWith("my app.exe", StringComparison.OrdinalIgnoreCase), p4);

            check("env var %SystemRoot%\\System32\\notepad.exe is NOT missing",
                !IsCommandMissing(@"%SystemRoot%\System32\notepad.exe", out var p5) && File.Exists(p5), p5);

            check("full path omitting .exe (C:\\Windows\\System32\\notepad) is NOT missing",
                !IsCommandMissing(@"C:\Windows\System32\notepad", out var p6) && File.Exists(p6), p6);

            var mPb1 = IsCommandMissing("notepad.exe", out var pb1);
            var mPb2 = IsCommandMissing("cmd.exe /c echo ok", out var pb2);
            var mPb3 = IsCommandMissing(@"explorer.exe shell:AppsFolder\Microsoft.WindowsTerminal_8wekyb3d8bbwe!App", out var pb3);
            var mPb4 = IsCommandMissing("regedit", out var pb4);
            check("PATH/System32/SystemRoot bare names (notepad.exe, cmd.exe, explorer.exe, regedit) are NOT missing",
                !mPb1 && File.Exists(pb1)
                && !mPb2 && File.Exists(pb2)
                && !mPb3 && File.Exists(pb3)
                && !mPb4 && File.Exists(pb4),
                $"{pb1}; {pb3}; {pb4}");

            check("rundll32 with system DLL is NOT missing",
                !IsCommandMissing("rundll32.exe shell32.dll,Control_RunDLL desk.cpl", out var pr1) && File.Exists(pr1), pr1);

            check("cmd /c start with empty window title and existing exe resolves to that exe and is NOT missing",
                !IsCommandMissing($"cmd.exe /c start \"\" \"{existingExe}\" --tray", out var pc1)
                && string.Equals(pc1, existingExe, StringComparison.OrdinalIgnoreCase), pc1);

            check("powershell -Command inline script is NOT missing",
                !IsCommandMissing(@"powershell.exe -NoProfile -WindowStyle Hidden -Command ""Write-Output ok""", out var pp1) && File.Exists(pp1), pp1);

            // 2. Confirmed missing local commands (MUST be flagged as missing with accurate path)
            check("quoted missing path with args IS missing",
                IsCommandMissing($"\"{missingQuotedExe}\" --autostart", out var m1)
                && string.Equals(m1, missingQuotedExe, StringComparison.OrdinalIgnoreCase), m1);

            check("unquoted missing path with spaces preserves full exe path (does not truncate to C:\\Program)",
                IsCommandMissing($"{missingSpacedExe} --silent --config C:\\other\\a.dll", out var m2)
                && string.Equals(m2, missingSpacedExe, StringComparison.OrdinalIgnoreCase), m2);

            var localAppDataMissing = $@"%LocalAppData%\JeekCleanMissing_{token}\ghost.exe";
            var expectedLocalMissing = Environment.ExpandEnvironmentVariables(localAppDataMissing);
            check("env var %LocalAppData% pointing to missing exe IS missing",
                IsCommandMissing($"\"{localAppDataMissing}\" /bg", out var m3)
                && string.Equals(m3, expectedLocalMissing, StringComparison.OrdinalIgnoreCase), m3);

            check("rundll32 with unquoted spaced missing DLL and comma IS missing with full DLL path",
                IsCommandMissing($"rundll32.exe {missingDll},EntryPoint", out var m4)
                && string.Equals(m4, missingDll, StringComparison.OrdinalIgnoreCase), m4);

            check("cmd /c start with quoted empty title and missing exe IS missing",
                IsCommandMissing($"cmd.exe /c start /min \"\" \"{missingQuotedExe}\" --bg", out var m5)
                && string.Equals(m5, missingQuotedExe, StringComparison.OrdinalIgnoreCase), m5);

            check("powershell -File with missing script IS missing",
                IsCommandMissing($"powershell.exe -NoProfile -ExecutionPolicy:Bypass -File \"{missingPs1}\"", out var m6)
                && string.Equals(m6, missingPs1, StringComparison.OrdinalIgnoreCase), m6);

            // 3. Conservative anti-false-positive cases (MUST NEVER be flagged as missing)
            string[] conservativeCommands =
            [
                @"shell:AppsFolder\Microsoft.WindowsTerminal_8wekyb3d8bbwe!App",
                @"ms-settings:privacy",
                @"https://example.com/startup-check",
                @"Microsoft.WindowsTerminal_8wekyb3d8bbwe!App",
                @"C:\Program Files\WindowsApps\FakeStorePkg_1.0.0.0_x64__abc123\StoreApp.exe",
                @"cmd.exe /c start """" shell:AppsFolder\Microsoft.WindowsTerminal_8wekyb3d8bbwe!App",
                @"cmd.exe /c start """" ms-settings:display",
                @"cmd.exe /c echo startup-ok",
                @"rundll32.exe javascript:""..\mshtml,RunHTMLApplication""",
                @"mshta.exe vbscript:Close()",
                $@"%JEEK_UNSET_ENV_{token}%\app.exe",
                $@"C:\Tools\%JEEK_UNSET_ENV_{token}%\app.exe",
                $@"\\nonexistent-jeek-host-{token}\share\app.exe",
                $@"relative\subdir\jeek_missing_{token}.exe",
                $@"jeek_unknown_bare_cmd_{token}.exe",
                @"\Device\HarddiskVolume1\Windows\System32\drivers\foo.sys",
                @"\??\Volume{01234567-89ab-cdef-0123-456789abcdef}\foo.sys",
            ];

            foreach (var cmd in conservativeCommands)
            {
                var missing = IsCommandMissing(cmd, out var exp);
                check($"conservative guard does NOT mark '{cmd}' as missing", !missing, exp);
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void ShortcutResolutionScenario(string token, CheckFn check)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"Jeek CleanMissing Lnk {token}");
        var startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        var validTarget = Path.Combine(tempDir, "valid target.exe");
        var validScript = Path.Combine(tempDir, "helper.vbs");
        var missingTarget = $@"C:\JeekCleanMissingLnk_{token}\gone.exe";

        var validLnkName = $"JeekCleanMissingValid_{token}.lnk";
        var scriptLnkName = $"JeekCleanMissingScript_{token}.lnk";
        var brokenLnkName = $"JeekCleanMissingBroken_{token}.lnk";
        var validLnk = Path.Combine(startupDir, validLnkName);
        var scriptLnk = Path.Combine(startupDir, scriptLnkName);
        var brokenLnk = Path.Combine(startupDir, brokenLnkName);

        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(validTarget, "stub");
            File.WriteAllText(validScript, "' stub");

            ShellLinkHelper.Create(validLnk, validTarget, "--silent", tempDir);
            ShellLinkHelper.Create(
                scriptLnk,
                Path.Combine(Environment.SystemDirectory, "wscript.exe"),
                "helper.vbs",
                tempDir);
            ShellLinkHelper.Create(brokenLnk, missingTarget, "--bg", tempDir);

            var scanned = StartupFolderScanner.Scan();
            var validEntry = scanned.FirstOrDefault(e => e.Name == validLnkName);
            var scriptEntry = scanned.FirstOrDefault(e => e.Name == scriptLnkName);
            var brokenEntry = scanned.FirstOrDefault(e => e.Name == brokenLnkName);

            check("valid .lnk shortcut resolves target and is NOT missing",
                validEntry is not null && !StartupIdentity.IsMissingTarget(StartupIdentity.ExpandPath(validEntry.ImagePath)),
                validEntry?.ImagePath ?? "(null)");

            check("wscript .lnk with relative script resolved against WorkingDirectory is NOT missing",
                scriptEntry is not null
                && string.Equals(StartupIdentity.ExpandPath(scriptEntry.ImagePath), validScript, StringComparison.OrdinalIgnoreCase)
                && !StartupIdentity.IsMissingTarget(StartupIdentity.ExpandPath(scriptEntry.ImagePath)),
                scriptEntry?.ImagePath ?? "(null)");

            check("broken .lnk shortcut pointing to missing exe IS missing and deletable",
                brokenEntry is not null
                && StartupIdentity.IsMissingTarget(StartupIdentity.ExpandPath(brokenEntry.ImagePath))
                && brokenEntry.DeleteTarget is StartupFolderDeleteTarget,
                brokenEntry?.ImagePath ?? "(null)");
        }
        finally
        {
            foreach (var f in new[] { validLnk, scriptLnk, brokenLnk })
            {
                try { if (File.Exists(f)) File.Delete(f); } catch { }
            }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static StartupItem Materialize(RawStartupEntry entry)
    {
        var expanded = StartupIdentity.ExpandPath(entry.ImagePath);
        return new StartupItem
        {
            Kind = entry.Kind,
            Key = StartupIdentity.ComputeKey(entry.Kind, entry.Location, entry.Name, expanded),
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

    private static async Task HkcuEndToEndBatchCleanScenarioAsync(string token, CheckFn check)
    {
        var runMissingQuoted = $"JeekCleanMissingRunA_{token}";
        var runMissingEnv = $"JeekCleanMissingRunB_{token}";
        var runOnceMissing = $"JeekCleanMissingRunOnce_{token}";
        var runValid = $"JeekCleanMissingValid_{token}";
        var runUwp = $"JeekCleanMissingUwp_{token}";

        var tempDir = Path.Combine(Path.GetTempPath(), $"Jeek CleanMissing E2E {token}");
        var validExe = Path.Combine(tempDir, "keep-me.exe");
        var missingQuotedExe = $@"C:\JeekCleanMissingE2E_{token}\Missing App\agent.exe";
        var missingEnvCmd = $@"""%LocalAppData%\JeekCleanMissingE2E_{token}\ghost.exe"" --silent";
        var missingRunOnceExe = $@"C:\JeekCleanMissingE2E_{token}\once.exe";

        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(validExe, "keep");

            using (var runKey = Registry.CurrentUser.CreateSubKey(RunPath, writable: true))
            {
                runKey!.SetValue(runMissingQuoted, $"\"{missingQuotedExe}\" --bg", RegistryValueKind.String);
                runKey.SetValue(runMissingEnv, missingEnvCmd, RegistryValueKind.String);
                runKey.SetValue(runValid, $"\"{validExe}\" --ok", RegistryValueKind.String);
                runKey.SetValue(runUwp, @"shell:AppsFolder\Microsoft.WindowsTerminal_8wekyb3d8bbwe!App", RegistryValueKind.String);
            }
            using (var approvedKey = Registry.CurrentUser.CreateSubKey($@"{ApprovedRoot}\Run", writable: true))
            {
                approvedKey!.SetValue(runMissingQuoted, new byte[12], RegistryValueKind.Binary);
                approvedKey.SetValue(runMissingEnv, new byte[12], RegistryValueKind.Binary);
            }
            using (var runOnceKey = Registry.CurrentUser.CreateSubKey(RunOncePath, writable: true))
            {
                runOnceKey!.SetValue(runOnceMissing, missingRunOnceExe, RegistryValueKind.String);
            }

            var probeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                runMissingQuoted, runMissingEnv, runOnceMissing, runValid, runUwp,
            };

            var rawEntries = await Task.Run(() => StartupRegistryScanner.Scan()
                .Where(e => probeNames.Contains(e.Name))
                .ToList());
            var materialized = rawEntries.Select(Materialize).ToList();

            check("E2E scan finds all 5 isolated HKCU test entries",
                materialized.Count == 5, $"found={materialized.Count}");

            var orphanedNames = materialized.Where(i => i.IsOrphaned && i.CanDelete).Select(i => i.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            check("E2E classifies exactly the 3 missing entries as deletable orphans and protects valid + UWP entries",
                orphanedNames.SetEquals([runMissingQuoted, runMissingEnv, runOnceMissing])
                && materialized.Single(i => i.Name == runValid) is { IsOrphaned: false, CanDelete: false }
                && materialized.Single(i => i.Name == runUwp) is { IsOrphaned: false, CanDelete: false },
                string.Join(", ", orphanedNames));

            // Test isolated MainViewModel: filtering, cancel confirmation, then confirm real HKCU batch deletion.
            var confirmDecision = false;
            IReadOnlyList<StartupItem>? confirmedTargets = null;

            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                var vm = new MainViewModel
                {
                    StartupCleanOrphanedConfirmHandler = targets =>
                    {
                        confirmedTargets = targets;
                        return Task.FromResult(confirmDecision);
                    },
                };

                vm.RebuildStartupGroups(materialized);
                vm.UpdateStartupSummary();

                check("VM exposes StartupOrphanedCount=3 and StartupDeletableOrphanedCount=3",
                    vm.StartupOrphanedCount == 3
                    && vm.StartupDeletableOrphanedCount == 3
                    && vm.HasStartupOrphaned
                    && vm.HasStartupDeletableOrphaned
                    && vm.CleanOrphanedStartupItemsCommand.CanExecute(null),
                    $"orphaned={vm.StartupOrphanedCount} deletable={vm.StartupDeletableOrphanedCount}");

                // Filter toggle test: ShowOnlyOrphanedStartupItems
                vm.ShowOnlyOrphanedStartupItems = true;
                var filteredCount = vm.VisibleStartupItems.Count();
                var allFilteredAreOrphaned = vm.VisibleStartupItems.All(i => i.IsOrphaned);
                vm.ShowOnlyOrphanedStartupItems = false;
                check("ShowOnlyOrphanedStartupItems filter narrows list to the 3 missing items only",
                    filteredCount == 3 && allFilteredAreOrphaned && vm.VisibleStartupItems.Count() == 5,
                    $"filtered={filteredCount}");

                // 1) Cancel confirmation: zero items deleted.
                confirmDecision = false;
                var cancelResult = await vm.CleanOrphanedStartupItemsAsync(confirm: true, showResultDialog: false);
                check("cancelling batch clean confirmation leaves all HKCU entries intact",
                    !cancelResult.Confirmed
                    && cancelResult.TotalCount == 3
                    && cancelResult.SucceededCount == 0
                    && confirmedTargets is { Count: 3 }
                    && vm.StartupDeletableOrphanedCount == 3);

                // 2) Confirm batch clean: deletes the 3 missing HKCU entries + StartupApproved, preserves valid & UWP.
                confirmDecision = true;
                var cleanResult = await vm.CleanOrphanedStartupItemsAsync(confirm: true, showResultDialog: false);
                check("confirming batch clean deletes all 3 missing entries with 0 failures",
                    cleanResult.Confirmed
                    && cleanResult.TotalCount == 3
                    && cleanResult.SucceededCount == 3
                    && cleanResult.PendingRebootCount == 0
                    && cleanResult.FailedCount == 0,
                    $"ok={cleanResult.SucceededCount}/{cleanResult.TotalCount} fail={cleanResult.FailedCount}");

                check("after batch clean, VM refreshes list and disables clean button",
                    vm.StartupDeletableOrphanedCount == 0
                    && vm.StartupOrphanedCount == 0
                    && !vm.CleanOrphanedStartupItemsCommand.CanExecute(null)
                    && vm.StartupItems.Count() == 2);
            });

            // Verify real HKCU registry state after batch clean.
            using var runVerify = Registry.CurrentUser.OpenSubKey(RunPath);
            using var approvedVerify = Registry.CurrentUser.OpenSubKey($@"{ApprovedRoot}\Run");
            using var runOnceVerify = Registry.CurrentUser.OpenSubKey(RunOncePath);

            check("HKCU registry confirms missing Run/RunOnce/StartupApproved deleted while valid + UWP survived",
                runVerify?.GetValue(runMissingQuoted) is null
                && runVerify?.GetValue(runMissingEnv) is null
                && approvedVerify?.GetValue(runMissingQuoted) is null
                && approvedVerify?.GetValue(runMissingEnv) is null
                && runOnceVerify?.GetValue(runOnceMissing) is null
                && runVerify?.GetValue(runValid) is not null
                && runVerify?.GetValue(runUwp) is not null);
        }
        finally
        {
            DeleteRegistryValueQuietly(Registry.CurrentUser, RunPath, runMissingQuoted);
            DeleteRegistryValueQuietly(Registry.CurrentUser, RunPath, runMissingEnv);
            DeleteRegistryValueQuietly(Registry.CurrentUser, RunPath, runValid);
            DeleteRegistryValueQuietly(Registry.CurrentUser, RunPath, runUwp);
            DeleteRegistryValueQuietly(Registry.CurrentUser, $@"{ApprovedRoot}\Run", runMissingQuoted);
            DeleteRegistryValueQuietly(Registry.CurrentUser, $@"{ApprovedRoot}\Run", runMissingEnv);
            DeleteRegistryValueQuietly(Registry.CurrentUser, RunOncePath, runOnceMissing);
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task PartialFailureAndRebootSummaryScenarioAsync(CheckFn check)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var okItem = CreateSyntheticOrphan("SynthOk", StartupItemKind.LogonRegistry, @"HKCU\...\Run", @"C:\Missing\ok.exe");
            var rebootItem = CreateSyntheticOrphan("SynthReboot", StartupItemKind.Service, @"HKLM\...\Services\SynthReboot", @"C:\Missing\svc.exe");
            var failItem = CreateSyntheticOrphan("SynthFail", StartupItemKind.ScheduledTask, "Task Scheduler", @"C:\Missing\task.exe");

            var vm = new MainViewModel
            {
                StartupCleanOrphanedConfirmHandler = _ => Task.FromResult(true),
                StartupDeleteHandler = item => item.Name switch
                {
                    "SynthOk" => StartupDeleteResult.Ok(),
                    "SynthReboot" => StartupDeleteResult.MarkedForDelete("Marked for deletion on reboot"),
                    _ => StartupDeleteResult.Fail("Access is denied (Win32=5)"),
                },
            };

            vm.RebuildStartupGroups([okItem, rebootItem, failItem]);
            vm.UpdateStartupSummary();

            var result = await vm.CleanOrphanedStartupItemsAsync(confirm: true, showResultDialog: false);
            check("batch clean accurately summarizes mixed succeeded / pendingReboot / failed outcomes",
                result.Confirmed
                && result.TotalCount == 3
                && result.SucceededCount == 2
                && result.PendingRebootCount == 1
                && result.FailedCount == 1
                && !vm.StartupItems.Contains(okItem)
                && vm.StartupItems.Contains(rebootItem)
                && !string.IsNullOrEmpty(rebootItem.WarningMessage)
                && vm.StartupItems.Contains(failItem)
                && failItem.HasErrorText,
                $"ok={result.SucceededCount} reboot={result.PendingRebootCount} fail={result.FailedCount}");
        });
    }

    private static async Task ConfirmDialogLayoutAndInteractionScenarioAsync(CheckFn check)
    {
        var app = Application.Current;
        var savedTheme = app?.RequestedThemeVariant;
        var savedLanguage = Localizer.Language;

        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                var singleItems = new[]
                {
                    CreateSyntheticOrphan("OldUpdater", StartupItemKind.LogonRegistry,
                        @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
                        @"C:\Program Files\Old Vendor\OldUpdater\updater.exe"),
                };

                var manyItems = Enumerable.Range(1, 7)
                    .Select(i => CreateSyntheticOrphan(
                        $"MissingEntry_{i}",
                        i % 2 == 0 ? StartupItemKind.StartupFolder : StartupItemKind.LogonRegistry,
                        i % 2 == 0
                            ? @"C:\Users\Demo\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup"
                            : @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
                        $@"C:\Program Files\Removed Software {i}\bin\app_{i}.exe"))
                    .ToList();

                var cautionItems = new List<StartupItem>
                {
                    CreateSyntheticOrphan("RegularMissing", StartupItemKind.LogonRegistry,
                        @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
                        @"C:\OldApp\launcher.exe"),
                    CreateSyntheticOrphan("RogueBootDrv", StartupItemKind.Driver,
                        @"HKLM\SYSTEM\CurrentControlSet\Services\RogueBootDrv",
                        @"C:\Windows\System32\drivers\rogue_drv.sys",
                        deleteTarget: new ServiceDeleteTarget(
                            "RogueBootDrv",
                            RequiresHighRiskBootDriverConfirmation: true,
                            BootDriverStartType: 1,
                            LoadOrderGroup: "FSFilter Activity Monitor")),
                };

                var scenarios = new (string Name, IReadOnlyList<StartupItem> Items, bool ExpectScroll, bool ExpectCaution)[]
                {
                    ("single", singleItems, false, false),
                    ("batch_many", manyItems, true, false),
                    ("batch_caution", cautionItems, false, true),
                };

                foreach (var lang in new[] { "zh", "en" })
                {
                    Localizer.Language = lang;
                    foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
                    {
                        if (app is not null)
                            app.RequestedThemeVariant = theme;

                        foreach (var (name, items, expectScroll, expectCaution) in scenarios)
                        {
                            var vm = new StartupCleanOrphanedConfirmViewModel(items);
                            var dialog = new StartupCleanOrphanedConfirmWindow(vm)
                            {
                                ShowActivated = false,
                                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                            };

                            try
                            {
                                dialog.Show();
                                await Dispatcher.UIThread.InvokeAsync(dialog.UpdateLayout, DispatcherPriority.Background);
                                await Dispatcher.UIThread.InvokeAsync(dialog.UpdateLayout, DispatcherPriority.Background);

                                VerifyDialogLayout(dialog, $"{lang}/{theme}/{name}", expectScroll, expectCaution, check);
                            }
                            finally
                            {
                                dialog.Close();
                            }
                        }
                    }
                }

                // Verify Cancel and Confirm button click interactions.
                Localizer.Language = "zh";
                var cancelDialog = new StartupCleanOrphanedConfirmWindow(new StartupCleanOrphanedConfirmViewModel(singleItems))
                {
                    ShowActivated = false,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                };
                var cancelClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                cancelDialog.Closed += (_, _) => cancelClosed.TrySetResult(cancelDialog.Confirmed);
                cancelDialog.Show();
                await Dispatcher.UIThread.InvokeAsync(cancelDialog.UpdateLayout, DispatcherPriority.Background);
                cancelDialog.FindControl<Button>("CancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var cancelResult = await cancelClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                check("clicking CancelButton closes dialog with Confirmed=false", !cancelResult);

                var confirmDialog = new StartupCleanOrphanedConfirmWindow(new StartupCleanOrphanedConfirmViewModel(singleItems))
                {
                    ShowActivated = false,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                };
                var confirmClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                confirmDialog.Closed += (_, _) => confirmClosed.TrySetResult(confirmDialog.Confirmed);
                confirmDialog.Show();
                await Dispatcher.UIThread.InvokeAsync(confirmDialog.UpdateLayout, DispatcherPriority.Background);
                confirmDialog.FindControl<Button>("ConfirmButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var confirmResult = await confirmClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                check("clicking ConfirmButton closes dialog with Confirmed=true", confirmResult);
            }
            finally
            {
                if (app is not null && savedTheme is not null)
                    app.RequestedThemeVariant = savedTheme;
                Localizer.Language = savedLanguage;
            }
        });
    }

    private static void VerifyDialogLayout(
        StartupCleanOrphanedConfirmWindow dialog,
        string scenario,
        bool expectScroll,
        bool expectCaution,
        CheckFn check)
    {
        var vm = dialog.ViewModel;
        var winRect = new Rect(dialog.ClientSize);

        var header = dialog.FindControl<Grid>("DialogHeader")!;
        var title = dialog.FindControl<TextBlock>("DialogTitleText")!;
        var subtitle = dialog.FindControl<TextBlock>("DialogSubtitleText")!;
        var summary = dialog.FindControl<StackPanel>("SummaryMetricsPanel")!;
        var cautionBanner = dialog.FindControl<Border>("CautionBanner")!;
        var itemsCard = dialog.FindControl<Border>("ItemsCard")!;
        var scrollViewer = dialog.FindControl<ScrollViewer>("ItemsScrollViewer")!;
        var footer = dialog.FindControl<Border>("DialogFooter")!;
        var footerHint = dialog.FindControl<Grid>("FooterHintPanel")!;
        var cancelBtn = dialog.FindControl<Button>("CancelButton")!;
        var confirmBtn = dialog.FindControl<Button>("ConfirmButton")!;

        var headerRect = Bounds(header, dialog);
        var itemsRect = Bounds(itemsCard, dialog);
        var footerRect = Bounds(footer, dialog);
        var titleRect = Bounds(title, dialog);
        var subtitleRect = Bounds(subtitle, dialog);
        var summaryRect = Bounds(summary, dialog);
        var cancelRect = Bounds(cancelBtn, dialog);
        var confirmRect = Bounds(confirmBtn, dialog);
        var hintRect = Bounds(footerHint, dialog);

        var boundsOk = winRect.Width is >= 480 and <= 660
            && winRect.Height is >= 180 and <= 602
            && winRect.Inflate(1).Contains(headerRect)
            && winRect.Inflate(1).Contains(itemsRect)
            && winRect.Inflate(1).Contains(footerRect)
            && titleRect.Right <= summaryRect.Left + 0.5
            && subtitleRect.Right <= summaryRect.Left + 0.5
            && footerRect.Top >= itemsRect.Bottom - 0.5
            && hintRect.Right + 4 <= cancelRect.Left
            && cancelRect.Right + 4 <= confirmRect.Left
            && Math.Abs(cancelRect.Center.Y - confirmRect.Center.Y) <= 1.5;

        var rows = itemsCard.GetVisualDescendants().OfType<Border>()
            .Where(b => b.Classes.Contains("confirm-row") && b.IsEffectivelyVisible)
            .ToList();

        var isScrollable = scrollViewer.Extent.Height > scrollViewer.Viewport.Height + 0.5;
        var scrollOk = scrollViewer.Bounds.Height <= 311
            && scrollViewer.Classes.Contains("scrollable") == isScrollable
            && (!expectScroll || isScrollable);

        var cautionOk = cautionBanner.IsVisible == expectCaution
            && vm.HasCautionItems == expectCaution
            && vm.IsConfirmDefault == !expectCaution
            && (!expectCaution || (vm.Rows[0].RequiresCaution && vm.Rows[0].HasNote));

        var scrollbarClear = true;
        if (isScrollable)
        {
            var vBar = scrollViewer.GetVisualDescendants().OfType<ScrollBar>()
                .FirstOrDefault(b => b.IsEffectivelyVisible && b.Orientation == Avalonia.Layout.Orientation.Vertical);
            if (vBar is not null)
            {
                var barRect = Bounds(vBar, dialog);
                foreach (var row in rows)
                {
                    var pill = row.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("kind-pill"));
                    if (pill is not null && Bounds(pill, dialog).Right + 4 > barRect.Left)
                    {
                        scrollbarClear = false;
                        break;
                    }
                }
            }
        }

        check($"dialog layout {scenario}",
            boundsOk && rows.Count == vm.Rows.Count && scrollOk && cautionOk && scrollbarClear,
            $"win={winRect.Width:0}x{winRect.Height:0} rows={rows.Count}/{vm.Rows.Count} scroll={isScrollable} caution={cautionBanner.IsVisible} barClear={scrollbarClear}");
    }

    private static Rect Bounds(Control control, Visual root) =>
        new(control.TranslatePoint(default, root)!.Value, control.Bounds.Size);

    private static StartupItem CreateSyntheticOrphan(
        string name,
        StartupItemKind kind,
        string location,
        string missingPath,
        StartupDeleteTarget? deleteTarget = null) =>
        new()
        {
            Kind = kind,
            Key = $"{kind}|synthetic|{name}",
            Name = name,
            Location = location,
            Command = $"\"{missingPath}\"",
            ImagePath = missingPath,
            IsOrphaned = true,
            DeleteTarget = deleteTarget ?? new RegistryValueDeleteTarget(
                RegistryHive.CurrentUser,
                RegistryView.Registry64,
                RunPath,
                name,
                "Run"),
            CanToggle = kind != StartupItemKind.Driver,
            IsEnabled = true,
        };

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
}
