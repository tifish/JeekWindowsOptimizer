namespace JeekWindowsOptimizer.Mcp;

internal static class NewCleanupItemsProbe
{
    internal static async Task<string> RunReservedStorageAsync()
    {
        static void Check(bool value, string name) => DiskSpaceCleanupProbe.Require(value, name);

        // Real machine sample (English): Used exceeds Guarantee on all non-zero reserves => discovered=true, reclaimable=0.
        const string realEnglishSample = """
            Reserve ID:       1
            Flags:            0x00000001
            Space Guarantee:  0x15de8c000       (5598 MB)
            Space Used:       0x449ef3000       (17566 MB)

            Reserve ID:       2
            Flags:            0x000000a0
            Space Guarantee:  0x60000000        (1536 MB)
            Space Used:       0x139df0000       (5021 MB)

            Reserve ID:       3
            Flags:            0x00000001
            Space Guarantee:  0x0               (0 MB)
            Space Used:       0x0               (0 MB)
            """;
        var (realReclaimable, realDiscovered) = ReservedStorageCleanupItem.ParseFsutilOutput(realEnglishSample);
        Check(realDiscovered && realReclaimable == 0, "real sample with Used > Guarantee is discovered with 0 reclaimable");

        // Chinese localized labels with partially unused guarantees:
        // Reserve 1: 0x100000000 (4096 MB) - 0x40000000 (1024 MB) = 0xC0000000 (3072 MB)
        // Reserve 2: 0x60000000 (1536 MB) - 0x20000000 (512 MB) = 0x40000000 (1024 MB)
        // Reserve 3: 0x10000000 - 0x20000000 => 0
        const string chineseSample = """
            保留 ID:          1
            标志:             0x00000001
            空间保证:         0x100000000       (4096 MB)
            已用空间:         0x40000000        (1024 MB)

            保留 ID:          2
            标志:             0x000000a0
            空间保证:         0x60000000        (1536 MB)
            已用空间:         0x20000000        (512 MB)

            保留 ID:          3
            标志:             0x00000001
            空间保证:         0x10000000        (256 MB)
            已用空间:         0x20000000        (512 MB)
            """;
        var (zhReclaimable, zhDiscovered) = ReservedStorageCleanupItem.ParseFsutilOutput(chineseSample);
        var expectedZh = (0x100000000L - 0x40000000L) + (0x60000000L - 0x20000000L);
        Check(zhDiscovered && zhReclaimable == expectedZh, "Chinese localized sample sums max(0, Guarantee - Used)");

        // All zero guarantees => not discovered.
        const string disabledSample = """
            Reserve ID:       1
            Flags:            0x00000001
            Space Guarantee:  0x0               (0 MB)
            Space Used:       0x0               (0 MB)
            """;
        var (offReclaimable, offDiscovered) = ReservedStorageCleanupItem.ParseFsutilOutput(disabledSample);
        Check(!offDiscovered && offReclaimable == 0, "zero guarantee marks Reserved Storage not discovered");

        // Synthetic item scan + clean + error surface.
        var currentOutput = chineseSample;
        var disableCalled = 0;
        var item = new ReservedStorageCleanupItem(
            _ => Task.FromResult(currentOutput),
            _ =>
            {
                disableCalled++;
                currentOutput = disabledSample;
                return Task.FromResult("ok");
            }
        );
        Check(!item.IsChecked && item.RequiresCaution && !string.IsNullOrWhiteSpace(item.CleanupConfirmNote),
            "ReservedStorage defaults unchecked with caution note");
        await item.RefreshAsync();
        Check(item.IsAvailable && item.SizeBytes == expectedZh, "ReservedStorage scan discovers and computes reclaimable");
        var freed = await item.CleanAsync();
        Check(disableCalled == 1 && item.State == DiskSpaceItemState.Done && freed == expectedZh && item.SizeBytes == 0,
            "ReservedStorage clean invokes DISM and verifies remaining 0");

        var failItem = new ReservedStorageCleanupItem(
            _ => Task.FromResult(chineseSample),
            _ => throw new IOException("DISM pending update error 0x800f0984")
        );
        await failItem.RefreshAsync();
        await failItem.CleanAsync();
        Check(failItem.State == DiskSpaceItemState.Failed
            && (failItem.ErrorMessage?.Contains("0x800f0984", StringComparison.Ordinal) ?? false),
            "DISM failure message is surfaced verbatim");

        return "PASS reserved_storage: real sample (0 reclaimable), localized Chinese sample, disabled detection, synthetic clean, DISM error surface";
    }

    internal static async Task<string> RunSearchIndexAsync()
    {
        static void Check(bool value, string name) => DiskSpaceCleanupProbe.Require(value, name);

        var root = Path.Join(Path.GetTempPath(), "JeekSearchIndexProbe-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Join(root, "GatherLogs"));
            File.WriteAllBytes(Path.Join(root, "Windows.db"), new byte[4096]);
            File.WriteAllBytes(Path.Join(root, "GatherLogs", "log1.gthr"), new byte[1024]);

            // 1. Disabled WSearch: auto-checks on first scan, no rebuild confirm note, cleans directory.
            var disabledCleanCalls = 0;
            var disabledItem = new SearchIndexCleanupItem(
                root,
                () => WindowsService.StartMode.Disabled,
                () => false,
                (path, token) =>
                {
                    disabledCleanCalls++;
                    return Task.FromResult(FileSystemCleaner.DeleteDirectoryContents(path, token));
                }
            );
            Check(!disabledItem.IsChecked, "SearchIndex starts unchecked before scan");
            await disabledItem.RefreshAsync();
            Check(disabledItem.SizeBytes == 5120
                && disabledItem.IsChecked
                && !disabledItem.HasExplicitCheckedChoice
                && disabledItem.CleanupConfirmNote is null,
                "Disabled WSearch auto-checks after scan with no rebuild note");

            var freed = await disabledItem.CleanAsync();
            Check(disabledCleanCalls == 1 && freed == 5120 && disabledItem.State == DiskSpaceItemState.Done && disabledItem.SizeBytes == 0,
                "SearchIndex cleans isolated folder cleanly");

            // 2. Running Automatic WSearch: stays unchecked and exposes rebuild confirm note.
            Directory.CreateDirectory(root);
            File.WriteAllBytes(Path.Join(root, "Windows.db"), new byte[2048]);
            var runningItem = new SearchIndexCleanupItem(
                root,
                () => WindowsService.StartMode.Automatic,
                () => true,
                (path, token) => Task.FromResult(FileSystemCleaner.DeleteDirectoryContents(path, token))
            );
            await runningItem.RefreshAsync();
            Check(runningItem.SizeBytes == 2048
                && !runningItem.IsChecked
                && !string.IsNullOrWhiteSpace(runningItem.CleanupConfirmNote),
                "Running Automatic WSearch stays unchecked and provides rebuild confirm note");

            return "PASS search_index: auto-check when disabled, no auto-check + rebuild note when running, isolated clean";
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    internal static async Task<string> RunVirtualDiskCompactAsync()
    {
        static void Check(bool value, string name) => DiskSpaceCleanupProbe.Require(value, name);

        // 1. Discovery filtering: Version 2 only, system drive only, Docker anchor resolved, deduplicated.
        WslDistribution[] distros =
        [
            new("1", "Ubuntu", @"C:\Users\Dev\Ubuntu", Version: 2, "ext4.vhdx"),
            new("2", "LegacyWsl1", @"C:\Users\Dev\Wsl1", Version: 1, "ext4.vhdx"),
            new("3", "DebianOnD", @"D:\WSL\Debian", Version: 2, "ext4.vhdx"),
            new("4", "DuplicateUbuntu", @"C:\Users\Dev\Ubuntu", Version: 2, "ext4.vhdx"),
        ];
        var existingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\Users\Dev\Ubuntu\ext4.vhdx",
            @"C:\Users\Dev\Wsl1\ext4.vhdx",
            @"D:\WSL\Debian\ext4.vhdx",
            @"C:\Users\Dev\DockerData\docker_data.vhdx",
        };
        var discovered = VirtualDiskCompactCleanupItem.DiscoverSystemDriveVhdxs(
            distros,
            dockerAnchor: @"C:\Users\Dev\AppData\Local\Docker\wsl\disk",
            resolveDockerAnchor: _ => @"C:\Users\Dev\DockerData",
            fileExists: existingFiles.Contains,
            isOnSystemDrive: p => p.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase)
        );
        Check(discovered.Count == 2
            && discovered.Contains(@"C:\Users\Dev\Ubuntu\ext4.vhdx", StringComparer.OrdinalIgnoreCase)
            && discovered.Contains(@"C:\Users\Dev\DockerData\docker_data.vhdx", StringComparer.OrdinalIgnoreCase),
            "discovers only system-drive WSL2 + resolved Docker vhdx, deduplicated");

        // Docker relocated to D: should be filtered out.
        var dockerMovedDiscovered = VirtualDiskCompactCleanupItem.DiscoverSystemDriveVhdxs(
            [],
            dockerAnchor: @"C:\Users\Dev\AppData\Local\Docker\wsl\disk",
            resolveDockerAnchor: _ => @"D:\UserProfile\AppData\Local\Docker\wsl\disk",
            fileExists: _ => true,
            isOnSystemDrive: p => p.StartsWith(@"C:\", StringComparison.OrdinalIgnoreCase)
        );
        Check(dockerMovedDiscovered.Count == 0, "relocated Docker vhdx on D: is excluded");

        // 2. Script generation & path validation.
        var compactScript = VirtualDiskCompactCleanupItem.BuildCompactScript(@"C:\Users\Dev\Ubuntu\ext4.vhdx");
        Check(compactScript.Contains("select vdisk file=\"C:\\Users\\Dev\\Ubuntu\\ext4.vhdx\"", StringComparison.Ordinal)
            && compactScript.Contains("attach vdisk readonly", StringComparison.Ordinal)
            && compactScript.Contains("compact vdisk", StringComparison.Ordinal)
            && compactScript.Contains("detach vdisk", StringComparison.Ordinal),
            "compact diskpart script contains expected commands");
        var detachScript = VirtualDiskCompactCleanupItem.BuildDetachScript(@"C:\Users\Dev\Ubuntu\ext4.vhdx");
        Check(detachScript.Contains("select vdisk file=\"C:\\Users\\Dev\\Ubuntu\\ext4.vhdx\"", StringComparison.Ordinal)
            && detachScript.Contains("detach vdisk", StringComparison.Ordinal)
            && !detachScript.Contains("compact vdisk", StringComparison.Ordinal),
            "detach diskpart script only selects and detaches");

        var invalidRejected = false;
        try { _ = VirtualDiskCompactCleanupItem.BuildCompactScript("C:\\bad\"path\\ext4.vhdx"); }
        catch (ArgumentException) { invalidRejected = true; }
        Check(invalidRejected, "quote in vhdx path rejected before diskpart script generation");

        // 3. Synthetic cleanup workflow: partial failure triggers finally detach and continues to next vhdx.
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\Fake\a.vhdx"] = 10_000,
            [@"C:\Fake\b.vhdx"] = 20_000,
        };
        var scriptsRun = new List<string>();
        var dockerGuardCalled = 0;
        var wslShutdownCalled = 0;
        var item = new VirtualDiskCompactCleanupItem(
            () => [@"C:\Fake\a.vhdx", @"C:\Fake\b.vhdx"],
            () => dockerGuardCalled++,
            _ => { wslShutdownCalled++; return Task.CompletedTask; },
            (script, _) =>
            {
                scriptsRun.Add(script);
                if (script.Contains("a.vhdx", StringComparison.Ordinal) && script.Contains("compact vdisk", StringComparison.Ordinal))
                    throw new IOException("Simulated diskpart compact failure");
                if (script.Contains("b.vhdx", StringComparison.Ordinal) && script.Contains("compact vdisk", StringComparison.Ordinal))
                    sizes[@"C:\Fake\b.vhdx"] = 12_000;
                return Task.CompletedTask;
            },
            p => sizes[p]
        );
        Check(!item.IsChecked && item.RequiresCaution && item.IsSlow && item.IsReclaimableUpperBound
            && !string.IsNullOrWhiteSpace(item.CleanupConfirmNote),
            "VirtualDiskCompact item metadata matches contract");

        await item.RefreshAsync();
        Check(item.IsAvailable && item.SizeBytes == 30_000, "scan sums discovered vhdx sizes");
        var freed = await item.CleanAsync();
        Check(dockerGuardCalled == 1 && wslShutdownCalled == 1
            && item.State == DiskSpaceItemState.Failed
            && freed == 8_000 && item.SizeBytes == 22_000
            && scriptsRun.Count == 3
            && scriptsRun[1].Contains("a.vhdx", StringComparison.Ordinal)
            && scriptsRun[1].Contains("detach vdisk", StringComparison.Ordinal)
            && !scriptsRun[1].Contains("compact vdisk", StringComparison.Ordinal),
            "failed compact triggers finally detach, continues to next vhdx, and measures freed delta");

        return "PASS virtual_disk_compact: WSL2/Docker discovery, system-drive filtering, script generation, failure detach + continue";
    }

    internal static async Task<string> RunDockerBuildCacheAsync()
    {
        static void Check(bool value, string name) => DiskSpaceCleanupProbe.Require(value, name);

        const string sampleDfJson = """
            {
              "BuildCache": [
                { "ID": "c1", "InUse": false, "Size": 104857600 },
                { "ID": "c2", "InUse": true,  "Size": 524288000 },
                { "ID": "c3", "InUse": false, "Size": 209715200 }
              ]
            }
            """;
        var parsed = DockerBuildCacheCleanupItem.ParseBuildCacheReclaimableBytes(sampleDfJson);
        Check(parsed == 314572800, "ParseBuildCacheReclaimableBytes sums only InUse=false entries");
        Check(DockerBuildCacheCleanupItem.ParseBuildCacheReclaimableBytes("{}") == 0, "empty JSON object yields 0");
        Check(DockerBuildCacheCleanupItem.ParseBuildCacheReclaimableBytes("""{"BuildCache":null}""") == 0, "null BuildCache yields 0");

        // Undiscovered when pipe unavailable.
        var unavailable = new DockerBuildCacheCleanupItem(
            _ => Task.FromResult<string?>(null),
            _ => Task.CompletedTask
        );
        await unavailable.RefreshAsync();
        Check(!unavailable.IsAvailable && unavailable.SizeBytes == 0, "unavailable pipe stays hidden");

        // Synthetic scan + prune flow.
        var pruned = false;
        var item = new DockerBuildCacheCleanupItem(
            _ => Task.FromResult<string?>(pruned ? """{"BuildCache":[]}""" : sampleDfJson),
            _ => { pruned = true; return Task.CompletedTask; }
        );
        Check(!item.IsChecked && item.GroupNameKey == DeveloperCacheCleanupItem.DeveloperGroup,
            "DockerBuildCache defaults unchecked in developer group");
        await item.RefreshAsync();
        Check(item.IsAvailable && item.SizeBytes == 314572800, "synthetic scan discovers and parses build cache size");
        var freed = await item.CleanAsync();
        Check(pruned && freed == 314572800 && item.State == DiskSpaceItemState.Done && item.SizeBytes == 0,
            "synthetic prune frees unused build cache");

        return "PASS docker_build_cache: JSON parsing (InUse filter), unavailable pipe hidden, synthetic scan & prune";
    }
}
