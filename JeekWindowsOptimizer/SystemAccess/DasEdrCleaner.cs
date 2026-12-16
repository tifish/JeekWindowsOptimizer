using System.Diagnostics;
using System.IO.Enumeration;
using JeekTools;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZLogger;

namespace JeekWindowsOptimizer;

internal sealed class DasEdrEnvironment
{
    public string WindowsDirectory { get; init; } =
        Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public string ProgramFilesX86Directory { get; init; } =
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

    public string ProgramFilesDirectory { get; init; } =
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

    public RegistryKey? LocalMachineRoot { get; init; }
    public bool IsIsolatedTest { get; init; }

    public Func<bool>? StopWinmgmtOverride { get; init; }
    public Func<string, WindowsService.ServiceDeleteResult>? DeleteServiceOverride { get; init; }

    public RegistryKey EffectiveLocalMachine => LocalMachineRoot ?? Registry.LocalMachine;
}

internal sealed class DasEdrDetectionReport
{
    public List<string> Services { get; } = [];
    public List<string> SafeBootKeys { get; } = [];
    public List<string> FilesAndDirectories { get; } = [];

    public bool HasAnyArtifact =>
        Services.Count > 0 || SafeBootKeys.Count > 0 || FilesAndDirectories.Count > 0;

    public List<string> DescribeAllItems()
    {
        var items = new List<string>();
        foreach (var svc in Services)
            items.Add($"[Service] {svc}");
        foreach (var key in SafeBootKeys)
            items.Add($"[SafeBoot] {key}");
        foreach (var path in FilesAndDirectories)
            items.Add($"[File/Directory] {path}");
        return items;
    }
}

internal sealed class DasEdrCleanupResult
{
    public bool IsSafeMode { get; init; }
    public bool WinmgmtStopAttempted { get; init; }
    public List<string> ExecutionStages { get; } = [];
    public required DasEdrDetectionReport Before { get; init; }
    public required DasEdrDetectionReport Remaining { get; init; }
    public bool RequiresReboot { get; set; }
    public bool IsFullyCleaned => !Remaining.HasAnyArtifact;
}

/// <summary>
/// Detection and Safe-Mode-capable removal engine for MingYu / DAS EDR (DBAppSecurity).
/// Mirrors the Jx3mHelperTray cleanup list and Safe Mode workflow, including stopping Winmgmt
/// in Safe Mode to release locks on <c>Windows\dasec</c>.
/// </summary>
internal static class DasEdrCleaner
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(DasEdrCleaner));

    private const string ServicesSubKey = @"SYSTEM\CurrentControlSet\Services";

    internal static readonly string[] DedicatedServiceNames =
    [
        "DASAgent",
        "dasnfw",
        "AgentService",
    ];

    public static DasEdrDetectionReport Detect(DasEdrEnvironment? env = null)
    {
        env ??= new DasEdrEnvironment();
        var report = new DasEdrDetectionReport();

        DetectServices(env, report);
        DetectSafeBootKeys(env, report);
        DetectFilesAndDirectories(env, report);

        return report;
    }

    public static DasEdrCleanupResult Clean(bool isSafeMode, DasEdrEnvironment? env = null)
    {
        env ??= new DasEdrEnvironment();
        var before = Detect(env);
        var stages = new List<string>();
        var requiresReboot = false;
        var winmgmtStopAttempted = false;

        Log.ZLogInformation(
            $"Starting DAS EDR cleanup (isSafeMode={isSafeMode}, artifactsBefore={before.DescribeAllItems().Count})."
        );

        // Stage 1 (Safe Mode): stop Winmgmt service to release its lock on Windows\dasec.
        if (isSafeMode)
        {
            stages.Add("StopWinmgmt");
            winmgmtStopAttempted = true;
            StopWinmgmt(env);
        }

        // Stage 2: remove any SafeBoot keys for DAS services so they do not start in Safe Mode.
        stages.Add("RemoveSafeBootEntries");
        RemoveSafeBootKeys(env);

        // Stage 3: stop and delete DAS services.
        stages.Add("StopAndDeleteServices");
        if (DeleteServices(env, before.Services))
            requiresReboot = true;

        // Stage 4: delete DAS driver files, ShellExt DLLs, Windows\dasec, and DBAppSecurity folders.
        stages.Add("DeleteFilesAndDirectories");
        DeleteFilesAndDirectories(before.FilesAndDirectories);

        // Stage 5: re-detect to confirm everything was removed or report exact survivors.
        stages.Add("ReDetect");
        var remaining = Detect(env);

        var result = new DasEdrCleanupResult
        {
            IsSafeMode = isSafeMode,
            WinmgmtStopAttempted = winmgmtStopAttempted,
            Before = before,
            Remaining = remaining,
            RequiresReboot = requiresReboot || remaining.Services.Count > 0,
        };
        result.ExecutionStages.AddRange(stages);

        Log.ZLogInformation(
            $"Finished DAS EDR cleanup (isSafeMode={isSafeMode}, fullyCleaned={result.IsFullyCleaned}, remaining={remaining.DescribeAllItems().Count})."
        );
        return result;
    }

    public static void RemoveSafeBootKeys(DasEdrEnvironment? env = null)
    {
        env ??= new DasEdrEnvironment();
        SafeModeBootHelper.RemoveSafeBootServiceKeys(env.EffectiveLocalMachine, DedicatedServiceNames);
    }

    private static void StopWinmgmt(DasEdrEnvironment env)
    {
        try
        {
            if (env.StopWinmgmtOverride is not null)
            {
                env.StopWinmgmtOverride();
                return;
            }

            if (env.IsIsolatedTest)
                return;

            var netPath = Path.Join(Environment.SystemDirectory, "net.exe");
            using var process = Process.Start(
                new ProcessStartInfo(netPath, "stop Winmgmt /y")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
            );
            if (process is null)
            {
                Log.ZLogWarning($"Failed to start net.exe to stop Winmgmt.");
                return;
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch { }
                Log.ZLogWarning($"Timed out waiting for 'net stop Winmgmt /y'.");
                return;
            }

            var output = (
                stdoutTask.GetAwaiter().GetResult() + "\n" + stderrTask.GetAwaiter().GetResult()
            ).Trim();
            Log.ZLogInformation($"'net stop Winmgmt /y' exited with code {process.ExitCode}: {output}");
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to stop Winmgmt service before deleting Windows\\dasec.");
        }
    }

    private static void DetectServices(DasEdrEnvironment env, DasEdrDetectionReport report)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var serviceName in DedicatedServiceNames)
        {
            if (ServiceExists(env, serviceName) && seen.Add(serviceName))
                report.Services.Add(serviceName);
        }
    }

    private static bool ServiceExists(DasEdrEnvironment env, string serviceName)
    {
        try
        {
            if (env.IsIsolatedTest)
            {
                using var key = env.EffectiveLocalMachine.OpenSubKey(
                    $@"{ServicesSubKey}\{serviceName}",
                    writable: false
                );
                return key is not null;
            }

            var service = new WindowsService(serviceName);
            return service.Exists();
        }
        catch
        {
            return false;
        }
    }

    private static void DetectSafeBootKeys(DasEdrEnvironment env, DasEdrDetectionReport report)
    {
        var lm = env.EffectiveLocalMachine;
        foreach (var branch in new[] { "Minimal", "Network" })
        {
            var parentPath = $@"SYSTEM\CurrentControlSet\Control\SafeBoot\{branch}";
            try
            {
                using var parent = lm.OpenSubKey(parentPath, writable: false);
                if (parent is null)
                    continue;

                foreach (var svc in DedicatedServiceNames)
                {
                    using var sub = parent.OpenSubKey(svc, writable: false);
                    if (sub is not null)
                        report.SafeBootKeys.Add($@"HKLM\{parentPath}\{svc}");
                }
            }
            catch
            {
                // Ignore inaccessible SafeBoot subkeys.
            }
        }
    }

    private static void DetectFilesAndDirectories(DasEdrEnvironment env, DasEdrDetectionReport report)
    {
        var winDir = env.WindowsDirectory;
        var driversDir = Path.Join(winDir, "System32", "drivers");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfExists(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            if ((File.Exists(path) || Directory.Exists(path)) && seen.Add(path))
                report.FilesAndDirectories.Add(path);
        }

        AddMatchingFiles(driversDir, "nfw_*.sys", seen, report);
        AddMatchingFiles(driversDir, "sysmon?.sys", seen, report);

        AddIfExists(Path.Join(driversDir, "dasnfw.sys"));
        AddIfExists(Path.Join(winDir, "ShellExt.dll"));
        AddIfExists(Path.Join(winDir, "ShellExt.dll.bak"));
        AddIfExists(Path.Join(winDir, "dasec"));

        if (!string.IsNullOrWhiteSpace(env.ProgramFilesX86Directory))
            AddIfExists(Path.Join(env.ProgramFilesX86Directory, "DBAppSecurity"));

        if (!string.IsNullOrWhiteSpace(env.ProgramFilesDirectory))
            AddIfExists(Path.Join(env.ProgramFilesDirectory, "DBAppSecurity"));
    }

    private static void AddMatchingFiles(
        string directory,
        string searchPattern,
        HashSet<string> seen,
        DasEdrDetectionReport report
    )
    {
        if (!Directory.Exists(directory))
            return;

        try
        {
            foreach (var entry in Directory.EnumerateFiles(directory))
            {
                var fileName = Path.GetFileName(entry);
                if (!FileSystemName.MatchesSimpleExpression(searchPattern, fileName, ignoreCase: true))
                    continue;
                if (seen.Add(entry))
                    report.FilesAndDirectories.Add(entry);
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to enumerate '{directory}' for pattern '{searchPattern}'.");
        }
    }

    private static bool DeleteServices(DasEdrEnvironment env, List<string> services)
    {
        var touchedAny = false;
        foreach (var serviceName in services)
        {
            try
            {
                if (env.DeleteServiceOverride is not null)
                {
                    var res = env.DeleteServiceOverride(serviceName);
                    if (res.Succeeded)
                        touchedAny = true;
                }
                else if (env.IsIsolatedTest)
                {
                    using var parent = env.EffectiveLocalMachine.OpenSubKey(
                        ServicesSubKey,
                        writable: true
                    );
                    parent?.DeleteSubKeyTree(serviceName, throwOnMissingSubKey: false);
                    touchedAny = true;
                }
                else
                {
                    var svc = new WindowsService(serviceName);
                    var res = svc.DeleteDetailed();
                    if (res.Succeeded)
                        touchedAny = true;
                    if (res.IsMarkedForDelete)
                    {
                        Log.ZLogInformation(
                            $"DAS service '{serviceName}' marked for delete on reboot ({res.DescribeTechnical()})."
                        );
                    }
                    else if (!res.IsDeleted)
                    {
                        Log.ZLogWarning(
                            $"Could not delete DAS service '{serviceName}': outcome={res.Outcome}, {res.DescribeTechnical()}."
                        );
                    }
                }
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Error deleting DAS service '{serviceName}'.");
            }
        }

        return touchedAny;
    }

    private static void DeleteFilesAndDirectories(List<string> paths)
    {
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
                TryDeleteDirectory(path);
            else if (File.Exists(path))
                TryDeleteFile(path);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return;

            var attrs = File.GetAttributes(path);
            if ((attrs & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }

            File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to delete DAS file '{path}'.");
        }
    }

    private static void TryDeleteDirectory(string dirPath)
    {
        try
        {
            if (!Directory.Exists(dirPath))
                return;

            ClearAttributesRecursive(dirPath);
            Directory.Delete(dirPath, recursive: true);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to delete DAS directory '{dirPath}'.");
        }
    }

    private static void ClearAttributesRecursive(string dirPath)
    {
        try
        {
            File.SetAttributes(dirPath, FileAttributes.Directory);
        }
        catch { }

        try
        {
            foreach (var file in Directory.EnumerateFiles(dirPath))
            {
                try
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
                catch { }
            }

            foreach (var subDir in Directory.EnumerateDirectories(dirPath))
                ClearAttributesRecursive(subDir);
        }
        catch { }
    }
}
