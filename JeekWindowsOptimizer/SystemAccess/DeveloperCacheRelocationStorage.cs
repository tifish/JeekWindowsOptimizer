using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

internal interface IEnvironmentStore
{
    string? GetUser(string name);
    string? GetEffective(string name);
    void SetUser(string name, string? value);
}

internal sealed class WindowsEnvironmentStore : IEnvironmentStore
{
    public string? GetUser(string name) =>
        Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User);

    public string? GetEffective(string name) =>
        Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User)
        ?? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Process)
        ?? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine);

    public void SetUser(string name, string? value)
    {
        Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.User);
        // Mirror into the current process so immediate rescans in this session reflect the move.
        var processValue = value ?? Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine);
        Environment.SetEnvironmentVariable(name, processValue, EnvironmentVariableTarget.Process);
    }
}

/// <summary>
///     Native configuration/environment-based relocation for developer and game-engine caches.
///     Copies files safely (preserving internal relative symlinks such as Hugging Face Hub
///     snapshots -> blobs), switches the official environment variable or Maven settings.xml,
///     maintains a compatibility NTFS directory junction at the original default path so
///     already-running processes continue working without writing back to C:, and cleans up
///     the obsolete source directory on a best-effort basis.
/// </summary>
internal sealed class DeveloperCacheRelocationStorage
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(DeveloperCacheRelocationStorage));

    internal readonly record struct ProgressUpdate(Func<string> Text, double? Percent, long? TransferredBytes = null);
    internal readonly record struct MoveResult(bool CompatJunctionActive, string DefaultPath, string TargetPath);

    internal sealed record KindSpec(
        string Kind,
        string? EnvVarName,
        bool IsHeavyBuildCache,
        string[] BusyProcesses,
        string GroupNameKey = DiskSpaceRelocationItem.DeveloperRelocationGroup,
        bool JunctionOnly = false
    );

    internal static readonly KindSpec[] Specs =
    [
        new("HuggingFace", "HF_HOME", IsHeavyBuildCache: false, ["python", "pythonw", "huggingface-cli"]),
        new("Ollama", "OLLAMA_MODELS", IsHeavyBuildCache: false, ["ollama", "ollama app"]),
        new("LmStudio", null, IsHeavyBuildCache: false, ["LM Studio", "lms"], JunctionOnly: true),
        new("AndroidAvd", "ANDROID_AVD_HOME", IsHeavyBuildCache: false, ["emulator", "qemu-system-x86_64", "studio64"]),
        new("NuGet", "NUGET_PACKAGES", IsHeavyBuildCache: true, ["devenv", "dotnet", "msbuild", "rider64"]),
        new("Gradle", "GRADLE_USER_HOME", IsHeavyBuildCache: true, ["java", "javaw"]),
        new("Maven", null, IsHeavyBuildCache: true, ["java", "javaw"]),
        new("GoMod", "GOMODCACHE", IsHeavyBuildCache: true, ["go"]),
        new("GoBuild", "GOCACHE", IsHeavyBuildCache: true, ["go"]),
        new("Playwright", "PLAYWRIGHT_BROWSERS_PATH", IsHeavyBuildCache: false, ["chrome-headless-shell", "playwright"]),
        new("Pub", "PUB_CACHE", IsHeavyBuildCache: true, ["dart", "flutter"]),
        new("Uv", "UV_CACHE_DIR", IsHeavyBuildCache: true, ["uv", "uvx"]),
        new("Pip", "PIP_CACHE_DIR", IsHeavyBuildCache: false, ["pip", "python", "pythonw"]),
        new("Npm", "npm_config_cache", IsHeavyBuildCache: false, ["node"]),
        new("Yarn", "YARN_CACHE_FOLDER", IsHeavyBuildCache: false, ["node"]),
        new("Bun", "BUN_INSTALL_CACHE_DIR", IsHeavyBuildCache: true, ["bun"]),
        new("UnrealEngineDdc", "UE-LocalDataCachePath", IsHeavyBuildCache: true, ["UnrealEditor", "UE4Editor", "UnrealEditor-Cmd", "EpicGamesLauncher"], DiskSpaceRelocationItem.GameEngineRelocationGroup),
        new("UnrealEngineZen", "UE-ZenDataPath", IsHeavyBuildCache: true, ["UnrealEditor", "UE4Editor", "UnrealEditor-Cmd", "zenserver", "EpicGamesLauncher"], DiskSpaceRelocationItem.GameEngineRelocationGroup),
    ];

    internal static readonly string[] Kinds = Specs.Select(s => s.Kind).ToArray();

    private static readonly Dictionary<string, KindSpec> SpecByKind =
        Specs.ToDictionary(s => s.Kind, StringComparer.Ordinal);

    internal string User { get; }
    internal string Local { get; }
    internal string Roaming { get; }
    internal string Shared { get; }
    private readonly IEnvironmentStore _env;
    private readonly Func<string, (bool IsBusy, IReadOnlyList<string> Processes)> _checkBusy;

    internal DeveloperCacheRelocationStorage()
        : this(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            new WindowsEnvironmentStore(),
            kind =>
            {
                var running = GetRunningBusyProcesses(kind);
                return (running.Count > 0, running);
            }
        )
    { }

    internal DeveloperCacheRelocationStorage(
        string user,
        string local,
        string roaming,
        string shared,
        IEnvironmentStore env,
        Func<string, bool> isBusy
    )
        : this(user, local, roaming, shared, env, kind => (isBusy(kind), []))
    { }

    internal DeveloperCacheRelocationStorage(
        string user,
        string local,
        string roaming,
        string shared,
        IEnvironmentStore env,
        Func<string, IReadOnlyList<string>> getBusyProcesses
    )
        : this(
            user,
            local,
            roaming,
            shared,
            env,
            kind =>
            {
                var running = getBusyProcesses(kind);
                return (running.Count > 0, running);
            }
        )
    { }

    private DeveloperCacheRelocationStorage(
        string user,
        string local,
        string roaming,
        string shared,
        IEnvironmentStore env,
        Func<string, (bool IsBusy, IReadOnlyList<string> Processes)> checkBusy
    )
    {
        User = user;
        Local = local;
        Roaming = roaming;
        Shared = shared;
        _env = env;
        _checkBusy = checkBusy;
    }

    internal static KindSpec GetSpec(string kind) =>
        SpecByKind.TryGetValue(kind, out var spec)
            ? spec
            : throw new ArgumentException("Unknown developer relocation kind: " + kind, nameof(kind));

    internal static IReadOnlyList<string> GetRunningBusyProcesses(string kind)
    {
        List<string>? running = null;
        foreach (var name in GetSpec(kind).BusyProcesses)
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                if (processes.Length > 0)
                    (running ??= []).Add(name);
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }
        }
        return running ?? (IReadOnlyList<string>)[];
    }

    internal static bool IsProcessRunning(string kind) =>
        GetRunningBusyProcesses(kind).Count > 0;

    private void ThrowIfBusy(string kind)
    {
        var (isBusy, processes) = _checkBusy(kind);
        if (!isBusy)
            return;
        if (processes.Count > 0)
            throw new IOException(string.Format(Localizer.Get("DeveloperCacheBusyProcesses"), string.Join(", ", processes)));
        throw new IOException(Localizer.Get("DeveloperCacheBusy"));
    }

    internal static bool IsCompatJunctionTo(string junctionPath, string expectedTarget)
    {
        if (string.IsNullOrWhiteSpace(junctionPath) || string.IsNullOrWhiteSpace(expectedTarget))
            return false;
        var target = DirectoryJunction.TryGetTarget(junctionPath);
        return !string.IsNullOrWhiteSpace(target) && PathsEqual(target, expectedTarget);
    }

    internal bool IsExactCompatJunction(string kind, string path, string? junctionTarget)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(junctionTarget))
            return false;
        var defaultPath = GetDefaultLocation(kind);
        if (!PathsEqual(path, defaultPath))
            return false;
        var (current, isConfigured) = ResolveCurrent(kind);
        return isConfigured && !string.IsNullOrEmpty(current) && PathsEqual(junctionTarget, current);
    }

    internal static List<DeveloperCacheRelocationItem> Discover()
    {
        var storage = new DeveloperCacheRelocationStorage();
        return storage.DiscoverItems();
    }

    internal List<DeveloperCacheRelocationItem> DiscoverItems()
    {
        var result = new List<DeveloperCacheRelocationItem>();
        foreach (var spec in Specs)
        {
            if (ShouldDiscover(spec.Kind))
                result.Add(new DeveloperCacheRelocationItem(spec.Kind, this));
        }
        return result;
    }

    internal bool ShouldDiscover(string kind)
    {
        try
        {
            var (current, isConfigured) = ResolveCurrent(kind);
            if (string.IsNullOrEmpty(current))
                return false;
            return isConfigured || Directory.Exists(current);
        }
        catch
        {
            return false;
        }
    }

    internal string GetDefaultLocation(string kind) => kind switch
    {
        "HuggingFace" => HasHuggingFaceHubOverride()
            ? Normalize(Path.Join(User, ".cache", "huggingface", "hub"))
            : Normalize(Path.Join(User, ".cache", "huggingface")),
        "Ollama" => Normalize(Path.Join(User, ".ollama", "models")),
        "LmStudio" => DefaultLmStudioLocation(),
        "AndroidAvd" => Normalize(Path.Join(User, ".android", "avd")),
        "NuGet" => Normalize(Path.Join(User, ".nuget", "packages")),
        "Gradle" => Normalize(Path.Join(User, ".gradle")),
        "Maven" => Normalize(Path.Join(User, ".m2", "repository")),
        "GoMod" => DefaultGoModLocation(),
        "GoBuild" => Normalize(Path.Join(Local, "go-build")),
        "Playwright" => Normalize(Path.Join(Local, "ms-playwright")),
        "Pub" => Normalize(Path.Join(Local, "Pub", "Cache")),
        "UnrealEngineDdc" => Normalize(Path.Join(Local, "UnrealEngine", "Common", "DerivedDataCache")),
        "UnrealEngineZen" => Normalize(Path.Join(Local, "UnrealEngine", "Common", "Zen", "Data")),
        "Uv" => Normalize(Path.Join(Local, "uv", "cache")),
        "Pip" => Normalize(Path.Join(Local, "pip", "Cache")),
        "Npm" => DefaultNpmLocation(),
        "Yarn" => Normalize(Path.Join(Local, "Yarn", "Cache")),
        "Bun" => Normalize(Path.Join(User, ".bun", "install", "cache")),
        _ => throw new ArgumentException("Unknown developer relocation kind: " + kind, nameof(kind)),
    };

    internal string GetTargetPath(string kind, string driveRoot)
    {
        var (current, _) = ResolveCurrent(kind);
        var source = string.IsNullOrEmpty(current) ? GetDefaultLocation(kind) : current;
        return DiskSpaceRelocationItem.MapPathToDrive(source, driveRoot, User);
    }

    internal (string Path, bool IsConfigured) ResolveCurrent(string kind)
    {
        if (kind == "Maven")
        {
            var configured = ReadMavenLocalRepository();
            return configured is not null
                ? (configured, true)
                : (GetDefaultLocation(kind), false);
        }

        if (kind == "HuggingFace")
        {
            if (TryExpandConfiguredPath(_env.GetEffective("HUGGINGFACE_HUB_CACHE")) is { } hub)
                return (hub, true);
            if (TryExpandConfiguredPath(_env.GetEffective("HF_HOME")) is { } hfHome)
                return (hfHome, true);
            return (GetDefaultLocation(kind), false);
        }

        if (kind == "GoBuild" && string.Equals(_env.GetEffective("GOCACHE")?.Trim(), "off", StringComparison.OrdinalIgnoreCase))
            return ("", false);

        if (kind == "Playwright" && string.Equals(_env.GetEffective("PLAYWRIGHT_BROWSERS_PATH")?.Trim(), "0", StringComparison.Ordinal))
            return ("", false);

        var spec = GetSpec(kind);
        if (spec.JunctionOnly)
        {
            var defaultPath = GetDefaultLocation(kind);
            var junctionTarget = DirectoryJunction.TryGetTarget(defaultPath);
            return !string.IsNullOrWhiteSpace(junctionTarget)
                ? (Normalize(junctionTarget), true)
                : (defaultPath, false);
        }

        var envName = spec.EnvVarName!;
        if (TryExpandConfiguredPath(_env.GetEffective(envName)) is { } envPath)
            return (envPath, true);

        if (kind == "Npm" && ReadNpmrcCache() is { } npmrcCache)
            return (npmrcCache, true);

        return (GetDefaultLocation(kind), false);
    }

    internal bool IsAtDefaultLocation(string kind, string currentLocation)
    {
        if (string.IsNullOrEmpty(currentLocation))
            return true;

        var defaultPath = GetDefaultLocation(kind);
        if (!PathsEqual(currentLocation, defaultPath))
            return false;

        if (kind == "Maven")
            return ReadMavenLocalRepository() is null;

        if (kind == "HuggingFace")
            return string.IsNullOrWhiteSpace(_env.GetUser("HUGGINGFACE_HUB_CACHE"))
                && string.IsNullOrWhiteSpace(_env.GetUser("HF_HOME"));

        var spec = GetSpec(kind);
        if (spec.JunctionOnly)
            return DirectoryJunction.TryGetTarget(defaultPath) is null;

        var envName = spec.EnvVarName!;
        if (kind == "Npm")
            return string.IsNullOrWhiteSpace(_env.GetUser(envName)) && ReadNpmrcCache() is null;
        return string.IsNullOrWhiteSpace(_env.GetUser(envName));
    }

    internal long Measure(string kind, string source, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(source) || !Directory.Exists(source))
            return 0;
        ValidateLocation(source);
        return FileSystemCleaner.GetDirectorySize(source, cancellationToken);
    }

    internal void ValidateMove(string kind, string expectedSource, string target, bool isRestore, long estimatedBytes)
    {
        ThrowIfBusy(kind);

        var (source, _) = ResolveCurrent(kind);
        if (string.IsNullOrEmpty(source) || !PathsEqual(source, expectedSource))
            throw new IOException(Localizer.Get("DiskSpaceQueuedSourceChanged"));

        source = Normalize(source);
        target = Normalize(target);

        if (PathsEqual(source, target) && !isRestore)
            throw new IOException(Localizer.Get("VirtualDiskMigrationInvalidPath"));

        if (!PathsEqual(source, target)
            && (target.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || source.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new IOException(Localizer.Get("VirtualDiskMigrationInvalidPath"));

        var defaultPath = GetDefaultLocation(kind);
        var allowCompatJunctionTarget = isRestore && PathsEqual(target, defaultPath) ? source : null;

        if (!isRestore && GetSpec(kind).JunctionOnly && PathsEqual(source, defaultPath) && !CanCreateCompatJunctionAt(defaultPath))
            throw new IOException(Localizer.Get("DeveloperRelocationJunctionRequired"));

        ValidateLocation(source);
        ValidateLocation(target, allowCompatJunctionTarget);

        if (!PathsEqual(source, target))
        {
            var targetIsCompatJunction = allowCompatJunctionTarget is not null && IsCompatJunctionTo(target, source);
            if (!targetIsCompatJunction)
            {
                if (File.Exists(target))
                    throw new IOException(Localizer.Get("VirtualDiskMigrationTargetExists"));
                if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
                    throw new IOException(Localizer.Get("VirtualDiskMigrationTargetExists"));
            }

            var driveRoot = Path.GetPathRoot(target);
            if (string.IsNullOrEmpty(driveRoot))
                throw new IOException(Localizer.Get("VirtualDiskMigrationInvalidPath"));

            var drive = new DriveInfo(driveRoot);
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                throw new IOException(Localizer.Get("VirtualDiskMigrationInvalidPath"));

            if (estimatedBytes > 0 && drive.AvailableFreeSpace < estimatedBytes)
                throw new IOException(Localizer.Get("VirtualDiskMigrationNoSpace"));
        }
    }

    private sealed record SymlinkEntry(string Source, string Target, string LinkTarget, bool IsDirectory, uint ReparseTag);

    internal Task<MoveResult> MoveAsync(
        string kind,
        string expectedSource,
        string target,
        bool isRestore,
        IProgress<ProgressUpdate>? progress,
        CancellationToken cancellationToken,
        Action? beforeConfigSwitch = null
    ) => Task.Run(
        () => MoveCore(kind, expectedSource, target, isRestore, progress, cancellationToken, beforeConfigSwitch),
        cancellationToken
    );

    private MoveResult MoveCore(
        string kind,
        string expectedSource,
        string target,
        bool isRestore,
        IProgress<ProgressUpdate>? progress,
        CancellationToken cancellationToken,
        Action? beforeConfigSwitch
    )
    {
        var source = Normalize(expectedSource);
        target = Normalize(target);

        // Validate cheap preconditions first (busy process, paths, target empty, drive NTFS) before walking the tree.
        ValidateMove(kind, source, target, isRestore, estimatedBytes: 0);

        var defaultPath = GetDefaultLocation(kind);

        // If already at the exact default folder (just clearing an explicit override pointing to default),
        // only update the config without touching any files.
        if (PathsEqual(source, target))
        {
            if (isRestore)
            {
                beforeConfigSwitch?.Invoke();
                ClearConfiguration(kind);
            }
            return new MoveResult(CompatJunctionActive: false, defaultPath, target);
        }

        var isMovingFromDefault = !isRestore && PathsEqual(source, defaultPath);
        var isRestoringOverCompatJunction = isRestore && PathsEqual(target, defaultPath) && IsCompatJunctionTo(target, source);
        var copyDest = isRestoringOverCompatJunction
            ? target + ".jeek-restore-" + Guid.NewGuid().ToString("N")
            : target;

        FastFileOperations.CollectedTree tree;
        var symlinks = new List<SymlinkEntry>();

        if (Directory.Exists(source))
        {
            tree = FastFileOperations.CollectTreeParallel(source, copyDest, cancellationToken);

            // Validate every reparse point stays strictly inside source before creating or copying anything.
            foreach (var link in tree.Links)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var linkSource = FastFileOperations.StripExtendedPrefix(link.SourceExt);
                var linkTargetPath = FastFileOperations.StripExtendedPrefix(link.TargetExt);
                var currentSource = Path.GetDirectoryName(linkSource) ?? source;
                FileSystemInfo linkInfo = link.IsDirectory
                    ? new DirectoryInfo(linkSource)
                    : new FileInfo(linkSource);
                // Rewritten internal absolute links must reference final `target` (not temporary staging `copyDest`).
                var resolvedTarget = ResolveInternalLinkTarget(source, currentSource, target, linkInfo);
                symlinks.Add(new SymlinkEntry(linkSource, linkTargetPath, resolvedTarget, link.IsDirectory, link.ReparseTag));
            }

            // Check disk space with exact collected byte count (single-pass walk, no redundant pre-scan).
            var drive = new DriveInfo(Path.GetPathRoot(copyDest)!);
            if (tree.TotalBytes > 0 && drive.AvailableFreeSpace < tree.TotalBytes)
                throw new IOException(Localizer.Get("VirtualDiskMigrationNoSpace"));
        }
        else
        {
            tree = new FastFileOperations.CollectedTree();
        }

        var totalBytes = tree.TotalBytes;
        var createdFiles = new ConcurrentBag<string>();
        var createdDirs = new ConcurrentBag<(string ExtendedPath, int Depth)>();
        var createdLinks = new ConcurrentBag<(string ExtendedPath, bool IsDirectory)>();
        var switched = false;
        var compatJunctionActive = false;
        var placedNewJunctionAtDefault = false;
        var movedStagingToDefault = false;
        string? preparedLink = null;
        string? backupSourceDir = null;
        string? backupOldLink = null;
        long copiedBytes = 0;

        try
        {
            if (!Directory.Exists(copyDest))
            {
                Directory.CreateDirectory(copyDest);
                createdDirs.Add((FastFileOperations.ToExtendedPath(copyDest), 0));
            }

            FastFileOperations.CreateTargetDirectoriesByDepth(tree.Directories, copyDest, createdDirs, cancellationToken);

            FastFileOperations.CopyFilesParallel(
                tree.Files,
                source,
                copyDest,
                preserveAllAttributes: false,
                skipIfIdenticalTarget: false,
                verifyExactLength: true,
                verificationFailedMessage: Localizer.Get("VirtualDiskMigrationVerificationFailed"),
                wrapCopyError: (src, ex) => new IOException(
                    FileLockDetector.AppendFileLockAttribution(
                        string.Format(Localizer.Get("UserFolderCopyFileFailed"), src, ex.Message),
                        src,
                        ex
                    ),
                    ex
                ),
                createdFiles,
                bytes =>
                {
                    Volatile.Write(ref copiedBytes, bytes);
                    if (progress is not null && totalBytes > 0)
                    {
                        var percent = Math.Clamp(bytes * 85.0 / totalBytes, 0, 85);
                        progress.Report(new ProgressUpdate(
                            () => string.Format(
                                Localizer.Get("DiskSpaceMoveProgressCopying"),
                                ByteSize.Format(bytes),
                                ByteSize.Format(totalBytes),
                                (int)Math.Round(Math.Clamp(bytes * 100.0 / totalBytes, 0, 100))
                            ),
                            percent,
                            bytes
                        ));
                    }
                },
                cancellationToken
            );

            // Recreate internal symlinks/junctions after real files exist (e.g. Hugging Face snapshots -> blobs, npm-cache\_npx).
            foreach (var link in symlinks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parent = Path.GetDirectoryName(link.Target);
                if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                {
                    var parentExt = FastFileOperations.ToExtendedPath(parent);
                    Directory.CreateDirectory(parentExt);
                    var relativeDepth = Path.GetRelativePath(copyDest, parent)
                        .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Length;
                    createdDirs.Add((parentExt, relativeDepth));
                }

                var linkTargetExt = FastFileOperations.ToExtendedPath(link.Target);
                if (link.IsDirectory)
                {
                    if (link.ReparseTag == DirectoryJunction.IoReparseTagMountPoint)
                        DirectoryJunction.Create(link.Target, link.LinkTarget, overwrite: false);
                    else
                        Directory.CreateSymbolicLink(linkTargetExt, link.LinkTarget);
                    createdLinks.Add((linkTargetExt, true));
                }
                else
                {
                    File.CreateSymbolicLink(linkTargetExt, link.LinkTarget);
                    createdLinks.Add((linkTargetExt, false));
                }
            }

            // Re-verify process guard and source before committing the configuration switch.
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfBusy(kind);

            var (currentBeforeSwitch, _) = ResolveCurrent(kind);
            if (!PathsEqual(currentBeforeSwitch, source))
                throw new IOException(Localizer.Get("DiskSpaceQueuedSourceChanged"));

            beforeConfigSwitch?.Invoke();

            if (isRestoringOverCompatJunction)
            {
                backupOldLink = target + ".jeek-oldlink-" + Guid.NewGuid().ToString("N");
                MoveDirectoryWithLockAttribution(target, backupOldLink, cancellationToken, target, source);
                MoveDirectoryWithLockAttribution(copyDest, target, cancellationToken, copyDest, target);
                movedStagingToDefault = true;
                ClearConfiguration(kind);
            }
            else if (isRestore)
            {
                ClearConfiguration(kind);
            }
            else if (isMovingFromDefault)
            {
                if (CanCreateCompatJunctionAt(defaultPath))
                {
                    var defaultParent = Path.GetDirectoryName(defaultPath)!;
                    Directory.CreateDirectory(defaultParent);
                    preparedLink = defaultPath + ".jeek-link-" + Guid.NewGuid().ToString("N");
                    CreateJunctionWithLockAttribution(preparedLink, target, defaultPath, target);

                    if (Directory.Exists(defaultPath))
                    {
                        backupSourceDir = defaultPath + ".jeek-backup-" + Guid.NewGuid().ToString("N");
                        MoveDirectoryWithLockAttribution(defaultPath, backupSourceDir, cancellationToken, defaultPath);
                    }

                    MoveDirectoryWithLockAttribution(preparedLink, defaultPath, cancellationToken, preparedLink, defaultPath);
                    preparedLink = null;
                    placedNewJunctionAtDefault = true;
                    compatJunctionActive = true;
                }
                else if (GetSpec(kind).JunctionOnly)
                {
                    throw new IOException(Localizer.Get("DeveloperRelocationJunctionRequired"));
                }
                ApplyConfiguration(kind, target);
            }
            else
            {
                // Secondary move (D -> E): update existing compat junction or create one if default path is vacant.
                if (!PathsEqual(target, defaultPath))
                {
                    if (IsCompatJunctionTo(defaultPath, source))
                    {
                        preparedLink = defaultPath + ".jeek-link-" + Guid.NewGuid().ToString("N");
                        CreateJunctionWithLockAttribution(preparedLink, target, defaultPath, target);

                        backupOldLink = defaultPath + ".jeek-oldlink-" + Guid.NewGuid().ToString("N");
                        MoveDirectoryWithLockAttribution(defaultPath, backupOldLink, cancellationToken, defaultPath, source);
                        MoveDirectoryWithLockAttribution(preparedLink, defaultPath, cancellationToken, preparedLink, defaultPath);
                        preparedLink = null;
                        placedNewJunctionAtDefault = true;
                        compatJunctionActive = true;
                    }
                    else if (!Directory.Exists(defaultPath) && !File.Exists(defaultPath) && !DirectoryJunction.Exists(defaultPath))
                    {
                        if (CanCreateCompatJunctionAt(defaultPath))
                        {
                            var defaultParent = Path.GetDirectoryName(defaultPath)!;
                            Directory.CreateDirectory(defaultParent);
                            preparedLink = defaultPath + ".jeek-link-" + Guid.NewGuid().ToString("N");
                            CreateJunctionWithLockAttribution(preparedLink, target, defaultPath, target);
                            MoveDirectoryWithLockAttribution(preparedLink, defaultPath, cancellationToken, preparedLink, defaultPath);
                            preparedLink = null;
                            placedNewJunctionAtDefault = true;
                            compatJunctionActive = true;
                        }
                    }
                    else
                    {
                        Log.ZLogWarning($"Developer cache relocation '{kind}' moved {source} -> {target}, but left unrelated entry at default path {defaultPath} untouched.");
                    }

                    if (GetSpec(kind).JunctionOnly && !compatJunctionActive)
                        throw new IOException(Localizer.Get("DeveloperRelocationJunctionRequired"));
                }
                ApplyConfiguration(kind, target);
            }

            switched = true;
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
                Log.ZLogWarning(ex, $"Developer cache relocation '{kind}' failed ({source} -> {target}, switched={switched}): {ex.Message}");

            if (!switched)
            {
                try
                {
                    if (movedStagingToDefault)
                        Directory.Move(FastFileOperations.ToExtendedPath(target), FastFileOperations.ToExtendedPath(copyDest));
                }
                catch { }
                try
                {
                    if (placedNewJunctionAtDefault && DirectoryJunction.Exists(defaultPath))
                        DirectoryJunction.Delete(defaultPath);
                }
                catch { }
                try
                {
                    if (backupOldLink is not null && DirectoryJunction.Exists(backupOldLink))
                        Directory.Move(FastFileOperations.ToExtendedPath(backupOldLink), FastFileOperations.ToExtendedPath(defaultPath));
                }
                catch { }
                try
                {
                    if (backupSourceDir is not null && Directory.Exists(backupSourceDir))
                        Directory.Move(FastFileOperations.ToExtendedPath(backupSourceDir), FastFileOperations.ToExtendedPath(defaultPath));
                }
                catch { }
                try
                {
                    if (preparedLink is not null && DirectoryJunction.Exists(preparedLink))
                        DirectoryJunction.Delete(preparedLink);
                }
                catch { }

                FastFileOperations.RollBackCreatedParallel(copyDest, createdFiles, createdDirs, createdLinks);
            }
            throw;
        }

        // Clean up displaced old compat junction (never touches target data).
        if (backupOldLink is not null && DirectoryJunction.Exists(backupOldLink))
        {
            try
            {
                DirectoryJunction.Delete(backupOldLink);
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Developer cache relocation '{kind}' switched to {target}, but could not remove temporary old junction {backupOldLink}");
            }
        }

        // Source is now obsolete; delete it in parallel on a best-effort basis without ever rolling back the committed target.
        if (backupSourceDir is not null && Directory.Exists(backupSourceDir))
        {
            var finalCopied = Volatile.Read(ref copiedBytes);
            progress?.Report(new ProgressUpdate(() => Localizer.Get("DiskSpaceMoveProgressDeleting"), 90, finalCopied));
            FastFileOperations.DeleteDirectoryContentsParallel(backupSourceDir, removeLinks: true, CancellationToken.None);
            if (!FastFileOperations.TryDeleteEmptyDirectoryFast(FastFileOperations.ToExtendedPath(backupSourceDir), 0, out _))
            {
                Log.ZLogWarning($"Developer cache relocation '{kind}' switched to {target}, but left locked item(s) at backup {backupSourceDir}");
            }
        }
        else if (!(PathsEqual(source, defaultPath) && placedNewJunctionAtDefault) && Directory.Exists(source))
        {
            var finalCopied = Volatile.Read(ref copiedBytes);
            progress?.Report(new ProgressUpdate(() => Localizer.Get("DiskSpaceMoveProgressDeleting"), 90, finalCopied));
            var leftovers = FastFileOperations.DeleteCollectedSourceParallel(
                source,
                tree,
                deleteLinks: true,
                deleteSourceRoot: true
            );
            if (leftovers.Count > 0)
            {
                Log.ZLogWarning($"Developer cache relocation '{kind}' switched to {target}, but left {leftovers.Count} locked item(s) at {source}: {string.Join("; ", leftovers.Take(20))}");
            }
        }

        progress?.Report(new ProgressUpdate(() => "", 100, Volatile.Read(ref copiedBytes)));
        return new MoveResult(compatJunctionActive, defaultPath, target);
    }

    private static void MoveDirectoryWithLockAttribution(
        string sourcePath,
        string destPath,
        CancellationToken cancellationToken,
        params string[] attributionPaths
    )
    {
        var sourceExt = FastFileOperations.ToExtendedPath(sourcePath);
        var destExt = FastFileOperations.ToExtendedPath(destPath);
        ReadOnlySpan<int> retryDelaysMs = [150, 300];

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(sourceExt, destExt);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < retryDelaysMs.Length
                    && !cancellationToken.IsCancellationRequested
                    && FileLockDetector.IsLikelyLockException(ex))
                {
                    if (cancellationToken.WaitHandle.WaitOne(retryDelaysMs[attempt]))
                        cancellationToken.ThrowIfCancellationRequested();
                    continue;
                }

                var paths = attributionPaths.Length > 0 ? attributionPaths : [sourcePath];
                var message = FileLockDetector.AppendFileLockAttribution(ex.Message, paths, ex);
                throw new IOException(message, ex) { HResult = ex.HResult };
            }
        }
    }

    private static void CreateJunctionWithLockAttribution(
        string junctionPath,
        string targetPath,
        params string[] attributionPaths
    )
    {
        try
        {
            DirectoryJunction.Create(junctionPath, targetPath, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            var paths = attributionPaths.Length > 0 ? attributionPaths : [junctionPath, targetPath];
            var message = FileLockDetector.AppendFileLockAttribution(ex.Message, paths, ex);
            throw new IOException(message, ex) { HResult = ex.HResult };
        }
    }

    private static bool CanCreateCompatJunctionAt(string defaultPath)
    {
        try
        {
            var parent = Path.GetDirectoryName(defaultPath);
            if (string.IsNullOrEmpty(parent))
                return false;
            var root = Path.GetPathRoot(defaultPath);
            if (string.IsNullOrEmpty(root))
                return false;
            var drive = new DriveInfo(root);
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                return false;
            // Verify every existing ancestor along parent chain is a plain directory (no reparse points).
            return FileSystemCleaner.IsPlainDirectoryPath(parent);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     Allows only symlinks whose final target stays strictly inside <paramref name="rootSource" />.
    ///     Any link pointing outside the cache root is rejected so relocation can never escape the cache.
    /// </summary>
    private static string ResolveInternalLinkTarget(
        string rootSource,
        string currentSource,
        string rootTarget,
        FileSystemInfo linkInfo
    )
    {
        var rawTarget = linkInfo.LinkTarget;
        if (string.IsNullOrWhiteSpace(rawTarget))
            throw new IOException(Localizer.Get("DeveloperCacheUnsafePath"));

        var linkDir = Path.GetDirectoryName(linkInfo.FullName) ?? currentSource;
        var resolved = linkInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        var candidate = resolved ?? (Path.IsPathFullyQualified(rawTarget) ? rawTarget : Path.GetFullPath(rawTarget, linkDir));
        var normalizedResolved = Normalize(StripDevicePrefix(candidate));

        if (!IsPathInside(normalizedResolved, rootSource))
            throw new IOException(Localizer.Get("DeveloperCacheUnsafePath"));

        if (!Path.IsPathFullyQualified(rawTarget))
            return rawTarget;

        // Rewrite an internal absolute link so it points into the relocated root.
        var relativeToRoot = Path.GetRelativePath(rootSource, normalizedResolved);
        return Normalize(Path.Join(rootTarget, relativeToRoot));
    }

    private void ApplyConfiguration(string kind, string target)
    {
        if (kind == "Maven")
        {
            WriteMavenLocalRepository(target);
            return;
        }

        if (kind == "HuggingFace")
        {
            if (HasHuggingFaceHubOverride())
                _env.SetUser("HUGGINGFACE_HUB_CACHE", target);
            else
                _env.SetUser("HF_HOME", target);
            return;
        }

        var spec = GetSpec(kind);
        if (spec.JunctionOnly)
            return;

        _env.SetUser(spec.EnvVarName!, target);
    }

    private void ClearConfiguration(string kind)
    {
        if (kind == "Maven")
        {
            WriteMavenLocalRepository(null);
            return;
        }

        if (kind == "HuggingFace")
        {
            if (HasHuggingFaceHubOverride())
                _env.SetUser("HUGGINGFACE_HUB_CACHE", null);
            else
                _env.SetUser("HF_HOME", null);
            return;
        }

        var spec = GetSpec(kind);
        if (spec.JunctionOnly)
            return;

        _env.SetUser(spec.EnvVarName!, null);
        if (kind == "Npm")
            ClearNpmrcCache();
    }

    internal void ValidateLocation(string path, string? allowLeafJunctionTo = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new IOException(Localizer.Get("DeveloperCacheUnsafePath"));

        var full = Normalize(path);
        if (string.Equals(full, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase))
            throw new IOException(Localizer.Get("DeveloperCacheUnsafePath"));

        foreach (var protectedTree in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            AppPaths.ProgramDir,
        })
        {
            if (string.IsNullOrEmpty(protectedTree))
                continue;
            var tree = Normalize(protectedTree);
            if (full.Equals(tree, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(tree + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException(Localizer.Get("DeveloperCacheUnsafePath"));
        }

        foreach (var root in new[]
        {
            User,
            Local,
            Roaming,
            Shared,
            Path.Join(Local, "UnrealEngine"),
            Path.Join(Local, "UnrealEngine", "Common", "Zen"),
        })
        {
            var normalizedRoot = Normalize(root);
            if (full.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                || normalizedRoot.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException(Localizer.Get("DeveloperCacheUnsafePath"));
        }

        var isAllowedCompatJunction = allowLeafJunctionTo is not null && IsCompatJunctionTo(full, allowLeafJunctionTo);
        if (isAllowedCompatJunction)
        {
            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(parent) || !FileSystemCleaner.IsPlainDirectoryPath(parent))
                throw new IOException(Localizer.Get("DeveloperCacheUnsafePath"));
            return;
        }

        if (Directory.Exists(full))
        {
            foreach (var marker in new[] { ".git", ".hg", "package.json", "pyproject.toml", "Cargo.toml", "pom.xml", "build.gradle", "settings.gradle" })
            {
                if (File.Exists(Path.Join(full, marker)) || Directory.Exists(Path.Join(full, marker)))
                    throw new IOException(Localizer.Get("DeveloperCacheUnsafePath"));
            }
        }

        if (!FileSystemCleaner.IsPlainDirectoryPath(full))
            throw new IOException(Localizer.Get("DeveloperCacheUnsafePath"));
    }

    private bool HasHuggingFaceHubOverride() =>
        !string.IsNullOrWhiteSpace(_env.GetEffective("HUGGINGFACE_HUB_CACHE"));

    private string DefaultGoModLocation()
    {
        if (_env.GetEffective("GOPATH") is { Length: > 0 } goPath)
        {
            var first = goPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (TryExpandConfiguredPath(first) is { } expanded)
                return Normalize(Path.Join(expanded, "pkg", "mod"));
        }
        return Normalize(Path.Join(User, "go", "pkg", "mod"));
    }

    private string DefaultNpmLocation()
    {
        var localCache = Normalize(Path.Join(Local, "npm-cache"));
        if (Directory.Exists(localCache))
            return localCache;
        var roamingCache = Normalize(Path.Join(Roaming, "npm-cache"));
        return Directory.Exists(roamingCache) ? roamingCache : localCache;
    }

    private string DefaultLmStudioLocation()
    {
        var primary = Normalize(Path.Join(User, ".lmstudio", "models"));
        if (Directory.Exists(primary) || DirectoryJunction.Exists(primary))
            return primary;
        var legacy = Normalize(Path.Join(User, ".cache", "lm-studio", "models"));
        if (Directory.Exists(legacy) || DirectoryJunction.Exists(legacy))
            return legacy;
        return primary;
    }

    private string ResolveNpmrcPath() =>
        TryExpandConfiguredPath(_env.GetEffective("NPM_CONFIG_USERCONFIG"))
        ?? Normalize(Path.Join(User, ".npmrc"));

    private string? ReadNpmrcCache()
    {
        var config = ResolveNpmrcPath();
        if (!File.Exists(config))
            return null;
        try
        {
            var match = File.ReadLines(config)
                .Select(line => Regex.Match(line, @"^\s*cache\s*=\s*(.*?)\s*$", RegexOptions.IgnoreCase))
                .LastOrDefault(m => m.Success);
            return match is not null ? TryExpandConfiguredPath(match.Groups[1].Value) : null;
        }
        catch
        {
            return null;
        }
    }

    private void ClearNpmrcCache()
    {
        var config = ResolveNpmrcPath();
        if (!File.Exists(config))
            return;
        try
        {
            var lines = File.ReadAllLines(config);
            var remaining = lines
                .Where(line => !Regex.IsMatch(line, @"^\s*cache\s*=", RegexOptions.IgnoreCase))
                .ToList();
            if (remaining.Count == lines.Length)
                return;
            if (remaining.All(string.IsNullOrWhiteSpace))
                File.Delete(config);
            else
                File.WriteAllLines(config, remaining);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Could not clear cache= entry from {config}");
        }
    }

    private string MavenSettingsPath => Path.Join(User, ".m2", "settings.xml");

    internal string? ReadMavenLocalRepository()
    {
        var settings = MavenSettingsPath;
        if (!File.Exists(settings))
            return null;
        try
        {
            using var reader = XmlReader.Create(settings, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var doc = XDocument.Load(reader);
            var value = doc.Root?.Elements().LastOrDefault(e => e.Name.LocalName == "localRepository")?.Value;
            return TryExpandConfiguredPath(value);
        }
        catch
        {
            return null;
        }
    }

    internal void WriteMavenLocalRepository(string? path)
    {
        var settingsPath = MavenSettingsPath;
        var m2Dir = Path.GetDirectoryName(settingsPath)!;
        if (path is null && !File.Exists(settingsPath))
            return;

        Directory.CreateDirectory(m2Dir);
        XDocument doc;
        if (File.Exists(settingsPath))
        {
            using var reader = XmlReader.Create(settingsPath, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            if (doc.Root is null || doc.Root.Name.LocalName != "settings")
                throw new IOException("Invalid Maven settings.xml root element.");
        }
        else
        {
            XNamespace ns = "http://maven.apache.org/SETTINGS/1.0.0";
            doc = new XDocument(new XDeclaration("1.0", "utf-8", null), new XElement(ns + "settings"));
        }

        var root = doc.Root!;
        var nsName = root.Name.Namespace;
        var existing = root.Elements().Where(e => e.Name.LocalName == "localRepository").ToList();
        if (path is null)
        {
            foreach (var elem in existing)
                elem.Remove();
        }
        else if (existing.Count > 0)
        {
            existing[0].Value = path;
            for (var i = 1; i < existing.Count; i++)
                existing[i].Remove();
        }
        else
        {
            root.AddFirst(new XElement(nsName + "localRepository", path));
        }

        var tempPath = settingsPath + ".jeek-tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var writer = XmlWriter.Create(tempPath, new XmlWriterSettings { Indent = true, OmitXmlDeclaration = doc.Declaration is null }))
                doc.Save(writer);
            File.Move(tempPath, settingsPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch { }
            }
        }
    }

    private string? TryExpandConfiguredPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        try
        {
            value = value.Trim().Trim('"');
            value = value.Replace("${user.home}", User, StringComparison.Ordinal);
            var unresolved = false;
            value = Regex.Replace(value, @"\$\{(?:env\.)?([^}]+)\}|%([^%]+)%", match =>
            {
                var name = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                var resolved = _env.GetEffective(name);
                if (resolved is null)
                {
                    unresolved = true;
                    return "";
                }
                return resolved;
            });
            if (unresolved || !Path.IsPathFullyQualified(value))
                return null;
            return Normalize(value);
        }
        catch
        {
            return null;
        }
    }

    private static string StripDevicePrefix(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\??\", StringComparison.Ordinal)
            ? path[4..]
            : path;

    private static bool IsPathInside(string candidate, string root) =>
        PathsEqual(candidate, root)
        || candidate.StartsWith(Normalize(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static bool PathsEqual(string left, string right) =>
        !string.IsNullOrEmpty(left)
        && !string.IsNullOrEmpty(right)
        && string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);
}
