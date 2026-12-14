using JeekTools;

namespace JeekWindowsOptimizer;

public enum DiskPathTier
{
    Tier0Blocked = 0,
    Tier1HighRisk = 1,
    Tier2Standard = 2,
}

public enum DiskPathAction
{
    Inspect,
    Relocate,
    Restore,
    Delete,
    DeleteLinkOnly,
    DeleteLinkAndTarget,
}

internal sealed record DiskPathGuardResult(
    string NormalizedPath,
    DiskPathTier Tier,
    string ReasonCode,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<LockingProcessInfo> LockingProcesses,
    IReadOnlyList<RegisteredServiceMatch> MatchingServices
)
{
    public bool IsBlocked => Tier == DiskPathTier.Tier0Blocked;
    public bool RequiresHighRiskConfirm => Tier == DiskPathTier.Tier1HighRisk;
}

/// <summary>
///     Injectable path environment for <see cref="DiskPathGuard" /> so unit probes can verify
///     all Tier 0 / Tier 1 / Tier 2 rules without depending on machine-specific paths.
/// </summary>
internal sealed class DiskPathGuardContext
{
    public required string SystemDriveRoot { get; init; }
    public required string WindowsDir { get; init; }
    public required string ProgramFilesDir { get; init; }
    public required string ProgramFilesX86Dir { get; init; }
    public required string ProgramDataDir { get; init; }
    public required string UsersRootDir { get; init; }
    public required string UserProfileDir { get; init; }
    public required string LocalAppDataDir { get; init; }
    public required string RoamingAppDataDir { get; init; }
    public required string LocalLowAppDataDir { get; init; }
    public required IReadOnlyList<string> AppOwnedPaths { get; init; }
    public string? CurrentProcessPath { get; init; }
    public Func<string, bool>? DirectoryHasEntries { get; init; }
    public Func<string, IReadOnlyList<LockingProcessInfo>>? DetectLocks { get; init; }
    public Func<string, IReadOnlyList<RegisteredServiceMatch>>? DetectServices { get; init; }
    public Func<string, bool>? IsManagedRelocatedJunction { get; init; }

    public static DiskPathGuardContext CreateLive()
    {
        var sysDrive = DiskSpaceItemManager.SystemDriveRoot;
        var winDir = SafeNorm(Environment.GetFolderPath(Environment.SpecialFolder.Windows), Path.Join(sysDrive, "Windows"));
        var pf = SafeNorm(Environment.GetEnvironmentVariable("ProgramW6432")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Path.Join(sysDrive, "Program Files"));
        var pf86 = SafeNorm(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Path.Join(sysDrive, "Program Files (x86)"));
        var progData = SafeNorm(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Path.Join(sysDrive, "ProgramData"));
        var userProfile = SafeNorm(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Path.Join(sysDrive, "Users", Environment.UserName));
        var usersRoot = Path.GetDirectoryName(userProfile) ?? Path.Join(sysDrive, "Users");
        var localApp = SafeNorm(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Path.Join(userProfile, "AppData", "Local"));
        var roamingApp = SafeNorm(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Path.Join(userProfile, "AppData", "Roaming"));
        var localLow = DirectoryJunction.NormalizeDisplayPath(Path.Join(userProfile, "AppData", "LocalLow"));

        var appOwned = new List<string>();
        AddIfValid(appOwned, AppPaths.ProgramDir);
        AddIfValid(appOwned, AppSettingsStore.LocalConfigDir);
        AddIfValid(appOwned, Path.GetDirectoryName(AppSettingsStore.LocalConfigDir));
        AddIfValid(appOwned, AppSettingsStore.CurrentRoamingConfigDir);
        if (!string.IsNullOrWhiteSpace(LogManager.CurrentRollingLogFile))
            AddIfValid(appOwned, Path.GetDirectoryName(LogManager.CurrentRollingLogFile));
        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
            AddIfValid(appOwned, Path.GetDirectoryName(Environment.ProcessPath));

        return new DiskPathGuardContext
        {
            SystemDriveRoot = sysDrive,
            WindowsDir = winDir,
            ProgramFilesDir = pf,
            ProgramFilesX86Dir = pf86,
            ProgramDataDir = progData,
            UsersRootDir = SafeNorm(usersRoot, Path.Join(sysDrive, "Users")),
            UserProfileDir = userProfile,
            LocalAppDataDir = localApp,
            RoamingAppDataDir = roamingApp,
            LocalLowAppDataDir = localLow,
            AppOwnedPaths = appOwned.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            CurrentProcessPath = string.IsNullOrWhiteSpace(Environment.ProcessPath)
                ? null
                : SafeNorm(Environment.ProcessPath, ""),
            DirectoryHasEntries = DefaultDirectoryHasEntries,
            DetectLocks = path => FileLockDetector.DetectLockingProcesses(path, includeCurrentProcess: false),
            DetectServices = FileLockDetector.DetectRegisteredServices,
            IsManagedRelocatedJunction = AppSettingsStore.IsManagedRelocatedSource,
        };
    }

    private static bool DefaultDirectoryHasEntries(string path)
    {
        try
        {
            if (!Directory.Exists(path) || FileSystemCleaner.IsReparsePoint(path))
                return false;
            return Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch
        {
            // Conservative: unreadable directory may contain data.
            return true;
        }
    }

    private static string SafeNorm(string? value, string fallback)
    {
        var candidate = string.IsNullOrWhiteSpace(value) ? fallback : value;
        try { return DirectoryJunction.NormalizeDisplayPath(candidate); }
        catch { return fallback; }
    }

    private static void AddIfValid(List<string> list, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try { list.Add(DirectoryJunction.NormalizeDisplayPath(path)); }
        catch { }
    }
}

/// <summary>
///     Three-tier safety guard enforced across the backend engines and MCP surface:
///     Tier 0 (Blocked, never bypassable), Tier 1 (HighRisk, explicit confirmation required),
///     Tier 2 (Standard).
/// </summary>
internal static class DiskPathGuard
{
    private static readonly string[] SystemMetadataDirs =
    [
        "$Recycle.Bin",
        "System Volume Information",
        "Recovery",
        "Boot",
        "$WinREAgent",
    ];

    private static readonly string[] SystemMetadataFiles =
    [
        "pagefile.sys",
        "hiberfil.sys",
        "swapfile.sys",
        "bootmgr",
        "BOOTNXT",
        "DumpStack.log",
        "DumpStack.log.tmp",
    ];

    private static readonly string[] UserProfileCompatibilityJunctions =
    [
        "Application Data",
        "Cookies",
        "Local Settings",
        "My Documents",
        "NetHood",
        "PrintHood",
        "Recent",
        "SendTo",
        "Start Menu",
        "Templates",
        @"AppData\Local\Application Data",
        @"AppData\Local\History",
        @"AppData\Local\Temporary Internet Files",
        @"Documents\My Music",
        @"Documents\My Pictures",
        @"Documents\My Videos",
    ];

    private static readonly string[] ProgramDataCompatibilityJunctions =
    [
        "Application Data",
        "Desktop",
        "Documents",
        "Start Menu",
        "Templates",
    ];

    public static DiskPathGuardResult Evaluate(
        string? rawPath,
        DiskPathAction action,
        bool includeRuntimeChecks = false,
        DiskPathGuardContext? context = null
    )
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return Blocked(rawPath ?? "", "InvalidPath", "Path must be fully qualified.");
        }

        var trimmed = rawPath.Trim();
        var slashNormalized = trimmed.Replace('/', '\\');
        if (!Path.IsPathFullyQualified(slashNormalized)
            && !slashNormalized.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return Blocked(rawPath, "InvalidPath", "Path must be fully qualified.");
        }

        string path;
        try
        {
            path = DirectoryJunction.NormalizeDisplayPath(trimmed);
        }
        catch (Exception ex)
        {
            return Blocked(rawPath, "InvalidPath", $"Invalid path: {ex.Message}");
        }

        if (!DirectoryJunction.IsStandardLocalDrivePath(path))
        {
            return Blocked(
                path,
                "UnsupportedPath",
                "Only standard local drive paths (e.g. C:\\...) are supported; UNC and device paths are blocked."
            );
        }

        var ctx = context ?? DiskPathGuardContext.CreateLive();

        // ---------------- Tier 0 (Blocked, cannot be bypassed) ----------------

        // 1. Drive root (e.g. C:\, D:\)
        var driveRoot = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(driveRoot)
            || string.Equals(path.TrimEnd('\\'), driveRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            return Blocked(path, "DriveRoot", "Drive roots cannot be relocated or deleted.");
        }

        // 2. System metadata on any drive root ($Recycle.Bin, System Volume Information, Recovery, Boot, pagefile.sys, hiberfil.sys, swapfile.sys, ...)
        foreach (var metaDir in SystemMetadataDirs)
        {
            var fullMeta = DirectoryJunction.NormalizeDisplayPath(Path.Join(driveRoot, metaDir));
            if (IsSameOrDescendant(path, fullMeta))
                return Blocked(path, "SystemMetadata", $"Protected NTFS/Windows metadata path ({metaDir}).");
        }
        foreach (var metaFile in SystemMetadataFiles)
        {
            var fullMeta = DirectoryJunction.NormalizeDisplayPath(Path.Join(driveRoot, metaFile));
            if (PathsEqual(path, fullMeta))
                return Blocked(path, "SystemMetadata", $"Protected Windows system file ({metaFile}).");
        }

        // 3. C:\Windows and ALL of its subdirectories
        if (IsSameOrDescendant(path, ctx.WindowsDir))
            return Blocked(path, "WindowsDirectory", "Windows system directory and its subdirectories are protected.");

        // 4. Program Files / Program Files (x86) / ProgramData roots themselves & WindowsApps (and all descendants)
        if (PathsEqual(path, ctx.ProgramFilesDir)
            || PathsEqual(path, ctx.ProgramFilesX86Dir)
            || PathsEqual(path, ctx.ProgramDataDir))
        {
            return Blocked(path, "ProtectedRoot", "System application root directory cannot be relocated or deleted.");
        }

        var windowsApps = DirectoryJunction.NormalizeDisplayPath(Path.Join(ctx.ProgramFilesDir, "WindowsApps"));
        if (IsSameOrDescendant(path, windowsApps))
            return Blocked(path, "WindowsAppsDirectory", "WindowsApps Store package directory is protected.");

        // 5. System compatibility junctions (C:\Documents and Settings, C:\Users\All Users, Default User, legacy profile/ProgramData junctions)
        if (IsSystemCompatibilityJunction(path, ctx))
            return Blocked(path, "SystemCompatibilityJunction", "Windows compatibility junction cannot be modified.");

        // 6. C:\Users, %USERPROFILE%, Default, Public, All Users roots themselves
        var defaultUserRoot = DirectoryJunction.NormalizeDisplayPath(Path.Join(ctx.UsersRootDir, "Default"));
        var publicUserRoot = DirectoryJunction.NormalizeDisplayPath(Path.Join(ctx.UsersRootDir, "Public"));
        var allUsersRoot = DirectoryJunction.NormalizeDisplayPath(Path.Join(ctx.UsersRootDir, "All Users"));
        if (PathsEqual(path, ctx.UsersRootDir)
            || PathsEqual(path, ctx.UserProfileDir)
            || PathsEqual(path, defaultUserRoot)
            || PathsEqual(path, publicUserRoot)
            || PathsEqual(path, allUsersRoot))
        {
            return Blocked(path, "ProtectedUserRoot", "User profile root directory cannot be relocated or deleted.");
        }

        // 7. AppData / AppData\Local / AppData\Roaming / AppData\LocalLow roots themselves
        var appDataRoot = DirectoryJunction.NormalizeDisplayPath(Path.Join(ctx.UserProfileDir, "AppData"));
        if (PathsEqual(path, appDataRoot)
            || PathsEqual(path, ctx.LocalAppDataDir)
            || PathsEqual(path, ctx.RoamingAppDataDir)
            || PathsEqual(path, ctx.LocalLowAppDataDir)
            || IsAnyUserAppDataRoot(path, ctx.UsersRootDir))
        {
            return Blocked(path, "ProtectedAppDataRoot", "AppData container root cannot be relocated or deleted directly.");
        }

        // 8. Current process executable and all its ancestors
        if (!string.IsNullOrWhiteSpace(ctx.CurrentProcessPath))
        {
            var procPath = DirectoryJunction.NormalizeDisplayPath(ctx.CurrentProcessPath);
            if (IsSameOrDescendant(procPath, path) || IsSameOrDescendant(path, Path.GetDirectoryName(procPath) ?? procPath))
                return Blocked(path, "CurrentProcessAncestor", "Directory contains the currently running optimizer process.");
        }

        // 9. App's own program, config, and log directories, their ancestors, and their descendants
        foreach (var appPath in ctx.AppOwnedPaths)
        {
            if (string.IsNullOrWhiteSpace(appPath))
                continue;
            if (IsSameOrDescendant(path, appPath) || IsSameOrDescendant(appPath, path))
                return Blocked(path, "AppSelfPath", "Application installation, configuration, or log directory is protected.");
        }

        // ---------------- Tier 1 (HighRisk, explicit confirmation required) ----------------
        var reasons = new List<string>();
        var primaryCode = "Standard";

        void AddHighRisk(string code, string reason)
        {
            if (primaryCode == "Standard")
                primaryCode = code;
            reasons.Add(reason);
        }

        if (IsStrictlyUnder(path, ctx.ProgramFilesDir) || IsStrictlyUnder(path, ctx.ProgramFilesX86Dir))
            AddHighRisk("ProgramFilesSubdirectory", "Directory is inside Program Files; installed applications may require services/processes to be stopped first.");
        else if (IsStrictlyUnder(path, ctx.ProgramDataDir))
            AddHighRisk("ProgramDataSubdirectory", "Directory is inside ProgramData; shared application data or services may depend on it.");
        else if (IsStrictlyUnder(path, ctx.LocalAppDataDir)
                 || IsStrictlyUnder(path, ctx.RoamingAppDataDir)
                 || IsStrictlyUnder(path, ctx.LocalLowAppDataDir)
                 || IsUnderAnyUserAppDataSubdir(path, ctx.UsersRootDir))
            AddHighRisk("AppDataSubdirectory", "Directory is inside AppData; active applications may lock files inside it.");

        IReadOnlyList<LockingProcessInfo> lockingProcesses = [];
        IReadOnlyList<RegisteredServiceMatch> matchingServices = [];

        if (includeRuntimeChecks)
        {
            if (ctx.DetectLocks is not null)
            {
                lockingProcesses = ctx.DetectLocks(path);
                if (lockingProcesses.Count > 0)
                {
                    var sample = string.Join(", ", lockingProcesses.Take(5).Select(p => $"{p.ProcessName}({p.ProcessId})"));
                    AddHighRisk("LockedByProcess", $"Active process(es) are using files or executables under this path: {sample}.");
                }
            }

            if (ctx.DetectServices is not null)
            {
                matchingServices = ctx.DetectServices(path);
                if (matchingServices.Count > 0)
                {
                    var sample = string.Join(", ", matchingServices.Take(5).Select(s => s.ServiceName));
                    AddHighRisk("RegisteredServiceBinary", $"Registered Windows service(s) reference binaries under this path: {sample}.");
                }
            }
        }

        if (action == DiskPathAction.DeleteLinkAndTarget)
        {
            AddHighRisk("DeleteRelocatedTarget", "Permanently deletes both the C: junction link and the relocated data on the target drive.");
        }
        else if (action == DiskPathAction.Delete)
        {
            var hasEntries = ctx.DirectoryHasEntries?.Invoke(path) ?? false;
            if (hasEntries)
                AddHighRisk("NonEmptyPermanentDelete", "Permanently deletes a non-empty directory without sending it to the Recycle Bin.");
        }

        if (reasons.Count > 0)
        {
            return new DiskPathGuardResult(
                path,
                DiskPathTier.Tier1HighRisk,
                primaryCode,
                reasons,
                lockingProcesses,
                matchingServices
            );
        }

        // ---------------- Tier 2 (Standard) ----------------
        return new DiskPathGuardResult(
            path,
            DiskPathTier.Tier2Standard,
            "Standard",
            [],
            lockingProcesses,
            matchingServices
        );
    }

    private static bool IsSystemCompatibilityJunction(string path, DiskPathGuardContext ctx)
    {
        var sysDrive = RelocationPathMapper.NormalizeDriveRoot(ctx.SystemDriveRoot) ?? @"C:\";
        if (PathsEqual(path, DirectoryJunction.NormalizeDisplayPath(Path.Join(sysDrive, "Documents and Settings")))
            || PathsEqual(path, DirectoryJunction.NormalizeDisplayPath(Path.Join(ctx.UsersRootDir, "All Users")))
            || PathsEqual(path, DirectoryJunction.NormalizeDisplayPath(Path.Join(ctx.UsersRootDir, "Default User"))))
            return true;

        foreach (var rel in ProgramDataCompatibilityJunctions)
        {
            var full = DirectoryJunction.NormalizeDisplayPath(Path.Join(ctx.ProgramDataDir, rel));
            if (PathsEqual(path, full))
                return true;
        }

        // Match under %USERPROFILE% and under any C:\Users\<user>\
        foreach (var rel in UserProfileCompatibilityJunctions)
        {
            var full = DirectoryJunction.NormalizeDisplayPath(Path.Join(ctx.UserProfileDir, rel));
            if (PathsEqual(path, full))
                return true;
        }

        var usersPrefix = ctx.UsersRootDir + Path.DirectorySeparatorChar;
        if (path.StartsWith(usersPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var rest = path[usersPrefix.Length..];
            var slash = rest.IndexOf('\\');
            if (slash > 0 && slash + 1 < rest.Length)
            {
                var afterUser = rest[(slash + 1)..];
                foreach (var rel in UserProfileCompatibilityJunctions)
                {
                    if (string.Equals(afterUser, rel, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }

        // Dynamic fallback: hidden + system directory junction under Users/ProgramData not managed by us.
        try
        {
            if ((IsStrictlyUnder(path, ctx.UsersRootDir) || IsStrictlyUnder(path, ctx.ProgramDataDir))
                && (ctx.IsManagedRelocatedJunction is null || !ctx.IsManagedRelocatedJunction(path))
                && Directory.Exists(path))
            {
                var attrs = File.GetAttributes(path);
                const FileAttributes sysHiddenReparse = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden;
                if ((attrs & sysHiddenReparse) == sysHiddenReparse && DirectoryJunction.Exists(path))
                {
                    var target = DirectoryJunction.TryGetTarget(path);
                    // Windows compatibility junctions point back onto the system drive (e.g. C:\ProgramData, AppData\Roaming).
                    if (!string.IsNullOrEmpty(target) && DiskSpaceItemManager.IsOnSystemDrive(target))
                        return true;
                }
            }
        }
        catch
        {
            // Ignore IO errors during heuristic check.
        }

        return false;
    }

    private static bool IsAnyUserAppDataRoot(string path, string usersRoot)
    {
        var prefix = usersRoot + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var rest = path[prefix.Length..];
        var slash = rest.IndexOf('\\');
        if (slash <= 0 || slash + 1 >= rest.Length)
            return false;

        var afterUser = rest[(slash + 1)..];
        return afterUser.Equals("AppData", StringComparison.OrdinalIgnoreCase)
            || afterUser.Equals(@"AppData\Local", StringComparison.OrdinalIgnoreCase)
            || afterUser.Equals(@"AppData\Roaming", StringComparison.OrdinalIgnoreCase)
            || afterUser.Equals(@"AppData\LocalLow", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUnderAnyUserAppDataSubdir(string path, string usersRoot)
    {
        var prefix = usersRoot + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var rest = path[prefix.Length..];
        var slash = rest.IndexOf('\\');
        if (slash <= 0 || slash + 1 >= rest.Length)
            return false;

        var afterUser = rest[(slash + 1)..];
        return afterUser.StartsWith(@"AppData\Local\", StringComparison.OrdinalIgnoreCase)
            || afterUser.StartsWith(@"AppData\Roaming\", StringComparison.OrdinalIgnoreCase)
            || afterUser.StartsWith(@"AppData\LocalLow\", StringComparison.OrdinalIgnoreCase);
    }

    private static DiskPathGuardResult Blocked(string normalizedPath, string code, string reason) =>
        new(normalizedPath, DiskPathTier.Tier0Blocked, code, [reason], [], []);

    internal static bool PathsEqual(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal static bool IsSameOrDescendant(string candidate, string ancestor)
    {
        if (PathsEqual(candidate, ancestor))
            return true;
        return IsStrictlyUnder(candidate, ancestor);
    }

    internal static bool IsStrictlyUnder(string candidate, string ancestor)
    {
        var prefix = ancestor.EndsWith('\\') ? ancestor : ancestor + "\\";
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && candidate.Length > prefix.Length;
    }
}
