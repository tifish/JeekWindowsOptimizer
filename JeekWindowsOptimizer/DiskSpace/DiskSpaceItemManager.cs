using JeekTools;

namespace JeekWindowsOptimizer;

/// <summary>
///     Builds the Disk Space tab's item list and answers drive questions. Items are
///     hand-written classes because each one talks to a different subsystem; there
///     is no data-driven variant yet.
/// </summary>
public static class DiskSpaceItemManager
{
    public static string SystemDriveRoot =>
        Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))
        ?? @"C:\";

    /// <summary>Bare system drive letter ("C") for user-facing text such as the tab title.</summary>
    public static string SystemDriveLetter => SystemDriveRoot.TrimEnd('\\', ':');

    /// <summary>Formats a localized template that may contain a {0} placeholder for the system drive letter.</summary>
    public static string FormatWithSystemDrive(string template) =>
        template.Contains("{0}") ? string.Format(template, SystemDriveLetter) : template;

    public static List<DiskSpaceItem> CreateItems()
    {
        return
        [
            // Everyday caches and diagnostic leftovers.
            new RecycleBinCleanupItem(),
            new TempFilesCleanupItem(),
            new BrowserCacheCleanupItem("Edge"),
            new BrowserCacheCleanupItem("Chrome"),
            new AppCacheCleanupItem("RdpCache"),
            new ElectronUpdaterCleanupItem(),
            new AppCacheCleanupItem("SteamCache"),
            new AppCacheCleanupItem("EpicGamesCache"),
            new AppCacheCleanupItem("DiscordCache"),
            new AppCacheCleanupItem("SpotifyCache"),
            new AppCacheCleanupItem("WeChatCache"),
            new WindowsLogsCleanupItem(),
            new UserCrashDumpsCleanupItem(),
            new CrashDumpsCleanupItem(),

            // Downloaded/extracted installers, shader caches, followed by Windows update caches.
            new AppCacheCleanupItem("ShaderCache"),
            new GraphicsInstallerCleanupItem("NvidiaDownloader"),
            new GraphicsInstallerCleanupItem("NvidiaRoot"),
            new GraphicsInstallerCleanupItem("NvidiaInstaller"),
            new GraphicsInstallerCleanupItem("AmdRoot"),
            new DeliveryOptimizationCacheCleanupItem(),
            new WindowsUpdateCacheCleanupItem(),
            new LcuCleanupItem(),

            // Repair/rollback data and system features require more consideration.
            new InstallerBaselineCleanupItem(),
            new OldDriversCleanupItem(),
            new PreviousInstallationCleanupItem(),
            new ShadowCopiesCleanupItem(),
            new HibernationDiskSpaceItem(),

            // Developer caches are separate from routine system cleanup; low-risk leftovers and download caches default checked.
            new NuGetCacheCleanupItem(packages: false),
            new NuGetCacheCleanupItem(packages: true),
            // Listed one by one: the order is a display decision, not the order of the
            // kind list, and slicing that list moves rows whenever a kind is added.
            new DeveloperCacheCleanupItem("Pip"),
            new DeveloperCacheCleanupItem("Uv"),
            new DeveloperCacheCleanupItem("Npm"),
            new DeveloperCacheCleanupItem("Npx"),
            new PnpmStoreCleanupItem(),
            new DeveloperCacheCleanupItem("Yarn"),
            new DeveloperCacheCleanupItem("Bun"),
            new DeveloperCacheCleanupItem("Gradle"),
            new DeveloperCacheCleanupItem("GradleDistributions"),
            new DeveloperCacheCleanupItem("Maven"),
            new DeveloperCacheCleanupItem("Cargo"),
            new DeveloperCacheCleanupItem("GoBuild"),
            new DeveloperCacheCleanupItem("GoMod"),
            new DeveloperCacheCleanupItem("Pub"),
            new DeveloperCacheCleanupItem("Playwright"),
            new DeveloperCacheCleanupItem("HuggingFace"),
            new DeveloperCacheCleanupItem("UnrealEngine"),
            new DeveloperCacheCleanupItem("AzureFunctionsTools"),
            new DeveloperCacheCleanupItem("JetBrains"),
            new DeveloperCacheCleanupItem("VsComponentModel"),
            new DeveloperCacheCleanupItem("VsCode"),
            new AppCacheCleanupItem("ElectronAiEditors"),
            new DeveloperCacheCleanupItem("PackageCache"),
            new DeveloperCacheCleanupItem("PackageManagers"),

            // AI CLI and developer tool historical versions & updater leftovers (keep latest only).
            new AiToolVersionCleanupItem("CodexStandalone"),
            new AiToolVersionCleanupItem("CodexSandboxRunner"),
            new AiToolVersionCleanupItem("ClaudeCodeVersions"),
            new AiToolVersionCleanupItem("GrokCli"),
            new AiToolVersionCleanupItem("AntigravityCli"),
            new AiToolVersionCleanupItem("T3Code"),

            // User folder relocation (Shell Known Folders).
            new UserFolderRelocationItem(
                KnownFolders.Desktop,
                "Desktop",
                "DesktopRelocationName",
                "DesktopRelocationDescription"
            ),
            new UserFolderRelocationItem(
                KnownFolders.Documents,
                "Documents",
                "DocumentsRelocationName",
                "DocumentsRelocationDescription"
            ),
            new UserFolderRelocationItem(
                KnownFolders.Downloads,
                "Downloads",
                "DownloadsRelocationName",
                "DownloadsRelocationDescription"
            ),
            new UserFolderRelocationItem(
                KnownFolders.Pictures,
                "Pictures",
                "PicturesRelocationName",
                "PicturesRelocationDescription"
            ),
            new UserFolderRelocationItem(
                KnownFolders.Music,
                "Music",
                "MusicRelocationName",
                "MusicRelocationDescription"
            ),
            new UserFolderRelocationItem(
                KnownFolders.Videos,
                "Videos",
                "VideosRelocationName",
                "VideosRelocationDescription"
            ),

            // System file relocation.
            new PagingFileRelocationItem(),

            // Developer environment & cache relocation (dynamically discovered).
            .. WslStorage.Discover()
                .Where(d => !d.Name.Equals("docker-desktop", StringComparison.OrdinalIgnoreCase))
                .Select(d => new WslRelocationItem(d)),
            .. DockerDiskStorage.Discover() is not null
                ? [new DockerRelocationItem()]
                : Array.Empty<DiskSpaceItem>(),
            .. DeveloperCacheRelocationStorage.Discover(),
        ];
    }

    public static bool IsOnSystemDrive(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;

        var root = Path.GetPathRoot(path);
        return string.Equals(root, SystemDriveRoot, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Ready fixed NTFS drives, system drive included, largest free space first.
    ///     Each relocation item drops the drive it currently sits on.
    /// </summary>
    public static List<DriveOption> GetTargetDrives()
    {
        var drives = new List<DriveOption>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                    continue;
                if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool? isSsd = drive.TryIsSSD(out var ssd) ? ssd : null;
                drives.Add(new DriveOption(drive.Name, drive.AvailableFreeSpace, isSsd));
            }
            catch
            {
                // Drive vanished or is not accessible.
            }
        }

        return drives.OrderByDescending(d => d.FreeBytes).ToList();
    }

    public readonly record struct DriveUsage(string Letter, long TotalBytes, long FreeBytes)
    {
        public long UsedBytes => TotalBytes - FreeBytes;
        public double UsedPercent => TotalBytes > 0 ? UsedBytes * 100d / TotalBytes : 0;
    }

    public static DriveUsage? GetSystemDriveUsage()
    {
        try
        {
            var drive = new DriveInfo(SystemDriveRoot);
            return new DriveUsage(
                drive.Name.TrimEnd('\\', ':'),
                drive.TotalSize,
                drive.AvailableFreeSpace
            );
        }
        catch
        {
            return null;
        }
    }
}
