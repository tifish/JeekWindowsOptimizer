using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekWindowsOptimizer.Views;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>
///     Isolated end-to-end verification probe for pre-migration directory lock detection
///     (NtQuerySystemInformation handle-table prefix scan), process termination &amp; lock release,
///     Restart Manager single-file failure attribution, critical-process safety guards, and
///     <see cref="DirectoryLockWindow" /> rendering/interaction across Light/Dark themes and EN/ZH languages.
///     Uses strictly throwaway temporary directories and controlled child processes; always cleans up.
/// </summary>
internal static class DirectoryLockProbe
{
    private static readonly string[] AllScenarios =
    [
        "file_handle_and_rm",
        "cwd_lock_and_kill",
        "critical_guard",
        "ui_dialog",
    ];

    public static async Task<string> RunAsync(string scenario = "all")
    {
        var normalized = string.IsNullOrWhiteSpace(scenario) ? "all" : scenario.Trim().ToLowerInvariant();
        var targets = normalized == "all" ? AllScenarios : [normalized];

        var lines = new List<string>();
        foreach (var name in targets)
        {
            var result = name switch
            {
                "file_handle_and_rm" => await RunFileHandleAndRestartManagerAsync(),
                "cwd_lock_and_kill" => await RunCwdLockAndKillAsync(),
                "critical_guard" => await RunCriticalGuardAsync(),
                "ui_dialog" => await Dispatcher.UIThread.InvokeAsync(RunUiDialogAsync),
                _ => throw new ArgumentException($"Unknown scenario '{scenario}'. Valid: all | {string.Join(" | ", AllScenarios)}"),
            };
            lines.Add(result);
        }

        return $"ALL PASSED ({lines.Count} scenario(s)):\n" + string.Join("\n", lines);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("DirectoryLockProbe FAILED: " + message);
    }

    // -------------------- 1. File Handle Detection + Restart Manager Attribution + Kill --------------------

    private static async Task<string> RunFileHandleAndRestartManagerAsync()
    {
        var root = Path.Join(Path.GetTempPath(), "JwoLockProbe_File_" + Guid.NewGuid().ToString("N")[..8]);
        var subDir = Path.Join(root, "nested");
        var lockedFile = Path.Join(subDir, "session.dat");
        Process? holder = null;

        try
        {
            Directory.CreateDirectory(subDir);
            File.WriteAllText(lockedFile, "directory-lock-probe-payload");

            // Spawn controlled child process whose CWD is SystemDirectory (NOT inside root),
            // holding an exclusive file handle to nested\session.dat.
            var escapedPath = lockedFile.Replace("'", "''");
            var script =
                $"$fs = [System.IO.File]::Open('{escapedPath}', [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None); " +
                "Write-Output 'LOCKED_READY'; [Console]::Out.Flush(); " +
                "Start-Sleep -Seconds 45; $fs.Dispose()";

            holder = StartPowerShellHolder(script, workingDirectory: Environment.SystemDirectory);
            await WaitForStdoutMarkerAsync(holder, "LOCKED_READY", TimeSpan.FromSeconds(15));

            var holderPid = holder.Id;

            // 1a. Primary handle-table prefix scan on the ancestor directory must detect the child PID.
            var locks = FileLockDetector.DetectDirectoryLocks(root, includeCurrentProcess: false);
            Check(!locks.Any(p => p.ProcessId == Environment.ProcessId),
                "current process must be excluded from DetectDirectoryLocks");

            var matched = locks.FirstOrDefault(p => p.ProcessId == holderPid);
            Check(matched is not null, $"handle-table scan did not detect file-holding child PID {holderPid}");
            Check(matched!.CanTerminate && !matched.IsCritical && matched.Kind == DirectoryLockProcessKind.Normal,
                $"expected normal terminable process, got Kind={matched.Kind} CanTerminate={matched.CanTerminate}");
            Check(matched.TotalLockedHandleCount >= 1
                && matched.SamplePaths.Any(p => p.EndsWith("session.dat", StringComparison.OrdinalIgnoreCase)),
                $"expected session.dat in SamplePaths, got [{string.Join(", ", matched.SamplePaths)}]");
            Check(!string.IsNullOrWhiteSpace(matched.ExecutablePath), "expected ExecutablePath populated");

            // 1b. Restart Manager direct file attribution + error enrichment.
            var rmList = FileLockDetector.QueryRestartManagerForFile(lockedFile, includeCurrentProcess: false);
            Check(rmList.Any(p => p.ProcessId == holderPid),
                $"Restart Manager did not attribute locked file to PID {holderPid}");

            var sharingEx = new IOException("The process cannot access the file because it is being used by another process.")
            {
                HResult = unchecked((int)0x80070020), // ERROR_SHARING_VIOLATION
            };
            var enriched = FileLockDetector.AppendFileLockAttribution("Cannot copy file", lockedFile, sharingEx);
            Check(enriched.Contains(holderPid.ToString(), StringComparison.Ordinal)
                && enriched.Contains(matched.ProcessName, StringComparison.OrdinalIgnoreCase),
                $"AppendFileLockAttribution did not include holder PID/name: '{enriched}'");

            // 1b2. Directory path + UnauthorizedAccessException (Restart Manager blindspot):
            //      must attribute via handle-table prefix scan with process name, PID, and representative locked file.
            var accessDeniedEx = new UnauthorizedAccessException($"Access to the path '\\\\?\\{root}' is denied.")
            {
                HResult = unchecked((int)0x80070005), // ERROR_ACCESS_DENIED
            };
            var dirEnriched = FileLockDetector.AppendFileLockAttribution(accessDeniedEx.Message, root, accessDeniedEx);
            Check(dirEnriched.Contains(holderPid.ToString(), StringComparison.Ordinal)
                && dirEnriched.Contains(matched.ProcessName, StringComparison.OrdinalIgnoreCase)
                && dirEnriched.Contains("session.dat", StringComparison.OrdinalIgnoreCase)
                && !dirEnriched.Contains(@"\\?\", StringComparison.Ordinal),
                $"directory UnauthorizedAccessException attribution missing process/PID/path or extended prefix not stripped: '{dirEnriched}'");

            // 1c. Terminate the locking process and confirm the lock is released and file is writable.
            var termRes = await FileLockDetector.TerminateLockingProcessAsync(matched);
            Check(termRes.Succeeded, $"TerminateLockingProcessAsync failed: {termRes.ErrorMessage}");

            var afterLocks = FileLockDetector.DetectDirectoryLocks(root, includeCurrentProcess: false);
            Check(!afterLocks.Any(p => p.ProcessId == holderPid),
                $"terminated PID {holderPid} still appeared in post-kill rescan");

            // Verify exclusive open succeeds immediately after termination.
            using (var verifyFs = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Check(verifyFs.Length > 0, "file should be exclusively accessible after terminating holder");
            }

            return $"PASS file_handle_and_rm: handle-table prefix scan + RM attribution + terminate PID {holderPid} released lock";
        }
        finally
        {
            KillAndDispose(holder);
            CleanupDirectory(root);
        }
    }

    // -------------------- 2. Working Directory (CWD) Lock Detection + Kill + Directory.Move --------------------

    private static async Task<string> RunCwdLockAndKillAsync()
    {
        var root = Path.Join(Path.GetTempPath(), "JwoLockProbe_Cwd_" + Guid.NewGuid().ToString("N")[..8]);
        var movedRoot = root + "_Moved";
        var workSub = Path.Join(root, "workspace", "deep");
        Process? holder = null;

        try
        {
            Directory.CreateDirectory(workSub);
            File.WriteAllText(Path.Join(workSub, "note.txt"), "cwd-lock-test");

            // Child process has NO open file handles inside root — ONLY its Current Working Directory.
            var script = "Write-Output 'CWD_READY'; [Console]::Out.Flush(); Start-Sleep -Seconds 45";
            holder = StartPowerShellHolder(script, workingDirectory: workSub);
            await WaitForStdoutMarkerAsync(holder, "CWD_READY", TimeSpan.FromSeconds(15));

            var holderPid = holder.Id;

            // Confirm Windows blocks moving the directory while child CWD is inside it,
            // and verify AppendFileLockAttribution attributes the CWD holder (process name, PID, representative path).
            Exception? moveEx = null;
            try
            {
                Directory.Move(FastFileOperations.ToExtendedPath(root), FastFileOperations.ToExtendedPath(movedRoot));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                moveEx = ex;
            }
            Check(moveEx is not null, "expected Directory.Move to be blocked by child CWD lock");

            // Primary handle-table scan must catch the CWD handle on workSub via prefix match against root.
            var locks = FileLockDetector.DetectDirectoryLocks(root, includeCurrentProcess: false);
            var matched = locks.FirstOrDefault(p => p.ProcessId == holderPid);
            Check(matched is not null, $"handle-table scan did not detect CWD-locking child PID {holderPid}");
            Check(matched!.CanTerminate && matched.SamplePaths.Any(p => FileLockDetector.IsPathSameOrDescendant(p, root)),
                $"CWD lock sample paths did not match root '{root}': [{string.Join(", ", matched.SamplePaths)}]");

            var cwdAttributed = FileLockDetector.AppendFileLockAttribution(moveEx!.Message, root, moveEx);
            Check(cwdAttributed.Contains(holderPid.ToString(), StringComparison.Ordinal)
                && cwdAttributed.Contains(matched.ProcessName, StringComparison.OrdinalIgnoreCase)
                && cwdAttributed.Contains("deep", StringComparison.OrdinalIgnoreCase)
                && !cwdAttributed.Contains(@"\\?\", StringComparison.Ordinal),
                $"CWD Directory.Move attribution missing process/PID/path: '{cwdAttributed}'");

            // Terminate child and verify directory can now be moved cleanly.
            var termRes = await FileLockDetector.TerminateLockingProcessAsync(matched);
            Check(termRes.Succeeded, $"failed to terminate CWD holder: {termRes.ErrorMessage}");

            var afterLocks = FileLockDetector.DetectDirectoryLocks(root, includeCurrentProcess: false);
            Check(afterLocks.Count == 0, $"expected 0 locks after killing CWD holder, got {afterLocks.Count}");

            Directory.Move(root, movedRoot);
            Check(Directory.Exists(movedRoot) && !Directory.Exists(root),
                "Directory.Move should succeed after CWD holder is terminated");

            return $"PASS cwd_lock_and_kill: detected CWD lock PID {holderPid}, terminated, and moved directory cleanly";
        }
        finally
        {
            KillAndDispose(holder);
            CleanupDirectory(root);
            CleanupDirectory(movedRoot);
        }
    }

    // -------------------- 3. Critical & Protected Process Safety Guard --------------------

    private static async Task<string> RunCriticalGuardAsync()
    {
        var syntheticBlocked = new[]
        {
            new DirectoryLockProcess(
                4, "System", "System", null, [], [@"C:\Sample"], 1,
                IsCritical: true, IsProtected: true, IsExplorer: false,
                CanTerminate: false, CannotTerminateReasonKey: "DirectoryLockReasonCritical",
                Kind: DirectoryLockProcessKind.CriticalSystem, DetectionSource: "Synthetic"),
            new DirectoryLockProcess(
                680, "lsass", "Local Security Authority Process", @"C:\Windows\System32\lsass.exe", [], [@"C:\Sample\a"], 1,
                IsCritical: true, IsProtected: true, IsExplorer: false,
                CanTerminate: false, CannotTerminateReasonKey: "DirectoryLockReasonCritical",
                Kind: DirectoryLockProcessKind.CriticalSystem, DetectionSource: "Synthetic"),
            new DirectoryLockProcess(
                Environment.ProcessId, "JeekWindowsOptimizer", "JeekWindowsOptimizer", Environment.ProcessPath, [], [@"C:\Sample\b"], 1,
                IsCritical: false, IsProtected: true, IsExplorer: false,
                CanTerminate: false, CannotTerminateReasonKey: "DirectoryLockReasonCurrentProcess",
                Kind: DirectoryLockProcessKind.ProtectedProcess, DetectionSource: "Synthetic"),
            // Even if someone forces CanTerminate=true on PID 4 or self PID, backend must still refuse.
            new DirectoryLockProcess(
                4, "System", "System", null, [], [@"C:\Sample"], 1,
                IsCritical: false, IsProtected: false, IsExplorer: false,
                CanTerminate: true, CannotTerminateReasonKey: null,
                Kind: DirectoryLockProcessKind.Normal, DetectionSource: "Synthetic"),
            new DirectoryLockProcess(
                Environment.ProcessId, "JeekWindowsOptimizer", "JeekWindowsOptimizer", Environment.ProcessPath, [], [@"C:\Sample"], 1,
                IsCritical: false, IsProtected: false, IsExplorer: false,
                CanTerminate: true, CannotTerminateReasonKey: null,
                Kind: DirectoryLockProcessKind.Normal, DetectionSource: "Synthetic"),
        };

        foreach (var proc in syntheticBlocked)
        {
            var res = await FileLockDetector.TerminateLockingProcessAsync(proc);
            Check(!res.Succeeded && !string.IsNullOrWhiteSpace(res.ErrorMessage),
                $"TerminateLockingProcessAsync must refuse {proc.ProcessName} (PID {proc.ProcessId})");
        }

        return $"PASS critical_guard: refused all {syntheticBlocked.Length} critical/protected/self termination attempts";
    }

    // -------------------- 4. UI Dialog Rendering & Interaction (Light/Dark x EN/ZH) --------------------

    private static async Task<string> RunUiDialogAsync()
    {
        var app = Application.Current;
        var savedTheme = app?.RequestedThemeVariant;
        var savedLanguage = Localizer.Language;
        var combos = new (string Lang, ThemeVariant Theme)[]
        {
            ("en", ThemeVariant.Light),
            ("en", ThemeVariant.Dark),
            ("zh", ThemeVariant.Light),
            ("zh", ThemeVariant.Dark),
        };

        try
        {
            foreach (var (lang, theme) in combos)
            {
                Localizer.Language = lang;
                if (app is not null)
                    app.RequestedThemeVariant = theme;

                var scenarioTag = $"{lang}/{theme}";
                await VerifyUiDialogScenarioAsync(scenarioTag);
            }

            return $"PASS ui_dialog: verified layout, badges, disabled critical buttons, end/batch-end/rescan, and cleared highlight across {combos.Length} theme×language combinations";
        }
        finally
        {
            if (app is not null && savedTheme is not null)
                app.RequestedThemeVariant = savedTheme;
            Localizer.Language = savedLanguage;
        }
    }

    private static async Task VerifyUiDialogScenarioAsync(string scenarioTag)
    {
        var liveList = new List<DirectoryLockProcess>
        {
            new(
                12345, "Code", "Visual Studio Code", @"C:\Program Files\Microsoft VS Code\Code.exe",
                [], [@"C:\Users\Demo\Documents\project\index.ts", @"C:\Users\Demo\Documents\project\package.json"], 7,
                IsCritical: false, IsProtected: false, IsExplorer: false, CanTerminate: true,
                CannotTerminateReasonKey: null, DirectoryLockProcessKind.Normal, "HandleTable"
            ),
            new(
                23456, "MyWorkerSvc", "Demo Background Worker", @"C:\Program Files\Demo\MyWorkerSvc.exe",
                [new DirectoryLockServiceInfo("DemoWorkerSvc", "Demo Background Worker", AcceptsStop: true, IsSharedProcess: false)],
                [@"C:\Users\Demo\Documents\cache\state.db"], 2,
                IsCritical: false, IsProtected: false, IsExplorer: false, CanTerminate: true,
                CannotTerminateReasonKey: null, DirectoryLockProcessKind.StoppableService, "HandleTable"
            ),
            new(
                34567, "explorer", "Windows Explorer", @"C:\Windows\explorer.exe",
                [], [@"C:\Users\Demo\Documents"], 1,
                IsCritical: false, IsProtected: false, IsExplorer: true, CanTerminate: true,
                CannotTerminateReasonKey: null, DirectoryLockProcessKind.Explorer, "HandleTable"
            ),
            new(
                680, "lsass", "Local Security Authority Process", @"C:\Windows\System32\lsass.exe",
                [], [@"C:\Users\Demo\Documents\vault.dat"], 1,
                IsCritical: true, IsProtected: true, IsExplorer: false, CanTerminate: false,
                CannotTerminateReasonKey: "DirectoryLockReasonCritical", DirectoryLockProcessKind.CriticalSystem, "HandleTable"
            ),
            new(
                4096, "MsMpEng", "Antimalware Service Executable", @"C:\ProgramData\Microsoft\Windows Defender\Platform\MsMpEng.exe",
                [], [@"C:\Users\Demo\Documents\archive.zip"], 1,
                IsCritical: false, IsProtected: true, IsExplorer: false, CanTerminate: false,
                CannotTerminateReasonKey: "DirectoryLockReasonProtected", DirectoryLockProcessKind.ProtectedProcess, "HandleTable"
            ),
        };

        var vm = new DirectoryLockViewModel(
            [@"C:\Users\Demo\Documents"],
            liveList,
            _ => Task.FromResult<IReadOnlyList<DirectoryLockProcess>>(liveList.ToList()),
            (proc, _) =>
            {
                liveList.RemoveAll(p => p.ProcessId == proc.ProcessId);
                return Task.FromResult(new ProcessTerminationResult(
                    Succeeded: true,
                    ExplorerRestarted: proc.IsExplorer,
                    ServiceStopped: proc.Kind == DirectoryLockProcessKind.StoppableService
                ));
            }
        );

        var dialog = new DirectoryLockWindow(vm)
        {
            ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
        };

        try
        {
            dialog.Show();
            await PumpLayoutAsync(dialog);

            // Initial state: 5 locks, 3 terminable, 2 blocked (critical + protected).
            VerifyDialogGeometry(dialog, $"{scenarioTag}:initial");
            Check(vm.BlockingCount == 5 && vm.TerminableCount == 3 && !vm.IsAllCleared,
                $"{scenarioTag}: expected 5 total / 3 terminable initially");

            var endAllBtn = dialog.FindControl<Button>("EndAllSafeButton")!;
            var continueBtn = dialog.FindControl<Button>("ContinueButton")!;
            var rescanBtn = dialog.FindControl<Button>("RescanButton")!;
            var cancelBtn = dialog.FindControl<Button>("CancelButton")!;

            Check(endAllBtn.IsVisible && endAllBtn.IsEffectivelyEnabled,
                $"{scenarioTag}: EndAllSafeButton should be visible and enabled");
            Check(!continueBtn.Classes.Contains("cleared"),
                $"{scenarioTag}: ContinueButton must not have cleared highlight while locks remain");
            CheckButtonLabel(endAllBtn, $"{scenarioTag}:initial");
            CheckButtonLabel(rescanBtn, $"{scenarioTag}:initial");
            CheckButtonLabel(cancelBtn, $"{scenarioTag}:initial");
            CheckButtonLabel(continueBtn, $"{scenarioTag}:initial");

            // Verify critical/protected row buttons are disabled and safe row buttons are enabled.
            var rowButtons = dialog.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("row-end-btn") && b.IsEffectivelyVisible)
                .ToList();
            Check(rowButtons.Count == 5, $"{scenarioTag}: expected 5 row action buttons, found {rowButtons.Count}");
            Check(rowButtons.Count(b => b.IsEnabled) == 3 && rowButtons.Count(b => !b.IsEnabled) == 2,
                $"{scenarioTag}: expected 3 enabled and 2 disabled row buttons");

            // Single-row end (VS Code)
            await vm.EndSingleProcessAsync(vm.Rows[0]);
            await PumpLayoutAsync(dialog);
            Check(vm.BlockingCount == 4 && vm.TerminableCount == 2 && vm.HasFeedback && vm.IsFeedbackSuccess,
                $"{scenarioTag}: single process end did not refresh list/feedback");

            // Batch end all remaining safe processes (Service + Explorer)
            await vm.EndAllSafeAsync();
            await PumpLayoutAsync(dialog);
            Check(vm.BlockingCount == 2 && vm.TerminableCount == 0 && !endAllBtn.IsVisible,
                $"{scenarioTag}: EndAllSafe should clear safe processes and hide batch button");

            // Simulate remaining locks manually closed, then Rescan -> All cleared state!
            liveList.Clear();
            await vm.RescanAsync();
            await PumpLayoutAsync(dialog);

            VerifyDialogGeometry(dialog, $"{scenarioTag}:cleared");
            Check(vm.IsAllCleared && vm.BlockingCount == 0,
                $"{scenarioTag}: expected IsAllCleared=true after rescan");
            Check(continueBtn.Classes.Contains("cleared"),
                $"{scenarioTag}: ContinueButton must have .cleared primary highlight once all locks are gone");
            Check(dialog.FindControl<StackPanel>("ClearedEmptyState")!.IsVisible,
                $"{scenarioTag}: ClearedEmptyState should be visible when cleared");
            CheckButtonLabel(continueBtn, $"{scenarioTag}:cleared");
        }
        finally
        {
            dialog.Close();
        }
    }

    private static async Task PumpLayoutAsync(Window window)
    {
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
    }

    private static Rect Bounds(Control control, Visual root) =>
        new(control.TranslatePoint(default, root)!.Value, control.Bounds.Size);

    private static void CheckButtonLabel(Button button, string scenario)
    {
        var text = button.GetVisualDescendants().OfType<TextBlock>().Single(t => t.IsEffectivelyVisible);
        var label = Bounds(text, button);
        var box = new Rect(button.Bounds.Size);
        Check(Math.Abs(label.Center.X - box.Center.X) <= 1.5
            && Math.Abs(label.Center.Y - box.Center.Y) <= 1.5
            && box.Inflate(0.8).Contains(label)
            && text.TextLayout.Width <= label.Width + 1.5
            && text.TextLayout.Height <= label.Height + 1.5
            && !text.TextLayout.TextLines.Any(l => l.HasCollapsed || l.HasOverflowed),
            $"{scenario}: button '{button.Name}' clipped/misaligned label={label} box={box}");
    }

    private static void VerifyDialogGeometry(DirectoryLockWindow dialog, string scenario)
    {
        LocalizationProbe.CheckVisibleText(dialog, scenario);
        var winRect = new Rect(dialog.ClientSize);
        Check(winRect.Width is >= 540 and <= 720 && winRect.Height is >= 220 and <= 665,
            $"{scenario}: unexpected client size {winRect}");

        var header = dialog.FindControl<Grid>("DialogHeader")!;
        var targetCard = dialog.FindControl<Border>("TargetDirsCard")!;
        var processesCard = dialog.FindControl<Border>("ProcessesCard")!;
        var footer = dialog.FindControl<Border>("DialogFooter")!;

        var headerRect = Bounds(header, dialog);
        var targetRect = Bounds(targetCard, dialog);
        var procRect = Bounds(processesCard, dialog);
        var footerRect = Bounds(footer, dialog);

        Check(winRect.Inflate(1).Contains(headerRect)
            && winRect.Inflate(1).Contains(targetRect)
            && winRect.Inflate(1).Contains(procRect)
            && winRect.Inflate(1).Contains(footerRect),
            $"{scenario}: sections outside window bounds win={winRect} header={headerRect} target={targetRect} proc={procRect} footer={footerRect}");

        Check(targetRect.Top >= headerRect.Bottom - 0.5
            && procRect.Top >= targetRect.Bottom - 0.5
            && footerRect.Top >= procRect.Bottom - 0.5,
            $"{scenario}: vertical section overlap header={headerRect} target={targetRect} proc={procRect} footer={footerRect}");

        var title = dialog.FindControl<TextBlock>("DialogTitleText")!;
        var summary = dialog.FindControl<StackPanel>("SummaryMetricsPanel")!;
        Check(Bounds(title, dialog).Right <= Bounds(summary, dialog).Left + 0.5,
            $"{scenario}: title overlaps summary metrics");
    }

    // -------------------- Process & Cleanup Helpers --------------------

    internal static Process StartPowerShellHolder(string script, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -Command \"{script.Replace("\"", "\\\"")}\"",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        return Process.Start(psi) ?? throw new InvalidOperationException("Failed to start powershell.exe holder process.");
    }

    internal static async Task WaitForStdoutMarkerAsync(Process process, string marker, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!cts.IsCancellationRequested)
        {
            var line = await process.StandardOutput.ReadLineAsync(cts.Token);
            if (line is null)
            {
                var err = await process.StandardError.ReadToEndAsync(CancellationToken.None);
                throw new InvalidOperationException($"Holder process exited before '{marker}'. stderr={err}");
            }
            if (line.Contains(marker, StringComparison.Ordinal))
                return;
        }
        throw new TimeoutException($"Timed out waiting for holder marker '{marker}'.");
    }

    internal static void KillAndDispose(Process? proc)
    {
        if (proc is null)
            return;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
            }
        }
        catch
        {
            // Best effort.
        }
        finally
        {
            proc.Dispose();
        }
    }

    private static void CleanupDirectory(string path)
    {
        if (!Directory.Exists(path))
            return;
        for (var i = 0; i < 5; i++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch
            {
                Thread.Sleep(150);
            }
        }
    }
}
