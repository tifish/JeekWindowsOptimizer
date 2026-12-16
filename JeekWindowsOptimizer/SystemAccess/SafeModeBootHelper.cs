using System.Diagnostics;
using JeekTools;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
/// Shared helpers for switching Windows boot mode between normal mode and Minimal Safe Mode,
/// and for clearing SafeBoot service allow-list entries before rebooting into Safe Mode.
/// </summary>
internal static class SafeModeBootHelper
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(SafeModeBootHelper));

    public static void RemoveSafeBootServiceKeys(
        RegistryKey localMachineRoot,
        IEnumerable<string> serviceNames
    )
    {
        foreach (var branch in new[] { "Minimal", "Network" })
        {
            var parentPath = $@"SYSTEM\CurrentControlSet\Control\SafeBoot\{branch}";
            try
            {
                using var parent = localMachineRoot.OpenSubKey(parentPath, writable: true);
                if (parent is null)
                    continue;

                foreach (var svc in serviceNames)
                {
                    try
                    {
                        parent.DeleteSubKeyTree(svc, throwOnMissingSubKey: false);
                    }
                    catch (Exception ex)
                    {
                        Log.ZLogWarning(ex, $"Failed to delete SafeBoot key '{parentPath}\\{svc}'.");
                    }
                }
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Failed to open SafeBoot key '{parentPath}' for cleanup.");
            }
        }
    }

    public static bool TrySetBootToSafeMode(out string detail)
    {
        var (exitCode, output) = RunBcdEdit("/set {current} safeboot Minimal");
        detail = output.Trim();
        return exitCode == 0;
    }

    public static bool TrySetBootToNormalMode(out string detail)
    {
        var (exitCode, output) = RunBcdEdit("/deletevalue {current} safeboot");
        detail = output.Trim();
        // Exit code 0 means removed; if safeboot wasn't present, verify via /enum {current}.
        if (exitCode == 0)
            return true;

        var (enumCode, enumOutput) = RunBcdEdit("/enum {current}");
        if (enumCode == 0 && !enumOutput.Contains("safeboot", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static (int ExitCode, string Output) RunBcdEdit(string arguments)
    {
        try
        {
            var bcdEditPath = Path.Join(Environment.SystemDirectory, "bcdedit.exe");
            using var process = Process.Start(
                new ProcessStartInfo(bcdEditPath, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                }
            );
            if (process is null)
                return (-1, "Failed to start bcdedit.exe.");

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch { }
                return (-1, "bcdedit.exe timed out.");
            }

            var combined = (
                stdoutTask.GetAwaiter().GetResult() + "\n" + stderrTask.GetAwaiter().GetResult()
            ).Trim();
            return (process.ExitCode, combined);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}
