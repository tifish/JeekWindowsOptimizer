using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>
///     Isolated verification for ElectronUpdaterCleanupItem and all AppCacheCleanupItem kinds
///     (shader caches, RDP, Steam, Epic Games, WeChat, Discord, Spotify, Electron AI editors).
/// </summary>
internal static class AppCacheProbe
{
    internal static async Task<string> RunAsync()
    {
        var root = Path.Join(Path.GetTempPath(), "JeekAppCacheProbe-" + Guid.NewGuid().ToString("N"));
        var local = Path.Join(root, "local");
        var roaming = Path.Join(root, "roaming");
        var outside = Path.Join(root, "outside");
        foreach (var dir in new[] { local, roaming, outside })
            Directory.CreateDirectory(dir);

        static void Check(bool condition, string name) => DiskSpaceCleanupProbe.Require(condition, name);

        static string Write(string path, int bytes = 100)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[bytes]);
            return path;
        }

        try
        {
            var outsideKeep = Write(Path.Join(outside, "keep.dat"), 500);

            // 1. ElectronUpdaterCleanupItem: discovers generic *-updater folders, keeps current.blockmap,
            //    excludes antigravity-updater / t3code-updater (no double-counting), skips locked files.
            var vortexInstaller = Write(Path.Join(local, "vortex-updater", "installer.exe"), 200);
            var vortexBlockmap = Write(Path.Join(local, "vortex-updater", "current.blockmap"), 50);
            var vortexPending = Write(Path.Join(local, "vortex-updater", "pending", "vortex-setup.exe"), 300);
            var gamebuddyInstaller = Write(Path.Join(local, "gamebuddy-updater", "installer.exe"), 150);
            var gamebuddyKeep = Write(Path.Join(local, "com.seasun.gamebuddy-updater", "gamebuddy-resume", "keep.bin"), 40);
            var gamebuddyPending = Write(Path.Join(local, "com.seasun.gamebuddy-updater", "pending", "setup.exe"), 250);
            // Excluded folders owned by AiToolVersionCleanupItem:
            var excludedT3 = Write(Path.Join(local, "t3code-updater", "installer.exe"), 400);
            var excludedAgy = Write(Path.Join(local, "antigravity-updater", "installer.exe"), 400);

            var updaterItem = new ElectronUpdaterCleanupItem(local);
            Check(!updaterItem.IsAvailable, "ElectronUpdater starts hidden before discovery");
            Check(updaterItem.IsChecked && updaterItem.GroupNameKey == "DiskSpaceCleanup", "ElectronUpdater default checked in cleanup group");
            await updaterItem.RefreshAsync();
            Check(updaterItem.IsAvailable, "ElectronUpdater becomes available once discovered");
            // 200 + 300 + 150 + 250 = 900 (excludes blockmap, resume, t3code-updater, antigravity-updater).
            Check(updaterItem.SizeBytes == 900, "ElectronUpdater scan excludes blockmap and dedicated AI tool updaters");

            var emptyUpdater = new ElectronUpdaterCleanupItem(outside);
            await emptyUpdater.RefreshAsync();
            Check(!emptyUpdater.IsAvailable && emptyUpdater.SizeBytes == 0, "ElectronUpdater stays hidden when no updater folders exist");

            using (File.Open(vortexPending, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await updaterItem.CleanAsync();
                Check(updaterItem.State == DiskSpaceItemState.Done && updaterItem.FreedBytes == 600 && updaterItem.SizeBytes == 300,
                    "ElectronUpdater skips locked pending file without failing");
                Check(File.Exists(vortexBlockmap) && File.Exists(gamebuddyKeep)
                    && File.Exists(excludedT3) && File.Exists(excludedAgy)
                    && !File.Exists(vortexInstaller) && !File.Exists(gamebuddyInstaller) && !File.Exists(gamebuddyPending),
                    "ElectronUpdater preserves blockmap, non-payload dirs, and excluded AI tool updaters");
            }
            await updaterItem.CleanAsync();
            Check(updaterItem.State == DiskSpaceItemState.Done && updaterItem.SizeBytes == 0 && !File.Exists(vortexPending),
                "ElectronUpdater retry clears unlocked pending installer");

            // 2. AppCacheCleanupItem: verify all 8 kinds, preserved user data, lock skipping, and reparse guard.
            Directory.CreateDirectory(Path.Join(local, "EpicGamesLauncher", "Saved", "webcache_4430"));
            var paths = new AppCachePaths(local, roaming);
            var keep = new[]
            {
                Write(Path.Join(local, "com.epicgames.eglv2", "auth", "token.dat"), 80),
                Write(Path.Join(local, "com.epicgames.eglv2", "cloud-saves", "save.dat"), 80),
                Write(Path.Join(local, "com.epicgames.eglv2", "EBWebView", "Default", "Network", "Cookies"), 80),
                Write(Path.Join(roaming, "Tencent", "xwechat", "config", "user.cfg"), 80),
                Write(Path.Join(roaming, "Tencent", "xwechat", "All Users", "data.db"), 80),
                Write(Path.Join(roaming, "t3code-v2", "IndexedDB", "state.db"), 80),
                Write(Path.Join(roaming, "Cursor", "User", "settings.json"), 80),
                Write(Path.Join(roaming, "discord", "Local Storage", "leveldb"), 80),
                Write(Path.Join(local, "Spotify", "prefs"), 80),
            };

            foreach (var kind in AppCachePaths.Kinds)
            {
                var targets = paths.Resolve(kind);
                Check(targets.Count > 0, kind + " has target paths");
                foreach (var target in targets)
                    Write(Path.Join(target, "cache.bin"), 100);

                var item = new AppCacheCleanupItem(kind, paths);
                Check(item.IsAvailable == (kind == "ShaderCache"), kind + " initial availability");
                var expectChecked = kind is "RdpCache" or "SteamCache" or "EpicGamesCache" or "DiscordCache" or "WeChatCache" or "ElectronAiEditors";
                Check(item.IsChecked == expectChecked && !item.HasExplicitCheckedChoice, kind + " default checked state");
                if (kind == "ElectronAiEditors")
                    Check(item.GroupNameKey == DeveloperCacheCleanupItem.DeveloperGroup, "ElectronAiEditors in developer group");

                await item.RefreshAsync();
                Check(item.IsAvailable && item.SizeBytes == targets.Count * 100, kind + " exact scan and availability");

                var lockedFile = Path.Join(targets[0], "cache.bin");
                using (File.Open(lockedFile, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    await item.CleanAsync();
                    Check(item.State == DiskSpaceItemState.Done
                        && item.FreedBytes == (targets.Count - 1) * 100
                        && item.SizeBytes == 100,
                        kind + " skips locked file without failing");
                }
                await item.CleanAsync();
                Check(item.State == DiskSpaceItemState.Done && item.SizeBytes == 0, kind + " retry clears unlocked file");
                Check(keep.All(File.Exists), kind + " preserves non-cache user data");
            }

            var emptyAppPaths = new AppCachePaths(outside, outside);
            var missingSteam = new AppCacheCleanupItem("SteamCache", emptyAppPaths);
            await missingSteam.RefreshAsync();
            Check(!missingSteam.IsAvailable && missingSteam.SizeBytes == 0, "undiscovered third-party app cache stays hidden");
            var missingShader = new AppCacheCleanupItem("ShaderCache", emptyAppPaths);
            await missingShader.RefreshAsync();
            Check(missingShader.IsAvailable, "built-in ShaderCache stays available");

            // Reparse point inside a cache root must never delete outside files.
            var steamCache = Path.Join(local, "Steam", "htmlcache");
            var linkInside = Path.Join(steamCache, "linked");
            Directory.CreateSymbolicLink(linkInside, outside);
            var steamItem = new AppCacheCleanupItem("SteamCache", paths);
            await steamItem.RefreshAsync();
            Check(steamItem.SizeBytes == 0, "reparse subdir excluded from scan");
            await steamItem.CleanAsync();
            Check(File.Exists(outsideKeep), "reparse target outside preserved");

            // 3. Registration & localization check.
            var created = DiskSpaceItemManager.CreateItems();
            Check(created.OfType<ElectronUpdaterCleanupItem>().Count() == 1, "ElectronUpdater registered once");
            foreach (var kind in AppCachePaths.Kinds)
            {
                var registered = created.OfType<AppCacheCleanupItem>().SingleOrDefault(i => i.Kind == kind);
                Check(registered is not null, kind + " registered");
                Check(!string.IsNullOrWhiteSpace(Localizer.Get(registered!.NameKey)) && Localizer.Get(registered.NameKey) != registered.NameKey,
                    kind + " localized name");
                Check(!string.IsNullOrWhiteSpace(Localizer.Get(registered.DescriptionKey)) && Localizer.Get(registered.DescriptionKey) != registered.DescriptionKey,
                    kind + " localized description");
            }
            var regUpdater = created.OfType<ElectronUpdaterCleanupItem>().Single();
            Check(!string.IsNullOrWhiteSpace(Localizer.Get(regUpdater.NameKey)) && Localizer.Get(regUpdater.NameKey) != regUpdater.NameKey,
                "ElectronUpdater localized name");
            Check(!string.IsNullOrWhiteSpace(Localizer.Get(regUpdater.DescriptionKey)) && Localizer.Get(regUpdater.DescriptionKey) != regUpdater.DescriptionKey,
                "ElectronUpdater localized description");

            return "PASS app_caches: ElectronUpdater + all 8 app/shader/AI-editor caches verified (exact scan, blockmap/user-data preservation, AI-updater deduplication, locked-file skipping without failure, reparse safety, registration & localization)";
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
