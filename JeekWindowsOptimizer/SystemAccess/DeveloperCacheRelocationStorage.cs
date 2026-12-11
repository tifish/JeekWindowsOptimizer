using System.Buffers;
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
///     Native configuration/environment-based relocation for developer caches.
///     Copies files safely (preserving internal relative symlinks such as Hugging Face Hub
///     snapshots -> blobs), switches the official environment variable or Maven settings.xml,
///     then deletes the old directory on a best-effort basis.
/// </summary>
internal sealed class DeveloperCacheRelocationStorage
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(DeveloperCacheRelocationStorage));

    internal const string TargetRootFolder = "DevCache";

    internal readonly record struct ProgressUpdate(string Text, double? Percent, long? TransferredBytes = null);

    internal sealed record KindSpec(
        string Kind,
        string TargetSubfolder,
        string? EnvVarName,
        bool IsHeavyBuildCache,
        string[] BusyProcesses
    );

    internal static readonly KindSpec[] Specs =
    [
        new("HuggingFace", "HuggingFace", "HF_HOME", IsHeavyBuildCache: false, ["python", "pythonw", "huggingface-cli"]),
        new("NuGet", "NuGet", "NUGET_PACKAGES", IsHeavyBuildCache: true, ["devenv", "dotnet", "msbuild", "rider64"]),
        new("Gradle", "Gradle", "GRADLE_USER_HOME", IsHeavyBuildCache: true, ["java", "javaw"]),
        new("Maven", "Maven", null, IsHeavyBuildCache: true, ["java", "javaw"]),
        new("GoMod", "GoMod", "GOMODCACHE", IsHeavyBuildCache: true, ["go"]),
        new("GoBuild", "GoBuild", "GOCACHE", IsHeavyBuildCache: true, ["go"]),
        new("Playwright", "Playwright", "PLAYWRIGHT_BROWSERS_PATH", IsHeavyBuildCache: false, ["chrome-headless-shell", "playwright"]),
        new("Pub", "Pub", "PUB_CACHE", IsHeavyBuildCache: true, ["dart", "flutter"]),
        new("UnrealEngineDdc", "UnrealEngineDDC", "UE-LocalDataCachePath", IsHeavyBuildCache: true, ["UnrealEditor", "UE4Editor", "UnrealEditor-Cmd", "zenserver"]),
        new("Uv", "Uv", "UV_CACHE_DIR", IsHeavyBuildCache: true, ["uv", "uvx"]),
        new("Pip", "Pip", "PIP_CACHE_DIR", IsHeavyBuildCache: false, ["pip", "python", "pythonw"]),
        new("Npm", "Npm", "npm_config_cache", IsHeavyBuildCache: false, ["node"]),
        new("Yarn", "Yarn", "YARN_CACHE_FOLDER", IsHeavyBuildCache: false, ["node"]),
        new("Bun", "Bun", "BUN_INSTALL_CACHE_DIR", IsHeavyBuildCache: true, ["bun"]),
    ];

    internal static readonly string[] Kinds = Specs.Select(s => s.Kind).ToArray();

    private static readonly Dictionary<string, KindSpec> SpecByKind =
        Specs.ToDictionary(s => s.Kind, StringComparer.Ordinal);

    internal string User { get; }
    internal string Local { get; }
    internal string Roaming { get; }
    internal string Shared { get; }
    private readonly IEnvironmentStore _env;
    private readonly Func<string, bool> _isBusy;

    internal DeveloperCacheRelocationStorage()
        : this(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            new WindowsEnvironmentStore(),
            IsProcessRunning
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
    {
        User = user;
        Local = local;
        Roaming = roaming;
        Shared = shared;
        _env = env;
        _isBusy = isBusy;
    }

    internal static KindSpec GetSpec(string kind) =>
        SpecByKind.TryGetValue(kind, out var spec)
            ? spec
            : throw new ArgumentException("Unknown developer relocation kind: " + kind, nameof(kind));

    internal static bool IsProcessRunning(string kind)
    {
        foreach (var name in GetSpec(kind).BusyProcesses)
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                if (processes.Length > 0)
                    return true;
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }
        }
        return false;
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
        "NuGet" => Normalize(Path.Join(User, ".nuget", "packages")),
        "Gradle" => Normalize(Path.Join(User, ".gradle")),
        "Maven" => Normalize(Path.Join(User, ".m2", "repository")),
        "GoMod" => DefaultGoModLocation(),
        "GoBuild" => Normalize(Path.Join(Local, "go-build")),
        "Playwright" => Normalize(Path.Join(Local, "ms-playwright")),
        "Pub" => Normalize(Path.Join(Local, "Pub", "Cache")),
        "UnrealEngineDdc" => Normalize(Path.Join(Local, "UnrealEngine", "Common", "DerivedDataCache")),
        "Uv" => Normalize(Path.Join(Local, "uv", "cache")),
        "Pip" => Normalize(Path.Join(Local, "pip", "Cache")),
        "Npm" => DefaultNpmLocation(),
        "Yarn" => Normalize(Path.Join(Local, "Yarn", "Cache")),
        "Bun" => Normalize(Path.Join(User, ".bun", "install", "cache")),
        _ => throw new ArgumentException("Unknown developer relocation kind: " + kind, nameof(kind)),
    };

    internal string GetTargetPath(string kind, string driveRoot)
    {
        var spec = GetSpec(kind);
        var path = Path.Join(driveRoot, TargetRootFolder, spec.TargetSubfolder);
        if (kind == "HuggingFace" && HasHuggingFaceHubOverride())
            path = Path.Join(path, "hub");
        return Normalize(path);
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

        var envName = GetSpec(kind).EnvVarName!;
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

        var envName = GetSpec(kind).EnvVarName!;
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
        if (_isBusy(kind))
            throw new IOException(Localizer.Get("DeveloperCacheBusy"));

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

        ValidateLocation(source);
        ValidateLocation(target);

        if (!PathsEqual(source, target))
        {
            if (File.Exists(target))
                throw new IOException(Localizer.Get("VirtualDiskMigrationTargetExists"));
            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
                throw new IOException(Localizer.Get("VirtualDiskMigrationTargetExists"));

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

    private sealed record CopyEntry(string Source, string Target, bool IsDirectory, long Length, FileAttributes Attributes);
    private sealed record SymlinkEntry(string Source, string Target, string LinkTarget, bool IsDirectory);

    internal async Task MoveAsync(
        string kind,
        string expectedSource,
        string target,
        bool isRestore,
        IProgress<ProgressUpdate>? progress,
        CancellationToken cancellationToken,
        Action? beforeConfigSwitch = null
    )
    {
        var source = Normalize(expectedSource);
        target = Normalize(target);

        long estimatedBytes = Directory.Exists(source)
            ? FileSystemCleaner.GetDirectorySize(source, cancellationToken)
            : 0;
        ValidateMove(kind, source, target, isRestore, estimatedBytes);

        // If already at the exact default folder (just clearing an explicit override pointing to default),
        // only update the config without touching any files.
        if (PathsEqual(source, target))
        {
            if (isRestore)
            {
                beforeConfigSwitch?.Invoke();
                ClearConfiguration(kind);
            }
            return;
        }

        var entries = new List<CopyEntry>();
        var symlinks = new List<SymlinkEntry>();
        long totalBytes = 0;

        if (Directory.Exists(source))
        {
            totalBytes = CollectTree(source, source, target, entries, symlinks, cancellationToken);
            // Re-check disk space with exact collected byte count.
            var drive = new DriveInfo(Path.GetPathRoot(target)!);
            if (totalBytes > 0 && drive.AvailableFreeSpace < totalBytes)
                throw new IOException(Localizer.Get("VirtualDiskMigrationNoSpace"));
        }

        var created = new List<(string Path, bool IsDirectory)>();
        var switched = false;
        long copiedBytes = 0;

        try
        {
            var targetExisted = Directory.Exists(target);
            if (!targetExisted)
            {
                Directory.CreateDirectory(target);
                created.Add((target, true));
            }

            var lastReportTick = Environment.TickCount64;
            var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
            try
            {
                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entry.IsDirectory)
                    {
                        if (!Directory.Exists(entry.Target))
                        {
                            Directory.CreateDirectory(entry.Target);
                            created.Add((entry.Target, true));
                        }
                        continue;
                    }

                    await CopyFileVerifiedAsync(entry, buffer, created, bytesJustCopied =>
                    {
                        copiedBytes += bytesJustCopied;
                        if (progress is not null && totalBytes > 0)
                        {
                            var now = Environment.TickCount64;
                            if (copiedBytes >= totalBytes || now - lastReportTick >= 100)
                            {
                                lastReportTick = now;
                                var percent = Math.Clamp(copiedBytes * 85.0 / totalBytes, 0, 85);
                                progress.Report(new ProgressUpdate(
                                    string.Format(
                                        Localizer.Get("DiskSpaceMoveProgressCopying"),
                                        ByteSize.Format(copiedBytes),
                                        ByteSize.Format(totalBytes),
                                        (int)Math.Round(Math.Clamp(copiedBytes * 100.0 / totalBytes, 0, 100))
                                    ),
                                    percent,
                                    copiedBytes
                                ));
                            }
                        }
                    }, cancellationToken);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            // Recreate internal symlinks after real files exist (e.g. Hugging Face snapshots -> blobs).
            foreach (var link in symlinks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parent = Path.GetDirectoryName(link.Target);
                if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                {
                    Directory.CreateDirectory(parent);
                    created.Add((parent, true));
                }

                if (link.IsDirectory)
                {
                    Directory.CreateSymbolicLink(link.Target, link.LinkTarget);
                    created.Add((link.Target, true));
                }
                else
                {
                    File.CreateSymbolicLink(link.Target, link.LinkTarget);
                    created.Add((link.Target, false));
                }
            }

            // Re-verify process guard and source before committing the configuration switch.
            cancellationToken.ThrowIfCancellationRequested();
            if (_isBusy(kind))
                throw new IOException(Localizer.Get("DeveloperCacheBusy"));

            var (currentBeforeSwitch, _) = ResolveCurrent(kind);
            if (!PathsEqual(currentBeforeSwitch, source))
                throw new IOException(Localizer.Get("DiskSpaceQueuedSourceChanged"));

            beforeConfigSwitch?.Invoke();

            if (isRestore)
                ClearConfiguration(kind);
            else
                ApplyConfiguration(kind, target);

            switched = true;
        }
        catch
        {
            if (!switched)
                RollBack(created);
            throw;
        }

        // Source is now obsolete; delete it on a best-effort basis without ever rolling back the committed target.
        if (Directory.Exists(source))
        {
            progress?.Report(new ProgressUpdate(Localizer.Get("DiskSpaceMoveProgressDeleting"), 90, copiedBytes));
            var leftovers = DeleteSourceBestEffort(source, entries, symlinks);
            if (leftovers.Count > 0)
            {
                Log.ZLogWarning($"Developer cache relocation '{kind}' switched to {target}, but left {leftovers.Count} locked item(s) at {source}: {string.Join("; ", leftovers.Take(20))}");
            }
        }

        progress?.Report(new ProgressUpdate("", 100, copiedBytes));
    }

    private long CollectTree(
        string rootSource,
        string currentSource,
        string currentTarget,
        List<CopyEntry> entries,
        List<SymlinkEntry> symlinks,
        CancellationToken ct
    )
    {
        long total = 0;
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
        };

        foreach (var info in new DirectoryInfo(currentSource).EnumerateFileSystemInfos("*", options))
        {
            ct.ThrowIfCancellationRequested();
            var targetPath = Path.Join(currentTarget, info.Name);

            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                var linkTarget = ResolveInternalLinkTarget(rootSource, currentSource, currentTarget, info);
                symlinks.Add(new SymlinkEntry(info.FullName, targetPath, linkTarget, info is DirectoryInfo));
                continue;
            }

            if (info is DirectoryInfo)
            {
                entries.Add(new CopyEntry(info.FullName, targetPath, IsDirectory: true, 0, info.Attributes));
                total = checked(total + CollectTree(rootSource, info.FullName, targetPath, entries, symlinks, ct));
            }
            else if (info is FileInfo file)
            {
                entries.Add(new CopyEntry(file.FullName, targetPath, IsDirectory: false, file.Length, file.Attributes));
                total = checked(total + file.Length);
            }
        }

        return total;
    }

    /// <summary>
    ///     Allows only symlinks whose final target stays strictly inside <paramref name="rootSource" />.
    ///     Any link pointing outside the cache root is rejected so relocation can never escape the cache.
    /// </summary>
    private static string ResolveInternalLinkTarget(
        string rootSource,
        string currentSource,
        string currentTarget,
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
        var rootTarget = ComputeRootTarget(rootSource, currentSource, currentTarget);
        return Normalize(Path.Join(rootTarget, relativeToRoot));
    }

    private static string ComputeRootTarget(string rootSource, string currentSource, string currentTarget)
    {
        if (PathsEqual(rootSource, currentSource))
            return currentTarget;
        var relative = Path.GetRelativePath(rootSource, currentSource);
        var depth = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Length;
        var root = currentTarget;
        for (var i = 0; i < depth; i++)
            root = Path.GetDirectoryName(root) ?? root;
        return root;
    }

    private static async Task CopyFileVerifiedAsync(
        CopyEntry entry,
        byte[] buffer,
        List<(string Path, bool IsDirectory)> created,
        Action<long> onBytesCopied,
        CancellationToken ct
    )
    {
        var sourceWriteUtc = File.GetLastWriteTimeUtc(entry.Source);
        await using (var input = new FileStream(entry.Source, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length, useAsync: true))
        await using (var output = new FileStream(entry.Target, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, useAsync: true))
        {
            created.Add((entry.Target, false));
            long written = 0;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                written += read;
                onBytesCopied(read);
            }
            await output.FlushAsync(ct);

            if (written != entry.Length)
                throw new IOException(Localizer.Get("VirtualDiskMigrationVerificationFailed"));
        }

        try
        {
            File.SetLastWriteTimeUtc(entry.Target, sourceWriteUtc);
            // Preserve read-only flag when present (e.g. Go module cache), without hidden/system surprises.
            if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(entry.Target, FileAttributes.ReadOnly);
        }
        catch
        {
            // Non-fatal metadata copy.
        }
    }

    private static void RollBack(List<(string Path, bool IsDirectory)> created)
    {
        for (var i = created.Count - 1; i >= 0; i--)
        {
            var (path, isDirectory) = created[i];
            try
            {
                if (isDirectory)
                {
                    if (Directory.Exists(path))
                    {
                        var attrs = File.GetAttributes(path);
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                        {
                            Directory.Delete(path, recursive: false);
                        }
                        else if (!Directory.EnumerateFileSystemEntries(path).Any())
                        {
                            File.SetAttributes(path, FileAttributes.Directory);
                            Directory.Delete(path, recursive: false);
                        }
                    }
                }
                else if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
            }
            catch
            {
                // Best effort rollback; source is untouched.
            }
        }
    }

    private static List<string> DeleteSourceBestEffort(
        string sourceRoot,
        List<CopyEntry> entries,
        List<SymlinkEntry> symlinks
    )
    {
        var leftovers = new List<string>();

        foreach (var link in symlinks)
        {
            try
            {
                if (link.IsDirectory)
                {
                    if (Directory.Exists(link.Source))
                        Directory.Delete(link.Source, recursive: false);
                }
                else if (File.Exists(link.Source))
                {
                    File.SetAttributes(link.Source, FileAttributes.Normal);
                    File.Delete(link.Source);
                }
            }
            catch (Exception ex)
            {
                leftovers.Add($"{link.Source} ({ex.Message})");
            }
        }

        foreach (var entry in entries)
        {
            if (entry.IsDirectory)
                continue;
            try
            {
                if (File.Exists(entry.Source))
                {
                    File.SetAttributes(entry.Source, FileAttributes.Normal);
                    File.Delete(entry.Source);
                }
            }
            catch (Exception ex)
            {
                leftovers.Add($"{entry.Source} ({ex.Message})");
            }
        }

        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (!entries[i].IsDirectory)
                continue;
            var dir = entries[i].Source;
            try
            {
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    File.SetAttributes(dir, FileAttributes.Directory);
                    Directory.Delete(dir, recursive: false);
                }
            }
            catch (Exception ex)
            {
                leftovers.Add($"{dir} ({ex.Message})");
            }
        }

        try
        {
            if (Directory.Exists(sourceRoot) && !Directory.EnumerateFileSystemEntries(sourceRoot).Any())
            {
                File.SetAttributes(sourceRoot, FileAttributes.Directory);
                Directory.Delete(sourceRoot, recursive: false);
            }
        }
        catch (Exception ex)
        {
            leftovers.Add($"{sourceRoot} ({ex.Message})");
        }

        return leftovers;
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

        _env.SetUser(GetSpec(kind).EnvVarName!, target);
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

        _env.SetUser(GetSpec(kind).EnvVarName!, null);
    }

    internal void ValidateLocation(string path)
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

        foreach (var root in new[] { User, Local, Roaming, Shared })
        {
            var normalizedRoot = Normalize(root);
            if (full.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                || normalizedRoot.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException(Localizer.Get("DeveloperCacheUnsafePath"));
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

    private string? ReadNpmrcCache()
    {
        var config = TryExpandConfiguredPath(_env.GetEffective("NPM_CONFIG_USERCONFIG"))
            ?? Normalize(Path.Join(User, ".npmrc"));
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
            var value = doc.Root?.Elements().SingleOrDefault(e => e.Name.LocalName == "localRepository")?.Value;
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
