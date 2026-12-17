using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekWindowsOptimizer.Views;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>Deterministic checks driven through this worktree's Debug MCP.</summary>
internal static class DiskSpaceCleanupProbe
{
    public static async Task<string> RunAsync(string scenario)
    {
        if (scenario == "fast_file_ops") return await FastFileOpsProbe.RunAsync();
        if (scenario == "selection") return await SelectionAsync();
        if (scenario == "pnpm") return await PnpmStoreProbe.RunAsync();
        if (scenario == "developer") return await DeveloperCacheProbe.RunAsync();
        if (scenario == "ai_tools") return await AiToolCleanupProbe.RunAsync();
        if (scenario == "app_caches") return await AppCacheProbe.RunAsync();
        if (scenario == "lcu") return await LcuAsync();
        if (scenario == "installer_baseline") return await InstallerBaselineAsync();
        if (scenario == "graphics") return await FixedDirectoryAsync();
        if (scenario == "services") return VerifyServiceRestoration();
        if (scenario == "disk_cleanup") return await DiskCleanupAsync();
        if (scenario == "previous_installation") return await PreviousInstallationAsync();
        if (scenario == "reserved_storage") return await NewCleanupItemsProbe.RunReservedStorageAsync();
        if (scenario == "search_index") return await NewCleanupItemsProbe.RunSearchIndexAsync();
        if (scenario == "virtual_disk_compact") return await NewCleanupItemsProbe.RunVirtualDiskCompactAsync();
        if (scenario == "docker_build_cache") return await NewCleanupItemsProbe.RunDockerBuildCacheAsync();
        if (scenario == "mft") return await Task.Run(MftAsync);
        if (scenario == "drivers")
        {
            var packages = DriverStoreCleanup.Parse("Published Name: oem1.inf\nOriginal Name: gpu.inf\nProvider Name: Vendor\nClass Name: Display\nClass GUID: {4d36e968-e325-11ce-bfc1-08002be10318}\nClass Version: 2.0\nDriver Version: 01/01/2025 1.2.0.0\n\n发布名称: oem2.inf\n原始名称: gpu.inf\n提供商名称: Vendor\n类名: Display\n类 GUID: {4d36e968-e325-11ce-bfc1-08002be10318}\n驱动程序版本: 01/01/2026 1.10.0.0");
            Require(packages.Count == 2, "English and Chinese parsing");
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Require(DriverStoreCleanup.SelectOld(packages, used).Single().Published == "oem1.inf", "numeric version order");
            used.Add("OEM1.INF");
            Require(DriverStoreCleanup.SelectOld(packages, used).Count == 0, "in-use protected");
            used.Clear();
            Require(DriverStoreCleanup.SelectOld([packages[0], packages[1] with { Provider = "Other" }], used).Count == 0, "provider isolation");
            Require(DriverStoreCleanup.SelectOld([packages[0], packages[1] with { Architecture = "arm64" }], used).Count == 0, "architecture isolation");
            Require(DriverStoreCleanup.SelectOld([packages[0], packages[1] with { Version = packages[0].Version }], used).Count == 0, "equal versions retained");
            Require(DriverStoreCleanup.DeleteArguments("oem1.inf") == "/delete-driver oem1.inf", "no force or uninstall");
            Require(!new OldDriversCleanupItem().IsChecked, "driver rollback opt-in");
            // Console output is not UTF-8 on a localized system: decoding a non-ASCII label as
            // UTF-8 can consume the separator that follows it and shift every parsed field.
            var localized = new byte[] { 0xB7, 0xA2, (byte)':', (byte)' ', (byte)'o', (byte)'k' };
            Require(CleanupCommand.Decode(localized).EndsWith(": ok", StringComparison.Ordinal), "code page separators survive");
            Require(CleanupCommand.Decode("Published Name: oem1.inf"u8.ToArray()) == "Published Name: oem1.inf", "ascii decoding");
            return "PASS drivers: localized records, numeric versions, in-use/provider/architecture guards, equal versions, no force, opt-in, console decoding";
        }
        if (scenario == "hibernation")
        {
            var mode = "Full";
            var calls = new List<string>();
            var fail = false;
            var hibernation = new HibernationDiskSpaceItem(() => (mode == "Off" ? 0 : mode == "Full" ? 1000 : 400, mode), (command, _) =>
            {
                calls.Add(command);
                if (fail && command == "/h /type reduced") throw new IOException("Injected powercfg failure");
                if (command == "/h off") mode = "Off";
                if (command == "/h on" || command == "/h /type full") mode = "Full";
                if (command == "/h /type reduced") mode = "Reduced";
                return Task.FromResult("");
            });
            Require((await hibernation.SetModeAsync("Reduced")).FreedBytes == 600 && hibernation.Mode == "Reduced", "reduce measurement");
            Require(calls.SequenceEqual(HibernationDiskSpaceItem.Commands("Reduced")), "reset custom size before reducing");
            Require((await hibernation.SetModeAsync("Off")).Succeeded && hibernation.SizeBytes == 0, "off");
            Require((await hibernation.SetModeAsync("Full")).Succeeded && hibernation.SizeBytes == 1000, "restore from off");
            fail = true;
            Require(!(await hibernation.SetModeAsync("Reduced")).Succeeded && hibernation.Mode == "Full" && hibernation.State == DiskSpaceItemState.Failed, "partial failure reconciled");
            Require(HibernationDiskSpaceItem.ModeFor(false, null) == "Off"
                && HibernationDiskSpaceItem.ModeFor(false, 2) == "Off"
                && HibernationDiskSpaceItem.ModeFor(true, 1) == "Reduced"
                && HibernationDiskSpaceItem.ModeFor(true, 2) == "Full"
                && HibernationDiskSpaceItem.ModeFor(true, null) == "Full", "applied mode is never unresolved");
            return "PASS hibernation: reduce/off/restore, measured sizes, custom size reset, partial failure, mode detection";
        }
        if (scenario == "shadows")
        {
            var now = DateTime.Now;
            var newest = new ShadowCopyStorage.Snapshot("new", now);
            var old = new ShadowCopyStorage.Snapshot("old", now.AddDays(-1));
            Require(ShadowCopyStorage.KeepNewest([old, newest]).SequenceEqual([old]), "keep latest");
            Require(ShadowCopyStorage.KeepNewest([newest]).Count == 0 && ShadowCopyStorage.KeepNewest([]).Count == 0, "zero/one snapshot");
            Require(ShadowCopyStorage.KeepNewest([newest, old with { Created = now }]).Count == 1, "tied dates retain one");
            Require(!new ShadowCopiesCleanupItem().IsChecked, "restore history opt-in");
            Require(new ShadowCopiesCleanupItem().IsReclaimableUpperBound
                && new PnpmStoreCleanupItem().IsReclaimableUpperBound
                && !new UserCrashDumpsCleanupItem().IsReclaimableUpperBound, "kept content marked as an upper bound");
            return "PASS shadows: newest retained, zero/one snapshot, tied dates, opt-in, upper bound";
        }
        if (scenario == "browser")
            return await BrowserAsync();
        if (scenario == "nuget")
            return await NuGetAsync();
        if (scenario == "user_dumps")
            return await UserDumpsAsync();
        if (scenario != "accuracy")
            throw new ArgumentException("Unknown scenario: " + scenario);

        // Existing scan result is reused directly without a redundant pre-clean scan, regardless of age.
        var scanned = new MeasurementItem();
        await scanned.RefreshAsync();
        Require(scanned.ScanCalls == 1 && scanned.SizeBytes == 1000, "initial scan recorded");
        Require(await scanned.CleanAsync() == 960 && scanned.IsFreedBytesKnown && scanned.ScanCalls == 2,
            "existing scan result skips redundant pre-clean measurement");

        // Unscanned item or retry after completion/failure measures before deleting.
        var item = new MeasurementItem();
        Require(await item.CleanAsync() == 60 && item.IsFreedBytesKnown && item.ScanCalls == 2,
            "unscanned item measures before cleaning");
        item.FailRescan = true;
        Require(await item.CleanAsync() == 0 && !item.IsFreedBytesKnown
            && item.SizeBytes is null && item.State == DiskSpaceItemState.Failed
            && item.FreedBytes == 0, "rescan failure and stale result reset");
        item.FailRescan = false;
        item.CancelClean = true;
        Require(await item.CleanAsync() == 0 && item.IsFreedBytesKnown
            && item.SizeBytes == 100 && item.State == DiskSpaceItemState.Failed, "cancellation");
        item.CancelClean = false;
        item.FailClean = true;
        Require(await item.CleanAsync() == 0 && item.IsFreedBytesKnown
            && item.SizeBytes == 100 && item.State == DiskSpaceItemState.Failed, "cleanup exception");
        item.FailClean = false;
        item.PartialClean = true;
        Require(await item.CleanAsync() == 60 && item.IsFreedBytesKnown && item.SizeBytes == 40
            && item.State == DiskSpaceItemState.Failed, "partial cleanup still reports freed space");
        item.PartialClean = false;
        Require(await item.CleanAsync() == 60 && item.State == DiskSpaceItemState.Done,
            "successful retry");
        return "PASS accuracy: scanned result reuse, unscanned/retry pre-measurement, rescan failure, stale result reset, cancellation, cleanup exception, partial cleanup, retry";
    }

    internal static void Require(bool condition, string name)
    {
        if (!condition)
            throw new InvalidOperationException("FAIL: " + name);
    }

    private static string VerifyServiceRestoration()
    {
        using var cancellation = new CancellationTokenSource();
        var restarted = new List<string>();
        ServiceStopResult Stop(string name) => new(name, ServiceStopOutcome.Stopped, [], null);
        bool Start(string name) { restarted.Add(name); return true; }
        try
        {
            ServiceCacheCleanup.WithServicesStopped(["first", "inactive", "second"], cancellation.Token,
                name => name != "inactive", Stop, Start, () =>
                {
                    cancellation.Cancel();
                    cancellation.Token.ThrowIfCancellationRequested();
                    return 0;
                });
            throw new InvalidOperationException("Cancellation was lost.");
        }
        catch (OperationCanceledException) { }
        Require(restarted.SequenceEqual(["second", "first"]), "restore only previously running services on cancellation");
        restarted.Clear();
        try
        {
            ServiceCacheCleanup.WithServicesStopped(["first", "second"], default, _ => true,
                name => name == "first" ? Stop(name) : new(name, ServiceStopOutcome.TimedOut, [], null),
                Start, () => throw new InvalidOperationException("Cleanup ran after stop failed."));
            throw new InvalidOperationException("Stop failure was lost.");
        }
        catch (IOException) { }
        Require(restarted.SequenceEqual(["second", "first"]), "partial stop failure restores both services");
        restarted.Clear();
        try
        {
            ServiceCacheCleanup.WithServicesStopped(["first", "second"], default, _ => true, Stop,
                name => Start(name) && name != "second", () => 100);
            throw new InvalidOperationException("Restart failure was lost.");
        }
        catch (IOException) { }
        Require(restarted.SequenceEqual(["second", "first"]), "one restart failure does not skip the rest");
        return "PASS services: cancellation, stop timeout, inactive services, and restart failure";
    }

    private static async Task<string> BrowserAsync()
    {
        var root = Path.Join(Path.GetTempPath(), "JeekCleanupProbe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var data = Path.Join(root, "User Data");
            string Write(string relative)
            {
                var path = Path.Join(data, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, new byte[100]);
                return path;
            }
            Write(@"Default\Cache\Cache_Data\entry");
            Write(@"Profile 1\Code Cache\js\entry");
            var locked = Write(@"Default\Cache\locked");
            var keep = new[] { Write(@"Default\Network\Cookies"), Write(@"Default\Login Data"),
                Write(@"Default\History"), Write(@"Default\Local Storage\data"),
                Write(@"Unrecognized\Cache\data") };
            var running = true;
            var item = new BrowserCacheCleanupItem("Edge", data, () => running);
            await item.RefreshAsync();
            Require(item.SizeBytes == 300, "multiple profiles and exact cache allowlist");
            await item.CleanAsync();
            Require(item.State == DiskSpaceItemState.Failed && File.Exists(locked), "running browser blocked");
            running = false;
            using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await item.CleanAsync();
                Require(item.State == DiskSpaceItemState.Failed && item.SizeBytes == 100,
                    "locked cache reports incomplete");
            }
            await item.CleanAsync();
            Require(item.State == DiskSpaceItemState.Done && item.SizeBytes == 0
                && keep.All(File.Exists), "retry and preserve profile data");
            var outside = Path.Join(root, "outside");
            Directory.CreateDirectory(outside);
            File.WriteAllBytes(Path.Join(outside, "keep"), new byte[50]);
            Directory.CreateSymbolicLink(Path.Join(data, "Profile 2"), outside);
            Directory.CreateDirectory(Path.Join(data, "Profile 3"));
            Directory.CreateSymbolicLink(Path.Join(data, "Profile 3", "Cache"), outside);
            await item.RefreshAsync();
            await item.CleanAsync();
            Require(item.SizeBytes == 0 && File.Exists(Path.Join(outside, "keep")), "linked profiles and caches skipped");
            return "PASS browser: multiple profiles, cache allowlist, running guard, locked file, retry, preserved data, reparse points";
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<string> NuGetAsync()
    {
        var root = Path.Join(Path.GetTempPath(), "JeekCleanupProbe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var http = Path.Join(root, "http cache");
            var packages = Path.Join(root, "packages");
            Directory.CreateDirectory(http);
            Directory.CreateDirectory(packages);
            var httpFile = Path.Join(http, "sample.dat");
            var packageFile = Path.Join(packages, "sample.nupkg");
            File.WriteAllBytes(httpFile, new byte[100]);
            File.WriteAllBytes(packageFile, new byte[200]);
            var cache = new NuGetCache(new Dictionary<string, string>
            {
                ["NUGET_HTTP_CACHE_PATH"] = http,
                ["NUGET_PACKAGES"] = packages,
                ["NUGET_SCRATCH"] = Path.Join(root, "scratch"),
            }, root);
            var httpItem = new NuGetCacheCleanupItem(false, cache);
            var packagesItem = new NuGetCacheCleanupItem(true, cache);
            Require(httpItem.IsChecked && !httpItem.HasExplicitCheckedChoice && !packagesItem.IsChecked && !packagesItem.HasExplicitCheckedChoice,
                "NuGet HTTP cache default checked; global packages opt-in");
            await httpItem.RefreshAsync();
            await packagesItem.RefreshAsync();
            Require(httpItem.SizeBytes == 100 && packagesItem.SizeBytes == 200, "CLI resolves overridden paths with spaces");
            await httpItem.CleanAsync();
            Require(httpItem.State == DiskSpaceItemState.Done && httpItem.FreedBytes == 100
                && !File.Exists(httpFile) && File.Exists(packageFile), "HTTP cleanup leaves packages");
            using (File.Open(packageFile, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await packagesItem.CleanAsync();
                Require(packagesItem.State == DiskSpaceItemState.Failed && packagesItem.IsFreedBytesKnown
                    && packagesItem.SizeBytes == 200 && packagesItem.FreedBytes == 0
                    && File.Exists(packageFile), "CLI nonzero exit with locked package");
            }
            await packagesItem.CleanAsync();
            Require(packagesItem.State == DiskSpaceItemState.Done && !File.Exists(packageFile), "package retry");
            Directory.CreateDirectory(http);
            Directory.CreateDirectory(packages);
            Directory.CreateSymbolicLink(Path.Join(http, "link"), packages);
            var rejectedLink = false;
            try { NuGetCache.ValidatePath(http); }
            catch (IOException) { rejectedLink = true; }
            Require(rejectedLink, "linked cache rejected before external deletion");
            var rejectedRoot = false;
            try { NuGetCache.ValidatePath(Path.GetPathRoot(root)!); }
            catch (IOException) { rejectedRoot = true; }
            Require(rejectedRoot, "drive root rejected");
            return "PASS nuget: real CLI, overridden paths, separate caches, package opt-in, locked file error, retry, links and root guard";
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<string> UserDumpsAsync()
    {
        var root = Path.Join(Path.GetTempPath(), "JeekCleanupProbe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dumps = Path.Join(root, "CrashDumps");
            Directory.CreateDirectory(dumps);
            var dump = Path.Join(dumps, "app.DMP");
            var locked = Path.Join(dumps, "locked.dmp");
            var keep = Path.Join(dumps, "notes.txt");
            var nested = Path.Join(dumps, "nested");
            Directory.CreateDirectory(nested);
            File.WriteAllBytes(dump, new byte[100]);
            File.SetAttributes(dump, FileAttributes.ReadOnly);
            File.WriteAllBytes(locked, new byte[200]);
            File.WriteAllBytes(keep, new byte[500]);
            File.WriteAllBytes(Path.Join(nested, "keep.dmp"), new byte[500]);
            var item = new UserCrashDumpsCleanupItem(dumps);
            Require(item.IsChecked && !item.HasExplicitCheckedChoice, "user crash dumps default checked");
            await item.RefreshAsync();
            Require(item.SizeBytes == 300, "only top-level dump files");
            using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await item.CleanAsync();
                Require(item.State == DiskSpaceItemState.Failed && item.SizeBytes == 200
                    && !File.Exists(dump), "read-only removed and locked dump retained");
            }
            await item.CleanAsync();
            Require(item.State == DiskSpaceItemState.Done && item.SizeBytes == 0
                && File.Exists(keep) && File.Exists(Path.Join(nested, "keep.dmp")), "retry and preserve other files");
            var linked = Path.Join(root, "LinkedDumps");
            Directory.CreateSymbolicLink(linked, nested);
            var linkedItem = new UserCrashDumpsCleanupItem(linked);
            await linkedItem.CleanAsync();
            Require(linkedItem.SizeBytes == 0 && File.Exists(Path.Join(nested, "keep.dmp")), "linked dump directory skipped");
            var absentItem = new UserCrashDumpsCleanupItem(Path.Join(root, "missing"));
            await absentItem.CleanAsync();
            Require(absentItem.State == DiskSpaceItemState.Done && absentItem.SizeBytes == 0, "missing directory");
            return "PASS user_dumps: exact extension, top-level only, diagnostic opt-in, read-only and locked files, retry, links, missing directory";
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<string> LcuAsync()
    {
        var root = Path.Join(Path.GetTempPath(), "JeekLcuProbe-" + Guid.NewGuid().ToString("N"));
        var cache = Path.Join(root, "servicing", "LCU");
        Directory.CreateDirectory(cache);
        try
        {
            var file = Path.Join(cache, "package");
            var keep = Path.Join(root, "servicing", "keep");
            File.WriteAllBytes(file, new byte[321]);
            File.WriteAllBytes(keep, new byte[100]);
            var pending = true;
            var busy = false;
            var boot = DateTime.UtcNow.AddHours(1);
            var lcu = new LcuCleanupItem(root, () => pending, () => busy, () => boot);
            await lcu.RefreshAsync();
            Require(lcu.SizeBytes == 321 && lcu.NeedsReboot && lcu.ReclaimableBytes == 0 && !lcu.IsChecked, "pending restart visible, not reclaimable");
            await lcu.CleanAsync();
            Require(lcu.State == DiskSpaceItemState.Failed && File.Exists(file), "pending guard at execution");
            pending = false;
            busy = true;
            await lcu.RefreshAsync();
            Require(!lcu.CanClean && lcu.ServicingBusy, "servicing blocked");
            await lcu.CleanAsync();
            Require(File.Exists(file) && lcu.State == DiskSpaceItemState.Failed, "servicing execution guard");
            busy = false;
            boot = DateTime.UtcNow.AddHours(-1);
            await lcu.RefreshAsync();
            Require(lcu.NeedsReboot, "new staging requires restart");
            boot = DateTime.UtcNow.AddHours(1);
            await lcu.RefreshAsync();
            Require(lcu.CanClean && lcu.ReclaimableBytes == 321, "post-restart eligible");
            pending = true; // State changed after scan.
            await lcu.CleanAsync();
            Require(File.Exists(file) && lcu.State == DiskSpaceItemState.Failed, "stale scan revalidated");
            pending = false;
            await lcu.CleanAsync();
            Require(lcu.State == DiskSpaceItemState.Done && lcu.FreedBytes == 321 && File.Exists(keep), "post-restart cleanup limited to LCU");

            // Deleting staging files updates the directories left behind. With a real boot time
            // in the past that must not be re-read as new staging while the cleanup is running.
            boot = DateTime.UtcNow.AddMinutes(-30);
            var held = Path.Join(cache, "busy", "held");
            var gone = Path.Join(cache, "busy", "gone");
            var later = Path.Join(cache, "later");
            Directory.CreateDirectory(Path.GetDirectoryName(held)!);
            foreach (var (path, size) in new[] { (held, 10), (gone, 20), (later, 50) })
                File.WriteAllBytes(path, new byte[size]);
            foreach (var entry in new DirectoryInfo(cache).EnumerateFileSystemInfos("*",
                new EnumerationOptions { RecurseSubdirectories = true }))
            {
                entry.CreationTimeUtc = boot.AddHours(-1);
                entry.LastWriteTimeUtc = boot.AddHours(-1);
            }
            await lcu.RefreshAsync();
            Require(!lcu.NeedsReboot && lcu.SizeBytes == 80, "staging written before boot stays eligible");
            using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
                await lcu.CleanAsync();
            Require(lcu.State == DiskSpaceItemState.Failed && File.Exists(held) && !File.Exists(gone) && !File.Exists(later),
                "locked entry reported incomplete without stopping the remaining entries");
            return "PASS lcu: pending reboot, servicing activity, current-boot staging, stale scan guard, successful retry, sibling preserved, locked entry";
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<string> InstallerBaselineAsync()
    {
        var root = Path.Join(Path.GetTempPath(), "JeekInstallerProbe-" + Guid.NewGuid().ToString("N"));
        var installer = Path.Join(root, "Installer");
        var cache = Path.Join(installer, "$PatchCache$");
        Directory.CreateDirectory(cache);
        try
        {
            var baseline = Path.Join(cache, "baseline");
            var msi = Path.Join(installer, "keep.msi");
            var msp = Path.Join(installer, "keep.msp");
            File.WriteAllBytes(baseline, new byte[123]);
            File.WriteAllBytes(msi, new byte[50]);
            File.WriteAllBytes(msp, new byte[60]);
            var busy = true;
            var cacheItem = new InstallerBaselineCleanupItem(root, () => busy);
            await cacheItem.RefreshAsync();
            Require(cacheItem.SizeBytes == 123 && !cacheItem.IsChecked, "exact baseline size and opt-in");
            await cacheItem.CleanAsync();
            Require(cacheItem.State == DiskSpaceItemState.Failed && File.Exists(baseline), "installer activity guard");
            busy = false;
            await cacheItem.CleanAsync();
            Require(cacheItem.State == DiskSpaceItemState.Done && cacheItem.FreedBytes == 123
                && File.Exists(msi) && File.Exists(msp), "only baseline removed; MSI/MSP preserved");
            Directory.Delete(cache);
            Directory.CreateSymbolicLink(cache, installer);
            await cacheItem.CleanAsync();
            Require(cacheItem.State == DiskSpaceItemState.Failed && File.Exists(msi), "redirected cache blocked");
            return "PASS installer_baseline: exact directory, opt-in, active installer guard, MSI/MSP preserved, link blocked";
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<string> FixedDirectoryAsync()
    {
        var root = Path.Join(Path.GetTempPath(), "JeekGraphicsProbe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (var kind in new[] { "NvidiaDownloader", "NvidiaInstaller", "NvidiaRoot", "AmdRoot" })
            {
                var path = Path.Join(root, kind);
                Directory.CreateDirectory(path);
                var locked = Path.Join(path, "locked");
                var keep = Path.Join(root, "keep");
                File.WriteAllBytes(locked, new byte[100]);
                File.WriteAllBytes(keep, new byte[200]);
                var cache = new GraphicsInstallerCleanupItem(kind, path);
                await cache.RefreshAsync();
                Require(cache.SizeBytes == 100
                    && cache.IsChecked == GraphicsInstallerCleanupItem.IsDefaultChecked(kind)
                    && !cache.HasExplicitCheckedChoice, "size and expected default checked state");
                using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    await cache.CleanAsync();
                    Require(cache.State == DiskSpaceItemState.Failed && File.Exists(locked), "locked file incomplete");
                }
                await cache.CleanAsync();
                Require(cache.State == DiskSpaceItemState.Done && cache.FreedBytes == 100 && File.Exists(keep), "allowlist cleanup and retry");
                var outside = Path.Join(root, "outside");
                Directory.CreateDirectory(outside);
                File.WriteAllBytes(Path.Join(outside, "keep"), new byte[50]);
                Directory.CreateSymbolicLink(Path.Join(path, "link"), outside);
                await cache.CleanAsync();
                Require(File.Exists(Path.Join(outside, "keep")), "nested link preserved");
                var child = Directory.CreateDirectory(Path.Join(outside, "child")).FullName;
                File.WriteAllBytes(Path.Join(child, "keep"), new byte[20]);
                var redirected = Path.Join(path, "link", "child");
                Require(FileSystemCleaner.GetDirectorySize(redirected) == 0
                    && FileSystemCleaner.GetFilesSize(redirected, "*") == 0
                    && FileSystemCleaner.GetFileSize(Path.Join(redirected, "keep")) == 0,
                    "linked ancestor excluded from measurement");
                FileSystemCleaner.DeleteFile(Path.Join(redirected, "keep"));
                FileSystemCleaner.DeleteFiles(redirected, "*");
                FileSystemCleaner.DeleteDirectoryContents(redirected);
                FileSystemCleaner.DeleteDirectory(redirected);
                Require(File.Exists(Path.Join(child, "keep")), "all cleanup entry points preserve linked ancestors");
            }

            var busyPath = Path.Join(root, "busy");
            Directory.CreateDirectory(busyPath);
            File.WriteAllBytes(Path.Join(busyPath, "package"), new byte[70]);
            var busy = new GraphicsInstallerCleanupItem("NvidiaRoot", busyPath, () => true);
            await busy.RefreshAsync();
            await busy.CleanAsync();
            Require(busy.State == DiskSpaceItemState.Failed && busy.SizeBytes == 70
                && File.Exists(Path.Join(busyPath, "package")), "running installer blocks cleanup");

            foreach (var protectedRoot in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))! })
            {
                try
                {
                    _ = new GraphicsInstallerCleanupItem("NvidiaRoot", protectedRoot);
                    Require(false, "system root refused: " + protectedRoot);
                }
                catch (ArgumentException) { }
            }
            return "PASS graphics: all four paths, opt-in, measured size, locked files, retry, siblings and link targets preserved, installer guard, system roots refused";
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<string> SelectionAsync()
    {
        var defaults = new SelectionItem();
        Require(!defaults.IsChecked, "default opt-in");
        await defaults.RefreshAsync();
        Require(defaults.IsChecked, "first scan default still works");
        Require(!defaults.HasExplicitCheckedChoice, "scan-derived choice is not remembered as the user's");
        var settings = new RoamingSettings
        {
            DiskSpaceCleanupSelections = new() { ["savedOff"] = false, ["savedOn"] = true }
        };
        var restored = System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.Serialize(settings, OptimizerJsonContext.Default.RoamingSettings),
            OptimizerJsonContext.Default.RoamingSettings)!;
        foreach (var choice in restored.DiskSpaceCleanupSelections!.Values)
        {
            var item = new SelectionItem();
            item.SetCheckedExplicitly(choice);
            await item.RefreshAsync();
            await item.RefreshAsync();
            Require(item.IsChecked == choice, "saved choice survives first scan and rescan");
        }
        var manual = new SelectionItem();
        manual.ToggleChecked();
        manual.ToggleChecked();
        await manual.RefreshAsync();
        Require(!manual.IsChecked && manual.HasExplicitCheckedChoice, "manual choice before scan preserved");
        var unchanged = new SelectionItem();
        unchanged.SetCheckedExplicitly(false);
        await unchanged.RefreshAsync();
        Require(!unchanged.IsChecked && unchanged.HasExplicitCheckedChoice,
            "a group action that changes nothing still counts as a choice");
        Require(System.Text.Json.JsonSerializer.Deserialize("{}", OptimizerJsonContext.Default.RoamingSettings)!
            .DiskSpaceCleanupSelections is null, "old settings retain defaults");
        var created = DiskSpaceItemManager.CreateItems();
        var expectedDeveloperDefaults = new HashSet<string>(StringComparer.Ordinal)
        {
            "NuGetHttpCacheCleanupName",
            "DeveloperCargoCleanupName",
            "DeveloperVsCodeCleanupName",
            "DeveloperPackageManagersCleanupName",
            "PnpmStoreCleanupName",
            "AppElectronAiEditorsCleanupName",
            "AiToolCodexStandaloneCleanupName",
            "AiToolCodexSandboxRunnerCleanupName",
            "AiToolClaudeCodeVersionsCleanupName",
            "AiToolGrokCliCleanupName",
            "AiToolAntigravityCliCleanupName",
            "AiToolT3CodeCleanupName",
        };
        Require(created.OfType<DiskSpaceCleanupItem>()
            .Where(item => item.GroupNameKey == DeveloperCacheCleanupItem.DeveloperGroup)
            .All(item => !item.HasExplicitCheckedChoice && item.IsChecked == expectedDeveloperDefaults.Contains(item.NameKey)),
            "developer items match expected default selections");
        Require(DeveloperCachePaths.Kinds.All(kind =>
            created.OfType<DeveloperCacheCleanupItem>().Count(item => item.Kind == kind) == 1),
            "every developer cache kind has exactly one row");
        return "PASS selection: settings roundtrip, defaults, restored checked/unchecked, first scan, rescan, manual choice, developer rows";
    }

    private static async Task<string> DiskCleanupAsync()
    {
        // 1. Live read-only pass (purge: false) over real Windows PreviousInstallationHandlers:
        //    proves real COM interop with setupcln.dll / DATACLEN.DLL works on the system drive
        //    without launching cleanmgr.exe or mutating HKLM VolumeCaches.
        var cleanmgrBefore = System.Diagnostics.Process.GetProcessesByName("cleanmgr").Length;
        var liveOk = await DiskCleanupTool.RunOnVolume(
            DiskCleanupTool.PreviousInstallationHandlers,
            DiskSpaceItemManager.SystemDriveRoot,
            purge: false
        );
        var cleanmgrAfter = System.Diagnostics.Process.GetProcessesByName("cleanmgr").Length;
        Require(liveOk, "real PreviousInstallationHandlers dry-run succeeds via COM");
        Require(cleanmgrAfter == cleanmgrBefore, "no cleanmgr.exe process spawned");

        // 2. Unknown handler returns false without error.
        Require(
            !await DiskCleanupTool.RunOnVolume(
                ["JeekNonExistentHandler_Probe"],
                DiskSpaceItemManager.SystemDriveRoot,
                purge: false
            ),
            "unknown handler returns false"
        );

        // 3. IEmptyVolumeCache2 full purge flow.
        var v2 = new FakeVolumeCache2 { SpaceUsed = 4096 };
        Require(
            DiskCleanupTool.RunHandlerInstance(v2, IntPtr.Zero, @"C:\", "FakeV2", purge: true, out var measured)
                && measured == 4096
                && v2.InitExCalled
                && v2.GetSpaceCalled
                && v2.PurgedBytes == 4096
                && v2.DeactivateCalled,
            "IEmptyVolumeCache2 initialize/scan/purge/deactivate"
        );

        // 4. S_FALSE skips scan, purge, and deactivate cleanly.
        var v2Empty = new FakeVolumeCache2 { InitResult = 1, SpaceUsed = 1234 };
        Require(
            DiskCleanupTool.RunHandlerInstance(v2Empty, IntPtr.Zero, @"C:\", "FakeEmpty", purge: true, out var emptyBytes)
                && emptyBytes == 0
                && !v2Empty.GetSpaceCalled
                && v2Empty.PurgedBytes == 0
                && !v2Empty.DeactivateCalled,
            "S_FALSE skips scan, purge, and deactivate"
        );

        // 5. Zero bytes skips purge but still deactivates.
        var v2Zero = new FakeVolumeCache2 { SpaceUsed = 0 };
        Require(
            DiskCleanupTool.RunHandlerInstance(v2Zero, IntPtr.Zero, @"C:\", "FakeZero", purge: true, out _)
                && v2Zero.GetSpaceCalled
                && v2Zero.PurgedBytes == 0
                && v2Zero.DeactivateCalled,
            "zero reclaimable bytes skips purge"
        );

        // 6. IEmptyVolumeCache (v1) fallback.
        var v1 = new FakeVolumeCache1 { SpaceUsed = 2048 };
        Require(
            DiskCleanupTool.RunHandlerInstance(v1, IntPtr.Zero, @"C:\", "FakeV1", purge: true, out var v1Bytes)
                && v1Bytes == 2048
                && v1.InitCalled
                && v1.PurgedBytes == 2048
                && v1.DeactivateCalled,
            "IEmptyVolumeCache v1 fallback"
        );

        // 7. Cooperative cancellation via callback E_ABORT still deactivates and throws OperationCanceledException.
        using var cts = new CancellationTokenSource();
        var v2Cancel = new FakeVolumeCache2
        {
            SpaceUsed = 8192,
            OnPurgeCallback = cb =>
            {
                cts.Cancel();
                return cb?.PurgeProgress(1024, 8192, 0, "cancelling") ?? 0;
            },
        };
        var cancelled = false;
        try
        {
            DiskCleanupTool.RunHandlerInstance(v2Cancel, IntPtr.Zero, @"C:\", "FakeCancel", purge: true, out _, cts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        Require(cancelled && v2Cancel.DeactivateCalled, "cancellation via callback E_ABORT throws and deactivates");

        // 8. Purge failure returns false and still deactivates.
        var v2Fail = new FakeVolumeCache2 { SpaceUsed = 512, PurgeResult = unchecked((int)0x80004005) };
        Require(
            !DiskCleanupTool.RunHandlerInstance(v2Fail, IntPtr.Zero, @"C:\", "FakeFail", purge: true, out _)
                && v2Fail.DeactivateCalled,
            "purge error returns false and deactivates"
        );

        return "PASS disk_cleanup: live COM dry-run (no cleanmgr.exe), unknown handler, v2 purge, S_FALSE, zero bytes, v1 fallback, E_ABORT cancel, failure handling";
    }

    private static async Task<string> PreviousInstallationAsync()
    {
        // PreviousInstallationCleanupItem: initial scan -> clean calls GetSpaceUsed only ONCE total.
        var root = Path.Join(Path.GetTempPath(), "JeekPrevInstallProbe-" + Guid.NewGuid().ToString("N"));
        var fakeWindowsOld = Path.Join(root, "Windows.old");
        Directory.CreateDirectory(fakeWindowsOld);
        try
        {
            var file1 = Path.Join(fakeWindowsOld, "part1.bin");
            var file2 = Path.Join(fakeWindowsOld, "part2.bin");
            File.WriteAllBytes(file1, new byte[2000]);
            File.WriteAllBytes(file2, new byte[3000]);

            var createdHandlers = new List<FakeVolumeCache2>();
            var fallbackCalls = 0;
            CancellationTokenSource? cancelMidPurgeCts = null;

            FakeVolumeCache2 CreateFileHandler()
            {
                var h = new FakeVolumeCache2
                {
                    ComputeSpaceUsed = () => Directory.Exists(fakeWindowsOld)
                        ? (ulong)FileSystemCleaner.GetDirectorySize(fakeWindowsOld)
                        : 0UL,
                    OnPurgeCallback = cb =>
                    {
                        if (File.Exists(file1))
                        {
                            File.Delete(file1);
                            var hr = cb?.PurgeProgress(2000, 5000, 0, "part1") ?? 0;
                            if (hr != 0) return hr;
                        }
                        if (cancelMidPurgeCts is not null)
                        {
                            cancelMidPurgeCts.Cancel();
                            var cancelHr = cb?.PurgeProgress(2000, 5000, 0, "cancel") ?? 0;
                            // Mirror real setupcln.dll, which translates callback E_ABORT into E_FAIL.
                            return cancelHr == unchecked((int)0x80004004) ? unchecked((int)0x80004005) : cancelHr;
                        }
                        if (File.Exists(file2))
                        {
                            File.Delete(file2);
                            var hr = cb?.PurgeProgress(5000, 5000, 1, "part2") ?? 0;
                            if (hr != 0) return hr;
                        }
                        if (Directory.Exists(fakeWindowsOld) && !Directory.EnumerateFileSystemEntries(fakeWindowsOld).Any())
                            Directory.Delete(fakeWindowsOld);
                        return 0;
                    },
                };
                createdHandlers.Add(h);
                return h;
            }

            var measureCalls = 0;
            var item = new PreviousInstallationCleanupItem(
                () => [fakeWindowsOld],
                (paths, ct) =>
                {
                    measureCalls++;
                    return paths.Sum(p => FileSystemCleaner.GetDirectorySize(p, ct));
                },
                (remainingBytes, priorFreedBytes, ct) => DiskCleanupTool.RunDirectPurgeFromFactoriesAsync(
                    [("Previous Installations", CreateFileHandler)],
                    DiskCleanupTool.DirectPurgePreviousInstallationHandlers,
                    remainingBytes,
                    @"C:\",
                    ct,
                    priorFreedBytes
                ),
                _ => { fallbackCalls++; return Task.FromResult(true); }
            );

            await item.RefreshAsync();
            Require(item.State == DiskSpaceItemState.Scanned && item.SizeBytes == 5000 && measureCalls == 1
                && createdHandlers.Count == 0,
                "initial RefreshAsync measures without invoking COM GetSpaceUsed");

            var sawPreparingOrMeasuringOnClean = false;
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DiskSpaceCleanupItem.ProgressText)
                    && item.State == DiskSpaceItemState.Working
                    && (item.ProgressText.Contains("Preparing", StringComparison.OrdinalIgnoreCase)
                        || item.ProgressText.Contains("准备")
                        || item.ProgressText.Contains("Measuring", StringComparison.OrdinalIgnoreCase)
                        || item.ProgressText.Contains("统计待清理")))
                    sawPreparingOrMeasuringOnClean = true;
            };

            var freed = await item.CleanAsync();
            Require(freed == 5000 && item.State == DiskSpaceItemState.Done && item.SizeBytes == 0,
                "CleanAsync after RefreshAsync frees full size");
            Require(createdHandlers.Count == 1 && createdHandlers[0].GetSpaceCalls == 0
                && createdHandlers[0].PurgeCalls == 1 && createdHandlers[0].PurgedBytes == 5000
                && createdHandlers[0].DeactivateCalled && fallbackCalls == 0 && !sawPreparingOrMeasuringOnClean,
                "CleanAsync after RefreshAsync calls Purge directly with zero COM GetSpaceUsed");

            // 4. Unscanned CleanAsync + mid-purge cancellation + zero-rescan resume.
            Directory.CreateDirectory(fakeWindowsOld);
            File.WriteAllBytes(file1, new byte[2000]);
            File.WriteAllBytes(file2, new byte[3000]);
            var unscannedMeasureCalls = 0;
            var unscannedItem = new PreviousInstallationCleanupItem(
                () => [fakeWindowsOld],
                (paths, ct) =>
                {
                    unscannedMeasureCalls++;
                    return paths.Sum(p => FileSystemCleaner.GetDirectorySize(p, ct));
                },
                (remainingBytes, priorFreedBytes, ct) => DiskCleanupTool.RunDirectPurgeFromFactoriesAsync(
                    [("Previous Installations", CreateFileHandler)],
                    DiskCleanupTool.DirectPurgePreviousInstallationHandlers,
                    remainingBytes,
                    @"C:\",
                    ct,
                    priorFreedBytes
                ),
                _ => { fallbackCalls++; return Task.FromResult(true); }
            );
            var beforeCount = createdHandlers.Count;
            using (cancelMidPurgeCts = new CancellationTokenSource())
            {
                var partialFreed = await unscannedItem.CleanAsync(cancelMidPurgeCts.Token);
                Require(partialFreed == 2000 && unscannedItem.WasCancelled && unscannedItem.IsFreedBytesKnown
                    && unscannedItem.SizeBytes == 3000 && unscannedItem.State == DiskSpaceItemState.Failed
                    && unscannedItem.HasScannedResult && unscannedItem.MeasureRemainingCalls == 0
                    && unscannedMeasureCalls == 1,
                    "cancelled mid-purge computes remaining bytes from tracked progress without MeasureRemainingCore");
            }
            cancelMidPurgeCts = null;
            Require(createdHandlers.Count == beforeCount + 1
                && createdHandlers[^1].GetSpaceCalls == 0
                && createdHandlers[^1].PurgeCalls == 1
                && createdHandlers[^1].DeactivateCalled,
                "unscanned CleanAsync measures once and purges directly without COM GetSpaceUsed");

            var retryFreed = await unscannedItem.CleanAsync();
            Require(retryFreed == 3000 && unscannedItem.State == DiskSpaceItemState.Done && unscannedItem.SizeBytes == 0
                && unscannedMeasureCalls == 1
                && createdHandlers.Count == beforeCount + 2
                && createdHandlers[^1].GetSpaceCalls == 0
                && createdHandlers[^1].PurgeCalls == 1
                && createdHandlers[^1].PurgedBytes == 3000
                && createdHandlers[^1].DeactivateCalled
                && fallbackCalls == 0,
                "resuming after partial cancel skips both ScanCore and GetSpaceUsed and purges directly with remaining bytes");

            // 5. External removal between RefreshAsync and CleanAsync skips Purge.
            Directory.CreateDirectory(fakeWindowsOld);
            File.WriteAllBytes(file1, new byte[2000]);
            await unscannedItem.RefreshAsync();
            var countBeforeExternal = createdHandlers.Count;
            Directory.Delete(fakeWindowsOld, recursive: true);
            await unscannedItem.CleanAsync();
            Require(unscannedItem.State == DiskSpaceItemState.Done && unscannedItem.SizeBytes == 0
                && createdHandlers.Count == countBeforeExternal,
                "external removal before CleanAsync skips COM Purge");

            // 7. FileSystemCleaner-backed item: stopping computes remaining bytes instantly and resumes without rescanning.
            var cacheDir = Path.Join(root, "cache");
            Directory.CreateDirectory(cacheDir);
            var cacheFile1 = Path.Join(cacheDir, "c1.bin");
            var cacheFile2 = Path.Join(cacheDir, "c2.bin");
            File.WriteAllBytes(cacheFile1, new byte[1000]);
            File.WriteAllBytes(cacheFile2, new byte[2000]);
            var trackedItem = new TrackedCancelItem(cacheDir, cacheFile1, cacheFile2);
            await trackedItem.RefreshAsync();
            Require(trackedItem.ScanCalls == 1 && trackedItem.SizeBytes == 3000, "initial tracked item scan");
            using (var cancelCts = new CancellationTokenSource())
            {
                trackedItem.CancelAfterFirstFile = cancelCts;
                var partial = await trackedItem.CleanAsync(cancelCts.Token);
                Require(partial == 1000 && trackedItem.WasCancelled && trackedItem.SizeBytes == 2000
                    && trackedItem.HasScannedResult && trackedItem.ScanCalls == 1
                    && trackedItem.MeasureRemainingCalls == 0,
                    "byte-tracked stop skips MeasureRemainingCore and keeps remaining size reusable");
            }
            trackedItem.CancelAfterFirstFile = null;
            var resumed = await trackedItem.CleanAsync();
            Require(resumed == 2000 && trackedItem.State == DiskSpaceItemState.Done && trackedItem.SizeBytes == 0
                && trackedItem.ScanCalls == 1 && trackedItem.MeasureRemainingCalls == 1,
                "resuming byte-tracked item skips ScanCore and finishes remaining files");
            // 8. Fast bottom-up pre-cleanup: immediate progress, empty + ReadOnly dir removal,
            //    $WINDOWS.~BT / reparse / ReadOnly-hardlink preservation, priorFreed handoff, and instant cancel.
            var preRoot = Path.Join(root, "preclean");
            var preWinOld = Path.Join(preRoot, "Windows.old");
            var preTopBt = Path.Join(preRoot, "$Windows.~BT");
            var preOutside = Path.Join(preRoot, "OutsideTarget");
            Directory.CreateDirectory(Path.Join(preWinOld, "Users", "Alice", "Deep", "Empty"));
            var roEmptyDir = Directory.CreateDirectory(Path.Join(preWinOld, "Users", "Alice", "ReadOnlyEmpty"));
            roEmptyDir.Attributes |= FileAttributes.ReadOnly;
            Directory.CreateDirectory(Path.Join(preWinOld, "$WINDOWS.~BT", "Sources"));
            Directory.CreateDirectory(Path.Join(preTopBt, "Sources"));
            Directory.CreateDirectory(preOutside);

            var regularA = Path.Join(preWinOld, "Users", "Alice", "a.bin");
            var regularB = Path.Join(preWinOld, "Users", "Alice", "Deep", "b.bin");
            var roSingle = Path.Join(preWinOld, "Users", "Alice", "ro_single.bin");
            var outsideHardlink = Path.Join(preOutside, "shared_ro.bin");
            var innerHardlink = Path.Join(preWinOld, "Users", "Alice", "shared_ro.bin");
            var nestedBtFile = Path.Join(preWinOld, "$WINDOWS.~BT", "Sources", "setupplatform.dll");
            var topBtFile = Path.Join(preTopBt, "Sources", "rollback.dat");
            var outsideCanary = Path.Join(preOutside, "canary.txt");
            var junctionLink = Path.Join(preWinOld, "Users", "AllUsersLink");

            File.WriteAllBytes(regularA, new byte[1500]);
            File.WriteAllBytes(regularB, new byte[2500]);
            File.WriteAllBytes(roSingle, new byte[700]);
            File.SetAttributes(roSingle, File.GetAttributes(roSingle) | FileAttributes.ReadOnly);
            File.WriteAllBytes(outsideHardlink, new byte[1200]);
            Require(CreateHardLinkW(innerHardlink, outsideHardlink, IntPtr.Zero), "CreateHardLinkW creates test hardlink");
            File.SetAttributes(outsideHardlink, File.GetAttributes(outsideHardlink) | FileAttributes.ReadOnly);
            File.WriteAllBytes(nestedBtFile, new byte[600]);
            File.WriteAllBytes(topBtFile, new byte[500]);
            File.WriteAllText(outsideCanary, "keep");
            Directory.CreateSymbolicLink(junctionLink, preOutside);

            ulong handedOffRemaining = 0;
            ulong handedOffPriorFreed = 0;
            var preCleanAssertionsPassed = false;
            var preItem = new PreviousInstallationCleanupItem(
                () => [preWinOld, preTopBt],
                (paths, ct) => paths.Sum(p => FileSystemCleaner.GetDirectorySize(p, ct)),
                (remainingBytes, priorFreedBytes, ct) =>
                {
                    handedOffRemaining = remainingBytes;
                    handedOffPriorFreed = priorFreedBytes;
                    // At handoff time, pre-clean must have removed regular files, single-link ReadOnly file,
                    // and empty + ReadOnly empty subdirectories, while preserving $WINDOWS.~BT, reparse points,
                    // and ReadOnly hardlinked files (without clearing ReadOnly on the outside link).
                    preCleanAssertionsPassed =
                        !File.Exists(regularA)
                        && !File.Exists(regularB)
                        && !File.Exists(roSingle)
                        && !Directory.Exists(Path.Join(preWinOld, "Users", "Alice", "Deep"))
                        && !Directory.Exists(roEmptyDir.FullName)
                        && File.Exists(nestedBtFile)
                        && File.Exists(topBtFile)
                        && File.Exists(outsideCanary)
                        && Directory.Exists(junctionLink)
                        && File.Exists(innerHardlink)
                        && (File.GetAttributes(outsideHardlink) & FileAttributes.ReadOnly) != 0;

                    // Simulate setupcln.dll finalizing the remaining entries.
                    return DiskCleanupTool.RunDirectPurgeFromFactoriesAsync(
                        [("Previous Installations", () => new FakeVolumeCache2
                        {
                            OnPurgeCallback = cb =>
                            {
                                var hr = cb?.PurgeProgress(remainingBytes, remainingBytes, 1, "finalize") ?? 0;
                                if (hr != 0) return hr;
                                File.SetAttributes(innerHardlink, File.GetAttributes(innerHardlink) & ~FileAttributes.ReadOnly);
                                File.Delete(innerHardlink);
                                Directory.Delete(junctionLink);
                                Directory.Delete(preWinOld, recursive: true);
                                Directory.Delete(preTopBt, recursive: true);
                                return 0;
                            },
                        })],
                        DiskCleanupTool.DirectPurgePreviousInstallationHandlers,
                        remainingBytes,
                        @"C:\",
                        ct,
                        priorFreedBytes
                    );
                },
                _ => { fallbackCalls++; return Task.FromResult(true); },
                enableFastPreClean: true
            );

            await preItem.RefreshAsync();
            // Expected total: 1500 + 2500 + 700 + 1200 + 600 + 500 = 7000 bytes (junction target is not followed).
            Require(preItem.SizeBytes == 7000, $"pre-clean fixture scan size expected 7000, got {preItem.SizeBytes}");
            var sawDeterminatePreCleanProgress = false;
            preItem.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DiskSpaceCleanupItem.ProgressPercent)
                    && preItem.HasDeterminateProgress
                    && preItem.ProgressPercent > 0)
                    sawDeterminatePreCleanProgress = true;
            };
            var preTotalFreed = await preItem.CleanAsync();
            Require(preCleanAssertionsPassed,
                "pre-clean deletes regular + single-link ReadOnly files and empty/ReadOnly dirs while preserving $WINDOWS.~BT, reparse points, and ReadOnly hardlinks");
            Require(handedOffPriorFreed == 4700 && handedOffRemaining == 2300,
                $"pre-clean handoff expected prior=4700 remaining=2300, got prior={handedOffPriorFreed} remaining={handedOffRemaining}");
            Require(preTotalFreed == 7000 && preItem.State == DiskSpaceItemState.Done && preItem.SizeBytes == 0
                && File.Exists(outsideCanary) && File.Exists(outsideHardlink) && sawDeterminatePreCleanProgress,
                "pre-clean + COM finalize reports immediate progress, frees everything safely, and never touches outside targets");

            // 9. Mid-pre-clean cancel stops immediately with partial freed bytes and resumes without rescanning.
            var cancelPreWinOld = Path.Join(preRoot, "CancelWinOld");
            Directory.CreateDirectory(Path.Join(cancelPreWinOld, "Sub1"));
            Directory.CreateDirectory(Path.Join(cancelPreWinOld, "Sub2"));
            File.WriteAllBytes(Path.Join(cancelPreWinOld, "Sub1", "f1.bin"), new byte[1200]);
            File.WriteAllBytes(Path.Join(cancelPreWinOld, "Sub2", "f2.bin"), new byte[1800]);
            var cancelPreMeasureCalls = 0;
            var cancelPrePurgeCalls = 0;
            var cancelPreItem = new PreviousInstallationCleanupItem(
                () => [cancelPreWinOld],
                (paths, ct) =>
                {
                    cancelPreMeasureCalls++;
                    return paths.Sum(p => FileSystemCleaner.GetDirectorySize(p, ct));
                },
                (remainingBytes, priorFreedBytes, ct) =>
                {
                    cancelPrePurgeCalls++;
                    Directory.Delete(cancelPreWinOld, recursive: true);
                    return Task.FromResult(true);
                },
                _ => Task.FromResult(true),
                enableFastPreClean: true
            );
            await cancelPreItem.RefreshAsync();
            Require(cancelPreItem.SizeBytes == 3000 && cancelPreMeasureCalls == 1, "cancel pre-clean initial scan");
            using (var preCancelCts = new CancellationTokenSource())
            {
                // Cancel as soon as the first file deletion emits progress.
                cancelPreItem.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(DiskSpaceCleanupItem.ProgressPercent) && cancelPreItem.ProgressPercent > 0)
                        preCancelCts.Cancel();
                };
                // Slow down second step slightly via PauseGate isn't needed if first progress fires on UI thread;
                // pre-cancel deterministically on Sub1 by cancelling inside a custom pre-clean test below if race finishes both.
                var partialPreFreed = await cancelPreItem.CleanAsync(preCancelCts.Token);
                if (cancelPreItem.WasCancelled)
                {
                    Require(cancelPreItem.MeasureRemainingCalls == 0 && cancelPreItem.HasScannedResult
                        && cancelPreItem.IsFreedBytesKnown && partialPreFreed + cancelPreItem.SizeBytes == 3000
                        && cancelPrePurgeCalls == 0,
                        "mid-pre-clean cancel skips MeasureRemainingCore and never enters COM Purge");
                    var finishPreFreed = await cancelPreItem.CleanAsync();
                    Require(cancelPreItem.State == DiskSpaceItemState.Done && cancelPreItem.SizeBytes == 0
                        && cancelPreMeasureCalls == 1 && partialPreFreed + finishPreFreed == 3000,
                        "resuming after pre-clean cancel skips ScanCore and finishes remaining bytes");
                }
                else
                {
                    // Both tiny files finished before the async UI progress dispatch cancelled; still verify deterministic cancel via pre-cancelled token.
                    Directory.CreateDirectory(Path.Join(cancelPreWinOld, "Sub1"));
                    File.WriteAllBytes(Path.Join(cancelPreWinOld, "Sub1", "f1.bin"), new byte[1200]);
                    await cancelPreItem.RefreshAsync();
                    var beforePreCancelMeasures = cancelPreMeasureCalls;
                    var beforePreCancelPurges = cancelPrePurgeCalls;
                    using var alreadyCancelled = new CancellationTokenSource();
                    alreadyCancelled.Cancel();
                    var zeroFreed = await cancelPreItem.CleanAsync(alreadyCancelled.Token);
                    Require(cancelPreItem.WasCancelled && zeroFreed == 0 && cancelPreItem.SizeBytes == 1200
                        && cancelPreItem.MeasureRemainingCalls == 1 && cancelPreItem.HasScannedResult
                        && cancelPreMeasureCalls == beforePreCancelMeasures && cancelPrePurgeCalls == beforePreCancelPurges,
                        "cancelled pre-clean preserves scanned size without rescanning or invoking COM Purge");
                }
            }
        }
        finally
        {
            ClearReadOnlyAttributes(root);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }

        return "PASS previous_installation: MFT/direct-purge zero-GetSpaceUsed clean, PauseGate/PurgeProgress forwarding, fast safe pre-clean + handoff, instant cancel + zero-rescan resume, external removal";
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    private static void ClearReadOnlyAttributes(string root)
    {
        if (!Directory.Exists(root))
            return;
        try
        {
            foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                ReturnSpecialDirectories = false,
            }))
            {
                if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
                    entry.Attributes &= ~FileAttributes.ReadOnly;
            }
        }
        catch
        {
            // Best-effort cleanup of temp fixture attributes.
        }
    }

    private static string MftAsync()
    {
        // 1. Data-run decoder: positive, signed negative, and sparse runs.
        var runs = NtfsMftScanner.DecodeDataRuns([0x11, 0x05, 0x10, 0x11, 0x03, 0xFC, 0x01, 0x02, 0x00]);
        Require(runs.Count == 3
            && runs[0] == new NtfsMftScanner.MftRun(16, 5)
            && runs[1] == new NtfsMftScanner.MftRun(12, 3)
            && runs[2] == new NtfsMftScanner.MftRun(-1, 2),
            "NTFS data-run decoder handles positive, signed negative, and sparse runs");

        // 2. Synthetic MFT records: USA fixup, resident/non-resident $DATA, extension record,
        //    WOF vs symlink/junction reparse points, and internal vs external hardlinks.
        const int recSize = 1024;
        var builder = new NtfsMftScanner.MftIndexBuilder(32, recSize);

        static byte[] MakeRecord(
            ushort flags,
            long baseFrn,
            Action<List<byte>> writeAttrs
        )
        {
            var rec = new byte[recSize];
            System.Runtime.InteropServices.MemoryMarshal.Write(rec.AsSpan(0, 4), 0x454C4946u); // "FILE"
            System.Runtime.InteropServices.MemoryMarshal.Write(rec.AsSpan(4, 2), (ushort)48);  // USA offset
            System.Runtime.InteropServices.MemoryMarshal.Write(rec.AsSpan(6, 2), (ushort)3);   // USN + 2 sectors
            System.Runtime.InteropServices.MemoryMarshal.Write(rec.AsSpan(20, 2), (ushort)56); // first attr offset
            System.Runtime.InteropServices.MemoryMarshal.Write(rec.AsSpan(22, 2), flags);
            System.Runtime.InteropServices.MemoryMarshal.Write(rec.AsSpan(32, 8), (ulong)baseFrn);

            var attrs = new List<byte>();
            writeAttrs(attrs);
            attrs.AddRange([0xFF, 0xFF, 0xFF, 0xFF]);
            attrs.CopyTo(rec, 56);

            // Apply synthetic USA fixup (USN = 0x1234) so ValidateAndFixupRecord must restore sector tails.
            const ushort usn = 0x1234;
            System.Runtime.InteropServices.MemoryMarshal.Write(rec.AsSpan(48, 2), usn);
            rec[50] = rec[510]; rec[51] = rec[511];
            rec[52] = rec[1022]; rec[53] = rec[1023];
            System.Runtime.InteropServices.MemoryMarshal.Write(rec.AsSpan(510, 2), usn);
            System.Runtime.InteropServices.MemoryMarshal.Write(rec.AsSpan(1022, 2), usn);
            return rec;
        }

        static void AppendResidentAttr(List<byte> attrs, uint type, byte[] content, string? name = null)
        {
            var nameBytes = name is null ? [] : System.Text.Encoding.Unicode.GetBytes(name);
            var valOff = (ushort)((24 + nameBytes.Length + 7) & ~7);
            var len = (uint)((valOff + content.Length + 7) & ~7);
            var buf = new byte[len];
            System.Runtime.InteropServices.MemoryMarshal.Write(buf.AsSpan(0, 4), type);
            System.Runtime.InteropServices.MemoryMarshal.Write(buf.AsSpan(4, 4), len);
            buf[8] = 0; // resident
            buf[9] = (byte)(nameBytes.Length / 2);
            System.Runtime.InteropServices.MemoryMarshal.Write(buf.AsSpan(10, 2), (ushort)24);
            System.Runtime.InteropServices.MemoryMarshal.Write(buf.AsSpan(16, 4), (uint)content.Length);
            System.Runtime.InteropServices.MemoryMarshal.Write(buf.AsSpan(20, 2), valOff);
            if (nameBytes.Length > 0) nameBytes.CopyTo(buf, 24);
            content.CopyTo(buf, valOff);
            attrs.AddRange(buf);
        }

        static void AppendNonResidentData(List<byte> attrs, long lowestVcn, long dataSize)
        {
            var buf = new byte[64];
            System.Runtime.InteropServices.MemoryMarshal.Write(buf.AsSpan(0, 4), 0x80u);
            System.Runtime.InteropServices.MemoryMarshal.Write(buf.AsSpan(4, 4), 64u);
            buf[8] = 1; // non-resident
            System.Runtime.InteropServices.MemoryMarshal.Write(buf.AsSpan(16, 8), lowestVcn);
            System.Runtime.InteropServices.MemoryMarshal.Write(buf.AsSpan(48, 8), dataSize);
            attrs.AddRange(buf);
        }

        static byte[] MakeFileNameContent(long parentFrn, string name, byte ns, bool isDir)
        {
            var nameBytes = System.Text.Encoding.Unicode.GetBytes(name);
            var buf = new byte[66 + nameBytes.Length];
            System.Runtime.InteropServices.MemoryMarshal.Write(buf.AsSpan(0, 8), (ulong)parentFrn);
            System.Runtime.InteropServices.MemoryMarshal.Write(buf.AsSpan(56, 4), isDir ? 0x10000000u : 0u);
            buf[64] = (byte)name.Length;
            buf[65] = ns;
            nameBytes.CopyTo(buf, 66);
            return buf;
        }

        static byte[] MakeStdInfo(uint fileAttrs)
        {
            var buf = new byte[48];
            System.Runtime.InteropServices.MemoryMarshal.Write(buf.AsSpan(32, 4), fileAttrs);
            return buf;
        }

        static byte[] MakeReparsePoint(uint tag)
        {
            var buf = new byte[8];
            System.Runtime.InteropServices.MemoryMarshal.Write(buf.AsSpan(0, 4), tag);
            return buf;
        }

        // FRN 5: Root, FRN 10: Windows.old, FRN 11: Windows.old\Sub, FRN 12: Windows.old\Junction (reparse),
        // FRN 13: Outside
        builder.ParseRecord(MakeRecord(0x0003, 0, a => AppendResidentAttr(a, 0x30, MakeFileNameContent(5, ".", 3, true))), 5);
        builder.ParseRecord(MakeRecord(0x0003, 0, a => AppendResidentAttr(a, 0x30, MakeFileNameContent(5, "Windows.old", 1, true))), 10);
        builder.ParseRecord(MakeRecord(0x0003, 0, a => AppendResidentAttr(a, 0x30, MakeFileNameContent(10, "Sub", 1, true))), 11);
        builder.ParseRecord(MakeRecord(0x0003, 0, a =>
        {
            AppendResidentAttr(a, 0x10, MakeStdInfo(0x0400));
            AppendResidentAttr(a, 0x30, MakeFileNameContent(10, "Junction", 1, true));
            AppendResidentAttr(a, 0xC0, MakeReparsePoint(0xA0000003u));
        }), 12);
        builder.ParseRecord(MakeRecord(0x0003, 0, a => AppendResidentAttr(a, 0x30, MakeFileNameContent(5, "Outside", 1, true))), 13);

        // FRN 14: normal file in Windows.old (1000 bytes, resident + DOS short name ignored)
        builder.ParseRecord(MakeRecord(0x0001, 0, a =>
        {
            AppendResidentAttr(a, 0x30, MakeFileNameContent(10, "normal.bin", 1, false));
            AppendResidentAttr(a, 0x30, MakeFileNameContent(10, "NORMAL~1.BIN", 2, false));
            AppendResidentAttr(a, 0x80, new byte[100]);
            AppendResidentAttr(a, 0x80, new byte[50], name: "Zone.Identifier"); // ADS ignored
        }), 14);
        // FRN 15: WOF-compressed file in Sub (4000 bytes, non-resident) -> MUST be counted!
        builder.ParseRecord(MakeRecord(0x0001, 0, a =>
        {
            AppendResidentAttr(a, 0x10, MakeStdInfo(0x0400));
            AppendResidentAttr(a, 0x30, MakeFileNameContent(11, "wof.dll", 1, false));
            AppendResidentAttr(a, 0xC0, MakeReparsePoint(0x80000017u));
            AppendNonResidentData(a, 0, 4000);
        }), 15);
        // FRN 16: file inside Junction (9999 bytes) -> MUST be excluded!
        builder.ParseRecord(MakeRecord(0x0001, 0, a =>
        {
            AppendResidentAttr(a, 0x30, MakeFileNameContent(12, "linked.bin", 1, false));
            AppendNonResidentData(a, 0, 9999);
        }), 16);
        // FRN 17: file symlink in Windows.old (8888 bytes) -> MUST be excluded!
        builder.ParseRecord(MakeRecord(0x0001, 0, a =>
        {
            AppendResidentAttr(a, 0x10, MakeStdInfo(0x0400));
            AppendResidentAttr(a, 0x30, MakeFileNameContent(10, "sym.bin", 1, false));
            AppendResidentAttr(a, 0xC0, MakeReparsePoint(0xA000000Cu));
            AppendNonResidentData(a, 0, 8888);
        }), 17);
        // FRN 18: external hardlink (Windows.old + Outside, 5000 bytes) with $DATA in extension FRN 19
        builder.ParseRecord(MakeRecord(0x0001, 0, a =>
        {
            AppendResidentAttr(a, 0x30, MakeFileNameContent(10, "shared.dll", 1, false));
            AppendResidentAttr(a, 0x30, MakeFileNameContent(13, "shared.dll", 1, false));
        }), 18);
        builder.ParseRecord(MakeRecord(0x0001, 18, a =>
        {
            AppendNonResidentData(a, 0, 5000);
            AppendNonResidentData(a, 2, 0); // non-zero VCN extent must not overwrite DataSize
        }), 19);
        // FRN 20: internal hardlink (Windows.old + Windows.old\Sub, 700 bytes)
        builder.ParseRecord(MakeRecord(0x0001, 0, a =>
        {
            AppendResidentAttr(a, 0x30, MakeFileNameContent(10, "dup1.bin", 1, false));
            AppendResidentAttr(a, 0x30, MakeFileNameContent(11, "dup2.bin", 1, false));
            AppendNonResidentData(a, 0, 700);
        }), 20);

        var synthetic = builder.Build(@"C:\", 1);
        Require(synthetic.TryGetDirectorySize(@"C:\Windows.old", out var synthRaw, excludeExternalHardlinks: false)
            && synthRaw == 100 + 4000 + 5000 + 700 * 2,
            $"synthetic raw size expected 10500, got {synthRaw}");
        Require(synthetic.TryGetDirectorySize(@"C:\Windows.old", out var synthReclaim, excludeExternalHardlinks: true)
            && synthReclaim == 100 + 4000 + 700,
            $"synthetic reclaimable size (excluding external hardlink) expected 4800, got {synthReclaim}");
        Require(synthetic.TryGetDirectorySize(@"C:\Windows.old\Junction", out var juncSize) && juncSize == 0,
            "junction target itself reports 0");

        // 3. Live read-only NTFS $MFT scan of the real system drive + accuracy check against FileSystemCleaner.
        var systemRoot = DiskSpaceItemManager.SystemDriveRoot;
        var live = NtfsMftScanner.TryScanVolume(systemRoot);
        Require(live is not null && live.FileCount > 1000 && live.DirectoryCount > 100,
            $"live NTFS $MFT scan on {systemRoot} succeeded");

        var sampleDir = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Web");
        if (!Directory.Exists(sampleDir))
            sampleDir = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
        var win32SampleSize = FileSystemCleaner.GetDirectorySize(sampleDir);
        Require(live!.TryGetDirectorySize(sampleDir, out var mftSampleSize),
            $"live MFT resolved {sampleDir}");
        var diff = Math.Abs(mftSampleSize - win32SampleSize);
        Require(diff <= 64 * 1024,
            $"live MFT size ({mftSampleSize:N0}) matches FileSystemCleaner ({win32SampleSize:N0}) on {sampleDir} (diff={diff:N0})");

        var extra = "";
        if (Directory.Exists(PreviousInstallationCleanupItem.WindowsOldPath)
            && live.TryGetDirectorySize(PreviousInstallationCleanupItem.WindowsOldPath, out var winOldMft, excludeExternalHardlinks: true))
            extra = $", Windows.old={ByteSize.Format(winOldMft)} ({winOldMft:N0} B)";

        return $"PASS mft: data-runs, USA fixup, extension records, WOF/reparse/hardlinks, live {systemRoot} ({live.FileCount:N0} files, {live.DirectoryCount:N0} dirs, {live.HardlinkCount:N0} hardlinks in {live.ScanMilliseconds} ms; {Path.GetFileName(sampleDir)} mft={mftSampleSize:N0} vs win32={win32SampleSize:N0}{extra})";
    }

    private sealed class TrackedCancelItem(string dir, string file1, string file2) : DiskSpaceCleanupItem
    {
        public override string NameKey => "TempFilesCleanupName";
        public override string DescriptionKey => "TempFilesCleanupDescription";
        protected override bool TracksFreedBytesDuringClean => true;
        public CancellationTokenSource? CancelAfterFirstFile { get; set; }
        public int ScanCalls { get; private set; }
        public int MeasureRemainingCalls { get; private set; }

        protected override Task<long> ScanCore(CancellationToken cancellationToken)
        {
            ScanCalls++;
            return Task.FromResult(FileSystemCleaner.GetDirectorySize(dir, cancellationToken));
        }

        protected override Task<long> MeasureRemainingCore(CancellationToken cancellationToken)
        {
            MeasureRemainingCalls++;
            return Task.FromResult(FileSystemCleaner.GetDirectorySize(dir, cancellationToken));
        }

        protected override Task<bool> CleanCore(CancellationToken cancellationToken)
        {
            if (File.Exists(file1))
                FileSystemCleaner.DeleteFile(file1);
            if (CancelAfterFirstFile is { } cts)
            {
                cts.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (File.Exists(file2))
                FileSystemCleaner.DeleteFile(file2);
            return Task.FromResult(true);
        }
    }

    private sealed class FakeVolumeCache2 : DiskCleanupTool.IEmptyVolumeCache2
    {
        public int InitResult { get; set; }
        public ulong SpaceUsed { get; set; }
        public Func<ulong>? ComputeSpaceUsed { get; set; }
        public int PurgeResult { get; set; }
        public Func<DiskCleanupTool.IEmptyVolumeCacheCallBack?, int>? OnPurgeCallback { get; set; }
        public bool InitExCalled { get; private set; }
        public bool GetSpaceCalled => GetSpaceCalls > 0;
        public int GetSpaceCalls { get; private set; }
        public int PurgeCalls { get; private set; }
        public ulong PurgedBytes { get; private set; }
        public bool DeactivateCalled { get; private set; }
        public int InitThreadId { get; private set; }
        public int PurgeThreadId { get; private set; }

        public int Initialize(IntPtr hkRegKey, string pcwszVolume, ref IntPtr ppwszDisplayName, ref IntPtr ppwszDescription, ref uint pdwFlags) =>
            throw new NotSupportedException("Expected InitializeEx on IEmptyVolumeCache2");

        public int InitializeEx(IntPtr hkRegKey, string pcwszVolume, string pcwszKeyName, ref IntPtr ppwszDisplayName, ref IntPtr ppwszDescription, ref IntPtr ppwszBtnText, ref uint pdwFlags)
        {
            InitExCalled = true;
            InitThreadId = Environment.CurrentManagedThreadId;
            return InitResult;
        }

        public int GetSpaceUsed(out ulong pdwlSpaceUsed, DiskCleanupTool.IEmptyVolumeCacheCallBack? picb)
        {
            GetSpaceCalls++;
            var space = ComputeSpaceUsed is not null ? ComputeSpaceUsed() : SpaceUsed;
            pdwlSpaceUsed = space;
            return picb?.ScanProgress(space, 1, null) ?? 0;
        }

        public int Purge(ulong dwlSpaceToFree, DiskCleanupTool.IEmptyVolumeCacheCallBack? picb)
        {
            PurgeCalls++;
            PurgeThreadId = Environment.CurrentManagedThreadId;
            PurgedBytes = dwlSpaceToFree;
            if (OnPurgeCallback is not null)
                return OnPurgeCallback(picb);
            return PurgeResult;
        }

        public int ShowProperties(IntPtr hwnd) => 0;

        public int Deactivate(out uint pdwFlags)
        {
            DeactivateCalled = true;
            pdwFlags = 0;
            return 0;
        }
    }

    private sealed class FakeVolumeCache1 : DiskCleanupTool.IEmptyVolumeCache
    {
        public ulong SpaceUsed { get; set; }
        public bool InitCalled { get; private set; }
        public int GetSpaceCalls { get; private set; }
        public int PurgeCalls { get; private set; }
        public ulong PurgedBytes { get; private set; }
        public bool DeactivateCalled { get; private set; }
        public int InitThreadId { get; private set; }
        public int PurgeThreadId { get; private set; }

        public int Initialize(IntPtr hkRegKey, string pcwszVolume, ref IntPtr ppwszDisplayName, ref IntPtr ppwszDescription, ref uint pdwFlags)
        {
            InitCalled = true;
            InitThreadId = Environment.CurrentManagedThreadId;
            return 0;
        }

        public int GetSpaceUsed(out ulong pdwlSpaceUsed, DiskCleanupTool.IEmptyVolumeCacheCallBack? picb)
        {
            GetSpaceCalls++;
            pdwlSpaceUsed = SpaceUsed;
            return picb?.ScanProgress(SpaceUsed, 1, null) ?? 0;
        }

        public int Purge(ulong dwlSpaceToFree, DiskCleanupTool.IEmptyVolumeCacheCallBack? picb)
        {
            PurgeCalls++;
            PurgeThreadId = Environment.CurrentManagedThreadId;
            PurgedBytes = dwlSpaceToFree;
            return picb?.PurgeProgress(dwlSpaceToFree, dwlSpaceToFree, 1, null) ?? 0;
        }

        public int ShowProperties(IntPtr hwnd) => 0;

        public int Deactivate(out uint pdwFlags)
        {
            DeactivateCalled = true;
            pdwFlags = 0;
            return 0;
        }
    }

    private sealed class SelectionItem : DiskSpaceCleanupItem
    {
        public override string NameKey => "SelectionProbe";
        public override string DescriptionKey => "SelectionProbe";
        protected override bool DefaultChecked => false;
        protected override bool? AutoCheckAfterScan => true;
        protected override Task<long> ScanCore(CancellationToken cancellationToken) => Task.FromResult(0L);
        protected override Task<bool> CleanCore(CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class MeasurementItem : DiskSpaceCleanupItem
    {
        public override string NameKey => "TempFilesCleanupName";
        public override string DescriptionKey => "TempFilesCleanupDescription";
        public bool FailRescan { get; set; }
        public bool CancelClean { get; set; }
        public bool FailClean { get; set; }
        public bool PartialClean { get; set; }
        public int ScanCalls { get; private set; }
        private bool _afterClean;

        protected override Task<long> ScanCore(CancellationToken cancellationToken)
        {
            ScanCalls++;
            if (State == DiskSpaceItemState.Scanning)
                return Task.FromResult(1000L);
            if (_afterClean)
            {
                _afterClean = false;
                if (FailRescan)
                    throw new IOException("Injected rescan failure");
                return Task.FromResult(40L);
            }
            return Task.FromResult(100L);
        }

        protected override Task<bool> CleanCore(CancellationToken cancellationToken)
        {
            if (CancelClean)
                throw new OperationCanceledException();
            if (FailClean)
                throw new IOException("Injected cleanup failure");
            _afterClean = true;
            if (PartialClean)
                throw new IOException("Injected failure after freeing part of the item");
            return Task.FromResult(true);
        }
    }

    internal static async Task<string> LargeSizeHighlightAsync(MainWindow window, MainViewModel vm)
    {
        Require(ByteSize.OneGigabyte == 1024L * 1024 * 1024, "OneGigabyte constant is 1 GiB");
        Require(DiskSpaceItem.LargeSizeThresholdBytes == ByteSize.OneGigabyte, "LargeSizeThresholdBytes is 1 GiB");

        var notifiedLarge = 0;
        var probe = new SyntheticSizeItem(0);
        probe.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DiskSpaceItem.IsLargeSize))
                notifiedLarge++;
        };

        // NotScanned (null size)
        Require(!probe.HasNonZeroSize && !probe.IsLargeSize && probe.SizeText == "—", "not scanned is not large");

        // Zero bytes
        await probe.RefreshAsync();
        Require(!probe.HasNonZeroSize && !probe.IsLargeSize && probe.SizeText == "0 B", "zero bytes is not large");

        // Just below 1 GiB
        probe.NextSize = ByteSize.OneGigabyte - 1;
        await probe.RefreshAsync();
        Require(probe.HasNonZeroSize && !probe.IsLargeSize && probe.SizeText == "1024 MB", "1 GiB - 1 is not large");

        // Exact 1 GiB boundary
        notifiedLarge = 0;
        probe.NextSize = ByteSize.OneGigabyte;
        await probe.RefreshAsync();
        Require(probe.HasNonZeroSize && probe.IsLargeSize && probe.SizeText == "1.00 GB", "1 GiB is large");
        Require(notifiedLarge > 0, "IsLargeSize PropertyChanged fired at 1 GiB");

        // While scanning, an item previously >= 1 GiB must not keep large-size styling on "…"
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        probe.ScanGate = gate;
        probe.NextSize = 2L * ByteSize.OneGigabyte;
        var scanTask = probe.RefreshAsync();
        Require(probe.State == DiskSpaceItemState.Scanning && !probe.IsLargeSize && probe.SizeText == "…",
            "scanning suppresses IsLargeSize");
        gate.SetResult();
        await scanTask;
        Require(probe.IsLargeSize && probe.SizeText == "2.00 GB", "2 GiB is large after scan");

        // After cleaning drops size below 1 GiB, IsLargeSize clears
        probe.NextSize = 512L * 1024 * 1024;
        await probe.CleanAsync();
        Require(probe.State == DiskSpaceItemState.Done && !probe.IsLargeSize && probe.SizeText == "512 MB",
            "cleaning below 1 GiB clears IsLargeSize");

        // Relocated off-system-drive items must not trigger C-drive large-size emphasis
        var relocatedModelProbe = new SyntheticRelocationItem((long)(2.0 * ByteSize.OneGigabyte), onSystemDrive: false);
        Require(!relocatedModelProbe.IsRelocated && !relocatedModelProbe.IsLargeSize,
            "not-scanned relocation item is neither relocated nor large");
        var relocatedNotified = 0;
        var relocatedLargeNotified = 0;
        relocatedModelProbe.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DiskSpaceItem.IsRelocated))
                relocatedNotified++;
            else if (e.PropertyName == nameof(DiskSpaceItem.IsLargeSize))
                relocatedLargeNotified++;
        };
        await relocatedModelProbe.RefreshAsync();
        Require(relocatedModelProbe.IsRelocated && !relocatedModelProbe.IsLargeSize && relocatedModelProbe.HasNonZeroSize,
            "relocated >= 1 GiB item reports IsRelocated=true and suppresses IsLargeSize");
        Require(relocatedNotified > 0 && relocatedLargeNotified > 0,
            "relocated scan fires PropertyChanged for IsRelocated and IsLargeSize");

        // Missing location off system drive must not be mistaken as relocated
        var missingLocProbe = new SyntheticRelocationItem(0, onSystemDrive: false, location: "");
        await missingLocProbe.RefreshAsync();
        Require(!missingLocProbe.IsRelocated && !missingLocProbe.IsLargeSize,
            "relocation item without a current location is not marked relocated");

        // Visual verification across Dark and Light themes with synthetic items rendered in MainWindow
        if (vm.IsDiskSpaceScanning)
            await vm.ScanDiskSpaceAsync();

        using var status = vm.BeginProbe();
        var restoreLists = window.CaptureProbeListState(vm);
        var savedTab = vm.SelectedTabIndex;
        var savedSearch = vm.SearchText;
        var savedTheme = Application.Current?.RequestedThemeVariant ?? ThemeVariant.Default;
        vm.EnsureDiskSpaceItems();
        var savedGroups = vm.DiskSpaceGroups.ToList();

        var zeroItem = new SyntheticSizeItem(0);
        var smallItem = new SyntheticSizeItem(512L * 1024 * 1024);
        var largeItem = new SyntheticSizeItem((long)(2.5 * ByteSize.OneGigabyte));
        var largeHibernation = new HibernationDiskSpaceItem(
            () => (4L * ByteSize.OneGigabyte, "Full"),
            (_, _) => Task.FromResult(""));
        var targetDrives = new List<DriveOption>
        {
            new(@"D:\", 420L * ByteSize.OneGigabyte, true),
            new(@"E:\", 800L * ByteSize.OneGigabyte, false),
        };
        var largeRelocation = new SyntheticRelocationItem((long)(1.5 * ByteSize.OneGigabyte), onSystemDrive: true);
        var relocatedLargeRelocation = new SyntheticRelocationItem((long)(3.2 * ByteSize.OneGigabyte), onSystemDrive: false);
        largeRelocation.SetTargetDrives(targetDrives);
        relocatedLargeRelocation.SetTargetDrives(targetDrives);
        await Task.WhenAll(
            zeroItem.RefreshAsync(),
            smallItem.RefreshAsync(),
            largeItem.RefreshAsync(),
            largeHibernation.RefreshAsync(),
            largeRelocation.RefreshAsync(),
            relocatedLargeRelocation.RefreshAsync());

        async Task Layout()
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        }

        try
        {
            vm.SearchText = "";
            vm.SelectedTabIndex = MainViewModel.DiskSpaceTabIndex;
            vm.DiskRows.Replace([
                new DiskSpaceGroup("DiskSpaceCleanup", [zeroItem, smallItem, largeItem, largeHibernation, largeRelocation, relocatedLargeRelocation]),
            ], restoreExpansion: false);

            var itemsControl = window.FindControl<ItemsControl>("DiskSpaceGroupsItemsControl")
                ?? throw new InvalidOperationException("Missing #DiskSpaceGroupsItemsControl");

            foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                if (Application.Current is { } app)
                    app.RequestedThemeVariant = theme;
                await Layout();

                async Task<(Border Card, Border Badge, TextBlock SizeText)> Parts(DiskSpaceItem key)
                {
                    var row = await GroupNavigationProbe.RealizeAsync(window, itemsControl, key);
                    var card = row.GetVisualDescendants().OfType<Border>()
                        .Single(b => b.Classes.Contains("setting-card") && ReferenceEquals(b.DataContext, key));
                    var badge = card.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("disk-size-badge"));
                    var text = badge.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("disk-size"));
                    return (card, badge, text);
                }

                foreach (var item in new DiskSpaceItem[] { zeroItem, smallItem })
                {
                    var nonLarge = await Parts(item);
                    Require(!nonLarge.Card.Classes.Contains("large-size"), $"{theme}: non-large card should not have large-size class");
                    Require(!nonLarge.Badge.Classes.Contains("large"), $"{theme}: non-large badge should not have large class");
                    Require(!nonLarge.SizeText.Classes.Contains("large"), $"{theme}: non-large size text should not have large class");
                    Require(nonLarge.Badge.BorderThickness == new Thickness(0), $"{theme}: non-large badge should have zero border thickness");
                    Require(Math.Abs(nonLarge.SizeText.FontSize - 15.5) < 0.01, $"{theme}: non-large font size should be 15.5");
                    Require(nonLarge.SizeText.FontWeight == FontWeight.SemiBold, $"{theme}: non-large font weight should be SemiBold");
                }

                var smallParts = await Parts(smallItem);
                var normalFontSize = smallParts.SizeText.FontSize;
                var smallCardBg = (smallParts.Card.Background as ISolidColorBrush)?.Color;
                var smallCardBorder = (smallParts.Card.BorderBrush as ISolidColorBrush)?.Color;
                var smallTextFg = (smallParts.SizeText.Foreground as ISolidColorBrush)?.Color;

                foreach (var item in new DiskSpaceItem[] { largeItem, largeHibernation, largeRelocation })
                {
                    var large = await Parts(item);
                    Require(large.Card.Classes.Contains("large-size"), $"{theme}: large card missing large-size class");
                    Require(large.Badge.Classes.Contains("large"), $"{theme}: large badge missing large class");
                    Require(large.SizeText.Classes.Contains("large"), $"{theme}: large size text missing large class");
                    Require(large.SizeText.FontSize > normalFontSize, $"{theme}: large font size ({large.SizeText.FontSize}) must exceed normal ({normalFontSize})");
                    Require(large.SizeText.FontWeight == FontWeight.Bold, $"{theme}: large font weight must be Bold");
                    Require(large.Badge.BorderThickness.Left > 0, $"{theme}: large badge must have visible border");
                    var badgeBg = (large.Badge.Background as ISolidColorBrush)?.Color;
                    Require(badgeBg is { A: > 0 }, $"{theme}: large badge must have non-transparent background");
                    var largeCardBg = (large.Card.Background as ISolidColorBrush)?.Color;
                    var largeCardBorder = (large.Card.BorderBrush as ISolidColorBrush)?.Color;
                    var largeTextFg = (large.SizeText.Foreground as ISolidColorBrush)?.Color;
                    Require(largeCardBg != smallCardBg, $"{theme}: large card background must differ from normal");
                    Require(largeCardBorder != smallCardBorder, $"{theme}: large card border must differ from normal");
                    Require(largeTextFg != smallTextFg, $"{theme}: large size text foreground must differ from normal");
                }

                // Verify relocated >= 1 GiB card recedes visually, suppresses amber large-size emphasis,
                // and restores full clarity on hover and located-highlight.
                var activeReloc = await Parts(largeRelocation);
                var activeTitleFg = (activeReloc.Card.GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => t.Classes.Contains("relocation-title")).Foreground as ISolidColorBrush)?.Color;
                var activeMoveBtnBg = (activeReloc.Card.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Classes.Contains("relocation-move-btn")).Background as ISolidColorBrush)?.Color;
                var activeLargeBg = (activeReloc.Card.Background as ISolidColorBrush)?.Color;

                var reloc = await Parts(relocatedLargeRelocation);
                Require(reloc.Card.Classes.Contains("relocated") && !reloc.Card.Classes.Contains("large-size"),
                    $"{theme}: relocated card must have 'relocated' class and never 'large-size'");
                Require(!reloc.Badge.Classes.Contains("large") && !reloc.SizeText.Classes.Contains("large"),
                    $"{theme}: relocated >= 1 GiB size badge/text must not trigger large amber emphasis");
                Require(reloc.Badge.BorderThickness == new Thickness(0) && Math.Abs(reloc.SizeText.FontSize - 15.5) < 0.01,
                    $"{theme}: relocated size badge/font should stay subdued");
                Require(reloc.SizeText.FontWeight == FontWeight.Medium,
                    $"{theme}: relocated size text weight should recede to Medium");

                var relocCardBg = (reloc.Card.Background as ISolidColorBrush)?.Color;
                var relocCardBorder = (reloc.Card.BorderBrush as ISolidColorBrush)?.Color;
                Require(relocCardBg != activeLargeBg && relocCardBg != smallCardBg,
                    $"{theme}: relocated card background ({relocCardBg}) should recede from both large ({activeLargeBg}) and normal ({smallCardBg})");
                Require(relocCardBorder != smallCardBorder,
                    $"{theme}: relocated card border ({relocCardBorder}) should soften relative to normal ({smallCardBorder})");

                var relocTitle = reloc.Card.GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => t.Classes.Contains("relocation-title"));
                var relocBadge = reloc.Card.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.Classes.Contains("relocated-badge"));
                var relocActions = reloc.Card.GetVisualDescendants().OfType<StackPanel>()
                    .Single(p => p.Classes.Contains("relocation-actions"));
                var relocMoveBtn = reloc.Card.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Classes.Contains("relocation-move-btn"));

                Require(relocBadge.IsEffectivelyVisible, $"{theme}: relocated badge must be visible on relocated card");
                var relocTitleFg = (relocTitle.Foreground as ISolidColorBrush)?.Color;
                var relocMoveBtnBg = (relocMoveBtn.Background as ISolidColorBrush)?.Color;
                Require(relocTitleFg != activeTitleFg,
                    $"{theme}: relocated title foreground ({relocTitleFg}) should soften relative to active ({activeTitleFg})");
                Require(relocActions.Opacity < 0.9,
                    $"{theme}: relocated card actions should stay subdued by default (opacity={relocActions.Opacity:0.##})");
                Require(relocMoveBtnBg != activeMoveBtnBg,
                    $"{theme}: relocated card Move button should recede from primary accent fill");

                if (window.TryFindResource("SuccessTintBrush", theme, out var successTintObj)
                    && successTintObj is ISolidColorBrush successTintBrush)
                {
                    var relocBadgeBg = (relocBadge.Background as ISolidColorBrush)?.Color;
                    Require(relocBadgeBg != successTintBrush.Color,
                        $"{theme}: relocated badge should use muted tint instead of saturated SuccessTintBrush");
                }

                // Hover restores clarity & interactive emphasis
                reloc.Card.Classes.Add("preview-hover");
                await Layout();
                var hoveredTitleFg = (relocTitle.Foreground as ISolidColorBrush)?.Color;
                var hoveredMoveBtnBg = (relocMoveBtn.Background as ISolidColorBrush)?.Color;
                Require(hoveredTitleFg == activeTitleFg,
                    $"{theme}: hovered relocated card should restore primary title foreground");
                Require(relocActions.Opacity >= 0.99,
                    $"{theme}: hovered relocated card should restore full actions opacity");
                Require(hoveredMoveBtnBg == activeMoveBtnBg,
                    $"{theme}: hovered relocated card should restore Move button accent fill");
                reloc.Card.Classes.Remove("preview-hover");
                await Layout();

                // Jump-to-native located-highlight restores clarity & accent emphasis
                relocatedLargeRelocation.IsLocatedHighlight = true;
                await Layout();
                var locatedTitleFg = (relocTitle.Foreground as ISolidColorBrush)?.Color;
                var locatedCardBorder = (reloc.Card.BorderBrush as ISolidColorBrush)?.Color;
                Require(reloc.Card.Classes.Contains("located-highlight"),
                    $"{theme}: relocated card should accept located-highlight class");
                Require(locatedTitleFg == activeTitleFg && relocActions.Opacity >= 0.99 && locatedCardBorder != relocCardBorder,
                    $"{theme}: located-highlight on relocated card should restore clarity and accent border");
                relocatedLargeRelocation.IsLocatedHighlight = false;
                await Layout();
            }

            return "PASS large_size: 1 GiB boundary, scanning suppression, post-clean clear, relocated suppression & muted/hover/located styling, PropertyChanged, and Dark/Light rendered verification across Cleanup/Hibernation/Relocation rows";
        }
        finally
        {
            vm.DiskRows.Replace(savedGroups, restoreExpansion: false);
            if (Application.Current is { } app)
                app.RequestedThemeVariant = savedTheme;
            vm.SearchText = savedSearch;
            vm.SelectedTabIndex = savedTab;
            await restoreLists();
        }
    }

    private sealed class SyntheticSizeItem(long initialSize) : DiskSpaceCleanupItem
    {
        public override string NameKey => "TempFilesCleanupName";
        public override string DescriptionKey => "TempFilesCleanupDescription";
        public long NextSize { get; set; } = initialSize;
        public TaskCompletionSource? ScanGate { get; set; }

        protected override async Task<long> ScanCore(CancellationToken cancellationToken)
        {
            if (ScanGate is { } gate)
            {
                ScanGate = null;
                await gate.Task.WaitAsync(cancellationToken);
            }
            return NextSize;
        }

        protected override Task<bool> CleanCore(CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class SyntheticRelocationItem(long size, bool onSystemDrive = true, string? location = null) : DiskSpaceRelocationItem
    {
        public override string NameKey => "DownloadsRelocationName";
        public override string DescriptionKey => "DownloadsRelocationDescription";
        public override string DefaultLocationText => @"C:\Users\Probe\Downloads";
        public override bool IsAtDefaultLocation => onSystemDrive;
        public override string GetTargetPath(DriveOption drive) => Path.Join(drive.Root, "Downloads");

        protected override Task RefreshCoreAsync(CancellationToken cancellationToken)
        {
            CurrentLocation = location ?? (onSystemDrive ? DefaultLocationText : @"D:\UserProfile\Downloads");
            IsOnSystemDrive = onSystemDrive;
            SizeBytes = size;
            return Task.CompletedTask;
        }

        protected override Task<(bool Succeeded, string? Error)> MoveCoreAsync(DriveOption drive, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        protected override Task<(bool Succeeded, string? Error)> RestoreDefaultCoreAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
