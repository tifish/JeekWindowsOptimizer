using System.Diagnostics;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

internal readonly record struct VerifiedProcessCandidate(
    int ProcessId,
    string ProcessName,
    string NormalizedExecutablePath
);

internal readonly record struct ProcessTerminationOutcome(
    int ProcessId,
    string ExecutablePath,
    bool Terminated,
    string? FailureReason = null
);

/// <summary>
/// Strictly path-verified process matcher and terminator.
/// Never matches or terminates by process name alone, and hard-blocks core Windows system
/// executables under System32/SysWOW64 roots to prevent BSOD when malware/EDR impersonates
/// core names such as SMSS.exe or svchost.exe inside another directory (e.g. msres).
/// </summary>
internal static class ProcessPathGuard
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(ProcessPathGuard));

    private static readonly HashSet<string> ProtectedSystemProcessFileNames = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        "smss.exe",
        "csrss.exe",
        "wininit.exe",
        "winlogon.exe",
        "services.exe",
        "lsass.exe",
        "lsaiso.exe",
        "svchost.exe",
        "ntoskrnl.exe",
        "dwm.exe",
        "explorer.exe",
        "fontdrvhost.exe",
        "sihost.exe",
        "taskhostw.exe",
        "conhost.exe",
        "runtimebroker.exe",
        "spoolsv.exe",
        "searchindexer.exe",
        "ctfmon.exe",
        "winresume.exe",
        "dllhost.exe",
        "audiodg.exe",
    };

    public static string NormalizePath(string? rawPath, string? windowsDirectoryOverride = null)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return string.Empty;

        var path = rawPath.Trim().Trim('"').Trim();
        if (path.Length == 0)
            return string.Empty;

        var winDir = string.IsNullOrWhiteSpace(windowsDirectoryOverride)
            ? Environment.GetFolderPath(Environment.SpecialFolder.Windows)
            : windowsDirectoryOverride.Trim().TrimEnd('\\', '/');

        if (path.StartsWith(@"\??\", StringComparison.Ordinal))
            path = path[4..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];

        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            path = Path.Join(winDir, path[@"\SystemRoot\".Length..]);
        else if (path.Equals(@"\SystemRoot", StringComparison.OrdinalIgnoreCase))
            path = winDir;
        else if (
            path.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"SysWOW64\", StringComparison.OrdinalIgnoreCase)
        )
            path = Path.Join(winDir, path);

        if (path.Contains('%'))
        {
            if (!string.IsNullOrWhiteSpace(windowsDirectoryOverride))
            {
                path = path.Replace("%SystemRoot%", winDir, StringComparison.OrdinalIgnoreCase)
                    .Replace("%WinDir%", winDir, StringComparison.OrdinalIgnoreCase);
            }
            path = Environment.ExpandEnvironmentVariables(path);
        }

        path = path.Replace('/', '\\');

        try
        {
            if (Path.IsPathFullyQualified(path))
                path = Path.GetFullPath(path);
        }
        catch
        {
            // Keep normalized string when path contains wildcard characters or unusual syntax.
        }

        if (path.Length > 3)
            path = path.TrimEnd('\\');

        return path;
    }

    /// <summary>
    /// Hard defense-in-depth guard: returns true if <paramref name="normalizedExecutablePath"/>
    /// sits directly inside Windows\System32 or Windows\SysWOW64 and has a core Windows system
    /// executable filename (such as smss.exe or svchost.exe).
    /// </summary>
    public static bool IsProtectedSystemProcessPath(
        string? normalizedExecutablePath,
        string? windowsDirectoryOverride = null
    )
    {
        if (string.IsNullOrWhiteSpace(normalizedExecutablePath))
            return true;

        var path = NormalizePath(normalizedExecutablePath, windowsDirectoryOverride);
        if (string.IsNullOrEmpty(path))
            return true;

        var fileName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(fileName) || !ProtectedSystemProcessFileNames.Contains(fileName))
            return false;

        var parentDir = Path.GetDirectoryName(path)?.TrimEnd('\\');
        if (string.IsNullOrEmpty(parentDir))
            return false;

        if (IsSystemBinaryRoot(parentDir, Environment.GetFolderPath(Environment.SpecialFolder.Windows)))
            return true;

        if (
            !string.IsNullOrWhiteSpace(windowsDirectoryOverride)
            && IsSystemBinaryRoot(parentDir, windowsDirectoryOverride)
        )
            return true;

        return false;
    }

    private static bool IsSystemBinaryRoot(string parentDir, string windowsDir)
    {
        var normalizedWin = NormalizePath(windowsDir);
        if (string.IsNullOrEmpty(normalizedWin))
            return false;

        var system32 = Path.Join(normalizedWin, "System32");
        var sysWow64 = Path.Join(normalizedWin, "SysWOW64");
        return parentDir.Equals(system32, StringComparison.OrdinalIgnoreCase)
            || parentDir.Equals(sysWow64, StringComparison.OrdinalIgnoreCase)
            || parentDir.Equals(normalizedWin, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true only when <paramref name="executablePath"/> resolves strictly inside
    /// <paramref name="directoryPath"/> (with directory boundary check) and is not a protected
    /// Windows system binary path.
    /// </summary>
    public static bool IsExecutableUnderDirectory(
        string? executablePath,
        string directoryPath,
        string? windowsDirectoryOverride = null
    )
    {
        var exe = NormalizePath(executablePath, windowsDirectoryOverride);
        var dir = NormalizePath(directoryPath, windowsDirectoryOverride);
        if (string.IsNullOrEmpty(exe) || string.IsNullOrEmpty(dir))
            return false;

        if (IsProtectedSystemProcessPath(exe, windowsDirectoryOverride))
            return false;

        var prefix = dir.EndsWith('\\') ? dir : dir + "\\";
        return exe.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true only when <paramref name="executablePath"/> resides directly inside
    /// <paramref name="directoryPath"/>, its filename matches <paramref name="fileNamePredicate"/>,
    /// and it is not a protected Windows system binary path.
    /// </summary>
    public static bool IsExecutableInDirectoryMatching(
        string? executablePath,
        string directoryPath,
        Func<string, bool> fileNamePredicate,
        string? windowsDirectoryOverride = null
    )
    {
        var exe = NormalizePath(executablePath, windowsDirectoryOverride);
        var dir = NormalizePath(directoryPath, windowsDirectoryOverride);
        if (string.IsNullOrEmpty(exe) || string.IsNullOrEmpty(dir))
            return false;

        if (IsProtectedSystemProcessPath(exe, windowsDirectoryOverride))
            return false;

        var parentDir = Path.GetDirectoryName(exe)?.TrimEnd('\\');
        if (string.IsNullOrEmpty(parentDir) || !parentDir.Equals(dir, StringComparison.OrdinalIgnoreCase))
            return false;

        var fileName = Path.GetFileName(exe);
        return !string.IsNullOrEmpty(fileName) && fileNamePredicate(fileName);
    }

    /// <summary>
    /// Enumerates live running processes using Win32 <c>QueryFullProcessImageNameW</c>.
    /// Processes whose full image path cannot be queried are skipped; never falls back to ProcessName.
    /// </summary>
    public static List<VerifiedProcessCandidate> EnumerateLiveProcessesWithVerifiedPaths()
    {
        var results = new List<VerifiedProcessCandidate>();
        var currentPid = Environment.ProcessId;
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to enumerate running processes.");
            return results;
        }

        try
        {
            foreach (var proc in processes)
            {
                var pid = proc.Id;
                if (pid <= 4 || pid == currentPid)
                    continue;

                var rawPath = FileLockDetector.TryGetProcessImagePath(pid);
                if (string.IsNullOrWhiteSpace(rawPath))
                    continue;

                var normalized = NormalizePath(rawPath);
                if (string.IsNullOrEmpty(normalized))
                    continue;

                var name = Path.GetFileName(normalized);
                results.Add(new VerifiedProcessCandidate(pid, name, normalized));
            }
        }
        finally
        {
            foreach (var proc in processes)
            {
                try
                {
                    proc.Dispose();
                }
                catch
                {
                    // Ignore process handle disposal errors.
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Terminates a live process after re-verifying its current full executable path via
    /// <c>QueryFullProcessImageNameW</c> to guard against PID reuse and protected system binaries.
    /// </summary>
    public static ProcessTerminationOutcome TerminateVerifiedProcess(
        int pid,
        string expectedNormalizedPath,
        Func<string, bool> fullPathPredicate,
        string? windowsDirectoryOverride = null,
        int waitExitTimeoutMs = 3_000
    )
    {
        if (pid <= 4 || pid == Environment.ProcessId)
            return new ProcessTerminationOutcome(pid, expectedNormalizedPath, false, "RefusedProtectedPid");

        var liveRawPath = FileLockDetector.TryGetProcessImagePath(pid);
        if (string.IsNullOrWhiteSpace(liveRawPath))
        {
            // Process may already have exited; verify existence before reporting failure.
            if (!IsProcessAlive(pid))
                return new ProcessTerminationOutcome(pid, expectedNormalizedPath, true);
            return new ProcessTerminationOutcome(pid, expectedNormalizedPath, false, "UnverifiedImagePath");
        }

        var livePath = NormalizePath(liveRawPath, windowsDirectoryOverride);
        if (
            IsProtectedSystemProcessPath(livePath, windowsDirectoryOverride)
            || !livePath.Equals(expectedNormalizedPath, StringComparison.OrdinalIgnoreCase)
            || !fullPathPredicate(livePath)
        )
        {
            Log.ZLogWarning(
                $"Refused to terminate PID {pid}: live path '{livePath}' failed full-path verification against '{expectedNormalizedPath}'."
            );
            return new ProcessTerminationOutcome(pid, livePath, false, "PathVerificationMismatch");
        }

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited)
                return new ProcessTerminationOutcome(pid, livePath, true);

            proc.Kill(entireProcessTree: false);
            proc.WaitForExit(waitExitTimeoutMs);
            var exited = proc.HasExited;
            return new ProcessTerminationOutcome(
                pid,
                livePath,
                exited,
                exited ? null : "WaitForExitTimeout"
            );
        }
        catch (ArgumentException)
        {
            // Process already exited.
            return new ProcessTerminationOutcome(pid, livePath, true);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to terminate verified process PID {pid} ({livePath}).");
            return new ProcessTerminationOutcome(pid, livePath, false, ex.Message);
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }
}
