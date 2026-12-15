namespace JeekWindowsOptimizer;

public enum RelocationRouteKind
{
    DirectoryJunction,
    UserFolderShellRedirect,
    DedicatedWsl,
    DedicatedDocker,
    DedicatedDeveloperCache,
}

internal sealed record UserFolderSpec(
    Guid FolderId,
    string CanonicalName,
    string NameKey,
    string DefaultPath,
    string? CurrentPath
);

internal sealed record RelocationRouteInfo(
    string SourcePath,
    string? MappedTargetPath,
    RelocationRouteKind Route,
    string? DedicatedItemNameKey,
    string? DedicatedKind,
    bool AllowJunctionFallback,
    bool IsUserProfileScoped,
    bool IsAlreadyRelocated,
    string? CurrentRelocatedTarget
);

/// <summary>
///     Injectable environment snapshot for <see cref="RelocationPathMapper" /> so both live execution
///     and isolated tests evaluate the exact same mapping and dedicated-migrator rules.
/// </summary>
internal sealed class RelocationPathMapperContext
{
    public required string SystemDriveRoot { get; init; }
    public required string UserProfile { get; init; }
    public required IReadOnlyList<UserFolderSpec> UserFolders { get; init; }
    public required IReadOnlyList<WslDistribution> WslDistributions { get; init; }
    public string? DockerDiskPath { get; init; }
    public required IReadOnlyList<(string Kind, string DefaultPath, string CurrentPath)> DeveloperCaches { get; init; }
    public Func<string, string?>? TryGetJunctionTarget { get; init; }

    public static RelocationPathMapperContext CreateLive()
    {
        var systemDrive = DiskSpaceItemManager.SystemDriveRoot;
        var userProfile = DirectoryJunction.NormalizeDisplayPath(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        );

        var userFolders = new UserFolderSpec[]
        {
            BuildUserFolder(KnownFolders.Desktop, "Desktop", "DesktopRelocationName", userProfile),
            BuildUserFolder(KnownFolders.Documents, "Documents", "DocumentsRelocationName", userProfile),
            BuildUserFolder(KnownFolders.Downloads, "Downloads", "DownloadsRelocationName", userProfile),
            BuildUserFolder(KnownFolders.Pictures, "Pictures", "PicturesRelocationName", userProfile),
            BuildUserFolder(KnownFolders.Music, "Music", "MusicRelocationName", userProfile),
            BuildUserFolder(KnownFolders.Videos, "Videos", "VideosRelocationName", userProfile),
        };

        List<WslDistribution> wslDistros;
        try { wslDistros = WslStorage.Discover(); }
        catch { wslDistros = []; }

        string? dockerPath;
        try { dockerPath = DockerDiskStorage.Discover(); }
        catch { dockerPath = null; }

        var devStorage = new DeveloperCacheRelocationStorage();
        var devCaches = new List<(string Kind, string DefaultPath, string CurrentPath)>(DeveloperCacheRelocationStorage.Specs.Length);
        foreach (var spec in DeveloperCacheRelocationStorage.Specs)
        {
            try
            {
                var def = devStorage.GetDefaultLocation(spec.Kind);
                var (cur, _) = devStorage.ResolveCurrent(spec.Kind);
                devCaches.Add((spec.Kind, def, string.IsNullOrWhiteSpace(cur) ? def : cur));
            }
            catch
            {
                // Ignore individual misconfigured environment variables.
            }
        }

        return new RelocationPathMapperContext
        {
            SystemDriveRoot = systemDrive,
            UserProfile = userProfile,
            UserFolders = userFolders,
            WslDistributions = wslDistros,
            DockerDiskPath = dockerPath,
            DeveloperCaches = devCaches,
            TryGetJunctionTarget = DirectoryJunction.TryGetTarget,
        };
    }

    private static UserFolderSpec BuildUserFolder(Guid id, string canonical, string nameKey, string userProfile)
    {
        var def = DirectoryJunction.NormalizeDisplayPath(Path.Join(userProfile, canonical));
        var cur = KnownFolders.GetPath(id);
        string? normalizedCur = null;
        if (!string.IsNullOrWhiteSpace(cur))
        {
            try { normalizedCur = DirectoryJunction.NormalizeDisplayPath(cur); }
            catch { normalizedCur = null; }
        }
        return new UserFolderSpec(id, canonical, nameKey, def, normalizedCur);
    }
}

/// <summary>
///     Unified path mapping &amp; relocation route resolver:
///     1) The 6 system user folders map to &lt;TargetDrive&gt;:\UserProfile\&lt;CanonicalName&gt; via Shell redirect.
///     2) Other subdirectories strictly under %USERPROFILE%\ map to &lt;TargetDrive&gt;:\UserProfile\&lt;RelPath&gt;
///        (identifying dedicated WSL/Docker/Developer &amp; Game Engine Cache migrators; all except WSL allow Junction fallback).
///     3) All other C: directories (including other users, Public, Games, Tools, ProgramData) preserve the exact
///        relative path structure with only the drive letter replaced.
///     Supports restoring to C: and cross-drive retargeting (D:\... -&gt; E:\...).
/// </summary>
internal static class RelocationPathMapper
{
    public const string UserProfileFolderName = DiskSpaceRelocationItem.TargetUserProfileFolder;

    public static string? NormalizeDriveRoot(string? driveInput)
    {
        if (string.IsNullOrWhiteSpace(driveInput))
            return null;
        var trimmed = driveInput.Trim();
        if (trimmed.Length == 1 && char.IsAsciiLetter(trimmed[0]))
            return $"{char.ToUpperInvariant(trimmed[0])}:\\";
        if (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
            return $"{char.ToUpperInvariant(trimmed[0])}:\\";
        return null;
    }

    public static RelocationRouteInfo Resolve(
        string sourcePath,
        string? targetDriveInput = null,
        RelocationPathMapperContext? context = null
    )
    {
        var ctx = context ?? RelocationPathMapperContext.CreateLive();
        var normalizedSource = DirectoryJunction.NormalizeDisplayPath(sourcePath);
        var targetDriveRoot = NormalizeDriveRoot(targetDriveInput);

        var junctionTarget = ctx.TryGetJunctionTarget?.Invoke(normalizedSource);
        var isAlreadyRelocated = !string.IsNullOrWhiteSpace(junctionTarget);
        var normalizedJunctionTarget = isAlreadyRelocated
            ? DirectoryJunction.NormalizeDisplayPath(junctionTarget!)
            : null;

        var systemDriveRoot = NormalizeDriveRoot(ctx.SystemDriveRoot) ?? @"C:\";
        var userProfile = DirectoryJunction.NormalizeDisplayPath(ctx.UserProfile);
        var isUnderUserProfile = IsStrictlyUnder(normalizedSource, userProfile);

        // 1. Check the 6 system user folders first (exact match against default or current redirected location).
        foreach (var uf in ctx.UserFolders)
        {
            if (PathsEqual(normalizedSource, uf.DefaultPath)
                || (!string.IsNullOrEmpty(uf.CurrentPath) && PathsEqual(normalizedSource, uf.CurrentPath)))
            {
                string? mapped = null;
                if (targetDriveRoot is not null)
                {
                    mapped = string.Equals(targetDriveRoot, systemDriveRoot, StringComparison.OrdinalIgnoreCase)
                        ? uf.DefaultPath
                        : DirectoryJunction.NormalizeDisplayPath(Path.Join(targetDriveRoot, UserProfileFolderName, uf.CanonicalName));
                }

                var relocated = !string.IsNullOrEmpty(uf.CurrentPath)
                    && !PathsEqual(uf.CurrentPath, uf.DefaultPath);

                return new RelocationRouteInfo(
                    normalizedSource,
                    mapped,
                    RelocationRouteKind.UserFolderShellRedirect,
                    uf.NameKey,
                    uf.CanonicalName,
                    AllowJunctionFallback: false,
                    IsUserProfileScoped: true,
                    IsAlreadyRelocated: relocated || isAlreadyRelocated,
                    CurrentRelocatedTarget: relocated ? uf.CurrentPath : normalizedJunctionTarget
                );
            }
        }

        // Compute mapped target path according to the unified path rules.
        var mappedTarget = targetDriveRoot is not null
            ? MapPath(normalizedSource, targetDriveRoot, systemDriveRoot, userProfile)
            : null;

        // 2. Check dedicated migrators (WSL -> Docker -> Developer & Game Engine Caches).
        //    Check both the anchor path and any relocated junction target.
        var matchCandidates = normalizedJunctionTarget is not null
            ? new[] { normalizedSource, normalizedJunctionTarget }
            : [normalizedSource];

        // 2a. WSL distributions: never allow raw Junction fallback.
        foreach (var distro in ctx.WslDistributions)
        {
            if (string.IsNullOrWhiteSpace(distro.Location))
                continue;
            var loc = DirectoryJunction.NormalizeDisplayPath(distro.Location);
            foreach (var candidate in matchCandidates)
            {
                if (PathsEqual(candidate, loc) || IsStrictlyUnder(loc, candidate) || IsStrictlyUnder(candidate, loc))
                {
                    return new RelocationRouteInfo(
                        normalizedSource,
                        mappedTarget,
                        RelocationRouteKind.DedicatedWsl,
                        "WslRelocation:" + distro.Id,
                        distro.Name,
                        AllowJunctionFallback: false,
                        IsUserProfileScoped: isUnderUserProfile,
                        IsAlreadyRelocated: isAlreadyRelocated,
                        CurrentRelocatedTarget: normalizedJunctionTarget
                    );
                }
            }
        }

        // 2b. Docker Desktop VHDX directory: dedicated migrator, allows Junction fallback after confirmation.
        if (!string.IsNullOrWhiteSpace(ctx.DockerDiskPath))
        {
            var dockerLoc = DirectoryJunction.NormalizeDisplayPath(ctx.DockerDiskPath);
            foreach (var candidate in matchCandidates)
            {
                if (PathsEqual(candidate, dockerLoc) || IsStrictlyUnder(dockerLoc, candidate) || IsStrictlyUnder(candidate, dockerLoc))
                {
                    return new RelocationRouteInfo(
                        normalizedSource,
                        mappedTarget,
                        RelocationRouteKind.DedicatedDocker,
                        "DockerMigrationName",
                        "Docker",
                        AllowJunctionFallback: true,
                        IsUserProfileScoped: isUnderUserProfile,
                        IsAlreadyRelocated: isAlreadyRelocated,
                        CurrentRelocatedTarget: normalizedJunctionTarget
                    );
                }
            }
        }

        // 2c. Developer & Game Engine Caches: dedicated env-var/config migrator, allows Junction fallback after confirmation.
        foreach (var (kind, defPath, curPath) in ctx.DeveloperCaches)
        {
            var normDef = DirectoryJunction.NormalizeDisplayPath(defPath);
            var normCur = DirectoryJunction.NormalizeDisplayPath(curPath);
            foreach (var candidate in matchCandidates)
            {
                if (PathsEqual(candidate, normDef)
                    || IsStrictlyUnder(normDef, candidate)
                    || PathsEqual(candidate, normCur)
                    || IsStrictlyUnder(normCur, candidate))
                {
                    return new RelocationRouteInfo(
                        normalizedSource,
                        mappedTarget,
                        RelocationRouteKind.DedicatedDeveloperCache,
                        "DeveloperRelocation" + kind + "Name",
                        kind,
                        AllowJunctionFallback: true,
                        IsUserProfileScoped: isUnderUserProfile,
                        IsAlreadyRelocated: isAlreadyRelocated,
                        CurrentRelocatedTarget: normalizedJunctionTarget
                    );
                }
            }
        }

        // 3. Default generic directory junction route.
        return new RelocationRouteInfo(
            normalizedSource,
            mappedTarget,
            RelocationRouteKind.DirectoryJunction,
            DedicatedItemNameKey: null,
            DedicatedKind: null,
            AllowJunctionFallback: true,
            IsUserProfileScoped: isUnderUserProfile || IsUnderNonSystemDriveUserProfile(normalizedSource, systemDriveRoot),
            IsAlreadyRelocated: isAlreadyRelocated,
            CurrentRelocatedTarget: normalizedJunctionTarget
        );
    }

    /// <summary>
    ///     Maps <paramref name="normalizedSource" /> to <paramref name="targetDriveRoot" />:
    ///     - Under current user's %USERPROFILE%\ -> &lt;TargetDrive&gt;:\UserProfile\&lt;RelPath&gt; (or stays under %USERPROFILE% when target is system drive)
    ///     - Under &lt;AnyDrive&gt;:\UserProfile\&lt;RelPath&gt; -> %USERPROFILE%\&lt;RelPath&gt; when restoring to system drive, or &lt;TargetDrive&gt;:\UserProfile\&lt;RelPath&gt; when moving to another drive
    ///     - Anything else (C:\Users\OtherUser\..., C:\Users\Public\..., C:\Games\Foo, C:\ProgramData\App, D:\Games\Foo) -> &lt;TargetDrive&gt;:\&lt;ExactRelPath&gt;
    /// </summary>
    public static string MapPath(
        string normalizedSource,
        string targetDriveRoot,
        string systemDriveRoot,
        string userProfile
    )
    {
        var full = DirectoryJunction.NormalizeDisplayPath(normalizedSource);
        var driveRoot = NormalizeDriveRoot(targetDriveRoot)
            ?? throw new ArgumentException($"Invalid target drive: {targetDriveRoot}", nameof(targetDriveRoot));
        var sysRoot = NormalizeDriveRoot(systemDriveRoot) ?? @"C:\";
        var profile = DirectoryJunction.NormalizeDisplayPath(userProfile);
        var targetIsSystem = string.Equals(driveRoot, sysRoot, StringComparison.OrdinalIgnoreCase);

        // Rule 2: strictly inside current user's %USERPROFILE%\
        var profilePrefix = profile + Path.DirectorySeparatorChar;
        if (full.StartsWith(profilePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var relative = full[profilePrefix.Length..];
            return targetIsSystem
                ? DirectoryJunction.NormalizeDisplayPath(Path.Join(profile, relative))
                : DirectoryJunction.NormalizeDisplayPath(Path.Join(driveRoot, UserProfileFolderName, relative));
        }

        // Already relocated under <NonSystemDrive>:\UserProfile\<rel>:
        // Restore to system drive maps back to %USERPROFILE%\<rel>; cross-drive retarget preserves UserProfile\<rel>.
        // A literal C:\UserProfile\* on the system drive is NOT a relocated user-profile folder and stays on Rule 3.
        var sourceRoot = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(sourceRoot))
        {
            var sourceIsSystem = string.Equals(sourceRoot, sysRoot, StringComparison.OrdinalIgnoreCase);
            var mappedPrefix = Path.Join(sourceRoot, UserProfileFolderName) + Path.DirectorySeparatorChar;
            if (!sourceIsSystem && full.StartsWith(mappedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var relative = full[mappedPrefix.Length..];
                return targetIsSystem
                    ? DirectoryJunction.NormalizeDisplayPath(Path.Join(profile, relative))
                    : DirectoryJunction.NormalizeDisplayPath(Path.Join(driveRoot, UserProfileFolderName, relative));
            }

            // Rule 3: All other directories keep exact relative structure with only drive letter replaced.
            var relativeToRoot = full.Length > sourceRoot.Length
                ? full[sourceRoot.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : "";
            if (relativeToRoot.Length > 0)
                return DirectoryJunction.NormalizeDisplayPath(Path.Join(driveRoot, relativeToRoot));
        }

        throw new ArgumentException($"Cannot map drive root or invalid path: {normalizedSource}", nameof(normalizedSource));
    }

    private static bool IsUnderNonSystemDriveUserProfile(string normalizedPath, string systemDriveRoot)
    {
        var root = Path.GetPathRoot(normalizedPath);
        if (string.IsNullOrEmpty(root)
            || string.Equals(root, systemDriveRoot, StringComparison.OrdinalIgnoreCase))
            return false;
        var prefix = Path.Join(root, UserProfileFolderName) + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool PathsEqual(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal static bool IsStrictlyUnder(string candidate, string ancestor)
    {
        var prefix = ancestor.EndsWith('\\') ? ancestor : ancestor + "\\";
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && candidate.Length > prefix.Length;
    }
}
