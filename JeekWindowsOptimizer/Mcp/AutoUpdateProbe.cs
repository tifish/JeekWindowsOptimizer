using System.Diagnostics;
using System.Text;
using JeekTools;
using JeekTools.Update;

namespace JeekWindowsOptimizer.Mcp;

internal static class AutoUpdateProbe
{
    public static async Task<string> RunAsync()
    {
        var results = new List<string>();
        VerifyUpdateSchedule(results);
        VerifyRuntimeLayout(results);
        await VerifySingleInstanceAsync(results).ConfigureAwait(false);
        VerifySelfUpdateApplier(results);
        return "PASS\n" + string.Join('\n', results.Select(r => "  - " + r));
    }

    private static void VerifyUpdateSchedule(List<string> results)
    {
        var firstCheck = DateTime.UtcNow - DateTime.MinValue;
        Require(!MainViewModel.IsAutoUpdateDue(AutoUpdateInterval.Never, firstCheck), "Never must skip the startup check.");
        foreach (var (interval, period) in new[] {
            (AutoUpdateInterval.Every6Hours, TimeSpan.FromHours(6)),
            (AutoUpdateInterval.Daily, TimeSpan.FromDays(1)),
            (AutoUpdateInterval.Weekly, TimeSpan.FromDays(7)),
        })
        {
            Require(MainViewModel.IsAutoUpdateDue(interval, firstCheck), $"{interval} must check at startup.");
            Require(!MainViewModel.IsAutoUpdateDue(interval, period - TimeSpan.FromTicks(1)), $"{interval} checked too early.");
            Require(MainViewModel.IsAutoUpdateDue(interval, period), $"{interval} missed its next check.");
            Require(!MainViewModel.IsAutoUpdateDue(AutoUpdateInterval.Never, period), "Never must skip periodic checks.");
        }
        results.Add("Never skips startup and periodic checks; 6-hour, daily and weekly schedules check at startup and when due");
    }

    private static void VerifyRuntimeLayout(List<string> results)
    {
        var programDir = AppPaths.ProgramDir;
        var runtimeDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        var expectedRuntimeDir = Path.Combine(programDir, "Runtime");

        Require(
            string.Equals(runtimeDir, expectedRuntimeDir, StringComparison.OrdinalIgnoreCase),
            $"Expected RuntimeDir '{expectedRuntimeDir}', got '{runtimeDir}'."
        );
        Require(
            string.Equals(
                Path.GetDirectoryName(Environment.ProcessPath ?? ""),
                programDir,
                StringComparison.OrdinalIgnoreCase),
            $"Expected ExecutablePath inside '{programDir}', got '{Environment.ProcessPath}'."
        );
        Require(File.Exists(Path.Combine(programDir, "JeekWindowsOptimizer.exe")), "JeekWindowsOptimizer.exe missing from ProgramDir.");
        Require(File.Exists(Path.Combine(runtimeDir, "JeekWindowsOptimizer.dll")), "JeekWindowsOptimizer.dll missing from RuntimeDir.");
        Require(File.Exists(Path.Combine(runtimeDir, "JeekWindowsOptimizerMcp.exe")), "JeekWindowsOptimizerMcp.exe missing from RuntimeDir.");
        Require(!File.Exists(Path.Combine(runtimeDir, "JeekWindowsOptimizer.exe")), "Duplicate JeekWindowsOptimizer.exe should not exist in RuntimeDir.");
        Require(!Directory.Exists(Path.Combine(programDir, "Libs")), "Legacy NetBeauty Libs directory should not exist in ProgramDir.");

        var strayRootBinaries = Directory.EnumerateFiles(programDir)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name)
                && !string.Equals(name, "JeekWindowsOptimizer.exe", StringComparison.OrdinalIgnoreCase)
                && (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        Require(
            strayRootBinaries.Length == 0,
            $"Unexpected binary/runtime files in ProgramDir: {string.Join(", ", strayRootBinaries)}"
        );

        results.Add($"nested Runtime layout verified (ProgramDir={programDir}, RuntimeDir={runtimeDir})");
    }

    private static async Task VerifySingleInstanceAsync(List<string> results)
    {
        var primary = App.SingleInstance;
        Require(primary is { IsPrimary: true }, "Current running app must hold the primary AppSingleInstance mutex.");

        // Same directory must be detected as a duplicate and deliver activation via IPC.
        var beforeCount = App.ActivationRequestCount;
        using (var duplicate = AppSingleInstance.Acquire(AppPaths.ProgramDir))
        {
            Require(!duplicate.IsPrimary, "Second acquire for the same app directory must not become primary.");
            Require(duplicate.NotifyPrimaryInstance(2000), "Duplicate NotifyPrimaryInstance() must succeed.");
        }

        await WaitForConditionAsync(
            () => App.ActivationRequestCount > beforeCount,
            TimeSpan.FromSeconds(3),
            "Primary instance did not receive in-process IPC activation signal."
        ).ConfigureAwait(false);
        results.Add($"in-process duplicate detection + IPC activation (count {beforeCount} -> {App.ActivationRequestCount})");

        // Different directory must be independent so parallel worktrees/installs coexist.
        var isolatedDir = Path.Combine(Path.GetTempPath(), $"JwoSingleInstanceProbe_{Guid.NewGuid():N}");
        Directory.CreateDirectory(isolatedDir);
        try
        {
            var isolatedSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var otherPrimary = AppSingleInstance.Acquire(isolatedDir))
            {
                Require(otherPrimary.IsPrimary, "Different app directory must acquire its own primary mutex.");
                otherPrimary.StartActivationListener(() => isolatedSignal.TrySetResult(true));

                using var otherDuplicate = AppSingleInstance.Acquire(isolatedDir);
                Require(!otherDuplicate.IsPrimary, "Second acquire for the isolated directory must not become primary.");
                Require(otherDuplicate.NotifyPrimaryInstance(2000), "Isolated duplicate IPC signal must succeed.");

                var signaled = await Task.WhenAny(isolatedSignal.Task, Task.Delay(3000)).ConfigureAwait(false);
                Require(signaled == isolatedSignal.Task, "Isolated primary listener did not receive activation signal.");
            }

            // Re-acquiring after disposal must succeed cleanly.
            using (var reacquired = AppSingleInstance.Acquire(isolatedDir))
            {
                Require(reacquired.IsPrimary, "Re-acquiring after primary disposal must succeed.");
            }

            results.Add("per-directory isolation + clean mutex release/re-acquire");
        }
        finally
        {
            TryDeleteDirectory(isolatedDir);
        }

        // End-to-end process launch: spawning a second copy of this exe must activate us and exit 0.
        var exePath = Environment.ProcessPath;
        Require(!string.IsNullOrEmpty(exePath) && File.Exists(exePath), "Environment.ProcessPath must point to the running exe.");

        var countBeforeSpawn = App.ActivationRequestCount;
        using var child = Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = AppPaths.ProgramDir,
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Failed to launch duplicate process.");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await child.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { child.Kill(entireProcessTree: true); } catch { }
            throw new InvalidOperationException("Spawned duplicate JeekWindowsOptimizer.exe did not exit within 10s.");
        }

        Require(child.ExitCode == 0, $"Duplicate process exited with code {child.ExitCode}, expected 0.");
        await WaitForConditionAsync(
            () => App.ActivationRequestCount > countBeforeSpawn,
            TimeSpan.FromSeconds(3),
            "Primary instance did not receive activation from spawned duplicate process."
        ).ConfigureAwait(false);
        results.Add($"real duplicate exe exited with code 0 and signaled primary (count {countBeforeSpawn} -> {App.ActivationRequestCount})");
    }

    private static void VerifySelfUpdateApplier(List<string> results)
    {
        Require(!File.Exists(Path.Combine(AppPaths.ProgramDir, "AutoUpdate.ps1")), "Legacy AutoUpdate.ps1 should be removed.");

        var tempRoot = Path.Combine(Path.GetTempPath(), $"JwoAutoUpdateProbe_{Guid.NewGuid():N}");
        var installDir = Path.Combine(tempRoot, "Install");
        var stageDir = Path.Combine(tempRoot, "Stage");
        try
        {
            Directory.CreateDirectory(Path.Combine(installDir, "Runtime"));
            Directory.CreateDirectory(Path.Combine(installDir, "Config"));
            Directory.CreateDirectory(Path.Combine(installDir, "Logs"));
            Directory.CreateDirectory(Path.Combine(installDir, "Tools", "Activator"));
            File.WriteAllText(Path.Combine(installDir, "JeekWindowsOptimizer.exe"), "old-exe");
            File.WriteAllText(Path.Combine(installDir, "Config", "user.json"), "keep-config");
            File.WriteAllText(Path.Combine(installDir, "Logs", "app.log"), "keep-log");
            File.WriteAllText(Path.Combine(installDir, "Tools", "Activator", "Run.cmd"), "keep-activator");

            Directory.CreateDirectory(Path.Combine(stageDir, "Runtime"));
            Directory.CreateDirectory(Path.Combine(stageDir, "Config"));
            Directory.CreateDirectory(Path.Combine(stageDir, "Logs"));
            Directory.CreateDirectory(Path.Combine(stageDir, "Tools", "Activator"));
            Directory.CreateDirectory(Path.Combine(stageDir, "Tools", "NewTool"));
            File.WriteAllText(Path.Combine(stageDir, "JeekWindowsOptimizer.exe"), "new-exe");
            File.WriteAllText(Path.Combine(stageDir, "Runtime", "new.dll"), "new-runtime");
            File.WriteAllText(Path.Combine(stageDir, "Config", "user.json"), "must-not-overwrite");
            File.WriteAllText(Path.Combine(stageDir, "Logs", "app.log"), "must-not-overwrite");
            File.WriteAllText(Path.Combine(stageDir, "Tools", "Activator", "Run.cmd"), "must-not-overwrite");
            File.WriteAllText(Path.Combine(stageDir, "Tools", "NewTool", "tool.txt"), "new-tool");

            var exitCode = SelfUpdateApplier.ApplyUpdate(
                sourceDir: stageDir,
                targetAppDir: installDir,
                waitProcessId: null,
                isPayloadFile: AutoUpdate.IsUpdatePayloadFile,
                targetExeName: "JeekWindowsOptimizer.exe",
                launchUpdatedExe: false);

            Require(exitCode == 0, $"SelfUpdateApplier.ApplyUpdate returned {exitCode}");
            Require(File.ReadAllText(Path.Combine(installDir, "JeekWindowsOptimizer.exe")) == "new-exe", "Updated exe was not copied.");
            Require(File.ReadAllText(Path.Combine(installDir, "Runtime", "new.dll")) == "new-runtime", "Updated Runtime file was not copied.");
            Require(File.ReadAllText(Path.Combine(installDir, "Tools", "NewTool", "tool.txt")) == "new-tool", "New tool folder was not copied.");
            Require(File.ReadAllText(Path.Combine(installDir, "Config", "user.json")) == "keep-config", "Config must be preserved.");
            Require(File.ReadAllText(Path.Combine(installDir, "Logs", "app.log")) == "keep-log", "Logs must be preserved.");
            Require(File.ReadAllText(Path.Combine(installDir, "Tools", "Activator", "Run.cmd")) == "keep-activator", "Tools\\Activator must be preserved.");
            results.Add("SelfUpdateApplier replaced payload files and preserved Config, Logs, and Tools\\Activator");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private static Process StartSleepProcess(string exePath, string workingDirectory)
    {
        return Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = "127.0.0.1 -n 60",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        }) ?? throw new InvalidOperationException($"Failed to start fixture process {exePath}");
    }

    private static async Task WaitForConditionAsync(Func<bool> predicate, TimeSpan timeout, string message)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!predicate())
        {
            if (Environment.TickCount64 >= deadline)
                throw new InvalidOperationException(message);
            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void TryKill(Process? proc)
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
        catch { }
        finally
        {
            proc.Dispose();
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        for (var i = 0; i < 5; i++)
        {
            try
            {
                if (Directory.Exists(path))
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
