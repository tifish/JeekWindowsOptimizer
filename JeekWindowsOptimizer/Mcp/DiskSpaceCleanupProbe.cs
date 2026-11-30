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
        if (scenario == "selection") return await SelectionAsync();
        if (scenario == "pnpm") return await PnpmStoreProbe.RunAsync();
        if (scenario == "developer") return await DeveloperCacheProbe.RunAsync();
        if (scenario == "lcu") return await LcuAsync();
        if (scenario == "installer_baseline") return await InstallerBaselineAsync();
        if (scenario == "graphics") return await FixedDirectoryAsync();
        if (scenario == "services") return VerifyServiceRestoration();
        if (scenario == "disk_cleanup") return await DiskCleanupAsync();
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

        // Fresh scan from initialization is reused without a redundant pre-clean scan.
        var clockMs = 1_000_000L;
        var fresh = new MeasurementItem { Clock = () => clockMs };
        await fresh.RefreshAsync();
        Require(fresh.ScanCalls == 1 && fresh.SizeBytes == 1000, "initial scan recorded");
        Require(await fresh.CleanAsync() == 960 && fresh.IsFreedBytesKnown && fresh.ScanCalls == 2,
            "fresh scan skips redundant pre-clean measurement");

        // Once the scan goes stale, CleanAsync re-measures before deleting.
        var item = new MeasurementItem { Clock = () => clockMs };
        await item.RefreshAsync(); // Old UI estimate is deliberately different.
        clockMs += (long)DiskSpaceCleanupItem.FreshScanMaxAge.TotalMilliseconds + 1;
        Require(await item.CleanAsync() == 60 && item.IsFreedBytesKnown && item.ScanCalls == 3,
            "stale scan re-measures before cleaning");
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
        return "PASS accuracy: fresh scan reuse, stale scan re-measurement, rescan failure, stale result reset, cancellation, cleanup exception, partial cleanup, retry";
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
            Require(!httpItem.IsChecked && !packagesItem.IsChecked, "developer caches opt-in");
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
            Require(!item.IsChecked, "diagnostic data opt-in");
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
                Require(cache.SizeBytes == 100 && !cache.IsChecked, "size and opt-in");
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
        var restored = System.Text.Json.JsonSerializer.Deserialize<RoamingSettings>(
            System.Text.Json.JsonSerializer.Serialize(settings))!;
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
        Require(System.Text.Json.JsonSerializer.Deserialize<RoamingSettings>("{}")!
            .DiskSpaceCleanupSelections is null, "old settings retain defaults");
        var created = DiskSpaceItemManager.CreateItems();
        Require(created.OfType<DiskSpaceCleanupItem>()
            .Where(item => item.GroupNameKey == DeveloperCacheCleanupItem.DeveloperGroup).All(item => !item.IsChecked),
            "new developer items remain opt-in");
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

    private sealed class FakeVolumeCache2 : DiskCleanupTool.IEmptyVolumeCache2
    {
        public int InitResult { get; set; }
        public ulong SpaceUsed { get; set; }
        public int PurgeResult { get; set; }
        public Func<DiskCleanupTool.IEmptyVolumeCacheCallBack?, int>? OnPurgeCallback { get; set; }
        public bool InitExCalled { get; private set; }
        public bool GetSpaceCalled { get; private set; }
        public ulong PurgedBytes { get; private set; }
        public bool DeactivateCalled { get; private set; }

        public int Initialize(IntPtr hkRegKey, string pcwszVolume, ref IntPtr ppwszDisplayName, ref IntPtr ppwszDescription, ref uint pdwFlags) =>
            throw new NotSupportedException("Expected InitializeEx on IEmptyVolumeCache2");

        public int InitializeEx(IntPtr hkRegKey, string pcwszVolume, string pcwszKeyName, ref IntPtr ppwszDisplayName, ref IntPtr ppwszDescription, ref IntPtr ppwszBtnText, ref uint pdwFlags)
        {
            InitExCalled = true;
            return InitResult;
        }

        public int GetSpaceUsed(out ulong pdwlSpaceUsed, DiskCleanupTool.IEmptyVolumeCacheCallBack? picb)
        {
            GetSpaceCalled = true;
            pdwlSpaceUsed = SpaceUsed;
            return picb?.ScanProgress(SpaceUsed, 1, null) ?? 0;
        }

        public int Purge(ulong dwlSpaceToFree, DiskCleanupTool.IEmptyVolumeCacheCallBack? picb)
        {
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
        public ulong PurgedBytes { get; private set; }
        public bool DeactivateCalled { get; private set; }

        public int Initialize(IntPtr hkRegKey, string pcwszVolume, ref IntPtr ppwszDisplayName, ref IntPtr ppwszDescription, ref uint pdwFlags)
        {
            InitCalled = true;
            return 0;
        }

        public int GetSpaceUsed(out ulong pdwlSpaceUsed, DiskCleanupTool.IEmptyVolumeCacheCallBack? picb)
        {
            pdwlSpaceUsed = SpaceUsed;
            return picb?.ScanProgress(SpaceUsed, 1, null) ?? 0;
        }

        public int Purge(ulong dwlSpaceToFree, DiskCleanupTool.IEmptyVolumeCacheCallBack? picb)
        {
            PurgedBytes = dwlSpaceToFree;
            return 0;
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

        // Visual verification across Dark and Light themes with synthetic items rendered in MainWindow
        if (vm.IsDiskSpaceScanning)
            await vm.ScanDiskSpaceAsync();

        var savedTab = vm.SelectedTabIndex;
        var savedSearch = vm.SearchText;
        var savedTheme = Application.Current?.RequestedThemeVariant ?? ThemeVariant.Default;
        var savedScannedOnce = vm.DiskSpaceScannedOnce;
        vm.EnsureDiskSpaceItems();
        var savedGroups = vm.DiskSpaceGroups.ToList();

        var zeroItem = new SyntheticSizeItem(0);
        var smallItem = new SyntheticSizeItem(512L * 1024 * 1024);
        var largeItem = new SyntheticSizeItem((long)(2.5 * ByteSize.OneGigabyte));
        var largeHibernation = new HibernationDiskSpaceItem(
            () => (4L * ByteSize.OneGigabyte, "Full"),
            (_, _) => Task.FromResult(""));
        var largeRelocation = new SyntheticRelocationItem((long)(1.5 * ByteSize.OneGigabyte));
        await Task.WhenAll(
            zeroItem.RefreshAsync(),
            smallItem.RefreshAsync(),
            largeItem.RefreshAsync(),
            largeHibernation.RefreshAsync(),
            largeRelocation.RefreshAsync());

        async Task Layout()
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        }

        try
        {
            vm.DiskSpaceScannedOnce = true;
            vm.SearchText = "";
            vm.SelectedTabIndex = MainViewModel.DiskSpaceTabIndex;
            vm.DiskSpaceGroups.Replace([
                new DiskSpaceGroup("DiskSpaceCleanup", [zeroItem, smallItem, largeItem, largeHibernation, largeRelocation]),
            ]);

            var itemsControl = window.FindControl<ItemsControl>("DiskSpaceGroupsItemsControl")
                ?? throw new InvalidOperationException("Missing #DiskSpaceGroupsItemsControl");

            foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                if (Application.Current is { } app)
                    app.RequestedThemeVariant = theme;
                await Layout();

                var cards = itemsControl.GetVisualDescendants()
                    .OfType<Border>()
                    .Where(b => b.Classes.Contains("setting-card") && b.DataContext is DiskSpaceItem)
                    .ToDictionary(b => (DiskSpaceItem)b.DataContext!);

                Require(cards.Count == 5, $"{theme}: expected 5 rendered disk-space cards, got {cards.Count}");

                static (Border Card, Border Badge, TextBlock SizeText) Parts(Dictionary<DiskSpaceItem, Border> map, DiskSpaceItem key)
                {
                    var card = map[key];
                    var badge = card.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("disk-size-badge"));
                    var text = badge.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("disk-size"));
                    return (card, badge, text);
                }

                var zeroParts = Parts(cards, zeroItem);
                var smallParts = Parts(cards, smallItem);
                var largeParts = Parts(cards, largeItem);
                var hibParts = Parts(cards, largeHibernation);
                var relocParts = Parts(cards, largeRelocation);

                foreach (var nonLarge in new[] { zeroParts, smallParts })
                {
                    Require(!nonLarge.Card.Classes.Contains("large-size"), $"{theme}: non-large card should not have large-size class");
                    Require(!nonLarge.Badge.Classes.Contains("large"), $"{theme}: non-large badge should not have large class");
                    Require(!nonLarge.SizeText.Classes.Contains("large"), $"{theme}: non-large size text should not have large class");
                    Require(nonLarge.Badge.BorderThickness == new Thickness(0), $"{theme}: non-large badge should have zero border thickness");
                    Require(Math.Abs(nonLarge.SizeText.FontSize - 15.5) < 0.01, $"{theme}: non-large font size should be 15.5");
                    Require(nonLarge.SizeText.FontWeight == FontWeight.SemiBold, $"{theme}: non-large font weight should be SemiBold");
                }

                var smallCardBg = (smallParts.Card.Background as ISolidColorBrush)?.Color;
                var smallCardBorder = (smallParts.Card.BorderBrush as ISolidColorBrush)?.Color;
                var smallTextFg = (smallParts.SizeText.Foreground as ISolidColorBrush)?.Color;

                foreach (var large in new[] { largeParts, hibParts, relocParts })
                {
                    Require(large.Card.Classes.Contains("large-size"), $"{theme}: large card missing large-size class");
                    Require(large.Badge.Classes.Contains("large"), $"{theme}: large badge missing large class");
                    Require(large.SizeText.Classes.Contains("large"), $"{theme}: large size text missing large class");
                    Require(large.SizeText.FontSize > smallParts.SizeText.FontSize, $"{theme}: large font size ({large.SizeText.FontSize}) must exceed normal ({smallParts.SizeText.FontSize})");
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
            }

            return "PASS large_size: 1 GiB boundary, scanning suppression, post-clean clear, PropertyChanged, and Dark/Light rendered card+badge+typography emphasis across Cleanup/Hibernation/Relocation rows";
        }
        finally
        {
            vm.DiskSpaceGroups.Replace(savedGroups);
            vm.DiskSpaceScannedOnce = savedScannedOnce;
            if (Application.Current is { } app)
                app.RequestedThemeVariant = savedTheme;
            vm.SearchText = savedSearch;
            vm.SelectedTabIndex = savedTab;
            await Layout();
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

    private sealed class SyntheticRelocationItem(long size) : DiskSpaceRelocationItem
    {
        public override string NameKey => "DownloadsRelocationName";
        public override string DescriptionKey => "DownloadsRelocationDescription";
        public override string DefaultLocationText => @"C:\Users\Probe\Downloads";
        public override bool IsAtDefaultLocation => true;
        public override string GetTargetPath(DriveOption drive) => Path.Join(drive.Root, "Downloads");

        protected override Task RefreshCoreAsync(CancellationToken cancellationToken)
        {
            CurrentLocation = DefaultLocationText;
            IsOnSystemDrive = true;
            SizeBytes = size;
            return Task.CompletedTask;
        }

        protected override Task<(bool Succeeded, string? Error)> MoveCoreAsync(DriveOption drive, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        protected override Task<(bool Succeeded, string? Error)> RestoreDefaultCoreAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
