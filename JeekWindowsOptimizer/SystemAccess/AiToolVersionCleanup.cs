using System.Text.RegularExpressions;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
///     Discovers, measures, and cleans historical versions and updater leftovers for AI CLI
///     and developer tools on the system drive. Multi-version entries always keep the active
///     or latest single version, never follow reparse points, and skip in-use files silently.
/// </summary>
internal sealed partial class AiToolVersionCleanup
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(AiToolVersionCleanup));
    internal static readonly string[] Kinds =
    [
        "CodexStandalone",
        "CodexSandboxRunner",
        "ClaudeCodeVersions",
        "GrokCli",
        "AntigravityCli",
        "T3Code",
    ];

    private static readonly EnumerationOptions TopLevelNonReparseOptions =
        new()
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };

    private const string CodexRunnerPrefix = "codex-command-runner-";
    private const string AgyBackupPrefix = "agy.exe.old.";

    internal string UserProfile { get; }
    internal string LocalAppData { get; }

    internal AiToolVersionCleanup()
        : this(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        )
    { }

    internal AiToolVersionCleanup(string userProfile, string localAppData)
    {
        UserProfile = userProfile;
        LocalAppData = localAppData;
    }

    internal readonly record struct GrokRuntimeTarget(
        string DirectoryPath,
        string? LockFilePath,
        IReadOnlyList<string> MetadataFiles
    );

    internal readonly record struct CleanupPlan(
        IReadOnlyList<string> Directories,
        IReadOnlyList<string> Files,
        IReadOnlyList<GrokRuntimeTarget> GrokRuntimes,
        IReadOnlyList<string> DisplayPaths
    );

    internal CleanupPlan Plan(string kind) => kind switch
    {
        "CodexStandalone" => PlanCodexStandalone(),
        "CodexSandboxRunner" => PlanCodexSandboxRunner(),
        "ClaudeCodeVersions" => PlanClaudeCodeVersions(),
        "GrokCli" => PlanGrokCli(),
        "AntigravityCli" => PlanAntigravityCli(),
        "T3Code" => PlanT3Code(),
        _ => throw new ArgumentException("Unknown AI tool cleanup kind: " + kind, nameof(kind)),
    };

    internal long Measure(string kind, CancellationToken cancellationToken, out IReadOnlyList<string> displayPaths)
    {
        var plan = Plan(kind);
        displayPaths = plan.DisplayPaths;

        long total = 0;
        foreach (var dir in plan.Directories)
        {
            PauseGate.WaitCurrentIfPaused(cancellationToken);
            total = checked(total + FileSystemCleaner.GetDirectorySize(dir, cancellationToken));
        }

        foreach (var file in plan.Files)
        {
            PauseGate.WaitCurrentIfPaused(cancellationToken);
            var size = FileSystemCleaner.GetFileSize(file);
            total = checked(total + size);
            if (size > 0)
                CleanupProgress.ReportMeasuredFile(size);
        }

        foreach (var runtime in plan.GrokRuntimes)
        {
            PauseGate.WaitCurrentIfPaused(cancellationToken);
            total = checked(total + FileSystemCleaner.GetDirectorySize(runtime.DirectoryPath, cancellationToken));
            if (runtime.LockFilePath is { } lockFile)
            {
                var size = FileSystemCleaner.GetFileSize(lockFile);
                total = checked(total + size);
                if (size > 0)
                    CleanupProgress.ReportMeasuredFile(size);
            }
            foreach (var metadata in runtime.MetadataFiles)
            {
                var size = FileSystemCleaner.GetFileSize(metadata);
                total = checked(total + size);
                if (size > 0)
                    CleanupProgress.ReportMeasuredFile(size);
            }
        }

        return total;
    }

    internal int Clean(string kind, CancellationToken cancellationToken)
    {
        var plan = Plan(kind);
        var skipped = 0;

        foreach (var dir in plan.Directories)
        {
            PauseGate.WaitCurrentIfPaused(cancellationToken);
            FileSystemCleaner.DeleteDirectory(dir, cancellationToken);
            if (Directory.Exists(dir))
                skipped++;
        }

        foreach (var file in plan.Files)
        {
            PauseGate.WaitCurrentIfPaused(cancellationToken);
            FileSystemCleaner.DeleteFile(file);
            if (File.Exists(file))
                skipped++;
        }

        foreach (var runtime in plan.GrokRuntimes)
        {
            PauseGate.WaitCurrentIfPaused(cancellationToken);
            if (runtime.LockFilePath is { } lockFile && IsFileLocked(lockFile))
            {
                skipped++;
                continue;
            }

            FileSystemCleaner.DeleteDirectory(runtime.DirectoryPath, cancellationToken);
            if (Directory.Exists(runtime.DirectoryPath))
            {
                // Keep lock/host metadata while files inside the runtime are still in use.
                skipped++;
                continue;
            }

            if (runtime.LockFilePath is { } lockPath)
            {
                FileSystemCleaner.DeleteFile(lockPath);
                if (File.Exists(lockPath))
                    skipped++;
            }

            foreach (var metadata in runtime.MetadataFiles)
            {
                PauseGate.WaitCurrentIfPaused(cancellationToken);
                FileSystemCleaner.DeleteFile(metadata);
                if (File.Exists(metadata))
                    skipped++;
            }
        }

        if (skipped > 0)
            Log.ZLogInformation($"AI tool cleanup '{kind}' skipped {skipped} in-use path(s).");

        return skipped;
    }

    private CleanupPlan PlanCodexStandalone()
    {
        var standaloneRoot = Path.Join(UserProfile, ".codex", "packages", "standalone");
        var releasesDir = Path.Join(standaloneRoot, "releases");
        var currentLink = Path.Join(standaloneRoot, "current");

        if (!IsAccessibleDirectory(releasesDir))
            return EmptyPlan();

        var dirs = EnumeratePlainDirectories(releasesDir);
        IReadOnlyList<string> display = [NormalizePath(releasesDir)];
        if (dirs.Count <= 1)
            return new CleanupPlan([], [], [], display);

        string? protectedPath = null;
        if (TryResolveDirectoryLink(currentLink) is { } target)
        {
            var matched = dirs.FirstOrDefault(d =>
                string.Equals(NormalizePath(d.FullName), target, StringComparison.OrdinalIgnoreCase)
            );
            if (matched is not null)
                protectedPath = NormalizePath(matched.FullName);
        }

        protectedPath ??= SelectNewestEntry(
            dirs,
            d => TryParseVersion(StripPlatformSuffix(d.Name))
        );

        var oldDirs = dirs
            .Select(d => NormalizePath(d.FullName))
            .Where(p => !string.Equals(p, protectedPath, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new CleanupPlan(oldDirs, [], [], display);
    }

    private CleanupPlan PlanCodexSandboxRunner()
    {
        var sandboxDir = Path.Join(UserProfile, ".codex", ".sandbox-bin");
        if (!IsAccessibleDirectory(sandboxDir))
            return EmptyPlan();

        var files = EnumeratePlainFiles(sandboxDir)
            .Where(f =>
                f.Name.StartsWith(CodexRunnerPrefix, StringComparison.OrdinalIgnoreCase)
                && f.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && f.Name.Length > CodexRunnerPrefix.Length + 4
            )
            .ToList();

        IReadOnlyList<string> display = [NormalizePath(sandboxDir)];
        if (files.Count <= 1)
            return new CleanupPlan([], [], [], display);

        var protectedPath = SelectNewestEntry(
            files,
            f => TryParseVersion(
                f.Name.Substring(CodexRunnerPrefix.Length, f.Name.Length - CodexRunnerPrefix.Length - 4)
            )
        );

        var oldFiles = files
            .Select(f => NormalizePath(f.FullName))
            .Where(p => !string.Equals(p, protectedPath, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new CleanupPlan([], oldFiles, [], display);
    }

    private CleanupPlan PlanClaudeCodeVersions()
    {
        var versionsDir = Path.Join(UserProfile, ".local", "share", "claude", "versions");
        var activeExe = Path.Join(UserProfile, ".local", "bin", "claude.exe");
        if (!IsAccessibleDirectory(versionsDir))
            return EmptyPlan();

        var files = EnumeratePlainFiles(versionsDir);
        IReadOnlyList<string> display = [NormalizePath(versionsDir)];
        if (files.Count <= 1)
            return new CleanupPlan([], [], [], display);

        string? protectedPath = TryMatchActiveClaudeVersion(activeExe, files);
        protectedPath ??= SelectNewestEntry(files, f => TryParseVersion(f.Name));

        var oldFiles = files
            .Select(f => NormalizePath(f.FullName))
            .Where(p => !string.Equals(p, protectedPath, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new CleanupPlan([], oldFiles, [], display);
    }

    private static string? TryMatchActiveClaudeVersion(string activeExePath, IReadOnlyList<FileInfo> versionFiles)
    {
        try
        {
            if (!File.Exists(activeExePath))
                return null;

            if (TryResolveFileLink(activeExePath) is { } linkTarget)
            {
                var linked = versionFiles.FirstOrDefault(f =>
                    string.Equals(NormalizePath(f.FullName), linkTarget, StringComparison.OrdinalIgnoreCase)
                );
                if (linked is not null)
                    return NormalizePath(linked.FullName);
            }

            var activeInfo = new FileInfo(activeExePath);
            var activeLength = activeInfo.Length;
            var activeWriteUtc = activeInfo.LastWriteTimeUtc;

            var matched = versionFiles
                .Where(f =>
                {
                    try
                    {
                        return f.Length == activeLength
                            && Math.Abs((f.LastWriteTimeUtc - activeWriteUtc).TotalSeconds) <= 2.0;
                    }
                    catch
                    {
                        return false;
                    }
                })
                .ToList();

            if (matched.Count == 0)
                return null;

            return SelectNewestEntry(matched, f => TryParseVersion(f.Name));
        }
        catch
        {
            return null;
        }
    }

    private CleanupPlan PlanGrokCli()
    {
        var downloadsDir = Path.Join(UserProfile, ".grok", "downloads");
        var runtimeDir = Path.Join(UserProfile, ".grok", "runtime");

        var oldFiles = new List<string>();
        var oldRuntimes = new List<GrokRuntimeTarget>();
        var display = new List<string>();

        if (IsAccessibleDirectory(downloadsDir))
        {
            display.Add(NormalizePath(downloadsDir));
            var files = EnumeratePlainFiles(downloadsDir);
            foreach (var group in files.GroupBy(f => ExtractGrokDownloadKey(f.Name).Prefix, StringComparer.OrdinalIgnoreCase))
            {
                var items = group.ToList();
                if (items.Count <= 1)
                    continue;

                var protectedPath = SelectNewestEntry(items, f => ExtractGrokDownloadKey(f.Name).Version);
                foreach (var file in items)
                {
                    var full = NormalizePath(file.FullName);
                    if (!string.Equals(full, protectedPath, StringComparison.OrdinalIgnoreCase))
                        oldFiles.Add(full);
                }
            }
        }

        if (IsAccessibleDirectory(runtimeDir))
        {
            display.Add(NormalizePath(runtimeDir));
            var hashDirs = EnumeratePlainDirectories(runtimeDir)
                .Where(d => IsHexHash(d.Name))
                .ToList();

            if (hashDirs.Count > 1)
            {
                var topFiles = EnumeratePlainFiles(runtimeDir);
                var runtimes = new List<(DirectoryInfo Dir, DateTime ActivityUtc, string? LockFile, List<string> Metadata)>();

                foreach (var dir in hashDirs)
                {
                    var hash = dir.Name;
                    var lockName = ".lock-" + hash;
                    var hostPrefix = ".host-" + hash;

                    string? lockFile = null;
                    var metadata = new List<string>();
                    var activityUtc = SafeLastWriteTimeUtc(dir);

                    foreach (var file in topFiles)
                    {
                        if (string.Equals(file.Name, lockName, StringComparison.OrdinalIgnoreCase))
                        {
                            lockFile = NormalizePath(file.FullName);
                            var mtime = SafeLastWriteTimeUtc(file);
                            if (mtime > activityUtc)
                                activityUtc = mtime;
                        }
                        else if (IsGrokHostFileForHash(file.Name, hostPrefix))
                        {
                            metadata.Add(NormalizePath(file.FullName));
                            var mtime = SafeLastWriteTimeUtc(file);
                            if (mtime > activityUtc)
                                activityUtc = mtime;
                        }
                    }

                    runtimes.Add((dir, activityUtc, lockFile, metadata));
                }

                var ordered = runtimes
                    .OrderByDescending(r => r.ActivityUtc)
                    .ThenByDescending(r => r.Dir.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // Protect the single most recently active runtime and its metadata.
                for (var i = 1; i < ordered.Count; i++)
                {
                    var item = ordered[i];
                    oldRuntimes.Add(new GrokRuntimeTarget(
                        NormalizePath(item.Dir.FullName),
                        item.LockFile,
                        item.Metadata.Order(StringComparer.OrdinalIgnoreCase).ToArray()
                    ));
                }
            }
        }

        oldFiles.Sort(StringComparer.OrdinalIgnoreCase);
        return new CleanupPlan([], oldFiles, oldRuntimes, display);
    }

    private CleanupPlan PlanAntigravityCli()
    {
        var agyBinDir = Path.Join(LocalAppData, "agy", "bin");
        var updaterDir = Path.Join(LocalAppData, "antigravity-updater");

        var oldFiles = new List<string>();
        var display = new List<string>();

        if (IsAccessibleDirectory(agyBinDir))
        {
            display.Add(NormalizePath(agyBinDir));
            foreach (var file in EnumeratePlainFiles(agyBinDir))
            {
                if (file.Name.StartsWith(AgyBackupPrefix, StringComparison.OrdinalIgnoreCase)
                    && file.Name.Length > AgyBackupPrefix.Length)
                {
                    oldFiles.Add(NormalizePath(file.FullName));
                }
            }
        }

        if (IsAccessibleDirectory(updaterDir))
        {
            display.Add(NormalizePath(updaterDir));
            var installer = Path.Join(updaterDir, "installer.exe");
            if (IsAccessibleFile(installer))
                oldFiles.Add(NormalizePath(installer));
        }

        oldFiles.Sort(StringComparer.OrdinalIgnoreCase);
        return new CleanupPlan([], oldFiles, [], display);
    }

    private CleanupPlan PlanT3Code()
    {
        var headlessDir = Path.Join(UserProfile, ".t3", "tools", "chrome-headless-shell", "win64");
        var updaterDir = Path.Join(LocalAppData, "t3code-updater");

        var oldDirs = new List<string>();
        var oldFiles = new List<string>();
        var display = new List<string>();

        if (IsAccessibleDirectory(headlessDir))
        {
            display.Add(NormalizePath(headlessDir));
            var dirs = EnumeratePlainDirectories(headlessDir);
            if (dirs.Count > 1)
            {
                var protectedPath = SelectNewestEntry(dirs, d => TryParseVersion(d.Name));
                foreach (var dir in dirs)
                {
                    var full = NormalizePath(dir.FullName);
                    if (!string.Equals(full, protectedPath, StringComparison.OrdinalIgnoreCase))
                        oldDirs.Add(full);
                }
            }
        }

        if (IsAccessibleDirectory(updaterDir))
        {
            display.Add(NormalizePath(updaterDir));
            var installer = Path.Join(updaterDir, "installer.exe");
            if (IsAccessibleFile(installer))
                oldFiles.Add(NormalizePath(installer));

            // Clean pending/ downloaded payloads while preserving top-level current.blockmap.
            var pendingDir = Path.Join(updaterDir, "pending");
            if (IsAccessibleDirectory(pendingDir))
                oldDirs.Add(NormalizePath(pendingDir));
        }

        oldDirs.Sort(StringComparer.OrdinalIgnoreCase);
        oldFiles.Sort(StringComparer.OrdinalIgnoreCase);
        return new CleanupPlan(oldDirs, oldFiles, [], display);
    }

    private static CleanupPlan EmptyPlan() => new([], [], [], []);

    private static bool IsAccessibleDirectory(string path) =>
        !string.IsNullOrWhiteSpace(path)
        && DiskSpaceItemManager.IsOnSystemDrive(path)
        && Directory.Exists(path)
        && FileSystemCleaner.IsPlainDirectoryPath(path);

    private static bool IsAccessibleFile(string path) =>
        !string.IsNullOrWhiteSpace(path)
        && DiskSpaceItemManager.IsOnSystemDrive(path)
        && File.Exists(path)
        && Path.GetDirectoryName(path) is { } parent
        && FileSystemCleaner.IsPlainDirectoryPath(parent)
        && !FileSystemCleaner.IsReparsePoint(path);

    private static List<DirectoryInfo> EnumeratePlainDirectories(string path)
    {
        try
        {
            return new DirectoryInfo(path).EnumerateDirectories("*", TopLevelNonReparseOptions).ToList();
        }
        catch
        {
            return [];
        }
    }

    private static List<FileInfo> EnumeratePlainFiles(string path)
    {
        try
        {
            return new DirectoryInfo(path).EnumerateFiles("*", TopLevelNonReparseOptions).ToList();
        }
        catch
        {
            return [];
        }
    }

    private static string? TryResolveDirectoryLink(string linkPath)
    {
        try
        {
            if (!FileSystemCleaner.IsReparsePoint(linkPath))
                return null;
            var info = new DirectoryInfo(linkPath);
            var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
            return NormalizeLinkTarget(linkPath, resolved?.FullName ?? info.LinkTarget);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryResolveFileLink(string linkPath)
    {
        try
        {
            if (!FileSystemCleaner.IsReparsePoint(linkPath))
                return null;
            var info = new FileInfo(linkPath);
            var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
            return NormalizeLinkTarget(linkPath, resolved?.FullName ?? info.LinkTarget);
        }
        catch
        {
            return null;
        }
    }

    private static string? NormalizeLinkTarget(string linkPath, string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return null;
        if (target.StartsWith(@"\\?\", StringComparison.Ordinal) || target.StartsWith(@"\??\", StringComparison.Ordinal))
            target = target[4..];
        if (!Path.IsPathFullyQualified(target))
            target = Path.GetFullPath(target, Path.GetDirectoryName(linkPath) ?? linkPath);
        return NormalizePath(target);
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static DateTime SafeLastWriteTimeUtc(FileSystemInfo info)
    {
        try { return info.LastWriteTimeUtc; }
        catch { return DateTime.MinValue; }
    }

    private static bool IsFileLocked(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
                return false;
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsHexHash(string name)
    {
        if (name.Length < 8)
            return false;
        foreach (var ch in name)
        {
            if (!Uri.IsHexDigit(ch))
                return false;
        }
        return true;
    }

    private static bool IsGrokHostFileForHash(string fileName, string hostPrefix)
    {
        if (!fileName.StartsWith(hostPrefix, StringComparison.OrdinalIgnoreCase))
            return false;
        if (fileName.Length == hostPrefix.Length)
            return true;
        var next = fileName[hostPrefix.Length];
        return next is '@' or '.' or '-' or '_';
    }

    private static string SelectNewestEntry<T>(IReadOnlyList<T> entries, Func<T, ParsedVersion?> versionSelector)
        where T : FileSystemInfo
    {
        var best = entries[0];
        var bestVersion = versionSelector(best);
        var bestTime = SafeLastWriteTimeUtc(best);

        for (var i = 1; i < entries.Count; i++)
        {
            var candidate = entries[i];
            var candidateVersion = versionSelector(candidate);
            var candidateTime = SafeLastWriteTimeUtc(candidate);

            if (CompareCandidates(candidateVersion, candidateTime, candidate.Name, bestVersion, bestTime, best.Name) > 0)
            {
                best = candidate;
                bestVersion = candidateVersion;
                bestTime = candidateTime;
            }
        }

        return NormalizePath(best.FullName);
    }

    private static int CompareCandidates(
        ParsedVersion? leftVersion,
        DateTime leftTime,
        string leftName,
        ParsedVersion? rightVersion,
        DateTime rightTime,
        string rightName
    )
    {
        if (leftVersion is not null && rightVersion is not null)
        {
            var versionCmp = leftVersion.Value.CompareTo(rightVersion.Value);
            if (versionCmp != 0)
                return versionCmp;
        }
        else if (leftVersion is not null)
        {
            return 1;
        }
        else if (rightVersion is not null)
        {
            return -1;
        }

        var timeCmp = leftTime.CompareTo(rightTime);
        if (timeCmp != 0)
            return timeCmp;

        return StringComparer.OrdinalIgnoreCase.Compare(leftName, rightName);
    }

    internal static (string Prefix, ParsedVersion? Version) ExtractGrokDownloadKey(string fileName)
    {
        var stem = StripKnownArchiveExtension(fileName);
        stem = StripPlatformSuffix(stem);

        var match = TrailingVersionRegex().Match(stem);
        if (match.Success)
        {
            var prefix = stem[..match.Index];
            if (prefix.Length > 0 && TryParseVersion(match.Groups["ver"].Value) is { } version)
                return (prefix, version);
        }

        return (stem, null);
    }

    private static string StripKnownArchiveExtension(string fileName)
    {
        foreach (var ext in new[] { ".tar.gz", ".exe", ".msi", ".zip", ".tgz", ".7z" })
        {
            if (fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase) && fileName.Length > ext.Length)
                return fileName[..^ext.Length];
        }
        return fileName;
    }

    internal static string StripPlatformSuffix(string value) =>
        PlatformSuffixRegex().Replace(value, "");

    internal static ParsedVersion? TryParseVersion(string text)
    {
        var match = VersionRegex().Match(text.Trim());
        if (!match.Success)
            return null;

        var coreSegments = match.Groups["core"].Value.Split('.');
        var parts = new long[coreSegments.Length];
        for (var i = 0; i < coreSegments.Length; i++)
        {
            if (!long.TryParse(coreSegments[i], out parts[i]))
                return null;
        }

        var prereleaseGroup = match.Groups["pre"];
        var prerelease = prereleaseGroup.Success && prereleaseGroup.Length > 0
            ? prereleaseGroup.Value.Split('.')
            : [];

        return new ParsedVersion(parts, prerelease);
    }

    internal readonly record struct ParsedVersion(long[] Parts, string[] Prerelease) : IComparable<ParsedVersion>
    {
        public int CompareTo(ParsedVersion other)
        {
            var maxLen = Math.Max(Parts.Length, other.Parts.Length);
            for (var i = 0; i < maxLen; i++)
            {
                var a = i < Parts.Length ? Parts[i] : 0;
                var b = i < other.Parts.Length ? other.Parts[i] : 0;
                var cmp = a.CompareTo(b);
                if (cmp != 0)
                    return cmp;
            }

            var aHasPre = Prerelease.Length > 0;
            var bHasPre = other.Prerelease.Length > 0;
            if (!aHasPre && !bHasPre)
                return 0;
            if (!aHasPre)
                return 1; // Stable release > prerelease.
            if (!bHasPre)
                return -1;

            var minPre = Math.Min(Prerelease.Length, other.Prerelease.Length);
            for (var i = 0; i < minPre; i++)
            {
                var aId = Prerelease[i];
                var bId = other.Prerelease[i];
                var aNumOk = ulong.TryParse(aId, out var aNum);
                var bNumOk = ulong.TryParse(bId, out var bNum);
                var cmp = (aNumOk, bNumOk) switch
                {
                    (true, true) => aNum.CompareTo(bNum),
                    (true, false) => -1, // Numeric < alphanumeric per SemVer 2.0.0.
                    (false, true) => 1,
                    (false, false) => StringComparer.OrdinalIgnoreCase.Compare(aId, bId),
                };
                if (cmp != 0)
                    return cmp;
            }

            return Prerelease.Length.CompareTo(other.Prerelease.Length);
        }
    }

    [GeneratedRegex(
        @"-(?:(?:x86_64|aarch64|arm64|i686|x64|amd64)-)?(?:pc-windows-(?:msvc|gnu)|windows|win32|win64)(?:-(?:x86_64|aarch64|arm64|i686|x64|amd64))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex PlatformSuffixRegex();

    [GeneratedRegex(
        @"-v?(?<ver>\d+\.\d+(?:\.\d+)*(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex TrailingVersionRegex();

    [GeneratedRegex(
        @"^v?(?<core>\d+\.\d+(?:\.\d+)*)(?:-(?<pre>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z.-]+)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex VersionRegex();
}
