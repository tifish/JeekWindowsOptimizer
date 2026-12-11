using System.Text;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>
///     Runs <see cref="UserFolderRelocationItem.RedirectToAsync" /> against a throwaway
///     per-user known folder registered under a random id, never the user's own folders:
///     the shell redirect, the manual fallback, a locked file, and cancellation.
/// </summary>
internal static class UserFolderRedirectProbe
{
    private static readonly string[] AllScenarios = ["shell", "fallback", "locked", "cancel"];

    internal static async Task<string> RunAsync(string scenario, string? targetRoot)
    {
        var scenarios = scenario.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? AllScenarios
            : [scenario.ToLowerInvariant()];
        var report = new StringBuilder();
        var failed = false;

        foreach (var name in scenarios)
        {
            string result;
            try
            {
                result = await RunScenarioAsync(name, targetRoot ?? Path.GetTempPath());
            }
            catch (Exception ex)
            {
                result = $"FAIL: {ex.Message}";
            }

            failed |= !result.StartsWith("PASS", StringComparison.Ordinal);
            report.AppendLine($"[{name}] {result}");
        }

        report.Insert(0, failed ? "SOME SCENARIOS FAILED\n" : "ALL PASSED\n");
        return report.ToString();
    }

    private static async Task<string> RunScenarioAsync(string scenario, string targetRoot)
    {
        if (!AllScenarios.Contains(scenario))
            throw new ArgumentException($"Unknown scenario '{scenario}'. Use: all | {string.Join(" | ", AllScenarios)}.");

        var id = Guid.NewGuid();
        var relative = $"JwoKfProbe-{scenario}-{id:N}"[..32];
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var source = Path.Join(profile, relative);
        var target = Path.Join(targetRoot, relative + "-target");
        var linkTarget = Path.Join(Path.GetTempPath(), relative + "-link");
        FileStream? lockedFile = null;

        try
        {
            var hr = KnownFolders.RegisterSandboxFolder(id, relative, relative);
            Require(hr == 0, $"RegisterFolder failed: {KnownFolders.DescribeHResult(hr)}");

            Populate(source, linkTarget);
            var item = new UserFolderRelocationItem(id, relative, "ProbeName", "ProbeDescription");
            await item.RefreshAsync();
            Require(KnownFolders.PathsEqual(item.CurrentLocation, source), $"Sandbox resolves to '{item.CurrentLocation}', expected '{source}'.");

            switch (scenario)
            {
                case "shell":
                {
                    var (ok, error) = await item.RedirectToAsync(target);
                    Require(ok, $"Redirect failed: {error}");
                    RequireMoved(id, source, target);
                    Require(File.GetAttributes(Path.Join(target, "desktop.ini")).HasFlag(FileAttributes.Hidden | FileAttributes.System),
                        "desktop.ini lost its hidden/system attributes.");
                    Require(File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly),
                        "Target folder lost the read-only (customized) attribute.");
                    Require(File.GetAttributes(Path.Join(target, "readonly.txt")).HasFlag(FileAttributes.ReadOnly),
                        "Read-only file lost its attribute.");
                    Require(!Directory.Exists(Path.Join(target, "Link")), "A reparse point was copied.");
                    Require(File.Exists(Path.Join(linkTarget, "outside.txt")), "The link's target was touched.");
                    return "PASS: fast parallel copy + metadata-only shell redirect moved files, kept attributes, skipped link, switched path and cleaned source.";
                }
                case "fallback":
                {
                    item.SimulateShellRedirectFailure = true;
                    var (ok, error) = await item.RedirectToAsync(target);
                    Require(ok, $"Fallback failed: {error}");
                    RequireMoved(id, source, target);
                    Require(File.GetAttributes(Path.Join(target, "desktop.ini")).HasFlag(FileAttributes.Hidden | FileAttributes.System),
                        "desktop.ini lost its hidden/system attributes.");
                    Require(File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly),
                        "Target folder lost the read-only (customized) attribute.");
                    Require(File.GetAttributes(Path.Join(target, "readonly.txt")).HasFlag(FileAttributes.ReadOnly),
                        "Read-only file lost its attribute.");
                    Require(!Directory.Exists(Path.Join(target, "Link")), "A reparse point was copied.");
                    Require(File.Exists(Path.Join(linkTarget, "outside.txt")), "The link's target was touched.");
                    return "PASS: fast parallel copy + SHSetKnownFolderPath fallback copied, kept attributes, skipped the link, switched the path and cleaned the source.";
                }
                case "locked":
                {
                    lockedFile = new FileStream(Path.Join(source, "sub", "b.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    var (ok, error) = await item.RedirectToAsync(target);
                    lockedFile.Dispose();
                    lockedFile = null;
                    Require(!ok, "Redirect succeeded with a locked file.");
                    RequireUnmoved(id, source, target);
                    error ??= "";
                    Require(error.Contains("b.txt", StringComparison.OrdinalIgnoreCase), $"Error does not name the locked file: {error}");
                    Require(error.Contains("0x8007", StringComparison.OrdinalIgnoreCase), $"Error lacks the Win32 HRESULT: {error}");
                    Require(error.Contains(source, StringComparison.OrdinalIgnoreCase) && error.Contains(target, StringComparison.OrdinalIgnoreCase),
                        $"Error lacks the source/target paths: {error}");
                    var logFile = JeekTools.LogManager.CurrentRollingLogFile;
                    Require(logFile.Length > 0 && error.Contains(logFile, StringComparison.OrdinalIgnoreCase), $"Error lacks the log file path: {error}");
                    await Task.Delay(1500); // ZLogger writes asynchronously.
                    string log;
                    using (var reader = new StreamReader(new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
                        log = await reader.ReadToEndAsync();
                    foreach (var marker in new[] { $"User folder move starting: ProbeName id={id:B}", "Manual move failed at stage=copy", "User folder move failed: ProbeName" })
                        Require(log.Contains(marker, StringComparison.Ordinal), $"Log lacks \"{marker}\".");
                    return $"PASS: failed cleanly, source intact, details in the message and the log. error=\n{error}";
                }
                case "cancel":
                {
                    item.SimulateShellRedirectFailure = true;
                    using var cancellation = new CancellationTokenSource();
                    cancellation.Cancel();
                    var (ok, error) = await item.RedirectToAsync(target, cancellation.Token);
                    Require(!ok, "Cancelled move succeeded.");
                    RequireUnmoved(id, source, target);
                    Require(!Directory.Exists(target), "Cancelled move left the target folder behind.");
                    return $"PASS: cancelled before the switch, rolled back. error={error}";
                }
            }

            throw new InvalidOperationException("Unreachable.");
        }
        finally
        {
            lockedFile?.Dispose();
            KnownFolders.UnregisterSandboxFolder(id);
            foreach (var directory in new[] { source, target, linkTarget })
                DeleteTree(directory);
        }
    }

    private static void Populate(string source, string linkTarget)
    {
        Directory.CreateDirectory(Path.Join(source, "sub", "deeper"));
        File.WriteAllText(Path.Join(source, "a.txt"), "a");
        File.WriteAllText(Path.Join(source, "sub", "b.txt"), "b");
        File.WriteAllText(Path.Join(source, "sub", "deeper", "c.txt"), new string('c', 100_000));

        var readOnly = Path.Join(source, "readonly.txt");
        File.WriteAllText(readOnly, "r");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);

        var desktopIni = Path.Join(source, "desktop.ini");
        File.WriteAllText(desktopIni, "[.ShellClassInfo]\r\nIconResource=%SystemRoot%\\system32\\imageres.dll,-112\r\n", Encoding.Unicode);
        File.SetAttributes(desktopIni, FileAttributes.Hidden | FileAttributes.System);
        File.SetAttributes(source, File.GetAttributes(source) | FileAttributes.ReadOnly);

        Directory.CreateDirectory(linkTarget);
        File.WriteAllText(Path.Join(linkTarget, "outside.txt"), "outside");
        Directory.CreateSymbolicLink(Path.Join(source, "Link"), linkTarget);
    }

    private static void RequireMoved(Guid id, string source, string target)
    {
        Require(KnownFolders.PathsEqual(KnownFolders.GetPath(id) ?? "", target), $"Known folder now resolves to '{KnownFolders.GetPath(id)}'.");
        foreach (var file in new[] { "a.txt", @"sub\b.txt", @"sub\deeper\c.txt", "readonly.txt", "desktop.ini" })
        {
            Require(File.Exists(Path.Join(target, file)), $"Target is missing {file}.");
            Require(!File.Exists(Path.Join(source, file)), $"Source still has {file}.");
        }
        Require(new FileInfo(Path.Join(target, @"sub\deeper\c.txt")).Length == 100_000, "c.txt has the wrong size.");
    }

    private static void RequireUnmoved(Guid id, string source, string target)
    {
        Require(KnownFolders.PathsEqual(KnownFolders.GetPath(id) ?? "", source), $"Known folder now resolves to '{KnownFolders.GetPath(id)}'.");
        foreach (var file in new[] { "a.txt", @"sub\b.txt", @"sub\deeper\c.txt", "readonly.txt", "desktop.ini" })
            Require(File.Exists(Path.Join(source, file)), $"Source lost {file}.");
        Require(!Directory.Exists(target) || !Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Any(),
            "Files were left in the target.");
    }

    private static void DeleteTree(string path)
    {
        try
        {
            if (!Directory.Exists(path))
                return;
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, RecurseSubdirectories = true };
            foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", options))
                File.SetAttributes(entry, Directory.Exists(entry) ? FileAttributes.Directory : FileAttributes.Normal);
            File.SetAttributes(path, FileAttributes.Directory);
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Probe leftovers only.
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
