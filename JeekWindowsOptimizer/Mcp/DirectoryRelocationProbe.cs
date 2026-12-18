using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using JeekTools;
using Microsoft.Win32.SafeHandles;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>
///     Comprehensive isolated probe for Stage 1 arbitrary directory relocation, safety guard,
///     Unicode long-path junctions, MFT tree index &amp; O(Depth) refresh, permanent deletion
///     with LinkOnly/LinkAndTarget modes, and queue ancestor/descendant path conflict protection.
///     Runs strictly inside throwaway temporary directories and an in-memory record store;
///     never modifies user data or real <see cref="MachineSettings" />.
/// </summary>
internal static partial class DirectoryRelocationProbe
{
    private static readonly string[] AllScenarios =
    [
        "path_rules",
        "guard",
        "unicode_junction",
        "relocate_and_restore",
        "cross_drive_or_retarget",
        "locked_file",
        "cancel_rollback",
        "permanent_delete_and_junction_modes",
        "tree_mft_and_refresh",
        "queue_path_conflict",
    ];

    public static async Task<string> RunAsync(string scenario = "all")
    {
        var normalized = string.IsNullOrWhiteSpace(scenario) ? "all" : scenario.Trim().ToLowerInvariant();
        var targets = normalized == "all" ? AllScenarios : [normalized];

        var lines = new List<string>();
        foreach (var name in targets)
        {
            var result = name switch
            {
                "path_rules" => RunPathRules(),
                "guard" => RunGuard(),
                "unicode_junction" => RunUnicodeJunction(),
                "relocate_and_restore" => await RunRelocateAndRestoreAsync(),
                "cross_drive_or_retarget" => await RunCrossDriveOrRetargetAsync(),
                "locked_file" => await RunLockedFileAsync(),
                "cancel_rollback" => await RunCancelRollbackAsync(),
                "permanent_delete_and_junction_modes" => await RunPermanentDeleteAndJunctionModesAsync(),
                "tree_mft_and_refresh" => await RunTreeMftAndRefreshAsync(),
                "queue_path_conflict" => await RunQueuePathConflictAsync(),
                _ => throw new ArgumentException($"Unknown scenario '{scenario}'. Valid: all | {string.Join(" | ", AllScenarios)}"),
            };
            lines.Add(result);
        }

        return $"ALL PASSED ({lines.Count} scenario(s)):\n" + string.Join("\n", lines);
    }

    private sealed class InMemoryRelocationRecordStore : IRelocationRecordStore
    {
        private readonly Dictionary<string, RelocatedDirectoryRecord> _records = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<RelocatedDirectoryRecord> GetAll() => _records.Values.ToList();
        public bool ContainsSource(string sourcePath) => _records.ContainsKey(DirectoryJunction.NormalizeDisplayPath(sourcePath));

        public void Upsert(string sourcePath, string targetPath, long lastKnownBytes)
        {
            var src = DirectoryJunction.NormalizeDisplayPath(sourcePath);
            var tgt = DirectoryJunction.NormalizeDisplayPath(targetPath);
            _records[src] = new RelocatedDirectoryRecord
            {
                SourcePath = src,
                TargetPath = tgt,
                RelocatedAtUtc = DateTimeOffset.UtcNow,
                LastKnownBytes = lastKnownBytes,
            };
        }

        public void Remove(string sourcePath) => _records.Remove(DirectoryJunction.NormalizeDisplayPath(sourcePath));
    }

    // -------------------- 1. path_rules --------------------
    private static string RunPathRules()
    {
        const string alice = @"C:\Users\Alice";
        const string local = @"C:\Users\Alice\AppData\Local";
        const string roaming = @"C:\Users\Alice\AppData\Roaming";

        var devStorage = new DeveloperCacheRelocationStorage(
            alice, local, roaming, @"C:\ProgramData",
            new EmptyEnvStore(),
            _ => false
        );
        var devCaches = DeveloperCacheRelocationStorage.Specs
            .Select(s => (s.Kind, devStorage.GetDefaultLocation(s.Kind), devStorage.GetDefaultLocation(s.Kind)))
            .ToList();

        var ctx = new RelocationPathMapperContext
        {
            SystemDriveRoot = @"C:\",
            UserProfile = alice,
            UserFolders =
            [
                new(KnownFolders.Desktop, "Desktop", "DesktopRelocationName", $@"{alice}\Desktop", $@"{alice}\Desktop"),
                new(KnownFolders.Documents, "Documents", "DocumentsRelocationName", $@"{alice}\Documents", $@"{alice}\Documents"),
                new(KnownFolders.Downloads, "Downloads", "DownloadsRelocationName", $@"{alice}\Downloads", $@"{alice}\Downloads"),
                new(KnownFolders.Pictures, "Pictures", "PicturesRelocationName", $@"{alice}\Pictures", $@"{alice}\Pictures"),
                new(KnownFolders.Music, "Music", "MusicRelocationName", $@"{alice}\Music", $@"{alice}\Music"),
                new(KnownFolders.Videos, "Videos", "VideosRelocationName", $@"{alice}\Videos", $@"{alice}\Videos"),
            ],
            WslDistributions = [new("{11111111-1111-1111-1111-111111111111}", "Ubuntu", $@"{local}\Packages\Ubuntu\LocalState", 2, "ext4.vhdx")],
            DockerDiskPath = $@"{local}\Docker\wsl\disk",
            DeveloperCaches = devCaches,
            TryGetJunctionTarget = null,
        };

        // Rule 1: 6 system user folders -> <Drive>:\UserProfile\<CanonicalName>, Shell redirect
        foreach (var canonical in new[] { "Desktop", "Documents", "Downloads", "Pictures", "Music", "Videos" })
        {
            var r = RelocationPathMapper.Resolve($@"{alice}\{canonical}", "D", ctx);
            Check(r.Route == RelocationRouteKind.UserFolderShellRedirect
                && r.MappedTargetPath == $@"D:\UserProfile\{canonical}"
                && !r.AllowJunctionFallback
                && r.DedicatedItemNameKey == $"{canonical}RelocationName",
                $"user folder {canonical} maps to D:\\UserProfile\\{canonical} via shell redirect");
        }

        // Rule 2: Subdirectories strictly inside %USERPROFILE%\ -> <Drive>:\UserProfile\<RelPath>
        var docSub = RelocationPathMapper.Resolve($@"{alice}\Documents\SubProject", "D", ctx);
        Check(docSub.Route == RelocationRouteKind.DirectoryJunction
            && docSub.MappedTargetPath == @"D:\UserProfile\Documents\SubProject"
            && docSub.AllowJunctionFallback,
            "Documents\\SubProject strips username into D:\\UserProfile\\Documents\\SubProject");

        var appLocal = RelocationPathMapper.Resolve($@"{local}\SomeApp", "D", ctx);
        Check(appLocal.Route == RelocationRouteKind.DirectoryJunction
            && appLocal.MappedTargetPath == @"D:\UserProfile\AppData\Local\SomeApp",
            "AppData\\Local\\SomeApp maps to D:\\UserProfile\\AppData\\Local\\SomeApp");

        // Prefix boundary check: C:\Users\Alice2\Foo must NOT strip Alice2!
        var alice2 = RelocationPathMapper.Resolve(@"C:\Users\Alice2\Foo", "D", ctx);
        Check(alice2.MappedTargetPath == @"D:\Users\Alice2\Foo" && !alice2.IsUserProfileScoped,
            "C:\\Users\\Alice2\\Foo preserves Users\\Alice2 without prefix bug");

        // Rule 3: Other users, Public, Games, Tools, ProgramData preserve exact relative path
        var cases = new (string Src, string Drive, string Expected)[]
        {
            (@"C:\Users\OtherUser\Data", "D", @"D:\Users\OtherUser\Data"),
            (@"C:\Users\Public\Videos", "D", @"D:\Users\Public\Videos"),
            (@"C:\Games\Foo", "D", @"D:\Games\Foo"),
            (@"C:\Tools\SDK", "E", @"E:\Tools\SDK"),
            (@"C:\ProgramData\MyApp", "D", @"D:\ProgramData\MyApp"),
            // Cross-drive retarget & restore to C:
            (@"D:\UserProfile\AppData\Local\SomeApp", "E", @"E:\UserProfile\AppData\Local\SomeApp"),
            (@"D:\UserProfile\AppData\Local\SomeApp", "C", $@"{alice}\AppData\Local\SomeApp"),
            (@"D:\Games\Foo", "E", @"E:\Games\Foo"),
            (@"D:\Games\Foo", "C", @"C:\Games\Foo"),
            // P2-4: literal C:\UserProfile\* on system drive is NOT treated as relocated user profile
            (@"C:\UserProfile\MyApp", "D", @"D:\UserProfile\MyApp"),
            (@"C:\UserProfile\MyApp", "C", @"C:\UserProfile\MyApp"),
        };
        foreach (var (src, drv, expected) in cases)
        {
            var r = RelocationPathMapper.Resolve(src, drv, ctx);
            Check(string.Equals(r.MappedTargetPath, expected, StringComparison.OrdinalIgnoreCase),
                $"map {src} -> {drv}: expected {expected}, got {r.MappedTargetPath}");
        }

        // P2-4: literal C:\UserProfile\* must not be marked IsUserProfileScoped
        var literalSysUserProfile = RelocationPathMapper.Resolve(@"C:\UserProfile\MyApp", "D", ctx);
        Check(!literalSysUserProfile.IsUserProfileScoped,
            "C:\\UserProfile\\MyApp is not marked IsUserProfileScoped");

        // P1-1: Already-redirected KnownFolder restores to system-drive default path in Plan(Restore) & Resolve("C")
        var kfSandbox = CreateSandbox("KnownFolderPlan");
        try
        {
            var redirectedDocs = Path.Join(kfSandbox, "UserProfile", "Documents");
            Directory.CreateDirectory(redirectedDocs);
            var kfCtx = new RelocationPathMapperContext
            {
                SystemDriveRoot = ctx.SystemDriveRoot,
                UserProfile = ctx.UserProfile,
                UserFolders =
                [
                    new(KnownFolders.Documents, "Documents", "DocumentsRelocationName", $@"{alice}\Documents", redirectedDocs),
                ],
                WslDistributions = [],
                DockerDiskPath = null,
                DeveloperCaches = [],
                TryGetJunctionTarget = null,
            };
            var kfRestoreRoute = RelocationPathMapper.Resolve(redirectedDocs, "C", kfCtx);
            Check(kfRestoreRoute.Route == RelocationRouteKind.UserFolderShellRedirect
                && kfRestoreRoute.IsAlreadyRelocated
                && string.Equals(kfRestoreRoute.MappedTargetPath, $@"{alice}\Documents", StringComparison.OrdinalIgnoreCase),
                "redirected KnownFolder resolves restore/C: target to default system-drive path");

            var kfRestorePlan = DirectoryJunctionRelocator.Plan(
                redirectedDocs,
                DiskPathAction.Restore,
                targetDrive: null,
                checkLocks: false,
                guardContext: BuildPermissiveTestGuard(kfSandbox, kfSandbox),
                mapperContext: kfCtx
            );
            Check(kfRestorePlan.CanProceed
                && kfRestorePlan.Route.Route == RelocationRouteKind.UserFolderShellRedirect
                && string.Equals(kfRestorePlan.ResolvedTargetPath, $@"{alice}\Documents", StringComparison.OrdinalIgnoreCase),
                $"KnownFolder Plan(Restore) sets CanProceed=true and ResolvedTargetPath={alice}\\Documents (got {kfRestorePlan.ResolvedTargetPath}, errs={string.Join("; ", kfRestorePlan.ValidationErrors)})");
        }
        finally
        {
            CleanupDirectory(kfSandbox);
        }

        // Dedicated migrators: WSL (no junction fallback), Docker (exact + ancestor + descendant), all 18 developer & game engine caches (exact + ancestor)
        var wsl = RelocationPathMapper.Resolve($@"{local}\Packages\Ubuntu\LocalState", "D", ctx);
        Check(wsl.Route == RelocationRouteKind.DedicatedWsl && !wsl.AllowJunctionFallback,
            "WSL distro detected as DedicatedWsl with AllowJunctionFallback=false");

        var docker = RelocationPathMapper.Resolve($@"{local}\Docker\wsl\disk", "D", ctx);
        Check(docker.Route == RelocationRouteKind.DedicatedDocker && docker.AllowJunctionFallback
            && docker.DedicatedItemNameKey == "DockerMigrationName",
            "Docker disk detected as DedicatedDocker with AllowJunctionFallback=true");
        // P1-2: Docker ancestor containment
        var dockerAncestor = RelocationPathMapper.Resolve($@"{local}\Docker", "D", ctx);
        Check(dockerAncestor.Route == RelocationRouteKind.DedicatedDocker && dockerAncestor.AllowJunctionFallback,
            "Docker ancestor directory detected as DedicatedDocker");
        var dockerWslAncestor = RelocationPathMapper.Resolve($@"{local}\Docker\wsl", "D", ctx);
        Check(dockerWslAncestor.Route == RelocationRouteKind.DedicatedDocker,
            "Docker\\wsl ancestor directory detected as DedicatedDocker");

        Check(DeveloperCacheRelocationStorage.Specs.Length == 18, "18 dedicated cache relocation specs present");
        foreach (var spec in DeveloperCacheRelocationStorage.Specs)
        {
            var defPath = devStorage.GetDefaultLocation(spec.Kind);
            var devRoute = RelocationPathMapper.Resolve(defPath, "D", ctx);
            Check(devRoute.Route == RelocationRouteKind.DedicatedDeveloperCache
                && devRoute.AllowJunctionFallback
                && devRoute.DedicatedKind == spec.Kind
                && devRoute.DedicatedItemNameKey == "DeveloperRelocation" + spec.Kind + "Name",
                $"dedicated cache {spec.Kind} detected as DedicatedDeveloperCache with AllowJunctionFallback=true");
        }
        // Independent UE DDC vs UE Zen dedicated routing & Zen\Install exclusion.
        var ueDdcRoute = RelocationPathMapper.Resolve($@"{local}\UnrealEngine\Common\DerivedDataCache", "D", ctx);
        Check(ueDdcRoute.Route == RelocationRouteKind.DedicatedDeveloperCache
            && ueDdcRoute.DedicatedKind == "UnrealEngineDdc"
            && ueDdcRoute.DedicatedItemNameKey == "DeveloperRelocationUnrealEngineDdcName"
            && string.Equals(ueDdcRoute.MappedTargetPath, @"D:\UserProfile\AppData\Local\UnrealEngine\Common\DerivedDataCache", StringComparison.OrdinalIgnoreCase),
            "UE DDC resolves to DeveloperRelocationUnrealEngineDdcName");
        var ueZenRoute = RelocationPathMapper.Resolve($@"{local}\UnrealEngine\Common\Zen\Data", "D", ctx);
        Check(ueZenRoute.Route == RelocationRouteKind.DedicatedDeveloperCache
            && ueZenRoute.DedicatedKind == "UnrealEngineZen"
            && ueZenRoute.DedicatedItemNameKey == "DeveloperRelocationUnrealEngineZenName"
            && string.Equals(ueZenRoute.MappedTargetPath, @"D:\UserProfile\AppData\Local\UnrealEngine\Common\Zen\Data", StringComparison.OrdinalIgnoreCase),
            "UE Zen\\Data resolves to DeveloperRelocationUnrealEngineZenName");
        var ueZenAncestor = RelocationPathMapper.Resolve($@"{local}\UnrealEngine\Common\Zen", "D", ctx);
        Check(ueZenAncestor.Route == RelocationRouteKind.DedicatedDeveloperCache
            && ueZenAncestor.DedicatedKind == "UnrealEngineZen"
            && ueZenAncestor.DedicatedItemNameKey == "DeveloperRelocationUnrealEngineZenName",
            "UE Zen ancestor resolves to DeveloperRelocationUnrealEngineZenName");
        var ueZenInstall = RelocationPathMapper.Resolve($@"{local}\UnrealEngine\Common\Zen\Install", "D", ctx);
        Check(ueZenInstall.Route == RelocationRouteKind.DirectoryJunction && ueZenInstall.DedicatedKind is null,
            "UE Zen\\Install does not falsely match UE Zen\\Data migrator");
        // P1-2: Developer cache ancestor containment (.nuget, .cache, .m2, go)
        foreach (var ancestorPath in new[] { $@"{alice}\.nuget", $@"{alice}\.cache", $@"{alice}\.m2", $@"{alice}\go" })
        {
            var ancRoute = RelocationPathMapper.Resolve(ancestorPath, "D", ctx);
            Check(ancRoute.Route == RelocationRouteKind.DedicatedDeveloperCache && ancRoute.AllowJunctionFallback,
                $"developer cache ancestor '{ancestorPath}' detected as DedicatedDeveloperCache (got {ancRoute.Route})");
        }

        return "PASS path_rules: 6 user folders, KnownFolder restore plan, %USERPROFILE% subdirs, Alice2 & C:\\UserProfile boundaries, other-user/Public/Games/ProgramData, cross-drive/restore, WSL/Docker+ancestor/18 dev & game-engine caches+ancestor (incl. independent UE DDC & UE Zen)";
    }

    // -------------------- 2. guard --------------------
    private static string RunGuard()
    {
        const string alice = @"C:\Users\Alice";
        const string appDir = @"D:\Tools\JeekWinOpt";
        const string appConfig = @"C:\Users\Alice\AppData\Local\JeekWindowsOptimizer\Config";
        const string appLogs = @"D:\Tools\JeekWinOpt\Logs";

        var ctx = new DiskPathGuardContext
        {
            SystemDriveRoot = @"C:\",
            WindowsDir = @"C:\Windows",
            ProgramFilesDir = @"C:\Program Files",
            ProgramFilesX86Dir = @"C:\Program Files (x86)",
            ProgramDataDir = @"C:\ProgramData",
            UsersRootDir = @"C:\Users",
            UserProfileDir = alice,
            LocalAppDataDir = $@"{alice}\AppData\Local",
            RoamingAppDataDir = $@"{alice}\AppData\Roaming",
            LocalLowAppDataDir = $@"{alice}\AppData\LocalLow",
            AppOwnedPaths = [appDir, appConfig, $@"{alice}\AppData\Local\JeekWindowsOptimizer", appLogs],
            CurrentProcessPath = $@"{appDir}\JeekWindowsOptimizer.exe",
            DirectoryHasEntries = path => path.Contains("NonEmpty", StringComparison.OrdinalIgnoreCase),
            DetectLocks = path => path.Contains("LockedApp", StringComparison.OrdinalIgnoreCase)
                ? [new LockingProcessInfo(9999, "LockedApp", "Locked App", $@"{path}\app.exe", "RestartManager", $@"{path}\data.db")]
                : [],
            DetectServices = path => path.Contains("ServiceApp", StringComparison.OrdinalIgnoreCase)
                ? [new RegisteredServiceMatch("MockSvc", "Mock Service", $@"{path}\svc.exe", true)]
                : [],
            IsManagedRelocatedJunction = _ => false,
        };

        // Tier 0 (Blocked)
        string[] tier0Paths =
        [
            @"C:\",
            @"D:\",
            @"C:\$Recycle.Bin",
            @"C:\$Recycle.Bin\S-1-5-21-100",
            @"C:\System Volume Information",
            @"C:\Recovery",
            @"C:\Boot",
            @"C:\pagefile.sys",
            @"C:\hiberfil.sys",
            @"C:\swapfile.sys",
            @"C:\Windows",
            @"C:\Windows\System32",
            @"C:\Windows\System32\drivers",
            @"C:\Program Files",
            @"C:\Program Files (x86)",
            @"C:\ProgramData",
            @"C:\Program Files\WindowsApps",
            @"C:\Program Files\WindowsApps\Microsoft.Store",
            @"C:\Users",
            alice,
            @"C:\Users\Default",
            @"C:\Users\Public",
            @"C:\Users\All Users",
            @"C:\Users\Default User",
            @"C:\Documents and Settings",
            $@"{alice}\Application Data",
            $@"{alice}\AppData",
            $@"{alice}\AppData\Local",
            $@"{alice}\AppData\Roaming",
            $@"{alice}\AppData\LocalLow",
            @"C:\Users\Bob\AppData\Local",
            appDir,
            @"D:\Tools", // ancestor of app/current process!
            appConfig,
            $@"{alice}\AppData\Local\JeekWindowsOptimizer",
            appLogs,
            // P0-2 adversarial Tier 0 bypass vectors (forward slashes, device prefix, NT prefix, UNC/admin share, GLOBALROOT)
            @"//?/C:/Windows",
            @"//?/C:/Windows/System32",
            @"\\.\C:\Windows",
            @"//./C:/Windows/System32",
            @"\??\C:\Windows",
            @"\\?\\\.\C:\Windows",
            @"\\localhost\C$\Windows",
            @"//localhost/C$/Windows",
            @"\\?\UNC\localhost\C$\Windows",
            @"//?/UNC/localhost/C$/Windows",
            @"\\127.0.0.1\C$\Games\Foo",
            @"\\?\GLOBALROOT\Device\HarddiskVolume1\Windows",
            @"\\.\PhysicalDrive0",
        ];

        foreach (var p in tier0Paths)
        {
            var r = DiskPathGuard.Evaluate(p, DiskPathAction.Relocate, includeRuntimeChecks: false, ctx);
            Check(r.Tier == DiskPathTier.Tier0Blocked, $"Tier 0 expected for '{p}', got {r.Tier} ({r.ReasonCode})");
            var rd = DiskPathGuard.Evaluate(p, DiskPathAction.Delete, includeRuntimeChecks: false, ctx);
            Check(rd.Tier == DiskPathTier.Tier0Blocked, $"Tier 0 Delete expected for '{p}', got {rd.Tier}");
        }

        // Tier 1 (HighRisk)
        var tier1Checks = new (string Path, DiskPathAction Action, bool Runtime, string Desc)[]
        {
            (@"C:\Program Files\SomeApp", DiskPathAction.Relocate, false, "Program Files subdir"),
            (@"C:\Program Files (x86)\LegacyApp", DiskPathAction.Relocate, false, "Program Files (x86) subdir"),
            (@"C:\ProgramData\VendorApp", DiskPathAction.Relocate, false, "ProgramData subdir"),
            ($@"{alice}\AppData\Local\SomeApp", DiskPathAction.Relocate, false, "AppData\\Local subdir"),
            ($@"{alice}\AppData\Roaming\SomeApp", DiskPathAction.Relocate, false, "AppData\\Roaming subdir"),
            ($@"{alice}\AppData\LocalLow\SomeApp", DiskPathAction.Relocate, false, "AppData\\LocalLow subdir"),
            (@"C:\Games\LockedApp", DiskPathAction.Relocate, true, "Locked process hit"),
            (@"C:\Tools\ServiceApp", DiskPathAction.Relocate, true, "Registered service binary hit"),
            (@"C:\Games\NonEmptyDir", DiskPathAction.Delete, false, "Non-empty permanent delete"),
            (@"C:\Games\MovedGame", DiskPathAction.DeleteLinkAndTarget, false, "DeleteLinkAndTarget"),
        };

        foreach (var (p, act, rt, desc) in tier1Checks)
        {
            var r = DiskPathGuard.Evaluate(p, act, includeRuntimeChecks: rt, ctx);
            Check(r.Tier == DiskPathTier.Tier1HighRisk, $"Tier 1 expected for {desc} ('{p}'), got {r.Tier} ({r.ReasonCode})");
        }

        // Tier 2 (Standard)
        var tier2Checks = new (string Path, DiskPathAction Action)[]
        {
            (@"C:\Games\MyGame", DiskPathAction.Relocate),
            (@"C:\Tools\MySdk", DiskPathAction.Relocate),
            (@"C:\Users\Public\Videos", DiskPathAction.Relocate),
            (@"C:\Users\OtherUser\Projects", DiskPathAction.Relocate),
            (@"C:\Games\EmptyDir", DiskPathAction.Delete),
            (@"C:\Games\MovedGame", DiskPathAction.DeleteLinkOnly),
        };
        foreach (var (p, act) in tier2Checks)
        {
            var r = DiskPathGuard.Evaluate(p, act, includeRuntimeChecks: true, ctx);
            Check(r.Tier == DiskPathTier.Tier2Standard, $"Tier 2 expected for '{p}' ({act}), got {r.Tier} ({r.ReasonCode})");
        }

        // Also check live guard blocks this app's real ProgramDir & current process ancestor
        var liveSelf = DiskPathGuard.Evaluate(AppPaths.ProgramDir, DiskPathAction.Delete);
        Check(liveSelf.IsBlocked, "live guard blocks AppPaths.ProgramDir");
        var liveWin = DiskPathGuard.Evaluate(Environment.GetFolderPath(Environment.SpecialFolder.Windows), DiskPathAction.Relocate);
        Check(liveWin.IsBlocked, "live guard blocks real Windows directory");

        return $"PASS guard: {tier0Paths.Length} Tier 0 blocks, {tier1Checks.Length} Tier 1 high-risk rules, {tier2Checks.Length} Tier 2 standard rules, live self-protection";
    }

    // -------------------- 3. unicode_junction --------------------
    private static string RunUnicodeJunction()
    {
        var sandbox = CreateSandbox("UnicodeJunction");
        try
        {
            // 3a. Chinese + spaces + special characters
            var targetUnicode = Path.Join(sandbox, "目标 目录 中文 (空间 测试)");
            var linkUnicode = Path.Join(sandbox, "联接 入口 中文 [测试]");
            Directory.CreateDirectory(targetUnicode);
            var canaryFile = Path.Join(targetUnicode, "测试文件 1.txt");
            File.WriteAllText(canaryFile, "hello-中文-junction", Encoding.UTF8);

            DirectoryJunction.Create(linkUnicode, targetUnicode, overwrite: false);
            Check(DirectoryJunction.Exists(linkUnicode), "Unicode junction Exists() == true");
            Check(string.Equals(DirectoryJunction.GetTarget(linkUnicode), targetUnicode, StringComparison.OrdinalIgnoreCase),
                "Unicode junction GetTarget() matches");
            Check(DirectoryJunction.TryGetReparsePointInfo(linkUnicode, out var info)
                && info.IsMountPoint
                && info.SubstituteName == @"\??\" + targetUnicode
                && info.PrintName == targetUnicode,
                "both SubstituteName (\\??\\<Target>) and PrintName (<Target>) are written and readable");
            Check(File.ReadAllText(Path.Join(linkUnicode, "测试文件 1.txt"), Encoding.UTF8) == "hello-中文-junction",
                "file readable through Unicode junction");

            // Delete removes ONLY the junction, leaving target and file intact
            DirectoryJunction.Delete(linkUnicode);
            Check(!Directory.Exists(linkUnicode) && !DirectoryJunction.Exists(linkUnicode), "junction deleted cleanly");
            Check(Directory.Exists(targetUnicode) && File.Exists(canaryFile),
                "target directory and canary file untouched after junction delete");

            // 3b. Long path (> 260 characters) using \\?\
            var longPrefix = Path.Join(sandbox, "long_root_" + new string('a', 60), "sub_" + new string('b', 60), "中文子目录_" + new string('c', 60), "deep_" + new string('d', 60));
            var longTarget = Path.Join(longPrefix, "target_目录_end");
            var longLink = Path.Join(longPrefix, "junction_入口_end");
            Check(longTarget.Length > 260 && longLink.Length > 260, $"long path length > 260 ({longTarget.Length}, {longLink.Length})");

            Directory.CreateDirectory(FastFileOperations.ToExtendedPath(longTarget));
            var longFile = Path.Join(FastFileOperations.ToExtendedPath(longTarget), "payload.txt");
            File.WriteAllText(longFile, "long-path-ok");

            DirectoryJunction.Create(longLink, longTarget, overwrite: false);
            Check(DirectoryJunction.Exists(longLink), "long-path junction Exists() == true");
            Check(string.Equals(DirectoryJunction.GetTarget(longLink), longTarget, StringComparison.OrdinalIgnoreCase),
                "long-path junction GetTarget() matches");
            Check(File.ReadAllText(Path.Join(FastFileOperations.ToExtendedPath(longLink), "payload.txt")) == "long-path-ok",
                "file readable through >260-char junction");
            DirectoryJunction.Delete(longLink);
            Check(!DirectoryJunction.Exists(longLink) && File.Exists(longFile),
                "long-path junction delete preserves target");

            // 3c. Dangling junction deletion succeeds; plain directory deletion throws
            var danglingTarget = Path.Join(sandbox, "dangling_tgt");
            var danglingLink = Path.Join(sandbox, "dangling_link");
            Directory.CreateDirectory(danglingTarget);
            DirectoryJunction.Create(danglingLink, danglingTarget);
            Directory.Delete(danglingTarget);
            DirectoryJunction.Delete(danglingLink);
            Check(!Directory.Exists(danglingLink), "dangling junction deleted cleanly");

            var plainDir = Path.Join(sandbox, "plain_dir");
            Directory.CreateDirectory(plainDir);
            var threwOnPlain = false;
            try { DirectoryJunction.Delete(plainDir); }
            catch (IOException) { threwOnPlain = true; }
            Check(threwOnPlain && Directory.Exists(plainDir), "Delete() rejects plain directory without removing it");

            return "PASS unicode_junction: Chinese/spaces, SubstituteName+PrintName, >260-char long paths, safe delete, dangling delete, plain-dir guard";
        }
        finally
        {
            CleanupDirectory(sandbox);
        }
    }

    // -------------------- 4. relocate_and_restore --------------------
    private static async Task<string> RunRelocateAndRestoreAsync()
    {
        var (srcRoot, dstRoot) = CreateTwoRootSandboxes("RelocRestore");
        try
        {
            var source = Path.Join(srcRoot, "应用 数据 中文");
            var target = Path.Join(dstRoot, "应用 数据 中文");
            var subData = Path.Join(source, "sub data");
            var subLinks = Path.Join(source, "links");
            Directory.CreateDirectory(subData);
            Directory.CreateDirectory(subLinks);

            // Normal, read-only, hidden files with explicit timestamps
            var mainFile = Path.Join(subData, "hello 中文.txt");
            var roFile = Path.Join(source, "readonly.dat");
            var hiddenFile = Path.Join(source, "hidden.cfg");
            var customAclFile = Path.Join(source, "explicit_acl.txt");
            File.WriteAllText(mainFile, "payload-main-中文", Encoding.UTF8);
            File.WriteAllBytes(roFile, [1, 2, 3, 4, 5, 6, 7, 8]);
            File.WriteAllText(hiddenFile, "secret-config");
            File.WriteAllText(customAclFile, "acl-protected");

            var fixedTime = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(mainFile, fixedTime);
            File.SetAttributes(roFile, FileAttributes.ReadOnly | FileAttributes.Archive);
            File.SetAttributes(hiddenFile, FileAttributes.Hidden | FileAttributes.Archive);

            // Add explicit non-inherited DACL rule on customAclFile
            var currentSid = WindowsIdentity.GetCurrent().User!;
            var fileSec = new FileInfo(customAclFile).GetAccessControl(AccessControlSections.Access);
            fileSec.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
            fileSec.AddAccessRule(new FileSystemAccessRule(currentSid, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(customAclFile).SetAccessControl(fileSec);

            // Valid internal relative symlink: links\rel.txt -> ..\sub data\hello 中文.txt
            var relLink = Path.Join(subLinks, "rel.txt");
            var symlinksAvailable = TryCreateRelativeSymlink(relLink, @"..\sub data\hello 中文.txt");

            // 4a. Test escaping & root-relative symlink rejection BEFORE real relocate
            var escapeTarget = Path.Join(srcRoot, "outside.txt");
            File.WriteAllText(escapeTarget, "outside");
            var escapeLink = Path.Join(source, "escape.txt");
            if (TryCreateRelativeSymlink(escapeLink, @"..\outside.txt"))
            {
                var escRes = await DirectoryJunctionRelocator.RelocateAsync(
                    source, target, options: new DirectoryRelocationOptions { RecordStore = new InMemoryRelocationRecordStore(), GuardContext = BuildPermissiveTestGuard(srcRoot, dstRoot) });
                Check(!escRes.Succeeded && escRes.Error!.Contains("Escaping", StringComparison.OrdinalIgnoreCase),
                    "escaping relative symlink is rejected");
                Check(!Directory.Exists(target), "rejected escaping symlink leaves no target residue");
                File.Delete(escapeLink);
            }

            // P2-2: Root-relative symlink (\...) must be rejected
            var rootRelLink = Path.Join(source, "root_rel.txt");
            if (TryCreateRelativeSymlink(rootRelLink, @"\Windows\System32\drivers\etc\hosts"))
            {
                var rootRelRes = await DirectoryJunctionRelocator.RelocateAsync(
                    source, target, options: new DirectoryRelocationOptions { RecordStore = new InMemoryRelocationRecordStore(), GuardContext = BuildPermissiveTestGuard(srcRoot, dstRoot) });
                Check(!rootRelRes.Succeeded && rootRelRes.Error!.Contains("rooted", StringComparison.OrdinalIgnoreCase),
                    $"root-relative symlink is rejected (got: {rootRelRes.Error})");
                Check(!Directory.Exists(target), "rejected root-relative symlink leaves no target residue");
                File.Delete(rootRelLink);
            }

            // P1-2: WSL defense-in-depth directly inside ExecuteMove (bypassing Plan())
            var wslMockCtx = new RelocationPathMapperContext
            {
                SystemDriveRoot = DiskSpaceItemManager.SystemDriveRoot,
                UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                UserFolders = [],
                WslDistributions = [new("{22222222-2222-2222-2222-222222222222}", "ProbeUbuntu", subData, 2, "ext4.vhdx")],
                DockerDiskPath = null,
                DeveloperCaches = [],
                TryGetJunctionTarget = null,
            };
            var wslDirectRes = await DirectoryJunctionRelocator.RelocateAsync(
                source,
                target,
                options: new DirectoryRelocationOptions
                {
                    RecordStore = new InMemoryRelocationRecordStore(),
                    GuardContext = BuildPermissiveTestGuard(srcRoot, dstRoot),
                    MapperContext = wslMockCtx,
                }
            );
            Check(!wslDirectRes.Succeeded && wslDirectRes.Error!.Contains("WSL", StringComparison.OrdinalIgnoreCase),
                $"ExecuteMove directly blocks WSL ancestor/path without Plan() (got: {wslDirectRes.Error})");
            Check(!Directory.Exists(target), "WSL defense-in-depth leaves no target residue");

            // P0-1: Non-NameSurrogate reparse point rejection (real custom NTFS reparse tag + Cloud/Recall/AppExecLink validator checks)
            var nonSurrogateFile = Path.Join(source, "custom_non_surrogate.dat");
            File.WriteAllText(nonSurrogateFile, "reparse-holder");
            if (TrySetSyntheticNonSurrogateReparsePoint(nonSurrogateFile))
            {
                Check(DirectoryJunction.TryGetReparsePointInfo(nonSurrogateFile, out var customRep)
                    && customRep.Tag == 0x0000BEEFu && !customRep.IsNameSurrogate,
                    "synthetic non-NameSurrogate file reparse point created");
                var nonSurRes = await DirectoryJunctionRelocator.RelocateAsync(
                    source, target, options: new DirectoryRelocationOptions { RecordStore = new InMemoryRelocationRecordStore(), GuardContext = BuildPermissiveTestGuard(srcRoot, dstRoot) });
                Check(!nonSurRes.Succeeded && nonSurRes.Error!.Contains("Unsupported reparse point", StringComparison.OrdinalIgnoreCase),
                    $"non-NameSurrogate file reparse point rejected before switch (got: {nonSurRes.Error})");
                Check(!Directory.Exists(target) && File.Exists(nonSurrogateFile),
                    "rejected non-NameSurrogate file leaves source intact and no target residue");
            }
            FastFileOperations.TryDeleteFileFast(FastFileOperations.ToExtendedPath(nonSurrogateFile), 0, out _);

            var nonSurrogateDir = Path.Join(source, "custom_non_surrogate_dir");
            Directory.CreateDirectory(nonSurrogateDir);
            if (TrySetSyntheticNonSurrogateReparsePoint(nonSurrogateDir))
            {
                var nonSurDirRes = await DirectoryJunctionRelocator.RelocateAsync(
                    source, target, options: new DirectoryRelocationOptions { RecordStore = new InMemoryRelocationRecordStore(), GuardContext = BuildPermissiveTestGuard(srcRoot, dstRoot) });
                Check(!nonSurDirRes.Succeeded && nonSurDirRes.Error!.Contains("Unsupported reparse point", StringComparison.OrdinalIgnoreCase),
                    $"non-NameSurrogate dir reparse point rejected before switch (got: {nonSurDirRes.Error})");
                Check(!Directory.Exists(target) && Directory.Exists(nonSurrogateDir),
                    "rejected non-NameSurrogate dir leaves source intact and no target residue");
            }
            FastFileOperations.TryDeleteEmptyDirectoryFast(FastFileOperations.ToExtendedPath(nonSurrogateDir), 0, out _);

            // P0-1 validator unit checks for WOF (0x80000017), Cloud (0x9000*01A), Recall attributes, and AppExecLink (0x8000001B)
            Check(FastFileOperations.IsWofRegularFile(isDirectory: false, attributes: 0x0400u, reparseTag: ReparsePointInfo.TagWof),
                "WOF regular file (0x80000017) classified as regular file");
            Check(!FastFileOperations.IsWofRegularFile(isDirectory: true, attributes: 0x0410u, reparseTag: ReparsePointInfo.TagWof),
                "WOF directory not classified as regular file");
            Check(!FastFileOperations.IsWofRegularFile(isDirectory: false, attributes: 0x00400400u, reparseTag: ReparsePointInfo.TagWof),
                "WOF file with RECALL_ON_DATA_ACCESS not classified as regular file");
            Check(!FastFileOperations.IsWofRegularFile(isDirectory: false, attributes: 0x0400u, reparseTag: ReparsePointInfo.TagAppExecLink),
                "AppExecLink not classified as regular file");
            Check(DirectoryJunctionRelocator.ValidateNonSymlinkAttributes(@"C:\src\cloud.docx", 0x00400400u, 0x9000101Au) is not null,
                "RECALL_ON_DATA_ACCESS + Cloud tag rejected");
            Check(DirectoryJunctionRelocator.ValidateNonSymlinkAttributes(@"C:\src\recall_open.dat", 0x00040000u, 0u) is not null,
                "RECALL_ON_OPEN attribute rejected");
            Check(DirectoryJunctionRelocator.ValidateReparsePointForRelocation(
                @"C:\src\cloud_dir", new ReparsePointInfo(0x9000001Au, null, null, false), @"C:\src", out _) is not null,
                "Cloud placeholder tag 0x9000001A rejected");
            Check(DirectoryJunctionRelocator.ValidateReparsePointForRelocation(
                @"C:\src\app.exe", new ReparsePointInfo(ReparsePointInfo.TagAppExecLink, null, null, false), @"C:\src", out _) is not null,
                "AppExecLink tag 0x8000001B rejected");

            // P0-1: Real WOF-compressed file (0x80000017) must be faithfully collected and copied
            var wofFile = Path.Join(source, "wof_compressed.txt");
            var wofPayload = string.Concat(Enumerable.Repeat("JeekWindowsOptimizer-WOF-Compression-Payload-Line-0123456789\n", 1024));
            File.WriteAllText(wofFile, wofPayload, Encoding.UTF8);
            var wofApplied = TryApplyWofCompression(wofFile);

            // P1-3: Long path (>260 chars) inside source with explicit dir/file DACL, dir timestamp/attrs, and relative symlink
            var longSubRel = Path.Join("long_" + new string('a', 60), "mid_" + new string('b', 60), "deep_" + new string('c', 60), "leaf_" + new string('d', 60));
            var longSubSrc = Path.Join(source, longSubRel);
            var longSubSrcExt = FastFileOperations.ToExtendedPath(longSubSrc);
            Directory.CreateDirectory(longSubSrcExt);
            var longFileSrc = Path.Join(longSubSrc, "deep_payload.txt");
            var longFileSrcExt = FastFileOperations.ToExtendedPath(longFileSrc);
            Check(longFileSrc.Length > 260, $"long file path exceeds 260 chars ({longFileSrc.Length})");
            File.WriteAllText(longFileSrcExt, "long-path-reloc-payload", Encoding.UTF8);

            var longFileSec = new FileInfo(longFileSrcExt).GetAccessControl(AccessControlSections.Access);
            longFileSec.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
            longFileSec.AddAccessRule(new FileSystemAccessRule(currentSid, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(longFileSrcExt).SetAccessControl(longFileSec);

            var longDirSec = new DirectoryInfo(longSubSrcExt).GetAccessControl(AccessControlSections.Access);
            longDirSec.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
            longDirSec.AddAccessRule(new FileSystemAccessRule(currentSid, FileSystemRights.FullControl, AccessControlType.Allow));
            new DirectoryInfo(longSubSrcExt).SetAccessControl(longDirSec);

            var longSymSrcExt = FastFileOperations.ToExtendedPath(Path.Join(longSubSrc, "deep_link.txt"));
            var longSymCreated = TryCreateRelativeSymlink(longSymSrcExt, "deep_payload.txt");

            var longDirFixedTime = new DateTime(2023, 11, 12, 13, 14, 15, DateTimeKind.Utc);
            Directory.SetLastWriteTimeUtc(longSubSrcExt, longDirFixedTime);
            File.SetAttributes(longSubSrcExt, File.GetAttributes(longSubSrcExt) | FileAttributes.Hidden);

            // 4b. Test nested junction rejection BEFORE real relocate
            var nestedExt = Path.Join(srcRoot, "nested_ext");
            var nestedJunc = Path.Join(source, "nested_junc");
            Directory.CreateDirectory(nestedExt);
            DirectoryJunction.Create(nestedJunc, nestedExt);
            var nestRes = await DirectoryJunctionRelocator.RelocateAsync(
                source, target, options: new DirectoryRelocationOptions { RecordStore = new InMemoryRelocationRecordStore(), GuardContext = BuildPermissiveTestGuard(srcRoot, dstRoot) });
            Check(!nestRes.Succeeded && nestRes.Error!.Contains("Nested", StringComparison.OrdinalIgnoreCase),
                "nested directory junction is rejected");
            Check(!Directory.Exists(target), "rejected nested junction leaves no target residue");
            DirectoryJunction.Delete(nestedJunc);

            // 4c. Real Relocate
            var store = new InMemoryRelocationRecordStore();
            var guardCtx = BuildPermissiveTestGuard(srcRoot, dstRoot);
            var opts = new DirectoryRelocationOptions { RecordStore = store, GuardContext = guardCtx };

            var reloc = await DirectoryJunctionRelocator.RelocateAsync(source, target, options: opts);
            Check(reloc.Succeeded, $"relocate succeeded: {reloc.Error}");
            Check(DirectoryJunction.Exists(source)
                && string.Equals(DirectoryJunction.GetTarget(source), target, StringComparison.OrdinalIgnoreCase),
                "source became junction pointing to target");
            Check(!Directory.Exists(source + ".jeek-backup"), "backup cleaned up after switch");
            Check(store.ContainsSource(source), "relocation recorded in store");

            // Verify DACL protection on target root, explicit file DACL, timestamps, attributes, symlink
            var targetRootSec = new DirectoryInfo(target).GetAccessControl(AccessControlSections.Access);
            Check(targetRootSec.AreAccessRulesProtected, "target root DACL has SetAccessRuleProtection(true, true)");
            var targetAclSec = new FileInfo(Path.Join(target, "explicit_acl.txt")).GetAccessControl(AccessControlSections.Access);
            Check(targetAclSec.AreAccessRulesProtected, "explicit non-inherited file DACL preserved");

            var movedMain = Path.Join(source, "sub data", "hello 中文.txt");
            Check(File.ReadAllText(movedMain, Encoding.UTF8) == "payload-main-中文", "content readable through junction");
            Check(Math.Abs((File.GetLastWriteTimeUtc(movedMain) - fixedTime).TotalSeconds) < 2, "LastWriteTimeUtc preserved");
            Check((File.GetAttributes(Path.Join(target, "readonly.dat")) & FileAttributes.ReadOnly) != 0, "ReadOnly preserved");
            Check((File.GetAttributes(Path.Join(target, "hidden.cfg")) & FileAttributes.Hidden) != 0, "Hidden preserved");

            if (symlinksAvailable)
            {
                var movedSym = Path.Join(target, "links", "rel.txt");
                Check(DirectoryJunction.TryGetReparsePointInfo(movedSym, out var symInfo)
                    && symInfo.IsSymlink && symInfo.IsRelativeSymlink
                    && symInfo.EffectiveTarget == @"..\sub data\hello 中文.txt",
                    "internal relative symlink recreated accurately");
                Check(File.ReadAllText(movedSym, Encoding.UTF8) == "payload-main-中文", "recreated relative symlink resolves inside target");
            }

            // P0-1: Verify WOF-compressed file was copied faithfully (never skipped!)
            var movedWofFile = Path.Join(target, "wof_compressed.txt");
            Check(File.Exists(movedWofFile) && File.ReadAllText(movedWofFile, Encoding.UTF8) == wofPayload,
                $"WOF file copied faithfully (wofApplied={wofApplied})");

            // P1-3: Verify >260-char dir/file DACLs, dir timestamp/attrs, and relative symlink preserved
            var longSubDstExt = FastFileOperations.ToExtendedPath(Path.Join(target, longSubRel));
            var longFileDstExt = FastFileOperations.ToExtendedPath(Path.Join(target, longSubRel, "deep_payload.txt"));
            Check(File.Exists(longFileDstExt) && File.ReadAllText(longFileDstExt, Encoding.UTF8) == "long-path-reloc-payload",
                "long-path (>260) file copied accurately");
            Check(new DirectoryInfo(longSubDstExt).GetAccessControl(AccessControlSections.Access).AreAccessRulesProtected,
                "long-path (>260) directory explicit DACL preserved");
            Check(new FileInfo(longFileDstExt).GetAccessControl(AccessControlSections.Access).AreAccessRulesProtected,
                "long-path (>260) file explicit DACL preserved");
            Check(Math.Abs((Directory.GetLastWriteTimeUtc(longSubDstExt) - longDirFixedTime).TotalSeconds) < 2,
                "long-path (>260) directory LastWriteTimeUtc preserved");
            Check((File.GetAttributes(longSubDstExt) & FileAttributes.Hidden) != 0,
                "long-path (>260) directory Hidden attribute preserved");
            if (longSymCreated)
            {
                var longSymDstExt = FastFileOperations.ToExtendedPath(Path.Join(target, longSubRel, "deep_link.txt"));
                Check(DirectoryJunction.TryGetReparsePointInfo(longSymDstExt, out var longSymInfo)
                    && longSymInfo.IsSymlink && longSymInfo.IsRelativeSymlink
                    && longSymInfo.EffectiveTarget == "deep_payload.txt",
                    "long-path (>260) internal relative symlink recreated accurately");
            }

            // 4d. Restore back to original location
            var restore = await DirectoryJunctionRelocator.RestoreAsync(source, options: opts);
            Check(restore.Succeeded, $"restore succeeded: {restore.Error}");
            Check(!DirectoryJunction.Exists(source) && Directory.Exists(source), "source is plain directory again");
            Check(!Directory.Exists(target), "old target directory cleaned up after restore");
            Check(!store.ContainsSource(source), "record removed from store after restore");
            Check(File.ReadAllText(mainFile, Encoding.UTF8) == "payload-main-中文", "restored file content intact");
            Check(File.ReadAllText(wofFile, Encoding.UTF8) == wofPayload, "restored WOF file content intact");
            Check((File.GetAttributes(roFile) & FileAttributes.ReadOnly) != 0, "restored ReadOnly intact");

            return $"PASS relocate_and_restore: escaping/root-rel symlink, WSL direct block, non-surrogate reject, WOF={wofApplied}, long-path(>260) ACL/time/symlink, symlinks={symlinksAvailable}, restore & cleanup";
        }
        finally
        {
            CleanupDirectory(srcRoot);
            if (!string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase))
                CleanupDirectory(dstRoot);
        }
    }

    // -------------------- 5. cross_drive_or_retarget --------------------
    private static async Task<string> RunCrossDriveOrRetargetAsync()
    {
        var (srcRoot, dstRoot) = CreateTwoRootSandboxes("Retarget");
        try
        {
            var source = Path.Join(srcRoot, "GameDir");
            var targetA = Path.Join(dstRoot, "TargetA", "GameDir");
            var targetB = Path.Join(dstRoot, "TargetB", "GameDir");
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Join(source, "save.bin"), "savegame-v1");

            var store = new InMemoryRelocationRecordStore();
            var guardCtx = BuildPermissiveTestGuard(srcRoot, dstRoot);
            var opts = new DirectoryRelocationOptions { RecordStore = store, GuardContext = guardCtx };

            var r1 = await DirectoryJunctionRelocator.RelocateAsync(source, targetA, options: opts);
            Check(r1.Succeeded && string.Equals(DirectoryJunction.GetTarget(source), targetA, StringComparison.OrdinalIgnoreCase),
                $"initial relocate to TargetA succeeded: {r1.Error}");

            var r2 = await DirectoryJunctionRelocator.RetargetAsync(source, targetB, options: opts);
            Check(r2.Succeeded, $"retarget TargetA -> TargetB succeeded: {r2.Error}");
            Check(DirectoryJunction.Exists(source)
                && string.Equals(DirectoryJunction.GetTarget(source), targetB, StringComparison.OrdinalIgnoreCase),
                "junction now points to TargetB");
            Check(!Directory.Exists(targetA), "old TargetA cleaned up after retarget");
            Check(File.ReadAllText(Path.Join(source, "save.bin")) == "savegame-v1", "content readable after retarget");
            Check(store.GetAll().Single().TargetPath.Equals(targetB, StringComparison.OrdinalIgnoreCase),
                "persisted record updated to TargetB");

            var r3 = await DirectoryJunctionRelocator.RestoreAsync(source, options: opts);
            Check(r3.Succeeded && !DirectoryJunction.Exists(source) && !Directory.Exists(targetB),
                $"restore from TargetB succeeded: {r3.Error}");

            return "PASS cross_drive_or_retarget: Relocate -> Retarget (TargetA -> TargetB) -> Restore with zero leftovers";
        }
        finally
        {
            CleanupDirectory(srcRoot);
            if (!string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase))
                CleanupDirectory(dstRoot);
        }
    }

    // -------------------- 6. locked_file --------------------
    private static async Task<string> RunLockedFileAsync()
    {
        var (srcRoot, dstRoot) = CreateTwoRootSandboxes("LockedFile");
        try
        {
            var source = Path.Join(srcRoot, "LockedDir");
            var target = Path.Join(dstRoot, "LockedDir");
            Directory.CreateDirectory(source);
            var lockedFile = Path.Join(source, "active.db");
            File.WriteAllText(lockedFile, "open-database-content");

            using var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            // 6a. Restart Manager detects our current process holding active.db
            var rmLocks = FileLockDetector.DetectLockingProcesses(source, includeCurrentProcess: true);
            Check(rmLocks.Any(p => p.ProcessId == Environment.ProcessId),
                $"Restart Manager detected current PID {Environment.ProcessId} locking active.db");

            // 6b. Phase 0 lock detection rejects relocate before touching destination
            var store = new InMemoryRelocationRecordStore();
            var guardCtx = BuildPermissiveTestGuard(srcRoot, dstRoot);
            var res = await DirectoryJunctionRelocator.RelocateAsync(
                source,
                target,
                options: new DirectoryRelocationOptions
                {
                    RecordStore = store,
                    GuardContext = guardCtx,
                    DetectCurrentProcessLocks = true,
                }
            );
            Check(!res.Succeeded && res.Error!.Contains("in use", StringComparison.OrdinalIgnoreCase),
                "Phase 0 lock guard rejected locked directory");
            Check(!Directory.Exists(target) && Directory.Exists(source) && !DirectoryJunction.Exists(source),
                "source untouched and target not created on Phase 0 lock");

            // 6c. Even if Phase 0 pre-check is skipped, copy/rename fails cleanly and rolls back with zero damage
            var res2 = await DirectoryJunctionRelocator.RelocateAsync(
                source,
                target,
                options: new DirectoryRelocationOptions
                {
                    RecordStore = store,
                    GuardContext = guardCtx,
                    SkipPreLockCheck = true,
                }
            );
            Check(!res2.Succeeded, "relocate fails when file is locked even without pre-check");
            Check(!Directory.Exists(target) && !Directory.Exists(source + ".jeek-backup")
                && Directory.Exists(source) && !DirectoryJunction.Exists(source),
                "zero-damage rollback leaves source intact and no target/backup residue");

            // Release in-process lock so we can test post-100%-copy switch-phase external locks.
            lockStream.Dispose();

            // 6d. Post-100%-copy switch-phase external file-handle lock (FileShare.Read allows 100% copy, blocks Directory.Move)
            var subCwd = Path.Join(source, "sub_cwd");
            Directory.CreateDirectory(subCwd);
            var switchFile = Path.Join(subCwd, "payload.dat");
            File.WriteAllText(switchFile, "post-copy-switch-lock-payload");

            Process? extFileHolder = null;
            try
            {
                var holderPid = 0;
                var resFileSwitch = await DirectoryJunctionRelocator.RelocateAsync(
                    source,
                    target,
                    options: new DirectoryRelocationOptions
                    {
                        RecordStore = store,
                        GuardContext = guardCtx,
                        SkipPreLockCheck = true,
                        BeforeSwitch = () =>
                        {
                            var escaped = switchFile.Replace("'", "''");
                            var script =
                                $"$fs = [System.IO.File]::Open('{escaped}', [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read); " +
                                "Write-Output 'REL_FILE_LOCKED'; [Console]::Out.Flush(); " +
                                "Start-Sleep -Seconds 30; $fs.Dispose()";
                            extFileHolder = DirectoryLockProbe.StartPowerShellHolder(script, Environment.SystemDirectory);
                            DirectoryLockProbe.WaitForStdoutMarkerAsync(extFileHolder, "REL_FILE_LOCKED", TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                            holderPid = extFileHolder.Id;
                        },
                    }
                );
                Check(!resFileSwitch.Succeeded && !resFileSwitch.Cancelled, "relocate fails when external process locks file at switch phase");
                Check(holderPid > 0
                    && resFileSwitch.Error is not null
                    && resFileSwitch.Error.Contains("powershell", StringComparison.OrdinalIgnoreCase)
                    && resFileSwitch.Error.Contains(holderPid.ToString(), StringComparison.Ordinal)
                    && resFileSwitch.Error.Contains("payload.dat", StringComparison.OrdinalIgnoreCase),
                    $"switch-phase file lock error must contain process name, PID, and locked file (got: '{resFileSwitch.Error}')");
                Check(!Directory.Exists(target) && !Directory.Exists(source + ".jeek-backup")
                    && Directory.Exists(source) && !DirectoryJunction.Exists(source),
                    "switch-phase file lock rolled back cleanly with zero residue");
            }
            finally
            {
                DirectoryLockProbe.KillAndDispose(extFileHolder);
            }

            // 6e. Post-100%-copy switch-phase external CWD directory lock (no open files, only WorkingDirectory)
            Process? extCwdHolder = null;
            try
            {
                var cwdPid = 0;
                var resCwdSwitch = await DirectoryJunctionRelocator.RelocateAsync(
                    source,
                    target,
                    options: new DirectoryRelocationOptions
                    {
                        RecordStore = store,
                        GuardContext = guardCtx,
                        SkipPreLockCheck = true,
                        BeforeSwitch = () =>
                        {
                            var script = "Write-Output 'REL_CWD_LOCKED'; [Console]::Out.Flush(); Start-Sleep -Seconds 30";
                            extCwdHolder = DirectoryLockProbe.StartPowerShellHolder(script, subCwd);
                            DirectoryLockProbe.WaitForStdoutMarkerAsync(extCwdHolder, "REL_CWD_LOCKED", TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                            cwdPid = extCwdHolder.Id;
                        },
                    }
                );
                Check(!resCwdSwitch.Succeeded && !resCwdSwitch.Cancelled, "relocate fails when external process holds CWD at switch phase");
                Check(cwdPid > 0
                    && resCwdSwitch.Error is not null
                    && resCwdSwitch.Error.Contains("powershell", StringComparison.OrdinalIgnoreCase)
                    && resCwdSwitch.Error.Contains(cwdPid.ToString(), StringComparison.Ordinal)
                    && resCwdSwitch.Error.Contains("sub_cwd", StringComparison.OrdinalIgnoreCase),
                    $"switch-phase CWD lock error must contain process name, PID, and locked dir (got: '{resCwdSwitch.Error}')");
                Check(!Directory.Exists(target) && !Directory.Exists(source + ".jeek-backup")
                    && Directory.Exists(source) && !DirectoryJunction.Exists(source),
                    "switch-phase CWD lock rolled back cleanly with zero residue");
            }
            finally
            {
                DirectoryLockProbe.KillAndDispose(extCwdHolder);
            }

            return "PASS locked_file: Restart Manager PID detection, Phase 0 fail-fast, Phase 1/2 zero-damage rollback, and post-copy external file/CWD switch-phase lock attribution";
        }
        finally
        {
            CleanupDirectory(srcRoot);
            if (!string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase))
                CleanupDirectory(dstRoot);
        }
    }

    // -------------------- 7. cancel_rollback --------------------
    private static async Task<string> RunCancelRollbackAsync()
    {
        var (srcRoot, dstRoot) = CreateTwoRootSandboxes("CancelRollback");
        try
        {
            var source = Path.Join(srcRoot, "CancelDir");
            var target = Path.Join(dstRoot, "CancelDir");
            Directory.CreateDirectory(source);
            for (var i = 0; i < 8; i++)
                File.WriteAllBytes(Path.Join(source, $"chunk_{i}.bin"), new byte[32 * 1024]);

            var store = new InMemoryRelocationRecordStore();
            var guardCtx = BuildPermissiveTestGuard(srcRoot, dstRoot);

            // 7a. Cancel right before switch (after copy finished) -> full target rollback, source untouched
            using var cts = new CancellationTokenSource();
            var cancelRes = await DirectoryJunctionRelocator.RelocateAsync(
                source,
                target,
                cancellationToken: cts.Token,
                options: new DirectoryRelocationOptions
                {
                    RecordStore = store,
                    GuardContext = guardCtx,
                    BeforeSwitch = () =>
                    {
                        cts.Cancel();
                        cts.Token.ThrowIfCancellationRequested();
                    },
                }
            );
            Check(!cancelRes.Succeeded && cancelRes.Cancelled, "cancellation reported accurately");
            Check(!Directory.Exists(target) && Directory.Exists(source) && !DirectoryJunction.Exists(source)
                && !Directory.Exists(source + ".jeek-backup")
                && Directory.GetFiles(source).Length == 8,
                "pre-switch cancellation rolled back target cleanly with zero damage to source");

            // 7b. Failure right after Directory.Move(sourceAnchor, backup) -> restores backup -> sourceAnchor & cleans target + prepared link
            var swapFailRes = await DirectoryJunctionRelocator.RelocateAsync(
                source,
                target,
                options: new DirectoryRelocationOptions
                {
                    RecordStore = store,
                    GuardContext = guardCtx,
                    AfterAnchorMoved = () => throw new IOException("Simulated swap failure"),
                }
            );
            Check(!swapFailRes.Succeeded && !swapFailRes.Cancelled, "simulated post-backup-move failure returned error");
            Check(Directory.Exists(source) && !DirectoryJunction.Exists(source)
                && Directory.GetFiles(source).Length == 8
                && !Directory.Exists(source + ".jeek-backup")
                && !Directory.Exists(target)
                && !Directory.EnumerateFileSystemEntries(srcRoot, "*.jeek-link-*").Any(),
                "swap failure restored .jeek-backup -> source and removed target + .jeek-link-*");

            return "PASS cancel_rollback: pre-switch cancellation rollback + post-backup-move atomic restore with 0 residue";
        }
        finally
        {
            CleanupDirectory(srcRoot);
            if (!string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase))
                CleanupDirectory(dstRoot);
        }
    }

    // -------------------- 8. permanent_delete_and_junction_modes --------------------
    private static async Task<string> RunPermanentDeleteAndJunctionModesAsync()
    {
        var sandbox = CreateSandbox("PermDelete");
        try
        {
            var store = new InMemoryRelocationRecordStore();
            var guardCtx = BuildPermissiveTestGuard(sandbox, sandbox);

            // 8a. Normal directory permanent delete (with read-only file + internal junction to external canary)
            var canaryDir = Path.Join(sandbox, "CanaryExternal");
            var canaryFile = Path.Join(canaryDir, "keep_me.txt");
            Directory.CreateDirectory(canaryDir);
            File.WriteAllText(canaryFile, "must-survive");

            var victimDir = Path.Join(sandbox, "VictimDir");
            Directory.CreateDirectory(Path.Join(victimDir, "sub"));
            var roFile = Path.Join(victimDir, "sub", "ro.bin");
            File.WriteAllBytes(roFile, new byte[4096]);
            File.SetAttributes(roFile, FileAttributes.ReadOnly);
            var innerJunc = Path.Join(victimDir, "inner_junc");
            DirectoryJunction.Create(innerJunc, canaryDir);

            var delNormal = await DiskTreeDeleter.DeleteAsync(victimDir, JunctionDeleteMode.Unspecified, default, store, guardCtx);
            Check(delNormal.Succeeded && delNormal.FreedBytes == 4096, $"permanent dir delete freed 4096B (got {delNormal.FreedBytes})");
            Check(!Directory.Exists(victimDir), "victim directory permanently removed");
            Check(Directory.Exists(canaryDir) && File.ReadAllText(canaryFile) == "must-survive",
                "external canary behind internal junction untouched");

            // 8b. Relocated junction requires explicit mode
            var tgt1 = Path.Join(sandbox, "RelocTarget1");
            var link1 = Path.Join(sandbox, "RelocLink1");
            Directory.CreateDirectory(tgt1);
            File.WriteAllBytes(Path.Join(tgt1, "data.bin"), new byte[2048]);
            DirectoryJunction.Create(link1, tgt1);
            store.Upsert(link1, tgt1, 2048);

            var delUnspecified = await DiskTreeDeleter.DeleteAsync(link1, JunctionDeleteMode.Unspecified, default, store, guardCtx);
            Check(!delUnspecified.Succeeded && DirectoryJunction.Exists(link1),
                "Unspecified mode refused for junction deletion");

            // 8c. LinkOnly removes junction only, preserves target data
            var delLinkOnly = await DiskTreeDeleter.DeleteAsync(link1, JunctionDeleteMode.LinkOnly, default, store, guardCtx);
            Check(delLinkOnly.Succeeded && delLinkOnly.TargetFreedBytes == 0, "LinkOnly succeeded");
            Check(!Directory.Exists(link1) && Directory.Exists(tgt1) && File.Exists(Path.Join(tgt1, "data.bin")),
                "LinkOnly removed link and preserved target data");
            Check(!store.ContainsSource(link1), "LinkOnly removed record from store");

            // 8d. LinkAndTarget removes both junction AND target data permanently
            var tgt2 = Path.Join(sandbox, "RelocTarget2");
            var link2 = Path.Join(sandbox, "RelocLink2");
            Directory.CreateDirectory(tgt2);
            File.WriteAllBytes(Path.Join(tgt2, "big.bin"), new byte[8192]);
            DirectoryJunction.Create(link2, tgt2);
            store.Upsert(link2, tgt2, 8192);

            var delBoth = await DiskTreeDeleter.DeleteAsync(link2, JunctionDeleteMode.LinkAndTarget, default, store, guardCtx);
            Check(delBoth.Succeeded && delBoth.TargetFreedBytes == 8192, $"LinkAndTarget freed 8192B target (got {delBoth.TargetFreedBytes})");
            Check(!Directory.Exists(link2) && !Directory.Exists(tgt2), "LinkAndTarget removed both link and target");
            Check(!store.ContainsSource(link2), "LinkAndTarget removed record from store");

            // 8e. P2-1: LinkAndTarget with a locked file inside target must return Succeeded=false and LeftoverCount>0
            var tgtLocked = Path.Join(sandbox, "RelocTargetLocked");
            var linkLocked = Path.Join(sandbox, "RelocLinkLocked");
            Directory.CreateDirectory(tgtLocked);
            var lockedTargetFile = Path.Join(tgtLocked, "held.bin");
            File.WriteAllBytes(lockedTargetFile, new byte[1024]);
            DirectoryJunction.Create(linkLocked, tgtLocked);
            store.Upsert(linkLocked, tgtLocked, 1024);
            using (var held = new FileStream(lockedTargetFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var delLocked = await DiskTreeDeleter.DeleteAsync(linkLocked, JunctionDeleteMode.LinkAndTarget, default, store, guardCtx);
                Check(!delLocked.Succeeded && delLocked.LeftoverCount > 0 && !string.IsNullOrWhiteSpace(delLocked.Error),
                    $"LinkAndTarget with locked target returns Succeeded=false & LeftoverCount>0 (got Succeeded={delLocked.Succeeded}, Leftovers={delLocked.LeftoverCount})");
                Check(!Directory.Exists(linkLocked) && Directory.Exists(tgtLocked),
                    "LinkAndTarget removed link while reporting target leftovers");
            }

            // 8f. P2-2: Volume mount point (Volume{...}) must be rejected by both DirectoryJunction.Delete and DiskTreeDeleter
            var volMount = Path.Join(sandbox, "SyntheticVolumeMount");
            if (TryCreateSyntheticVolumeMountPoint(volMount))
            {
                try
                {
                    Check(DirectoryJunction.TryGetReparsePointInfo(volMount, out var vInfo) && vInfo.IsVolumeMountPoint,
                        "synthetic Volume{...} mount point created");
                    var threwOnVol = false;
                    try { DirectoryJunction.Delete(volMount); }
                    catch (IOException) { threwOnVol = true; }
                    Check(threwOnVol && Directory.Exists(volMount),
                        "DirectoryJunction.Delete refuses Volume{...} mount point without removing it");

                    var delVol = await DiskTreeDeleter.DeleteAsync(volMount, JunctionDeleteMode.LinkOnly, default, store, guardCtx);
                    Check(!delVol.Succeeded && delVol.Error!.Contains("Volume mount point", StringComparison.OrdinalIgnoreCase)
                        && Directory.Exists(volMount),
                        $"DiskTreeDeleter refuses Volume{{...}} mount point without removing it (got: {delVol.Error})");
                }
                finally
                {
                    FastFileOperations.TryDeleteEmptyDirectoryFast(FastFileOperations.ToExtendedPath(volMount), 0, out _);
                }
            }

            // 8g. Tier 0 path blocked on delete
            var delBlocked = await DiskTreeDeleter.DeleteAsync(Environment.GetFolderPath(Environment.SpecialFolder.Windows), JunctionDeleteMode.LinkOnly);
            Check(!delBlocked.Succeeded && delBlocked.Error!.Contains("Tier 0", StringComparison.OrdinalIgnoreCase),
                "Tier 0 Windows path rejected by DiskTreeDeleter");

            return "PASS permanent_delete_and_junction_modes: normal+RO+inner-junction safe delete, LinkOnly, LinkAndTarget+locked leftovers, Volume mount guard, Tier 0 block";
        }
        finally
        {
            CleanupDirectory(sandbox);
        }
    }

    // -------------------- 9. tree_mft_and_refresh --------------------
    private static async Task<string> RunTreeMftAndRefreshAsync()
    {
        // 9a. Synthetic MFT records verifying directFileCount, subtreeFileCount, subtreeDirCount, reparseTag, and cloud placeholders
        const int recSize = 1024;
        var builder = new NtfsMftScanner.MftIndexBuilder(32, recSize);
        builder.ParseRecord(MakeMftRecord(recSize, 0x0003, 0, a => AppendResidentAttr(a, 0x30, MakeFileNameAttr(5, ".", 3, true))), 5);
        builder.ParseRecord(MakeMftRecord(recSize, 0x0003, 0, a => AppendResidentAttr(a, 0x30, MakeFileNameAttr(5, "Projects", 1, true))), 10);
        builder.ParseRecord(MakeMftRecord(recSize, 0x0003, 0, a =>
        {
            AppendResidentAttr(a, 0x10, MakeStdInfoAttr(0x0400));
            AppendResidentAttr(a, 0x30, MakeFileNameAttr(10, "OneDriveCloudDir", 1, true));
            AppendResidentAttr(a, 0xC0, MakeReparseAttr(0x9000001Au)); // IO_REPARSE_TAG_CLOUD (non-surrogate!)
        }), 11);
        builder.ParseRecord(MakeMftRecord(recSize, 0x0003, 0, a =>
        {
            AppendResidentAttr(a, 0x10, MakeStdInfoAttr(0x0400));
            AppendResidentAttr(a, 0x30, MakeFileNameAttr(10, "LinkedDir", 1, true));
            AppendResidentAttr(a, 0xC0, MakeReparseAttr(0xA0000003u)); // MountPoint (NameSurrogate!)
        }), 12);
        // Normal file in Projects (300 B) + 0-byte file in Projects
        builder.ParseRecord(MakeMftRecord(recSize, 0x0001, 0, a =>
        {
            AppendResidentAttr(a, 0x30, MakeFileNameAttr(10, "a.bin", 1, false));
            AppendNonResidentDataAttr(a, 0, 300);
        }), 13);
        builder.ParseRecord(MakeMftRecord(recSize, 0x0001, 0, a =>
        {
            AppendResidentAttr(a, 0x30, MakeFileNameAttr(10, "empty.txt", 1, false));
            AppendResidentAttr(a, 0x80, []);
        }), 14);
        // Hydrated cloud file (500 B) + dehydrated cloud placeholder (9000 B logical -> 0 local) inside OneDriveCloudDir
        builder.ParseRecord(MakeMftRecord(recSize, 0x0001, 0, a =>
        {
            AppendResidentAttr(a, 0x10, MakeStdInfoAttr(0x0400));
            AppendResidentAttr(a, 0x30, MakeFileNameAttr(11, "local.docx", 1, false));
            AppendResidentAttr(a, 0xC0, MakeReparseAttr(0x9000001Au));
            AppendNonResidentDataAttr(a, 0, 500);
        }), 15);
        builder.ParseRecord(MakeMftRecord(recSize, 0x0001, 0, a =>
        {
            AppendResidentAttr(a, 0x10, MakeStdInfoAttr(0x00400400)); // REPARSE | RECALL_ON_DATA_ACCESS
            AppendResidentAttr(a, 0x30, MakeFileNameAttr(11, "cloud_only.mp4", 1, false));
            AppendResidentAttr(a, 0xC0, MakeReparseAttr(0x9000101Au));
            AppendNonResidentDataAttr(a, 0, 9000);
        }), 16);
        // File inside LinkedDir (7777 B) -> MUST NOT be counted!
        builder.ParseRecord(MakeMftRecord(recSize, 0x0001, 0, a =>
        {
            AppendResidentAttr(a, 0x30, MakeFileNameAttr(12, "ignored.bin", 1, false));
            AppendNonResidentDataAttr(a, 0, 7777);
        }), 17);

        var snap = builder.Build(@"C:\", 1);
        Check(snap.TryGetDirectoryInfo(@"C:\Projects", out var projInfo), "MFT resolved C:\\Projects");
        Check(projInfo.DirectFileCount == 2 && projInfo.SubtreeFileCount == 4 && projInfo.SubtreeDirCount == 2
            && projInfo.SubtreeBytes == 800,
            $"MFT counts/bytes mismatch: direct={projInfo.DirectFileCount}, files={projInfo.SubtreeFileCount}, dirs={projInfo.SubtreeDirCount}, bytes={projInfo.SubtreeBytes}");
        Check(snap.TryGetChildDirectories(@"C:\Projects", out var projChildren) && projChildren.Count == 2,
            "TryGetChildDirectories returns OneDriveCloudDir + LinkedDir");
        var juncEntry = projChildren.Single(c => c.Name == "LinkedDir");
        Check(juncEntry.IsNameSurrogateReparse && juncEntry.ReparseTag == 0xA0000003u && juncEntry.SubtreeBytes == 0,
            "LinkedDir marked as MountPoint reparse with 0 subtree bytes");
        var cloudEntry = projChildren.Single(c => c.Name == "OneDriveCloudDir");
        Check(!cloudEntry.IsNameSurrogateReparse && cloudEntry.ReparseTag == 0x9000001Au
            && cloudEntry.SubtreeFileCount == 2 && cloudEntry.SubtreeBytes == 500,
            "Cloud dir descended, hydrated=500B, dehydrated=0B");

        // 9b. DiskTreeIndexService Win32 fallback + lazy direct files + O(Depth) refresh after delete/relocate/restore
        var sandbox = CreateSandbox("TreeRefresh");
        try
        {
            var treeRoot = Path.Join(sandbox, "Root");
            var dirA = Path.Join(treeRoot, "DirA");
            var dirSub = Path.Join(dirA, "Sub");
            var dirB = Path.Join(treeRoot, "DirB");
            var extTarget = Path.Join(sandbox, "ExternalTarget");
            Directory.CreateDirectory(dirSub);
            Directory.CreateDirectory(dirB);
            Directory.CreateDirectory(extTarget);

            File.WriteAllBytes(Path.Join(treeRoot, "root.bin"), new byte[100]);
            File.WriteAllBytes(Path.Join(dirA, "a.bin"), new byte[200]);
            File.WriteAllBytes(Path.Join(dirSub, "sub.bin"), new byte[400]);
            File.WriteAllBytes(Path.Join(dirB, "b.bin"), new byte[800]);
            File.WriteAllBytes(Path.Join(extTarget, "ext.bin"), new byte[5000]);

            // Junction inside DirA pointing to extTarget (5000B) -> MUST NOT be counted in DirA!
            var juncInA = Path.Join(dirA, "ExtLink");
            DirectoryJunction.Create(juncInA, extTarget);

            var store = new InMemoryRelocationRecordStore();
            var tree = new DiskTreeIndexService(store);
            var scanRes = await tree.ScanAsync(treeRoot, forceWin32Fallback: true);
            Check(scanRes.Engine == DiskTreeScanEngine.Win32Fallback
                && scanRes.IndexedBytes == 1500
                && scanRes.TotalFiles == 4,
                $"Win32 fallback indexed exact 1500B / 4 files (got {scanRes.IndexedBytes}B / {scanRes.TotalFiles} files)");

            var rootChildren = tree.GetChildren(treeRoot, includeDirectFiles: true);
            Check(rootChildren.Count == 3 && rootChildren[0].Name == "DirB" && rootChildren[0].SizeBytes == 800
                && rootChildren[1].Name == "DirA" && rootChildren[1].SizeBytes == 600
                && rootChildren[2].Name == "root.bin" && rootChildren[2].SizeBytes == 100,
                "root children sorted descending with lazy direct files");

            // Delete Sub (400B, 1 file, 1 dir) -> O(Depth) refresh updates DirA (600 -> 200) and Root (1500 -> 1100)
            var guardCtx = BuildPermissiveTestGuard(sandbox, sandbox);
            var delSub = await DiskTreeDeleter.DeleteAsync(dirSub, JunctionDeleteMode.Unspecified, default, store, guardCtx);
            Check(delSub.Succeeded, "deleted Sub");
            Check(tree.RefreshAfterMutation(dirSub, DiskTreeMutationKind.Deleted), "O(Depth) delete refresh succeeded");
            Check(tree.FindNode(dirA)!.SizeBytes == 200 && tree.Root!.SizeBytes == 1100 && tree.Root.SubtreeFileCount == 3,
                $"post-delete parent chain exact (DirA={tree.FindNode(dirA)!.SizeBytes}, Root={tree.Root!.SizeBytes})");

            // Relocate DirB (800B) -> O(Depth) refresh sets DirB=0 (junction) and Root=300
            var movedB = Path.Join(sandbox, "MovedDirB");
            var relocB = await DirectoryJunctionRelocator.RelocateAsync(
                dirB, movedB, options: new DirectoryRelocationOptions { RecordStore = store, GuardContext = guardCtx });
            Check(relocB.Succeeded, $"relocated DirB: {relocB.Error}");
            Check(tree.RefreshAfterMutation(dirB, DiskTreeMutationKind.Relocated), "O(Depth) relocate refresh succeeded");
            var dirBNode = tree.FindNode(dirB)!;
            Check(dirBNode.SizeBytes == 0 && dirBNode.IsJunction && dirBNode.IsRelocatedJunction
                && tree.Root.SizeBytes == 300 && tree.Root.SubtreeFileCount == 2,
                $"post-relocate refresh exact (DirB={dirBNode.SizeBytes}, Root={tree.Root.SizeBytes})");

            // Restore DirB -> O(Depth) refresh restores DirB=800 and Root=1100
            var restoreB = await DirectoryJunctionRelocator.RestoreAsync(
                dirB, options: new DirectoryRelocationOptions { RecordStore = store, GuardContext = guardCtx });
            Check(restoreB.Succeeded, $"restored DirB: {restoreB.Error}");
            Check(tree.RefreshAfterMutation(dirB, DiskTreeMutationKind.Restored), "O(Depth) restore refresh succeeded");
            Check(tree.FindNode(dirB)!.SizeBytes == 800 && !tree.FindNode(dirB)!.IsReparsePoint
                && tree.Root.SizeBytes == 1100 && tree.Root.SubtreeFileCount == 3,
                $"post-restore refresh exact (DirB={tree.FindNode(dirB)!.SizeBytes}, Root={tree.Root.SizeBytes})");

            // P2-3: Direct file deletion refresh (both loaded DirectFiles and unloaded DirectFiles) updates tree & volume space
            var rootFile = Path.Join(treeRoot, "root.bin");
            File.Delete(rootFile);
            Check(tree.RefreshAfterMutation(rootFile, DiskTreeMutationKind.Deleted), "direct file delete refresh (loaded) succeeded");
            Check(tree.Root.SizeBytes == 1000 && tree.Root.SubtreeFileCount == 2 && tree.VolumeTotalBytes > 0,
                $"post-loaded-file-delete exact (Root={tree.Root.SizeBytes}, files={tree.Root.SubtreeFileCount})");

            var dirAFile = Path.Join(dirA, "a.bin");
            File.Delete(dirAFile);
            Check(tree.RefreshAfterMutation(dirAFile, DiskTreeMutationKind.Deleted), "direct file delete refresh (unloaded) succeeded");
            Check(tree.FindNode(dirA)!.SizeBytes == 0 && tree.Root.SizeBytes == 800 && tree.Root.SubtreeFileCount == 1
                && tree.VolumeTotalBytes > 0,
                $"post-unloaded-file-delete exact (DirA={tree.FindNode(dirA)!.SizeBytes}, Root={tree.Root.SizeBytes})");

            return "PASS tree_mft_and_refresh: MFT counts/tags/cloud-placeholders, Win32 fallback, lazy files, O(Depth) refresh (dir/file delete, relocate, restore)";
        }
        finally
        {
            CleanupDirectory(sandbox);
        }
    }

    // -------------------- 10. queue_path_conflict --------------------
    private static async Task<string> RunQueuePathConflictAsync()
    {
        using var queue = new DiskSpaceOperationQueue();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var opRoot = new DiskTreeOperationItem(DiskPathAction.Relocate, @"C:\Games\BigTitle", @"D:\Games\BigTitle");
        var opSame = new DiskTreeOperationItem(DiskPathAction.Delete, @"C:\Games\BigTitle");
        var opChild = new DiskTreeOperationItem(DiskPathAction.Delete, @"C:\Games\BigTitle\DLC");
        var opAncestor = new DiskTreeOperationItem(DiskPathAction.Relocate, @"C:\Games", @"D:\Games");
        var opTargetConflict = new DiskTreeOperationItem(DiskPathAction.Relocate, @"C:\Other", @"D:\Games\BigTitle\Sub");
        var opSibling = new DiskTreeOperationItem(DiskPathAction.Delete, @"C:\Games\OtherTitle");

        // P0-2: Equivalent physical path spellings must all overlap in PathsOverlap
        Check(DiskSpaceOperationQueue.PathsOverlap(@"C:\Games\BigTitle", @"//?/C:/Games/BigTitle"),
            "PathsOverlap matches //?/C:/... with C:\\...");
        Check(DiskSpaceOperationQueue.PathsOverlap(@"C:\Games\BigTitle", @"\\.\C:\Games\BigTitle\DLC"),
            "PathsOverlap matches \\\\.\\C:\\... child with C:\\...");
        Check(DiskSpaceOperationQueue.PathsOverlap(@"C:\Games\BigTitle", @"\??\C:\Games\BigTitle"),
            "PathsOverlap matches \\??\\C:\\... with C:\\...");
        Check(DiskSpaceOperationQueue.PathsOverlap(@"C:\Games\BigTitle", @"\\localhost\C$\Games\BigTitle\Sub"),
            "PathsOverlap matches \\\\localhost\\C$\\... with C:\\...");

        var t1 = queue.Enqueue(opRoot, [@"C:\Games\BigTitle", @"D:\Games\BigTitle"], async _ =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return new DiskSpaceOperationResult(true);
        });
        Check(t1 is not null, "first operation enqueued");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Check(!queue.CanEnqueue(opSame, [@"C:\Games\BigTitle"])
            && queue.Enqueue(opSame, [@"C:\Games\BigTitle"], _ => Task.FromResult(new DiskSpaceOperationResult(true))) is null,
            "identical path rejected while active");
        Check(!queue.CanEnqueue(opChild, [@"C:\Games\BigTitle\DLC"])
            && queue.Enqueue(opChild, [@"C:\Games\BigTitle\DLC"], _ => Task.FromResult(new DiskSpaceOperationResult(true))) is null,
            "descendant path rejected while ancestor active");
        Check(!queue.CanEnqueue(opAncestor, [@"C:\Games", @"D:\Games"])
            && queue.Enqueue(opAncestor, [@"C:\Games", @"D:\Games"], _ => Task.FromResult(new DiskSpaceOperationResult(true))) is null,
            "ancestor path rejected while descendant active");
        Check(!queue.CanEnqueue(opTargetConflict, [@"C:\Other", @"D:\Games\BigTitle\Sub"])
            && queue.Enqueue(opTargetConflict, [@"C:\Other", @"D:\Games\BigTitle\Sub"], _ => Task.FromResult(new DiskSpaceOperationResult(true))) is null,
            "overlapping target path rejected while active");

        var siblingRan = false;
        var tSib = queue.Enqueue(opSibling, [@"C:\Games\OtherTitle"], _ =>
        {
            siblingRan = true;
            return Task.FromResult(new DiskSpaceOperationResult(true));
        });
        Check(tSib is not null, "non-overlapping sibling accepted into FIFO queue");

        release.TrySetResult();
        await Task.WhenAll(t1!, tSib!).WaitAsync(TimeSpan.FromSeconds(10));
        Check(siblingRan, "sibling ran cleanly after first finished");

        // Once idle, previously conflicting child path can now enqueue and execute
        var childRan = false;
        var tChild = queue.Enqueue(opChild, [@"C:\Games\BigTitle\DLC"], _ =>
        {
            childRan = true;
            return Task.FromResult(new DiskSpaceOperationResult(true));
        });
        Check(tChild is not null, "child path accepted once previous operation finished");
        await tChild!.WaitAsync(TimeSpan.FromSeconds(5));
        Check(childRan, "child ran cleanly after unlock");

        return "PASS queue_path_conflict: same/descendant/ancestor/target overlap rejected, sibling allowed, post-drain unlock works";
    }

    // -------------------- Helpers --------------------

    private static string CreateSandbox(string label)
    {
        var dir = Path.Join(Path.GetTempPath(), $"JeekRelocProbe-{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return DirectoryJunction.NormalizeDisplayPath(dir);
    }

    private static (string SourceRoot, string TargetRoot) CreateTwoRootSandboxes(string label)
    {
        var stamp = Guid.NewGuid().ToString("N");
        var src = CreateSandbox(label + "-Src");

        // Prefer a second fixed NTFS drive when available to exercise real cross-drive relocation,
        // falling back to a sibling temp folder on the same NTFS volume when only one drive exists.
        var srcDrive = Path.GetPathRoot(src);
        foreach (var drive in DiskSpaceItemManager.GetTargetDrives())
        {
            if (string.Equals(drive.Root, srcDrive, StringComparison.OrdinalIgnoreCase))
                continue;
            if (drive.FreeBytes < 64 * 1024 * 1024)
                continue;
            var candidate = Path.Join(drive.Root, $"JeekRelocProbe-{label}-Dst-{stamp}");
            try
            {
                Directory.CreateDirectory(candidate);
                return (src, DirectoryJunction.NormalizeDisplayPath(candidate));
            }
            catch
            {
                // Root of secondary drive not writable; try next or fallback.
            }
        }

        var fallbackDst = CreateSandbox(label + "-Dst");
        return (src, fallbackDst);
    }

    private static DiskPathGuardContext BuildPermissiveTestGuard(string sandboxA, string sandboxB)
    {
        // Use a realistic Windows layout where sandbox temp roots are NOT blocked as AppSelfPath,
        // while still keeping all real Tier 0 rules active (drive roots, Windows, metadata, etc.).
        var live = DiskPathGuardContext.CreateLive();
        return new DiskPathGuardContext
        {
            SystemDriveRoot = live.SystemDriveRoot,
            WindowsDir = live.WindowsDir,
            ProgramFilesDir = live.ProgramFilesDir,
            ProgramFilesX86Dir = live.ProgramFilesX86Dir,
            ProgramDataDir = live.ProgramDataDir,
            UsersRootDir = live.UsersRootDir,
            UserProfileDir = live.UserProfileDir,
            LocalAppDataDir = live.LocalAppDataDir,
            RoamingAppDataDir = live.RoamingAppDataDir,
            LocalLowAppDataDir = live.LocalLowAppDataDir,
            AppOwnedPaths = live.AppOwnedPaths,
            CurrentProcessPath = live.CurrentProcessPath,
            DirectoryHasEntries = live.DirectoryHasEntries,
            DetectLocks = live.DetectLocks,
            DetectServices = live.DetectServices,
            IsManagedRelocatedJunction = live.IsManagedRelocatedJunction,
        };
    }

    private static bool TryCreateRelativeSymlink(string linkPath, string relativeTarget)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, relativeTarget);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static unsafe bool TryApplyWofCompression(string filePath)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "compact.exe",
                Arguments = $"/c /f /exe:xpress4k \"{filePath}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (proc is null)
                return false;
            proc.WaitForExit(10000);
            if (proc.ExitCode != 0)
                return false;

            // Verify WOF external backing via FSCTL_GET_EXTERNAL_BACKING (0x00090310),
            // since wof.sys transparently hides FILE_ATTRIBUTE_REPARSE_POINT from GetFileAttributesW.
            const uint fileReadAttributes = 0x00000080u;
            const uint fileShareAll = 0x00000007u;
            const uint openExisting = 3u;
            const uint fsctlGetExternalBacking = 0x00090310u;

            using var handle = ProbeCreateFileW(
                FastFileOperations.ToExtendedPath(filePath),
                fileReadAttributes,
                fileShareAll,
                IntPtr.Zero,
                openExisting,
                0,
                IntPtr.Zero
            );
            if (handle.IsInvalid)
                return false;

            var buf = new byte[128];
            fixed (byte* ptr = buf)
            {
                return ProbeDeviceIoControl(handle, fsctlGetExternalBacking, IntPtr.Zero, 0, (IntPtr)ptr, (uint)buf.Length, out _, IntPtr.Zero);
            }
        }
        catch
        {
            return false;
        }
    }

    private static unsafe bool TrySetSyntheticNonSurrogateReparsePoint(string path)
    {
        try
        {
            const uint customNonSurrogateTag = 0x0000BEEFu;
            const uint genericWrite = 0x40000000u;
            const uint fileShareAll = 0x00000007u;
            const uint openExisting = 3u;
            const uint flags = 0x02000000u | 0x00200000u; // FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT
            const uint fsctlSetReparsePoint = 0x000900A4u;

            var extPath = FastFileOperations.ToExtendedPath(path);
            using var handle = ProbeCreateFileW(extPath, genericWrite, fileShareAll, IntPtr.Zero, openExisting, flags, IntPtr.Zero);
            if (handle.IsInvalid)
                return false;

            // REPARSE_GUID_DATA_BUFFER: 8-byte header + 16-byte GUID + 4-byte payload = 28 bytes
            var buffer = new byte[28];
            MemoryMarshal.Write(buffer.AsSpan(0, 4), customNonSurrogateTag);
            MemoryMarshal.Write(buffer.AsSpan(4, 2), (ushort)4);
            MemoryMarshal.Write(buffer.AsSpan(6, 2), (ushort)0);
            var guid = new Guid("7F3A1C9E-1234-4567-89AB-CDEF01234567");
            guid.TryWriteBytes(buffer.AsSpan(8, 16));
            buffer[24] = 0xDE; buffer[25] = 0xAD; buffer[26] = 0xBE; buffer[27] = 0xEF;

            fixed (byte* ptr = buffer)
            {
                return ProbeDeviceIoControl(handle, fsctlSetReparsePoint, (IntPtr)ptr, (uint)buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero);
            }
        }
        catch
        {
            return false;
        }
    }

    private static unsafe bool TryCreateSyntheticVolumeMountPoint(string path)
    {
        try
        {
            const uint genericWrite = 0x40000000u;
            const uint fileShareAll = 0x00000007u;
            const uint openExisting = 3u;
            const uint flags = 0x02000000u | 0x00200000u;
            const uint fsctlSetReparsePoint = 0x000900A4u;

            Directory.CreateDirectory(path);
            var extPath = FastFileOperations.ToExtendedPath(path);
            using var handle = ProbeCreateFileW(extPath, genericWrite, fileShareAll, IntPtr.Zero, openExisting, flags, IntPtr.Zero);
            if (handle.IsInvalid)
                return false;

            const string subName = @"\??\Volume{00000000-0000-0000-0000-000000000000}\";
            var subBytes = Encoding.Unicode.GetBytes(subName);
            var reparseDataLen = 8 + subBytes.Length + 2 + 2;
            var totalBytes = 8 + reparseDataLen;
            var buffer = new byte[totalBytes];
            MemoryMarshal.Write(buffer.AsSpan(0, 4), ReparsePointInfo.TagMountPoint);
            MemoryMarshal.Write(buffer.AsSpan(4, 2), (ushort)reparseDataLen);
            MemoryMarshal.Write(buffer.AsSpan(6, 2), (ushort)0);
            MemoryMarshal.Write(buffer.AsSpan(8, 2), (ushort)0);
            MemoryMarshal.Write(buffer.AsSpan(10, 2), (ushort)subBytes.Length);
            MemoryMarshal.Write(buffer.AsSpan(12, 2), (ushort)(subBytes.Length + 2));
            MemoryMarshal.Write(buffer.AsSpan(14, 2), (ushort)0);
            subBytes.CopyTo(buffer, 16);

            fixed (byte* ptr = buffer)
            {
                return ProbeDeviceIoControl(handle, fsctlSetReparsePoint, (IntPtr)ptr, (uint)totalBytes, IntPtr.Zero, 0, out _, IntPtr.Zero);
            }
        }
        catch
        {
            return false;
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle ProbeCreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile
    );

    [LibraryImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ProbeDeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped
    );

    private static void CleanupDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return;
        try
        {
            FastFileOperations.DeleteDirectoryContentsParallel(path, removeLinks: true, CancellationToken.None);
            FastFileOperations.TryDeleteEmptyDirectoryFast(FastFileOperations.ToExtendedPath(path), 0, out _);
        }
        catch
        {
            // Best effort.
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("FAIL: " + message);
    }

    private sealed class EmptyEnvStore : IEnvironmentStore
    {
        public string? GetUser(string name) => null;
        public string? GetEffective(string name) => null;
        public void SetUser(string name, string? value) { }
    }

    // Synthetic MFT builders (matching NtfsMftScanner binary layout)
    private static byte[] MakeMftRecord(int recSize, ushort flags, long baseFrn, Action<List<byte>> writeAttrs)
    {
        var rec = new byte[recSize];
        MemoryMarshal.Write(rec.AsSpan(0, 4), 0x454C4946u);
        MemoryMarshal.Write(rec.AsSpan(4, 2), (ushort)48);
        MemoryMarshal.Write(rec.AsSpan(6, 2), (ushort)3);
        MemoryMarshal.Write(rec.AsSpan(20, 2), (ushort)56);
        MemoryMarshal.Write(rec.AsSpan(22, 2), flags);
        MemoryMarshal.Write(rec.AsSpan(32, 8), (ulong)baseFrn);

        var attrs = new List<byte>();
        writeAttrs(attrs);
        attrs.AddRange([0xFF, 0xFF, 0xFF, 0xFF]);
        attrs.CopyTo(rec, 56);

        const ushort usn = 0x2468;
        MemoryMarshal.Write(rec.AsSpan(48, 2), usn);
        rec[50] = rec[510]; rec[51] = rec[511];
        rec[52] = rec[1022]; rec[53] = rec[1023];
        MemoryMarshal.Write(rec.AsSpan(510, 2), usn);
        MemoryMarshal.Write(rec.AsSpan(1022, 2), usn);
        return rec;
    }

    private static void AppendResidentAttr(List<byte> attrs, uint type, byte[] content)
    {
        const ushort valOff = 24;
        var len = (uint)((valOff + content.Length + 7) & ~7);
        var buf = new byte[len];
        MemoryMarshal.Write(buf.AsSpan(0, 4), type);
        MemoryMarshal.Write(buf.AsSpan(4, 4), len);
        buf[8] = 0;
        MemoryMarshal.Write(buf.AsSpan(16, 4), (uint)content.Length);
        MemoryMarshal.Write(buf.AsSpan(20, 2), valOff);
        content.CopyTo(buf, valOff);
        attrs.AddRange(buf);
    }

    private static void AppendNonResidentDataAttr(List<byte> attrs, long lowestVcn, long dataSize)
    {
        var buf = new byte[64];
        MemoryMarshal.Write(buf.AsSpan(0, 4), 0x80u);
        MemoryMarshal.Write(buf.AsSpan(4, 4), 64u);
        buf[8] = 1;
        MemoryMarshal.Write(buf.AsSpan(16, 8), lowestVcn);
        MemoryMarshal.Write(buf.AsSpan(48, 8), dataSize);
        attrs.AddRange(buf);
    }

    private static byte[] MakeFileNameAttr(long parentFrn, string name, byte ns, bool isDir)
    {
        var nameBytes = Encoding.Unicode.GetBytes(name);
        var buf = new byte[66 + nameBytes.Length];
        MemoryMarshal.Write(buf.AsSpan(0, 8), (ulong)parentFrn);
        MemoryMarshal.Write(buf.AsSpan(56, 4), isDir ? 0x10000000u : 0u);
        buf[64] = (byte)name.Length;
        buf[65] = ns;
        nameBytes.CopyTo(buf, 66);
        return buf;
    }

    private static byte[] MakeStdInfoAttr(uint fileAttrs)
    {
        var buf = new byte[48];
        MemoryMarshal.Write(buf.AsSpan(32, 4), fileAttrs);
        return buf;
    }

    private static byte[] MakeReparseAttr(uint tag)
    {
        var buf = new byte[8];
        MemoryMarshal.Write(buf.AsSpan(0, 4), tag);
        return buf;
    }
}
