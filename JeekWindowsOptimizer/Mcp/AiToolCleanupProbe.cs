using System.Diagnostics;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>
///     Isolated end-to-end verification for AI CLI / developer tool historical version
///     and updater cleanup items. Runs strictly inside a temporary directory.
/// </summary>
internal static class AiToolCleanupProbe
{
    internal static async Task<string> RunAsync()
    {
        var root = Path.Join(Path.GetTempPath(), "JeekAiToolProbe-" + Guid.NewGuid().ToString("N"));
        var user = Path.Join(root, "user");
        var local = Path.Join(root, "local");
        var outside = Path.Join(root, "outside");
        foreach (var dir in new[] { user, local, outside })
            Directory.CreateDirectory(dir);

        var cleanup = new AiToolVersionCleanup(user, local);
        static void Check(bool condition, string name) => DiskSpaceCleanupProbe.Require(condition, name);

        static string Write(string path, int bytes = 100, DateTime? writeTimeUtc = null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[bytes]);
            if (writeTimeUtc is { } utc)
                File.SetLastWriteTimeUtc(path, utc);
            return path;
        }

        static void CreateJunction(string linkPath, string targetPath)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink /J.");
            proc.WaitForExit(10_000);
            if (proc.ExitCode != 0)
                throw new InvalidOperationException("mklink /J failed: " + proc.StandardError.ReadToEnd());
        }

        try
        {
            var baseTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            var outsideKeep = Write(Path.Join(outside, "keep.txt"), 500);

            // 1. CodexStandalone: protect NTFS junction target even when higher SemVer exists,
            //    skip reparse-point entries, skip locked files without failing, and verify fallback.
            var standalone = Path.Join(user, ".codex", "packages", "standalone");
            var releases = Path.Join(standalone, "releases");
            var relOld = Path.Join(releases, "0.135.0-x86_64-pc-windows-msvc");
            var relActive = Path.Join(releases, "0.166.0-x86_64-pc-windows-msvc");
            var relAlpha = Path.Join(releases, "0.166.0-alpha.5.1-x86_64-pc-windows-msvc");
            var relNewer = Path.Join(releases, "0.177.1-x86_64-pc-windows-msvc");
            var relOldFile = Write(Path.Join(relOld, "codex.exe"), 100);
            var relActiveFile = Write(Path.Join(relActive, "codex.exe"), 200);
            var relAlphaFile = Write(Path.Join(relAlpha, "codex.exe"), 150);
            var relNewerFile = Write(Path.Join(relNewer, "codex.exe"), 250);
            CreateJunction(Path.Join(standalone, "current"), relActive);
            CreateJunction(Path.Join(releases, "0.100.0-link"), outside);

            var codexStandalone = new AiToolVersionCleanupItem("CodexStandalone", cleanup);
            Check(codexStandalone.IsChecked && !codexStandalone.HasExplicitCheckedChoice && codexStandalone.GroupNameKey == DeveloperCacheCleanupItem.DeveloperGroup,
                "CodexStandalone default checked in developer group");
            await codexStandalone.RefreshAsync();
            // Active (200) and link to outside (500) excluded; old (100) + alpha (150) + newer (250) = 500.
            Check(codexStandalone.SizeBytes == 500, "CodexStandalone scan excludes junction target and reparse entries");

            using (File.Open(relOldFile, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await codexStandalone.CleanAsync();
                Check(codexStandalone.State == DiskSpaceItemState.Done, "CodexStandalone skips locked file without failing");
                Check(codexStandalone.FreedBytes == 400 && codexStandalone.SizeBytes == 100,
                    "CodexStandalone reports exact freed and remaining bytes with lock");
                Check(File.Exists(relActiveFile), "CodexStandalone preserves junction target");
                Check(File.Exists(relOldFile), "CodexStandalone leaves locked old file");
                Check(!Directory.Exists(relAlpha) && !Directory.Exists(relNewer), "CodexStandalone deletes unlocked non-active releases");
                Check(File.Exists(outsideKeep), "CodexStandalone never follows reparse entry outside");
            }
            await codexStandalone.CleanAsync();
            Check(codexStandalone.State == DiskSpaceItemState.Done && codexStandalone.SizeBytes == 0 && !Directory.Exists(relOld),
                "CodexStandalone retry removes formerly locked release");

            // Fallback without current junction: SemVer stable > prerelease even if prerelease mtime is newer.
            Directory.Delete(Path.Join(standalone, "current"), false);
            var relAlpha2 = Path.Join(releases, "0.166.0-alpha.5.1-x86_64-pc-windows-msvc");
            Write(Path.Join(relAlpha2, "codex.exe"), 120, baseTime.AddDays(5));
            Directory.SetLastWriteTimeUtc(relAlpha2, baseTime.AddDays(5));
            Directory.SetLastWriteTimeUtc(relActive, baseTime.AddDays(1));
            await codexStandalone.RefreshAsync();
            Check(codexStandalone.SizeBytes == 120, "CodexStandalone fallback prefers SemVer stable over newer-mtime prerelease");
            await codexStandalone.CleanAsync();
            Check(codexStandalone.State == DiskSpaceItemState.Done && File.Exists(relActiveFile) && !Directory.Exists(relAlpha2),
                "CodexStandalone fallback keeps stable release");

            // 2. CodexSandboxRunner: SemVer keeps 0.166.0 over 0.166.0-alpha.5.1 (newer mtime) and keeps codex.EXE.
            var sandboxDir = Path.Join(user, ".codex", ".sandbox-bin");
            var codexExe = Write(Path.Join(sandboxDir, "codex.EXE"), 400, baseTime.AddDays(10));
            var runnerOld = Write(Path.Join(sandboxDir, "codex-command-runner-0.135.0-alpha.1.exe"), 100, baseTime);
            var runnerAlpha = Write(Path.Join(sandboxDir, "codex-command-runner-0.166.0-alpha.5.1.exe"), 150, baseTime.AddDays(4));
            var runnerStable = Write(Path.Join(sandboxDir, "codex-command-runner-0.166.0.exe"), 200, baseTime.AddDays(3));

            var sandboxItem = new AiToolVersionCleanupItem("CodexSandboxRunner", cleanup);
            await sandboxItem.RefreshAsync();
            Check(sandboxItem.SizeBytes == 250, "CodexSandboxRunner scan excludes latest SemVer and codex.EXE");
            using (File.Open(runnerOld, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await sandboxItem.CleanAsync();
                Check(sandboxItem.State == DiskSpaceItemState.Done && sandboxItem.FreedBytes == 150 && sandboxItem.SizeBytes == 100,
                    "CodexSandboxRunner skips locked runner without failing");
                Check(File.Exists(runnerStable) && File.Exists(codexExe) && !File.Exists(runnerAlpha),
                    "CodexSandboxRunner preserves latest runner and codex.EXE");
            }
            await sandboxItem.CleanAsync();
            Check(sandboxItem.State == DiskSpaceItemState.Done && sandboxItem.SizeBytes == 0 && !File.Exists(runnerOld),
                "CodexSandboxRunner retry clears unlocked runner");

            // 3. ClaudeCodeVersions: SemVer numeric sort (2.1.100 > 2.1.99) and active claude.exe protection.
            var claudeVersions = Path.Join(user, ".local", "share", "claude", "versions");
            var claude99 = Write(Path.Join(claudeVersions, "2.1.99"), 100, baseTime);
            var claude100 = Write(Path.Join(claudeVersions, "2.1.100"), 180, baseTime.AddDays(1));
            var claude345 = Write(Path.Join(claudeVersions, "2.1.345"), 220, baseTime.AddDays(2));

            var claudeItem = new AiToolVersionCleanupItem("ClaudeCodeVersions", cleanup);
            await claudeItem.RefreshAsync();
            Check(claudeItem.SizeBytes == 280, "ClaudeCodeVersions scan protects newest version by SemVer");

            // Match .local\bin\claude.exe to 2.1.100 (same size & timestamp): protects 2.1.100 instead.
            var claudeBin = Write(Path.Join(user, ".local", "bin", "claude.exe"), 180, baseTime.AddDays(1));
            await claudeItem.RefreshAsync();
            Check(claudeItem.SizeBytes == 320, "ClaudeCodeVersions protects version matching active claude.exe");
            await claudeItem.CleanAsync();
            Check(claudeItem.State == DiskSpaceItemState.Done && claudeItem.FreedBytes == 320
                && File.Exists(claude100) && File.Exists(claudeBin) && !File.Exists(claude99) && !File.Exists(claude345),
                "ClaudeCodeVersions keeps active version matching claude.exe");

            // 4. GrokCli: per-prefix downloads + hash runtimes with activity time & lock protection.
            var grokDownloads = Path.Join(user, ".grok", "downloads");
            var ah9 = Write(Path.Join(grokDownloads, "agent-host-2.0.9-windows-x86_64.exe"), 100, baseTime);
            var ah13 = Write(Path.Join(grokDownloads, "agent-host-2.0.13-windows-x86_64.exe"), 110, baseTime.AddDays(1));
            var ah15 = Write(Path.Join(grokDownloads, "agent-host-2.0.15-windows-x86_64.exe"), 120, baseTime.AddDays(2));
            var g5 = Write(Path.Join(grokDownloads, "grok-1.0.5-windows-x86_64"), 130, baseTime);
            var g13 = Write(Path.Join(grokDownloads, "grok-1.0.13-windows-x86_64"), 140, baseTime.AddDays(1));
            var gUnver = Write(Path.Join(grokDownloads, "grok-windows-x86_64.exe"), 150, baseTime.AddDays(5));

            var grokRuntime = Path.Join(user, ".grok", "runtime");
            const string hashLocked = "aaaaaaaaaaaaaaaa1111111111111111";
            const string hashActive = "bbbbbbbbbbbbbbbb2222222222222222";
            const string hashOld = "cccccccccccccccc3333333333333333";

            var rtLockedDir = Path.Join(grokRuntime, hashLocked);
            var rtActiveDir = Path.Join(grokRuntime, hashActive);
            var rtOldDir = Path.Join(grokRuntime, hashOld);

            Write(Path.Join(rtLockedDir, "host.bin"), 200, baseTime);
            Directory.SetLastWriteTimeUtc(rtLockedDir, baseTime);
            var rtLockedLock = Write(Path.Join(grokRuntime, ".lock-" + hashLocked), 10, baseTime);
            var rtLockedHost = Write(Path.Join(grokRuntime, ".host-" + hashLocked + "@windows@pc"), 20, baseTime);

            // hashActive has an older dir mtime than hashOld, but newer .lock mtime -> must be protected!
            Write(Path.Join(rtActiveDir, "host.bin"), 300, baseTime);
            Directory.SetLastWriteTimeUtc(rtActiveDir, baseTime.AddDays(1));
            var rtActiveLock = Write(Path.Join(grokRuntime, ".lock-" + hashActive), 10, baseTime.AddDays(9));
            var rtActiveHost = Write(Path.Join(grokRuntime, ".host-" + hashActive + "@windows@pc"), 20, baseTime.AddDays(9));

            Write(Path.Join(rtOldDir, "host.bin"), 250, baseTime.AddDays(3));
            Directory.SetLastWriteTimeUtc(rtOldDir, baseTime.AddDays(3));
            var rtOldLock = Write(Path.Join(grokRuntime, ".lock-" + hashOld), 10, baseTime.AddDays(3));
            var rtOldHost = Write(Path.Join(grokRuntime, ".host-" + hashOld + "@windows@pc"), 20, baseTime.AddDays(3));

            var grokItem = new AiToolVersionCleanupItem("GrokCli", cleanup);
            await grokItem.RefreshAsync();
            // Downloads to delete: ah9(100) + ah13(110) + g5(130) + gUnver(150) = 490.
            // Runtimes to delete: locked(200+10+20=230) + old(250+10+20=280) = 510. Total = 1000.
            Check(grokItem.SizeBytes == 1000, "GrokCli scan keeps latest per download prefix and latest active runtime");

            using (File.Open(rtLockedLock, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                await grokItem.CleanAsync();
                Check(grokItem.State == DiskSpaceItemState.Done, "GrokCli skips locked runtime without failing");
                Check(grokItem.FreedBytes == 770 && grokItem.SizeBytes == 230, "GrokCli exact freed/remaining with locked runtime");
                Check(File.Exists(ah15) && File.Exists(g13), "GrokCli preserves latest download per prefix");
                Check(!File.Exists(ah9) && !File.Exists(ah13) && !File.Exists(g5) && !File.Exists(gUnver),
                    "GrokCli removes old downloads");
                Check(Directory.Exists(rtActiveDir) && File.Exists(rtActiveLock) && File.Exists(rtActiveHost),
                    "GrokCli preserves newest active runtime and metadata");
                Check(!Directory.Exists(rtOldDir) && !File.Exists(rtOldLock) && !File.Exists(rtOldHost),
                    "GrokCli removes unlocked old runtime and its metadata");
                Check(Directory.Exists(rtLockedDir) && File.Exists(rtLockedLock) && File.Exists(rtLockedHost),
                    "GrokCli leaves locked old runtime and metadata intact");
            }
            await grokItem.CleanAsync();
            Check(grokItem.State == DiskSpaceItemState.Done && grokItem.SizeBytes == 0
                && !Directory.Exists(rtLockedDir) && !File.Exists(rtLockedLock) && !File.Exists(rtLockedHost),
                "GrokCli retry clears unlocked old runtime and metadata");

            // 5. AntigravityCli: agy.exe.old.* + antigravity-updater\installer.exe, keep agy.exe.
            var agyBin = Path.Join(local, "agy", "bin");
            var agyExe = Write(Path.Join(agyBin, "agy.exe"), 500);
            var agyOld1 = Write(Path.Join(agyBin, "agy.exe.old.1795258483979"), 120);
            var agyOld2 = Write(Path.Join(agyBin, "agy.exe.old.1796776204746"), 180);
            var agyInstaller = Write(Path.Join(local, "antigravity-updater", "installer.exe"), 300);
            var agyOther = Write(Path.Join(local, "antigravity-updater", "keep.txt"), 50);

            var agyItem = new AiToolVersionCleanupItem("AntigravityCli", cleanup);
            await agyItem.RefreshAsync();
            Check(agyItem.SizeBytes == 600, "AntigravityCli scan matches only agy.exe.old.* and installer.exe");
            using (File.Open(agyOld2, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await agyItem.CleanAsync();
                Check(agyItem.State == DiskSpaceItemState.Done && agyItem.FreedBytes == 420 && agyItem.SizeBytes == 180,
                    "AntigravityCli skips locked backup without failing");
                Check(File.Exists(agyExe) && File.Exists(agyOther) && !File.Exists(agyOld1) && !File.Exists(agyInstaller),
                    "AntigravityCli keeps agy.exe and removes unlocked backups/installer");
            }
            await agyItem.CleanAsync();
            Check(agyItem.State == DiskSpaceItemState.Done && agyItem.SizeBytes == 0 && !File.Exists(agyOld2),
                "AntigravityCli retry removes unlocked backup");

            // 6. T3Code: 4-part version chrome-headless-shell + t3code-updater installer & pending (keep current.blockmap).
            var headless = Path.Join(user, ".t3", "tools", "chrome-headless-shell", "win64");
            var hs157 = Path.Join(headless, "157.0.8103.38");
            var hs158a = Path.Join(headless, "158.0.8127.88");
            var hs158b = Path.Join(headless, "158.0.8127.100");
            Write(Path.Join(hs157, "chrome.exe"), 100);
            Write(Path.Join(hs158a, "chrome.exe"), 150);
            var hsNewestFile = Write(Path.Join(hs158b, "chrome.exe"), 200);

            var t3Updater = Path.Join(local, "t3code-updater");
            var t3Blockmap = Write(Path.Join(t3Updater, "current.blockmap"), 60);
            var t3Installer = Write(Path.Join(t3Updater, "installer.exe"), 250);
            var t3PendingDir = Path.Join(t3Updater, "pending");
            var t3PendingExe = Write(Path.Join(t3PendingDir, "T3-Code-0.1.15-x64.exe"), 300);
            var t3PendingInfo = Write(Path.Join(t3PendingDir, "update-info.json"), 50);

            var t3Item = new AiToolVersionCleanupItem("T3Code", cleanup);
            await t3Item.RefreshAsync();
            // hs157(100) + hs158a(150) + installer(250) + pending(300+50) = 850.
            Check(t3Item.SizeBytes == 850, "T3Code scan keeps latest 4-part version and current.blockmap");
            using (File.Open(t3PendingExe, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await t3Item.CleanAsync();
                Check(t3Item.State == DiskSpaceItemState.Done && t3Item.FreedBytes == 550 && t3Item.SizeBytes == 300,
                    "T3Code skips locked pending installer without failing");
                Check(File.Exists(hsNewestFile) && File.Exists(t3Blockmap)
                    && !Directory.Exists(hs157) && !Directory.Exists(hs158a)
                    && !File.Exists(t3Installer) && !File.Exists(t3PendingInfo),
                    "T3Code preserves newest headless shell and current.blockmap while removing unlocked leftovers");
            }
            await t3Item.CleanAsync();
            Check(t3Item.State == DiskSpaceItemState.Done && t3Item.SizeBytes == 0 && !Directory.Exists(t3PendingDir),
                "T3Code retry removes unlocked pending payload and empty pending directory");

            // 7. Registration & localization check.
            var registered = DiskSpaceItemManager.CreateItems().OfType<AiToolVersionCleanupItem>().ToList();
            Check(registered.Count == AiToolVersionCleanup.Kinds.Length, "all 6 AI tool cleanup items registered");
            foreach (var item in registered)
            {
                Check(item.IsChecked && !item.HasExplicitCheckedChoice && item.GroupNameKey == DeveloperCacheCleanupItem.DeveloperGroup,
                    item.Kind + " is default checked in developer group");
                Check(!string.IsNullOrWhiteSpace(Localizer.Get(item.NameKey)) && Localizer.Get(item.NameKey) != item.NameKey,
                    item.Kind + " has localized name");
                Check(!string.IsNullOrWhiteSpace(Localizer.Get(item.DescriptionKey)) && Localizer.Get(item.DescriptionKey) != item.DescriptionKey,
                    item.Kind + " has localized description");
            }

            return "PASS ai_tools: all 6 AI CLI/dev tool cleanups verified in isolation (junction target protection, SemVer & 4-part version ordering, claude.exe match, per-prefix Grok downloads, activity-time & lock-aware Grok runtimes, locked-file skipping without failure, reparse safety, registration & localization)";
        }
        finally
        {
            try
            {
                var currentLink = Path.Join(user, ".codex", "packages", "standalone", "current");
                if (Directory.Exists(currentLink))
                    Directory.Delete(currentLink, false);
                var relLink = Path.Join(user, ".codex", "packages", "standalone", "releases", "0.100.0-link");
                if (Directory.Exists(relLink))
                    Directory.Delete(relLink, false);
            }
            catch { }
            Directory.Delete(root, recursive: true);
        }
    }
}
