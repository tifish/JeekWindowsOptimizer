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

    /// <summary>Extracts the bare uppercase drive letter (e.g. "D") from <paramref name="path" />, falling back to <see cref="SystemDriveLetter" />.</summary>
    public static string GetDriveLetter(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            var root = Path.GetPathRoot(path);
            if (!string.IsNullOrWhiteSpace(root))
            {
                var letter = root.TrimEnd('\\', ':');
                if (letter.Length == 1 && char.IsAsciiLetter(letter[0]))
                    return char.ToUpperInvariant(letter[0]).ToString();
            }
        }
        return SystemDriveLetter;
    }

    /// <summary>Formats a localized template that may contain a {0} placeholder for the specified drive letter.</summary>
    public static string FormatWithDrive(string template, string driveLetter) =>
        template.Contains("{0}") ? string.Format(template, driveLetter) : template;

    /// <summary>Formats a localized template with {0} as the drive letter and {1} as an additional argument.</summary>
    public static string FormatWithDrive(string template, string driveLetter, object? arg1) =>
        template.Contains("{1}") ? string.Format(template, driveLetter, arg1)
        : template.Contains("{0}") ? string.Format(template, arg1)
        : template;

    /// <summary>Formats a localized template with {0} as the drive letter and {1}/{2} as additional arguments.</summary>
    public static string FormatWithDrive(string template, string driveLetter, object? arg1, object? arg2) =>
        template.Contains("{2}") ? string.Format(template, driveLetter, arg1, arg2)
        : template.Contains("{1}") ? string.Format(template, arg1, arg2)
        : template;

    /// <summary>Formats a localized template that may contain a {0} placeholder for the system drive letter.</summary>
    public static string FormatWithSystemDrive(string template) =>
        FormatWithDrive(template, SystemDriveLetter);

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
            new ReservedStorageCleanupItem(),
            new SearchIndexCleanupItem(),
            new HibernationDiskSpaceItem(),

            // Developer caches are separate from routine system cleanup; low-risk leftovers and download caches default checked.
            new NuGetCacheCleanupItem(packages: false),
            new NuGetCacheCleanupItem(packages: true),
            // Listed one by one: the order is a display decision, not the order of the
            // kind list, and slicing that list moves rows whenever a kind is added.
            new DeveloperCacheCleanupItem("Pip"),
            new DeveloperCacheCleanupItem("Uv"),
            new DeveloperCacheCleanupItem("Conda"),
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
            new DeveloperCacheCleanupItem("AzureFunctionsTools"),
            new DeveloperCacheCleanupItem("JetBrains"),
            new DeveloperCacheCleanupItem("VsComponentModel"),
            new DeveloperCacheCleanupItem("VsCode"),
            new AppCacheCleanupItem("ElectronAiEditors"),
            new DeveloperCacheCleanupItem("PackageCache"),
            new DeveloperCacheCleanupItem("PackageManagers"),
            new DockerBuildCacheCleanupItem(),
            new VirtualDiskCompactCleanupItem(),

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
            // Dynamic WSL, Docker, and developer-cache relocation items are discovered asynchronously during scan.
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

    public static List<DriveOption> GetTargetDrivesExcluding(string? excludedDriveRoot)
    {
        var excluded = RelocationPathMapper.NormalizeDriveRoot(excludedDriveRoot);
        var all = GetTargetDrives();
        if (string.IsNullOrEmpty(excluded))
            return all;
        return all
            .Where(d => !string.Equals(d.Root, excluded, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    ///     Projects already-enumerated <see cref="Views.AnalyzableDriveOption" /> snapshots into
    ///     fixed NTFS <see cref="DriveOption" /> relocation targets without re-querying DriveInfo/SSD IOCTLs.
    /// </summary>
    public static List<DriveOption> ToTargetDrives(IEnumerable<Views.AnalyzableDriveOption> analyzableDrives) =>
        analyzableDrives
            .Where(d => d.DriveType == DriveType.Fixed
                && string.Equals(d.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            .Select(d => new DriveOption(d.Root, d.FreeBytes, d.IsSsd))
            .OrderByDescending(d => d.FreeBytes)
            .ToList();

    /// <summary>
    ///     Ready local drives eligible for Space Analysis (fixed, removable, and RAM disks),
    ///     with the system drive first followed alphabetically by drive root.
    /// </summary>
    public static List<Views.AnalyzableDriveOption> GetAnalyzableDrives()
    {
        var drives = new List<Views.AnalyzableDriveOption>();
        var sysRoot = SystemDriveRoot;
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
                    continue;
                if (!drive.IsReady)
                    continue;

                var root = RelocationPathMapper.NormalizeDriveRoot(drive.Name);
                if (string.IsNullOrEmpty(root))
                    continue;

                var isSystem = string.Equals(root, sysRoot, StringComparison.OrdinalIgnoreCase);
                var format = "";
                try { format = drive.DriveFormat ?? ""; } catch { }
                var label = "";
                try { label = drive.VolumeLabel ?? ""; } catch { }
                bool? isSsd = drive.DriveType == DriveType.Fixed && drive.TryIsSSD(out var ssd) ? ssd : null;

                drives.Add(new Views.AnalyzableDriveOption(
                    root,
                    label,
                    drive.DriveType,
                    format,
                    drive.TotalSize,
                    drive.AvailableFreeSpace,
                    isSystem,
                    isSsd
                ));
            }
            catch
            {
                // Drive vanished or is not accessible.
            }
        }

        return drives
            .OrderByDescending(d => d.IsSystemDrive)
            .ThenBy(d => d.Root, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static Views.AnalyzableDriveOption? TryGetAnalyzableDrive(string? driveInput)
    {
        var root = RelocationPathMapper.NormalizeDriveRoot(driveInput);
        if (string.IsNullOrEmpty(root))
            return null;

        try
        {
            var drive = new DriveInfo(root);
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
                return null;
            if (!drive.IsReady)
                return null;

            var isSystem = string.Equals(root, SystemDriveRoot, StringComparison.OrdinalIgnoreCase);
            var format = "";
            try { format = drive.DriveFormat ?? ""; } catch { }
            var label = "";
            try { label = drive.VolumeLabel ?? ""; } catch { }
            bool? isSsd = drive.DriveType == DriveType.Fixed && drive.TryIsSSD(out var ssd) ? ssd : null;

            return new Views.AnalyzableDriveOption(
                root,
                label,
                drive.DriveType,
                format,
                drive.TotalSize,
                drive.AvailableFreeSpace,
                isSystem,
                isSsd
            );
        }
        catch
        {
            return null;
        }
    }

    public readonly record struct DriveUsage(string Letter, long TotalBytes, long FreeBytes)
    {
        public long UsedBytes => TotalBytes - FreeBytes;
        public double UsedPercent => TotalBytes > 0 ? UsedBytes * 100d / TotalBytes : 0;
    }

    public static DriveUsage? TryGetDriveUsage(string? driveRoot)
    {
        var root = RelocationPathMapper.NormalizeDriveRoot(driveRoot);
        if (string.IsNullOrEmpty(root))
            return null;

        try
        {
            var drive = new DriveInfo(root);
            if (!drive.IsReady)
                return null;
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

    public static DriveUsage? GetSystemDriveUsage() => TryGetDriveUsage(SystemDriveRoot);
}
