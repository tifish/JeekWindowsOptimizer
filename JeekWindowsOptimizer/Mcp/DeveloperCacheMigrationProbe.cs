using System.Diagnostics;
using System.Xml.Linq;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>
///     Isolated end-to-end verification for developer cache relocation:
///     dynamic discovery, native env-var move/re-move/restore, read-only Go module cache files,
///     Hugging Face internal symlink preservation & external symlink rejection, Maven settings.xml
///     namespace/credential preservation, busy-process guard, target-exists guard, cancellation
///     rollback, and registration/localization checks. Runs strictly in a temporary directory with
///     an in-memory environment store.
/// </summary>
internal static class DeveloperCacheMigrationProbe
{
    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class FakeEnvironmentStore : IEnvironmentStore
    {
        public Dictionary<string, string> User { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Machine { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? GetUser(string name) => User.GetValueOrDefault(name);

        public string? GetEffective(string name) =>
            User.GetValueOrDefault(name) ?? Machine.GetValueOrDefault(name);

        public void SetUser(string name, string? value)
        {
            if (value is null)
                User.Remove(name);
            else
                User[name] = value;
        }
    }

    internal static async Task<string> RunAsync()
    {
        var root = Path.Join(Path.GetTempPath(), "JeekDevRelocProbe-" + Guid.NewGuid().ToString("N"));
        var user = Path.Join(root, "user");
        var local = Path.Join(root, "local");
        var roaming = Path.Join(root, "roaming");
        var shared = Path.Join(root, "shared");
        var outside = Path.Join(root, "outside");
        var driveD = Path.Join(root, "driveD");
        var driveE = Path.Join(root, "driveE");
        foreach (var dir in new[] { user, local, roaming, shared, outside, driveD, driveE })
            Directory.CreateDirectory(dir);

        var env = new FakeEnvironmentStore();
        var busyKind = (string?)null;
        var storage = new DeveloperCacheRelocationStorage(
            user,
            local,
            roaming,
            shared,
            env,
            kind => string.Equals(kind, busyKind, StringComparison.Ordinal)
        );

        static void Check(bool condition, string name) => DiskSpaceCleanupProbe.Require(condition, name);

        static string Write(string path, int bytes = 128, bool readOnly = false)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var data = new byte[bytes];
            for (var i = 0; i < data.Length; i++)
                data[i] = (byte)((i * 31 + 7) & 0xFF);
            File.WriteAllBytes(path, data);
            if (readOnly)
                File.SetAttributes(path, FileAttributes.ReadOnly);
            return path;
        }

        try
        {
            // 1. Dynamic discovery: empty machine discovers 0 items.
            Check(storage.DiscoverItems().Count == 0, "empty machine discovers no developer relocation items");

            // Disabled overrides (GOCACHE=off, PLAYWRIGHT_BROWSERS_PATH=0) stay hidden even if default dirs exist.
            Write(Path.Join(local, "go-build", "00", "entry"), 64);
            Write(Path.Join(local, "ms-playwright", "chromium", "chrome.exe"), 64);
            env.User["GOCACHE"] = "off";
            env.User["PLAYWRIGHT_BROWSERS_PATH"] = "0";
            Check(!storage.ShouldDiscover("GoBuild"), "GOCACHE=off is skipped by discovery");
            Check(!storage.ShouldDiscover("Playwright"), "PLAYWRIGHT_BROWSERS_PATH=0 is skipped by discovery");
            env.User.Remove("GOCACHE");
            env.User.Remove("PLAYWRIGHT_BROWSERS_PATH");
            Check(storage.ShouldDiscover("GoBuild") && storage.ShouldDiscover("Playwright"),
                "clearing disabled flags restores discovery");

            // Explicit env var discovers the item even before its directory exists.
            env.User["PUB_CACHE"] = Path.Join(driveD, "UserProfile", "AppData", "Local", "Pub", "Cache");
            Check(storage.ShouldDiscover("Pub"), "configured env var discovered even before dir creation");
            var pubItem = new DeveloperCacheRelocationItem("Pub", storage);
            await pubItem.RefreshAsync();
            Check(!pubItem.IsAtDefaultLocation && pubItem.SizeBytes == 0, "configured non-default item reports not at default");
            env.User.Remove("PUB_CACHE");

            // 2. NuGet roundtrip: move -> re-move to second drive -> restore default.
            var nugetDefault = storage.GetDefaultLocation("NuGet");
            var nugetPkg = Write(Path.Join(nugetDefault, "demo.pkg", "1.0.0", "demo.nupkg"), 4096);
            var nugetItem = new DeveloperCacheRelocationItem("NuGet", storage);
            await nugetItem.RefreshAsync();
            Check(nugetItem.IsAtDefaultLocation && nugetItem.SizeBytes == 4096 && !nugetItem.IsChecked,
                "NuGet initial scan, default state, and unchecked default");
            Check(nugetItem.GroupNameKey == DeveloperCacheRelocationItem.DeveloperRelocationGroup,
                "NuGet uses dedicated developer relocation group");
            var driveOptionD = new DriveOption(@"D:\", 1_000_000_000, true);
            Check(nugetItem.GetTargetPath(driveOptionD)
                .Equals(@"D:\UserProfile\.nuget\packages", StringComparison.OrdinalIgnoreCase),
                "NuGet target path maps %USERPROFILE% to D:\\UserProfile\\.nuget\\packages");

            // Verify unified MapPathToDrive across all relocation types and edge cases.
            Check(DiskSpaceRelocationItem.MapPathToDrive(@"D:\UserProfile\.nuget\packages", @"E:\", user)
                .Equals(@"E:\UserProfile\.nuget\packages", StringComparison.OrdinalIgnoreCase),
                "re-relocating UserProfile path replaces drive without doubling UserProfile");
            Check(DiskSpaceRelocationItem.MapPathToDrive(@"C:\CustomCache\NuGet", @"D:\", user)
                .Equals(@"D:\CustomCache\NuGet", StringComparison.OrdinalIgnoreCase),
                "path outside UserProfile preserves relative path with only drive replaced");
            var docsItem = new UserFolderRelocationItem(KnownFolders.Documents, "Documents", "DocumentsRelocationName", "DocumentsRelocationDescription");
            Check(docsItem.GroupNameKey == DiskSpaceRelocationItem.UserFolderRelocationGroup,
                "UserFolderRelocationItem uses user folder relocation group");
            Check(docsItem.GetTargetPath(driveOptionD)
                .Equals(@"D:\UserProfile\Documents", StringComparison.OrdinalIgnoreCase),
                "UserFolderRelocationItem maps to D:\\UserProfile\\Documents");
            var pagingItem = new PagingFileRelocationItem();
            Check(pagingItem.GroupNameKey == DiskSpaceRelocationItem.SystemRelocationGroup,
                "PagingFileRelocationItem uses system relocation group");
            var dockerItem = new DockerRelocationItem();
            Check(dockerItem.GroupNameKey == DiskSpaceRelocationItem.DeveloperRelocationGroup,
                "DockerRelocationItem uses developer relocation group");
            Check(dockerItem.GetTargetPath(driveOptionD)
                .Equals(@"D:\UserProfile\AppData\Local\Docker\wsl\disk", StringComparison.OrdinalIgnoreCase),
                "DockerRelocationItem maps to D:\\UserProfile\\AppData\\Local\\Docker\\wsl\\disk");
            var realProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var sampleWsl = new WslRelocationItem(new WslDistribution(
                "{11111111-1111-1111-1111-111111111111}",
                "Ubuntu",
                Path.Join(realProfile, "AppData", "Local", "Packages", "Ubuntu", "LocalState"),
                2,
                "ext4.vhdx"
            ));
            Check(sampleWsl.GroupNameKey == DiskSpaceRelocationItem.DeveloperRelocationGroup,
                "WslRelocationItem uses developer relocation group");
            Check(sampleWsl.GetTargetPath(driveOptionD)
                .Equals(@"D:\UserProfile\AppData\Local\Packages\Ubuntu\LocalState", StringComparison.OrdinalIgnoreCase),
                "WslRelocationItem maps to D:\\UserProfile\\AppData\\Local\\Packages\\Ubuntu\\LocalState");

            var nugetTargetD = Path.Join(driveD, "UserProfile", ".nuget", "packages");
            var nugetTargetE = Path.Join(driveE, "UserProfile", ".nuget", "packages");
            var progressUpdates = 0;
            var progress = new Progress<DeveloperCacheRelocationStorage.ProgressUpdate>(_ => Interlocked.Increment(ref progressUpdates));

            // Busy process guard blocks move without touching disk or env.
            busyKind = "NuGet";
            var busyThrew = false;
            try { await storage.MoveAsync("NuGet", nugetDefault, nugetTargetD, isRestore: false, progress, CancellationToken.None); }
            catch (IOException) { busyThrew = true; }
            Check(busyThrew && File.Exists(nugetPkg) && env.GetUser("NUGET_PACKAGES") is null && !Directory.Exists(nugetTargetD),
                "busy process guard aborts move cleanly");
            busyKind = null;

            // Real move to driveD (sets env var + creates compat junction at default path).
            var nugetMoveD = await storage.MoveAsync("NuGet", nugetDefault, nugetTargetD, isRestore: false, progress, CancellationToken.None);
            Check(env.GetUser("NUGET_PACKAGES") == nugetTargetD, "NUGET_PACKAGES set to driveD target");
            Check(nugetMoveD.CompatJunctionActive
                && DirectoryJunction.Exists(nugetDefault)
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(nugetDefault, nugetTargetD)
                && storage.IsExactCompatJunction("NuGet", nugetDefault, nugetTargetD),
                "NuGet move creates compatibility junction at default path pointing to driveD");
            Check(File.Exists(Path.Join(nugetTargetD, "demo.pkg", "1.0.0", "demo.nupkg")) && File.Exists(nugetPkg),
                "NuGet files moved to driveD and remain transparently accessible via compat junction");
            await nugetItem.RefreshAsync();
            Check(!nugetItem.IsAtDefaultLocation && nugetItem.CurrentLocation == nugetTargetD && nugetItem.SizeBytes == 4096,
                "NuGet refresh reflects moved location");

            // Re-move from driveD to driveE: compat junction atomically repoints to driveE.
            var nugetMoveE = await storage.MoveAsync("NuGet", nugetTargetD, nugetTargetE, isRestore: false, progress, CancellationToken.None);
            Check(env.GetUser("NUGET_PACKAGES") == nugetTargetE && !Directory.Exists(nugetTargetD)
                && File.Exists(Path.Join(nugetTargetE, "demo.pkg", "1.0.0", "demo.nupkg"))
                && nugetMoveE.CompatJunctionActive
                && DirectoryJunction.Exists(nugetDefault)
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(nugetDefault, nugetTargetE),
                "NuGet re-move between data locations succeeds and repoints compat junction to driveE");

            // Non-empty target protection: refuse to overwrite existing target.
            var occupiedTarget = Path.Join(driveD, "UserProfile", "NuGetOccupied");
            var occupiedFile = Write(Path.Join(occupiedTarget, "existing.txt"), 50);
            var targetExistsThrew = false;
            try { await storage.MoveAsync("NuGet", nugetTargetE, occupiedTarget, isRestore: false, null, CancellationToken.None); }
            catch (IOException) { targetExistsThrew = true; }
            Check(targetExistsThrew && File.Exists(occupiedFile) && env.GetUser("NUGET_PACKAGES") == nugetTargetE
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(nugetDefault, nugetTargetE),
                "non-empty target is rejected without overwriting or disturbing compat junction");

            // Pre-switch failure during restore over compat junction must roll back cleanly without damaging junction or source.
            var restoreRollbackThrew = false;
            try
            {
                await storage.MoveAsync("NuGet", nugetTargetE, nugetDefault, isRestore: true, null, CancellationToken.None,
                    beforeConfigSwitch: () => throw new IOException("Simulated restore switch failure"));
            }
            catch (IOException) { restoreRollbackThrew = true; }
            var leftoverRestoreStaging = Directory.EnumerateDirectories(Path.GetDirectoryName(nugetDefault)!, "packages.jeek-restore-*").Any();
            Check(restoreRollbackThrew
                && env.GetUser("NUGET_PACKAGES") == nugetTargetE
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(nugetDefault, nugetTargetE)
                && File.Exists(Path.Join(nugetTargetE, "demo.pkg", "1.0.0", "demo.nupkg"))
                && !leftoverRestoreStaging,
                "restore pre-switch failure rolls back staging dir and keeps compat junction + source intact");

            // Restore NuGet back to default over existing compat junction.
            await storage.MoveAsync("NuGet", nugetTargetE, nugetDefault, isRestore: true, null, CancellationToken.None);
            Check(env.GetUser("NUGET_PACKAGES") is null
                && !DirectoryJunction.Exists(nugetDefault)
                && FileSystemCleaner.IsPlainDirectoryPath(nugetDefault)
                && File.Exists(nugetPkg)
                && !Directory.Exists(nugetTargetE),
                "NuGet restore replaces compat junction with real directory and clears NUGET_PACKAGES");
            await nugetItem.RefreshAsync();
            Check(nugetItem.IsAtDefaultLocation && nugetItem.SizeBytes == 4096, "NuGet back at default location");

            // Legacy upgrade path: secondary move when default path was absent creates compat junction;
            // unrelated real directory at default path is never clobbered.
            await storage.MoveAsync("NuGet", nugetDefault, nugetTargetD, isRestore: false, null, CancellationToken.None);
            DirectoryJunction.Delete(nugetDefault); // simulate older migration without compat junction
            var legacyUpgradeMove = await storage.MoveAsync("NuGet", nugetTargetD, nugetTargetE, isRestore: false, null, CancellationToken.None);
            Check(legacyUpgradeMove.CompatJunctionActive
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(nugetDefault, nugetTargetE),
                "secondary move creates compat junction when default path was previously vacant");
            DirectoryJunction.Delete(nugetDefault);
            var unrelatedDefaultFile = Write(Path.Join(nugetDefault, "keep-me.txt"), 16);
            var nonClobberMove = await storage.MoveAsync("NuGet", nugetTargetE, nugetTargetD, isRestore: false, null, CancellationToken.None);
            Check(!nonClobberMove.CompatJunctionActive
                && !DirectoryJunction.Exists(nugetDefault)
                && File.Exists(unrelatedDefaultFile)
                && env.GetUser("NUGET_PACKAGES") == nugetTargetD,
                "secondary move never clobbers an unrelated real directory at default path");
            Directory.Delete(nugetDefault, recursive: true);
            await storage.MoveAsync("NuGet", nugetTargetD, nugetDefault, isRestore: true, null, CancellationToken.None);
            Check(env.GetUser("NUGET_PACKAGES") is null && File.Exists(nugetPkg) && !Directory.Exists(nugetTargetD),
                "NuGet restore succeeds even when compat junction was absent");

            // 3. GoMod read-only files copy & delete cleanly with compat junction.
            var goModDefault = storage.GetDefaultLocation("GoMod");
            var roFile = Write(Path.Join(goModDefault, "github.com", "demo@v1.0.0", "go.mod"), 300, readOnly: true);
            var goModTarget = Path.Join(driveD, "UserProfile", "go", "pkg", "mod");
            await storage.MoveAsync("GoMod", goModDefault, goModTarget, isRestore: false, null, CancellationToken.None);
            var movedRo = Path.Join(goModTarget, "github.com", "demo@v1.0.0", "go.mod");
            Check(env.GetUser("GOMODCACHE") == goModTarget && File.Exists(movedRo)
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(goModDefault, goModTarget),
                "GoMod read-only files move, backup cleans up, and compat junction points to target");
            await storage.MoveAsync("GoMod", goModTarget, goModDefault, isRestore: true, null, CancellationToken.None);
            Check(env.GetUser("GOMODCACHE") is null && File.Exists(roFile)
                && !DirectoryJunction.Exists(goModDefault) && !Directory.Exists(goModTarget),
                "GoMod read-only restore removes compat junction and restores files");

            // 4. HuggingFace internal relative symlink preservation + external symlink rejection.
            var hfDefault = storage.GetDefaultLocation("HuggingFace");
            var hfToken = Write(Path.Join(hfDefault, "token"), 32);
            var hfBlob = Write(Path.Join(hfDefault, "hub", "models--demo", "blobs", "sha256abc"), 512);
            var hfSnapDir = Path.Join(hfDefault, "hub", "models--demo", "snapshots", "rev1");
            Directory.CreateDirectory(hfSnapDir);
            var hfLink = Path.Join(hfSnapDir, "model.bin");
            File.CreateSymbolicLink(hfLink, Path.Join("..", "..", "blobs", "sha256abc"));

            var hfTarget = Path.Join(driveD, "UserProfile", ".cache", "huggingface");
            await storage.MoveAsync("HuggingFace", hfDefault, hfTarget, isRestore: false, null, CancellationToken.None);
            var movedToken = Path.Join(hfTarget, "token");
            var movedBlob = Path.Join(hfTarget, "hub", "models--demo", "blobs", "sha256abc");
            var movedLink = Path.Join(hfTarget, "hub", "models--demo", "snapshots", "rev1", "model.bin");
            var movedLinkInfo = new FileInfo(movedLink);
            Check(env.GetUser("HF_HOME") == hfTarget && File.Exists(movedToken) && File.Exists(movedBlob)
                && movedLinkInfo.Exists && (movedLinkInfo.Attributes & FileAttributes.ReparsePoint) != 0
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(hfDefault, hfTarget),
                "HuggingFace preserves token and internal relative symlink and creates compat junction");
            var resolvedMovedLink = movedLinkInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
            Check(resolvedMovedLink is not null && DeveloperCacheRelocationStorage.PathsEqual(resolvedMovedLink, movedBlob),
                "HuggingFace moved symlink resolves to relocated blob");

            // External symlink pointing outside cache root must be rejected without touching outside target or compat junction.
            var outsideKeep = Write(Path.Join(outside, "secret.txt"), 100);
            var badLink = Path.Join(hfTarget, "escape.txt");
            File.CreateSymbolicLink(badLink, outsideKeep);
            var badLinkThrew = false;
            try { await storage.MoveAsync("HuggingFace", hfTarget, hfDefault, isRestore: true, null, CancellationToken.None); }
            catch (IOException) { badLinkThrew = true; }
            Check(badLinkThrew && File.Exists(outsideKeep) && env.GetUser("HF_HOME") == hfTarget
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(hfDefault, hfTarget),
                "external symlink rejected without touching outside target or compat junction");
            File.Delete(badLink);

            // Clean restore of HuggingFace.
            await storage.MoveAsync("HuggingFace", hfTarget, hfDefault, isRestore: true, null, CancellationToken.None);
            Check(env.GetUser("HF_HOME") is null && File.Exists(hfToken) && File.Exists(hfBlob) && File.Exists(hfLink)
                && !DirectoryJunction.Exists(hfDefault) && !Directory.Exists(hfTarget),
                "HuggingFace restore preserves internal symlinks, removes compat junction, and clears HF_HOME");

            // 5. Maven settings.xml: preserve namespace, mirrors, and server credentials on move & restore.
            var mavenDefault = storage.GetDefaultLocation("Maven");
            var mavenJar = Write(Path.Join(mavenDefault, "com", "example", "demo.jar"), 256);
            var mavenSettings = Path.Join(user, ".m2", "settings.xml");
            Directory.CreateDirectory(Path.GetDirectoryName(mavenSettings)!);
            File.WriteAllText(mavenSettings, """
                <?xml version="1.0" encoding="utf-8"?>
                <settings xmlns="http://maven.apache.org/SETTINGS/1.0.0">
                  <servers>
                    <server><id>private</id><username>user</username></server>
                  </servers>
                  <mirrors>
                    <mirror><id>m1</id><url>https://mirror.example</url></mirror>
                  </mirrors>
                </settings>
                """);
            var mavenTarget = Path.Join(driveD, "UserProfile", ".m2", "repository");
            await storage.MoveAsync("Maven", mavenDefault, mavenTarget, isRestore: false, null, CancellationToken.None);
            Check(storage.ReadMavenLocalRepository() == mavenTarget
                && File.Exists(Path.Join(mavenTarget, "com", "example", "demo.jar"))
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(mavenDefault, mavenTarget),
                "Maven moves repository, writes localRepository, and creates compat junction");
            var movedXml = XDocument.Load(mavenSettings);
            Check(movedXml.Root!.Name.NamespaceName == "http://maven.apache.org/SETTINGS/1.0.0"
                && movedXml.Descendants().Any(e => e.Name.LocalName == "server")
                && movedXml.Descendants().Any(e => e.Name.LocalName == "mirror"),
                "Maven preserves namespace, servers, and mirrors on move");

            await storage.MoveAsync("Maven", mavenTarget, mavenDefault, isRestore: true, null, CancellationToken.None);
            Check(storage.ReadMavenLocalRepository() is null && File.Exists(mavenJar)
                && !DirectoryJunction.Exists(mavenDefault) && !Directory.Exists(mavenTarget),
                "Maven restore removes localRepository, removes compat junction, and moves jar back");
            var restoredXml = XDocument.Load(mavenSettings);
            Check(restoredXml.Descendants().Any(e => e.Name.LocalName == "server")
                && restoredXml.Descendants().Any(e => e.Name.LocalName == "mirror"),
                "Maven preserves servers and mirrors on restore");

            // 6. Cancellation / pre-switch failure rollback leaves source & env untouched.
            var uvDefault = storage.GetDefaultLocation("Uv");
            var uvFile = Write(Path.Join(uvDefault, "wheel.whl"), 1024);
            var uvTarget = Path.Join(driveD, "UserProfile", "AppData", "Local", "uv", "cache");
            var rollbackThrew = false;
            try
            {
                await storage.MoveAsync("Uv", uvDefault, uvTarget, isRestore: false, null, CancellationToken.None,
                    beforeConfigSwitch: () => throw new IOException("Simulated switch failure"));
            }
            catch (IOException) { rollbackThrew = true; }
            Check(rollbackThrew && env.GetUser("UV_CACHE_DIR") is null
                && !DirectoryJunction.Exists(uvDefault) && File.Exists(uvFile) && !Directory.Exists(uvTarget),
                "failure before config switch rolls back newly created target and preserves plain source");

            // 7. Game Engines group: independent UnrealEngineDdc & UnrealEngineZen discovery,
            //    scan, move, re-move, restore, Zen\Install protection, and non-interference.
            var zenInstallExe = Write(Path.Join(local, "UnrealEngine", "Common", "Zen", "Install", "zenserver.exe"), 256);
            var ueDdcDefault = storage.GetDefaultLocation("UnrealEngineDdc");
            var ueZenDefault = storage.GetDefaultLocation("UnrealEngineZen");
            Check(!storage.ShouldDiscover("UnrealEngineDdc") && !storage.ShouldDiscover("UnrealEngineZen"),
                "UE DDC and Zen stay hidden when neither directory nor env var exists");

            // Creating only DerivedDataCache discovers ONLY UnrealEngineDdc.
            var ueDdcFile = Write(Path.Join(ueDdcDefault, "0", "0", "shader.bin"), 2048);
            Check(storage.ShouldDiscover("UnrealEngineDdc") && !storage.ShouldDiscover("UnrealEngineZen"),
                "creating only DerivedDataCache discovers UE DDC independently of UE Zen");

            // Creating Zen\Data independently discovers UnrealEngineZen as well.
            var ueZenFile = Write(Path.Join(ueZenDefault, "cas", "chunk.dat"), 3072);
            Check(storage.ShouldDiscover("UnrealEngineDdc") && storage.ShouldDiscover("UnrealEngineZen"),
                "UE DDC and UE Zen are both discovered independently");

            var ueDdcItem = new DeveloperCacheRelocationItem("UnrealEngineDdc", storage);
            var ueZenItem = new DeveloperCacheRelocationItem("UnrealEngineZen", storage);
            await ueDdcItem.RefreshAsync();
            await ueZenItem.RefreshAsync();
            Check(ueDdcItem.GroupNameKey == DiskSpaceRelocationItem.GameEngineRelocationGroup
                && ueZenItem.GroupNameKey == DiskSpaceRelocationItem.GameEngineRelocationGroup,
                "both UE DDC and UE Zen belong to DiskSpaceGameEngineRelocation group");
            Check(ueDdcItem.SizeBytes == 2048 && ueDdcItem.IsAtDefaultLocation
                && ueZenItem.SizeBytes == 3072 && ueZenItem.IsAtDefaultLocation,
                "UE DDC and UE Zen measure independent sizes at default locations");
            var realisticStorage = new DeveloperCacheRelocationStorage(
                user,
                Path.Join(user, "AppData", "Local"),
                Path.Join(user, "AppData", "Roaming"),
                shared,
                env,
                _ => false
            );
            Check(new DeveloperCacheRelocationItem("UnrealEngineDdc", realisticStorage).GetTargetPath(driveOptionD)
                .Equals(@"D:\UserProfile\AppData\Local\UnrealEngine\Common\DerivedDataCache", StringComparison.OrdinalIgnoreCase),
                "UE DDC target path maps to D:\\UserProfile\\AppData\\Local\\UnrealEngine\\Common\\DerivedDataCache");
            Check(new DeveloperCacheRelocationItem("UnrealEngineZen", realisticStorage).GetTargetPath(driveOptionD)
                .Equals(@"D:\UserProfile\AppData\Local\UnrealEngine\Common\Zen\Data", StringComparison.OrdinalIgnoreCase),
                "UE Zen target path maps to D:\\UserProfile\\AppData\\Local\\UnrealEngine\\Common\\Zen\\Data");

            // Move UE DDC to D -> E -> restore default; verify compat junction, UE Zen, and Zen\Install stay intact.
            var ueDdcTargetD = Path.Join(driveD, "UserProfile", "AppData", "Local", "UnrealEngine", "Common", "DerivedDataCache");
            var ueDdcTargetE = Path.Join(driveE, "UserProfile", "AppData", "Local", "UnrealEngine", "Common", "DerivedDataCache");
            await storage.MoveAsync("UnrealEngineDdc", ueDdcDefault, ueDdcTargetD, isRestore: false, null, CancellationToken.None);
            Check(env.GetUser("UE-LocalDataCachePath") == ueDdcTargetD
                && env.GetUser("UE-ZenDataPath") is null
                && File.Exists(Path.Join(ueDdcTargetD, "0", "0", "shader.bin"))
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(ueDdcDefault, ueDdcTargetD)
                && File.Exists(ueDdcFile)
                && File.Exists(ueZenFile)
                && File.Exists(zenInstallExe),
                "moving UE DDC updates only UE-LocalDataCachePath, creates compat junction, and leaves UE Zen and Zen\\Install untouched");
            await storage.MoveAsync("UnrealEngineDdc", ueDdcTargetD, ueDdcTargetE, isRestore: false, null, CancellationToken.None);
            Check(env.GetUser("UE-LocalDataCachePath") == ueDdcTargetE
                && File.Exists(Path.Join(ueDdcTargetE, "0", "0", "shader.bin"))
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(ueDdcDefault, ueDdcTargetE)
                && !Directory.Exists(ueDdcTargetD),
                "re-moving UE DDC across drives repoints compat junction");
            await storage.MoveAsync("UnrealEngineDdc", ueDdcTargetE, ueDdcDefault, isRestore: true, null, CancellationToken.None);
            Check(env.GetUser("UE-LocalDataCachePath") is null
                && !DirectoryJunction.Exists(ueDdcDefault)
                && File.Exists(ueDdcFile)
                && !Directory.Exists(ueDdcTargetE),
                "restoring UE DDC clears UE-LocalDataCachePath, removes compat junction, and restores default files");

            // Move UE Zen to D -> E -> restore default; verify compat junction, UE DDC, and Zen\Install stay untouched.
            var ueZenTargetD = Path.Join(driveD, "UserProfile", "AppData", "Local", "UnrealEngine", "Common", "Zen", "Data");
            var ueZenTargetE = Path.Join(driveE, "UserProfile", "AppData", "Local", "UnrealEngine", "Common", "Zen", "Data");
            await storage.MoveAsync("UnrealEngineZen", ueZenDefault, ueZenTargetD, isRestore: false, null, CancellationToken.None);
            Check(env.GetUser("UE-ZenDataPath") == ueZenTargetD
                && env.GetUser("UE-LocalDataCachePath") is null
                && File.Exists(Path.Join(ueZenTargetD, "cas", "chunk.dat"))
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(ueZenDefault, ueZenTargetD)
                && File.Exists(ueZenFile)
                && File.Exists(ueDdcFile)
                && File.Exists(zenInstallExe),
                "moving UE Zen updates only UE-ZenDataPath, creates compat junction, and preserves UE DDC and Zen\\Install");
            await storage.MoveAsync("UnrealEngineZen", ueZenTargetD, ueZenTargetE, isRestore: false, null, CancellationToken.None);
            Check(env.GetUser("UE-ZenDataPath") == ueZenTargetE
                && File.Exists(Path.Join(ueZenTargetE, "cas", "chunk.dat"))
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(ueZenDefault, ueZenTargetE)
                && !Directory.Exists(ueZenTargetD),
                "re-moving UE Zen across drives repoints compat junction");
            await storage.MoveAsync("UnrealEngineZen", ueZenTargetE, ueZenDefault, isRestore: true, null, CancellationToken.None);
            Check(env.GetUser("UE-ZenDataPath") is null
                && !DirectoryJunction.Exists(ueZenDefault)
                && File.Exists(ueZenFile)
                && !Directory.Exists(ueZenTargetE)
                && File.Exists(zenInstallExe),
                "restoring UE Zen clears UE-ZenDataPath, removes compat junction, and keeps Zen\\Install intact");

            // Safety guard: rejecting overrides pointing to UnrealEngine or UnrealEngine\Common\Zen (protects Zen\Install).
            var rejectedZenRoot = false;
            try { storage.ValidateLocation(Path.Join(local, "UnrealEngine", "Common", "Zen")); }
            catch (IOException) { rejectedZenRoot = true; }
            var rejectedUeRoot = false;
            try { storage.ValidateLocation(Path.Join(local, "UnrealEngine")); }
            catch (IOException) { rejectedUeRoot = true; }
            Check(rejectedZenRoot && rejectedUeRoot,
                "ValidateLocation rejects UnrealEngine and UnrealEngine\\Common\\Zen roots to protect Zen\\Install");

            // Busy-process guard: EpicGamesLauncher + zenserver specs and exact process-name error formatting.
            Check(DeveloperCacheRelocationStorage.GetSpec("UnrealEngineDdc").BusyProcesses.Contains("EpicGamesLauncher", StringComparer.OrdinalIgnoreCase)
                && DeveloperCacheRelocationStorage.GetSpec("UnrealEngineZen").BusyProcesses.Contains("EpicGamesLauncher", StringComparer.OrdinalIgnoreCase)
                && DeveloperCacheRelocationStorage.GetSpec("UnrealEngineZen").BusyProcesses.Contains("zenserver", StringComparer.OrdinalIgnoreCase),
                "UE DDC and UE Zen guard EpicGamesLauncher and UE Zen guards zenserver");
            var namedBusyStorage = new DeveloperCacheRelocationStorage(
                user, local, roaming, shared, env,
                kind => kind == "UnrealEngineZen" ? (IReadOnlyList<string>)["EpicGamesLauncher", "zenserver"] : []);
            string? namedBusyError = null;
            try { namedBusyStorage.ValidateMove("UnrealEngineZen", ueZenDefault, ueZenTargetD, isRestore: false, 3072); }
            catch (IOException ex) { namedBusyError = ex.Message; }
            Check(namedBusyError is not null
                && namedBusyError.Contains("EpicGamesLauncher", StringComparison.Ordinal)
                && namedBusyError.Contains("zenserver", StringComparison.Ordinal),
                "busy-process error names the exact blocking processes");
            busyKind = "UnrealEngineZen";
            var zenBusyRejected = false;
            try { storage.ValidateMove("UnrealEngineZen", ueZenDefault, ueZenTargetD, isRestore: false, 3072); }
            catch (IOException) { zenBusyRejected = true; }
            storage.ValidateMove("UnrealEngineDdc", ueDdcDefault, ueDdcTargetD, isRestore: false, 2048);
            busyKind = null;
            Check(zenBusyRejected, "busy guard on UE Zen blocks UE Zen without blocking UE DDC");

            // 7b. Unified post-relocation completion notice builder (single, batch, mixed, Maven-only, restore, partial failure).
            var ueBatchNotice = MainViewModel.BuildPostRelocationNotice(
                [
                    new MainViewModel.CompletedDeveloperRelocation("UnrealEngineDdc", "UE DDC", DiskSpaceRelocationItem.GameEngineRelocationGroup, "UE-LocalDataCachePath", ueDdcTargetD, IsRestore: false, CompatJunctionCreated: true),
                    new MainViewModel.CompletedDeveloperRelocation("UnrealEngineZen", "UE Zen", DiskSpaceRelocationItem.GameEngineRelocationGroup, "UE-ZenDataPath", ueZenTargetD, IsRestore: false, CompatJunctionCreated: true),
                ],
                failedCount: 0);
            Check(ueBatchNotice is { } ueNotice
                && ueNotice.Title == Localizer.Get("DiskSpaceRelocationCompleteTitle")
                && ueNotice.Message.Contains("UE DDC (UE-LocalDataCachePath)", StringComparison.Ordinal)
                && ueNotice.Message.Contains("UE Zen (UE-ZenDataPath)", StringComparison.Ordinal)
                && ueNotice.Message.Contains(Localizer.Get("DiskSpaceRelocationCompatJunctionNote"), StringComparison.Ordinal)
                && ueNotice.Message.Contains(Localizer.Get("DiskSpaceRelocationRestartGameEngineHint"), StringComparison.Ordinal)
                && ueNotice.Message.Contains("Epic Games Launcher", StringComparison.Ordinal),
                "UE batch relocation builds a single unified notice with both items, compat junction note, and Epic Games Launcher hint");

            var mixedBatchNotice = MainViewModel.BuildPostRelocationNotice(
                [
                    new MainViewModel.CompletedDeveloperRelocation("NuGet", "NuGet", DiskSpaceRelocationItem.DeveloperRelocationGroup, "NUGET_PACKAGES", nugetTargetD, IsRestore: false, CompatJunctionCreated: true),
                    new MainViewModel.CompletedDeveloperRelocation("UnrealEngineZen", "UE Zen", DiskSpaceRelocationItem.GameEngineRelocationGroup, "UE-ZenDataPath", ueZenTargetD, IsRestore: false, CompatJunctionCreated: true),
                ],
                failedCount: 1);
            Check(mixedBatchNotice is { } mixedNotice
                && mixedNotice.Message.Contains(Localizer.Get("DiskSpaceRelocationRestartCombinedHint"), StringComparison.Ordinal)
                && mixedNotice.Message.Contains(string.Format(Localizer.Get("DiskSpaceRelocationPartialFailureNote"), 1), StringComparison.Ordinal),
                "mixed dev + game engine batch uses combined restart hint and appends partial failure note");

            var restoreNotice = MainViewModel.BuildPostRelocationNotice(
                [
                    new MainViewModel.CompletedDeveloperRelocation("NuGet", "NuGet", DiskSpaceRelocationItem.DeveloperRelocationGroup, "NUGET_PACKAGES", nugetDefault, IsRestore: true, CompatJunctionCreated: false),
                ],
                failedCount: 0);
            Check(restoreNotice is { } resNotice
                && resNotice.Title == Localizer.Get("DiskSpaceRelocationRestoreCompleteTitle")
                && !resNotice.Message.Contains(Localizer.Get("DiskSpaceRelocationCompatJunctionNote"), StringComparison.Ordinal)
                && resNotice.Message.Contains(Localizer.Get("DiskSpaceRelocationRestartDeveloperHint"), StringComparison.Ordinal),
                "restore notice uses restore title and omits compat junction note");

            var mavenNotice = MainViewModel.BuildPostRelocationNotice(
                [
                    new MainViewModel.CompletedDeveloperRelocation("Maven", "Maven", DiskSpaceRelocationItem.DeveloperRelocationGroup, null, mavenTarget, IsRestore: false, CompatJunctionCreated: true),
                ],
                failedCount: 0);
            Check(mavenNotice is { } mvnNotice
                && mvnNotice.Message.Contains(Localizer.Get("DiskSpaceRelocationRestartMavenHint"), StringComparison.Ordinal),
                "Maven-only notice uses Maven settings.xml hint");

            // 7c. Junction-only mode (LmStudio): roundtrip default -> driveD -> driveE -> restore,
            //     legacy path fallback, refusal when compat junction cannot be created, and dedicated notice text.
            var lmDefault = Path.Join(user, ".lmstudio", "models");
            var lmLegacy = Path.Join(user, ".cache", "lm-studio", "models");
            Check(!storage.ShouldDiscover("LmStudio"), "LmStudio stays hidden when neither primary nor legacy directory exists");

            // Legacy fallback path discovery when only .cache\lm-studio\models exists.
            var lmLegacyFile = Write(Path.Join(lmLegacy, "legacy.gguf"), 512);
            Check(storage.GetDefaultLocation("LmStudio") == lmLegacy && storage.ShouldDiscover("LmStudio"),
                "LmStudio falls back to .cache\\lm-studio\\models when .lmstudio\\models is absent");
            Directory.Delete(Path.Join(user, ".cache", "lm-studio"), recursive: true);

            // Primary path roundtrip: default -> driveD -> driveE -> restore.
            var lmModelFile = Write(Path.Join(lmDefault, "org", "model.gguf"), 4096);
            Check(storage.GetDefaultLocation("LmStudio") == lmDefault
                && storage.ShouldDiscover("LmStudio")
                && storage.IsAtDefaultLocation("LmStudio", lmDefault),
                "LmStudio discovers primary .lmstudio\\models at default location");

            var lmItem = new DeveloperCacheRelocationItem("LmStudio", storage);
            await lmItem.RefreshAsync();
            Check(lmItem.MoveNotice.Contains(Localizer.Get("DeveloperRelocationJunctionOnlyNotice"), StringComparison.Ordinal)
                && !lmItem.MoveNotice.Contains(Localizer.Get("DeveloperRelocationMavenNotice"), StringComparison.Ordinal),
                "LmStudio MoveNotice uses junction-only notice rather than Maven notice");

            var lmTargetD = Path.Join(driveD, "UserProfile", ".lmstudio", "models");
            var lmTargetE = Path.Join(driveE, "UserProfile", ".lmstudio", "models");
            var lmMoveD = await storage.MoveAsync("LmStudio", lmDefault, lmTargetD, isRestore: false, null, CancellationToken.None);
            var (lmCurD, lmCfgD) = storage.ResolveCurrent("LmStudio");
            Check(lmMoveD.CompatJunctionActive
                && lmCfgD
                && DeveloperCacheRelocationStorage.PathsEqual(lmCurD, lmTargetD)
                && !storage.IsAtDefaultLocation("LmStudio", lmCurD)
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(lmDefault, lmTargetD)
                && File.Exists(Path.Join(lmTargetD, "org", "model.gguf"))
                && new FileInfo(lmModelFile).Length == 4096,
                "LmStudio move to driveD creates mandatory junction and preserves model data");

            var lmMoveE = await storage.MoveAsync("LmStudio", lmTargetD, lmTargetE, isRestore: false, null, CancellationToken.None);
            var (lmCurE, lmCfgE) = storage.ResolveCurrent("LmStudio");
            Check(lmMoveE.CompatJunctionActive
                && lmCfgE
                && DeveloperCacheRelocationStorage.PathsEqual(lmCurE, lmTargetE)
                && !storage.IsAtDefaultLocation("LmStudio", lmCurE)
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(lmDefault, lmTargetE)
                && File.Exists(Path.Join(lmTargetE, "org", "model.gguf"))
                && !Directory.Exists(lmTargetD),
                "LmStudio secondary move to driveE repoints junction and cleans up previous target");

            await storage.MoveAsync("LmStudio", lmTargetE, lmDefault, isRestore: true, null, CancellationToken.None);
            var (lmCurRestored, lmCfgRestored) = storage.ResolveCurrent("LmStudio");
            Check(!lmCfgRestored
                && DeveloperCacheRelocationStorage.PathsEqual(lmCurRestored, lmDefault)
                && storage.IsAtDefaultLocation("LmStudio", lmCurRestored)
                && !DirectoryJunction.Exists(lmDefault)
                && FileSystemCleaner.IsPlainDirectoryPath(lmDefault)
                && File.Exists(lmModelFile)
                && new FileInfo(lmModelFile).Length == 4096
                && !Directory.Exists(lmTargetE),
                "LmStudio restore replaces junction with plain directory and preserves model data");

            // Junction-only move must throw when compat junction cannot be created (e.g. reparse point in parent chain).
            var realUserDir = Path.Join(root, "lmUserReal");
            var linkUserDir = Path.Join(root, "lmUserLink");
            Directory.CreateDirectory(realUserDir);
            DirectoryJunction.Create(linkUserDir, realUserDir, overwrite: false);
            try
            {
                var blockedStorage = new DeveloperCacheRelocationStorage(linkUserDir, local, roaming, shared, env, _ => false);
                var blockedLmDefault = blockedStorage.GetDefaultLocation("LmStudio");
                Write(Path.Join(blockedLmDefault, "blocked.gguf"), 256);
                var junctionRefused = false;
                try
                {
                    await blockedStorage.MoveAsync("LmStudio", blockedLmDefault, Path.Join(driveD, "BlockedLm"), isRestore: false, null, CancellationToken.None);
                }
                catch (IOException ex) when (ex.Message.Contains(Localizer.Get("DeveloperRelocationJunctionRequired"), StringComparison.Ordinal))
                {
                    junctionRefused = true;
                }
                Check(junctionRefused, "LmStudio refuses relocation when default path parent cannot host a compat junction");
            }
            finally
            {
                if (DirectoryJunction.Exists(linkUserDir))
                    Directory.Delete(linkUserDir);
            }

            var lmNotice = MainViewModel.BuildPostRelocationNotice(
                [
                    new MainViewModel.CompletedDeveloperRelocation("LmStudio", "LM Studio", DiskSpaceRelocationItem.DeveloperRelocationGroup, null, lmTargetD, IsRestore: false, CompatJunctionCreated: true),
                ],
                failedCount: 0);
            Check(lmNotice is { } junctionOnlyNotice
                && junctionOnlyNotice.Message.Contains(Localizer.Get("DiskSpaceRelocationRestartJunctionOnlyHint"), StringComparison.Ordinal)
                && !junctionOnlyNotice.Message.Contains(Localizer.Get("DiskSpaceRelocationRestartMavenHint"), StringComparison.Ordinal),
                "LmStudio-only post-relocation notice uses junction-only hint rather than Maven hint");

            // 7d. npm-cache post-100%-copy switch-phase external lock attribution (file handle + CWD lock),
            //     plus read-only/hidden file & internal junction relocation roundtrip.
            var npmDefault = storage.GetDefaultLocation("Npm");
            var npmTargetD = Path.Join(driveD, "UserProfile", "AppData", "Local", "npm-cache");
            var npmEntry = Write(Path.Join(npmDefault, "_cacache", "content-v2", "sha512", "aa", "bb", "entry.bin"), 4096, readOnly: true);
            var npmHidden = Write(Path.Join(npmDefault, "_cacache", "index-v5", "hidden.idx"), 512, readOnly: true);
            File.SetAttributes(npmHidden, FileAttributes.ReadOnly | FileAttributes.Hidden);
            var npmTmpDir = Path.Join(npmDefault, "_cacache", "tmp");
            Directory.CreateDirectory(npmTmpDir);
            var npmNpxReal = Path.Join(npmDefault, "_npx", "store", "pkg");
            Write(Path.Join(npmNpxReal, "index.js"), 128);
            var npmNpxJunction = Path.Join(npmDefault, "_npx", "node_modules", "pkg");
            Directory.CreateDirectory(Path.GetDirectoryName(npmNpxJunction)!);
            DirectoryJunction.Create(npmNpxJunction, npmNpxReal, overwrite: false);

            // 7d-1. External child opens a FileShare.Read handle AFTER 100% copy completes, right before Directory.Move.
            Process? npmFileHolder = null;
            try
            {
                var sawFullCopy = false;
                var npmProgress = new SynchronousProgress<DeveloperCacheRelocationStorage.ProgressUpdate>(u =>
                {
                    if (u.Percent >= 85)
                        sawFullCopy = true;
                });

                string? fileLockError = null;
                var holderPid = 0;
                try
                {
                    await storage.MoveAsync(
                        "Npm",
                        npmDefault,
                        npmTargetD,
                        isRestore: false,
                        npmProgress,
                        CancellationToken.None,
                        beforeConfigSwitch: () =>
                        {
                            var escaped = npmEntry.Replace("'", "''");
                            var script =
                                $"$fs = [System.IO.File]::Open('{escaped}', [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read); " +
                                "Write-Output 'NPM_FILE_LOCKED'; [Console]::Out.Flush(); " +
                                "Start-Sleep -Seconds 30; $fs.Dispose()";
                            npmFileHolder = DirectoryLockProbe.StartPowerShellHolder(script, Environment.SystemDirectory);
                            DirectoryLockProbe.WaitForStdoutMarkerAsync(npmFileHolder, "NPM_FILE_LOCKED", TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                            holderPid = npmFileHolder.Id;
                        }
                    );
                }
                catch (IOException ex)
                {
                    fileLockError = ex.Message;
                }

                Check(sawFullCopy, "npm-cache copy phase reached 100% before switch lock failure");
                Check(fileLockError is not null
                    && holderPid > 0
                    && fileLockError.Contains("powershell", StringComparison.OrdinalIgnoreCase)
                    && fileLockError.Contains(holderPid.ToString(), StringComparison.Ordinal)
                    && fileLockError.Contains("entry.bin", StringComparison.OrdinalIgnoreCase)
                    && !fileLockError.Contains(@"\\?\", StringComparison.Ordinal),
                    $"npm-cache post-copy file-handle switch failure must report process name, PID, and path (got: '{fileLockError}')");
                Check(env.GetUser("npm_config_cache") is null
                    && !Directory.Exists(npmTargetD)
                    && Directory.Exists(npmDefault)
                    && !DirectoryJunction.Exists(npmDefault),
                    "npm-cache switch failure rolled back target and preserved original default directory");
            }
            finally
            {
                DirectoryLockProbe.KillAndDispose(npmFileHolder);
            }

            // 7d-2. External child holds ONLY a CWD directory lock inside npm-cache AFTER 100% copy completes.
            Process? npmCwdHolder = null;
            try
            {
                string? cwdLockError = null;
                var cwdPid = 0;
                try
                {
                    await storage.MoveAsync(
                        "Npm",
                        npmDefault,
                        npmTargetD,
                        isRestore: false,
                        null,
                        CancellationToken.None,
                        beforeConfigSwitch: () =>
                        {
                            var script = "Write-Output 'NPM_CWD_LOCKED'; [Console]::Out.Flush(); Start-Sleep -Seconds 30";
                            npmCwdHolder = DirectoryLockProbe.StartPowerShellHolder(script, npmTmpDir);
                            DirectoryLockProbe.WaitForStdoutMarkerAsync(npmCwdHolder, "NPM_CWD_LOCKED", TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                            cwdPid = npmCwdHolder.Id;
                        }
                    );
                }
                catch (IOException ex)
                {
                    cwdLockError = ex.Message;
                }

                Check(cwdLockError is not null
                    && cwdPid > 0
                    && cwdLockError.Contains("powershell", StringComparison.OrdinalIgnoreCase)
                    && cwdLockError.Contains(cwdPid.ToString(), StringComparison.Ordinal)
                    && cwdLockError.Contains("tmp", StringComparison.OrdinalIgnoreCase)
                    && !cwdLockError.Contains(@"\\?\", StringComparison.Ordinal),
                    $"npm-cache post-copy CWD switch failure must report process name, PID, and path (got: '{cwdLockError}')");
                Check(env.GetUser("npm_config_cache") is null
                    && !Directory.Exists(npmTargetD)
                    && Directory.Exists(npmDefault)
                    && !DirectoryJunction.Exists(npmDefault),
                    "npm-cache CWD switch failure rolled back target cleanly");
            }
            finally
            {
                DirectoryLockProbe.KillAndDispose(npmCwdHolder);
            }

            // 7d-3. Once locks are gone, npm-cache with RO/Hidden files and internal junction moves & restores cleanly.
            await storage.MoveAsync("Npm", npmDefault, npmTargetD, isRestore: false, null, CancellationToken.None);
            var movedNpmJunction = Path.Join(npmTargetD, "_npx", "node_modules", "pkg");
            Check(env.GetUser("npm_config_cache") == npmTargetD
                && DeveloperCacheRelocationStorage.IsCompatJunctionTo(npmDefault, npmTargetD)
                && File.Exists(Path.Join(npmTargetD, "_cacache", "content-v2", "sha512", "aa", "bb", "entry.bin"))
                && File.Exists(Path.Join(npmTargetD, "_cacache", "index-v5", "hidden.idx"))
                && DirectoryJunction.Exists(movedNpmJunction)
                && DeveloperCacheRelocationStorage.PathsEqual(
                    DirectoryJunction.TryGetTarget(movedNpmJunction) ?? "",
                    Path.Join(npmTargetD, "_npx", "store", "pkg")),
                "npm-cache with read-only/hidden files and internal junction relocates cleanly");
            await storage.MoveAsync("Npm", npmTargetD, npmDefault, isRestore: true, null, CancellationToken.None);
            Check(env.GetUser("npm_config_cache") is null
                && !DirectoryJunction.Exists(npmDefault)
                && !Directory.Exists(npmTargetD)
                && File.Exists(npmEntry)
                && DirectoryJunction.Exists(npmNpxJunction),
                "npm-cache restores cleanly with internal junction intact");

            // 8. Group target drive selector: SSD preference for all relocation groups, single-item header hiding,
            //    saved drive precedence, bulk sync across rows, and MachineSettings roundtrip.
            var cleanupGroup = new DiskSpaceGroup("DiskSpaceCleanup", [new TempFilesCleanupItem()]);
            cleanupGroup.RefreshGroupTargetDrives(null, preferSsd: true);
            Check(!cleanupGroup.ShowGroupTargetDrive && !cleanupGroup.ShowGroupSelectionActions,
                "single-item cleanup group hides target drive selector and selection actions");

            var driveC = new DriveOption(DiskSpaceItemManager.SystemDriveRoot, 500_000_000_000, true);
            var hddD = new DriveOption(@"D:\", 4_000_000_000_000, false);
            var ssdE = new DriveOption(@"E:\", 1_000_000_000_000, true);
            var ssdF = new DriveOption(@"F:\", 500_000_000_000, true);
            DriveOption[] mockDrives = [driveC, hddD, ssdE, ssdF];

            var devRow1 = new DeveloperCacheRelocationItem("NuGet", storage);
            var devRow2 = new DeveloperCacheRelocationItem("Gradle", storage);
            await devRow1.RefreshAsync();
            await devRow2.RefreshAsync();
            devRow1.SetTargetDrives(mockDrives, preferredDriveRoot: null, preferSsd: true);
            devRow2.SetTargetDrives(mockDrives, preferredDriveRoot: null, preferSsd: true);
            Check(devRow1.SelectedTargetDrive?.Root == @"E:\" && devRow2.SelectedTargetDrive?.Root == @"E:\",
                "relocation defaults to largest SSD over larger HDD");

            var devGroup = new DiskSpaceGroup(DeveloperCacheRelocationItem.DeveloperRelocationGroup, [devRow1, devRow2]);
            string? savedDriveRoot = null;
            devGroup.SetTargetDriveSelectedHandler((_, d) => savedDriveRoot = d.Root);
            devGroup.RefreshGroupTargetDrives(preferredDriveRoot: null, preferSsd: true);
            Check(devGroup.ShowGroupTargetDrive && devGroup.ShowGroupSelectionActions
                && devGroup.SelectedGroupTargetDrive?.Root == @"E:\" && savedDriveRoot is null,
                "multi-item relocation group shows header controls and initializes to preferred SSD without triggering spurious save");

            // User picks D: (HDD) -> both rows sync immediately and persistence callback fires.
            devGroup.SelectedGroupTargetDrive = devGroup.GroupTargetDrives.Single(d => d.Root == @"D:\");
            Check(devRow1.SelectedTargetDrive?.Root == @"D:\" && devRow2.SelectedTargetDrive?.Root == @"D:\"
                && savedDriveRoot == @"D:\",
                "selecting group target drive syncs all rows and notifies persistence");

            // Saved drive takes precedence over SSD default on next load.
            var devRow3 = new DeveloperCacheRelocationItem("Pip", storage);
            await devRow3.RefreshAsync();
            devRow3.SetTargetDrives(mockDrives, preferredDriveRoot: @"F:\", preferSsd: true);
            Check(devRow3.SelectedTargetDrive?.Root == @"F:\", "saved drive root takes precedence over SSD default");

            // Single-item relocation group (e.g., system paging file) hides redundant group header controls
            // while still preferring SSD for its row target.
            var singleRelocGroup = new DiskSpaceGroup(DiskSpaceRelocationItem.SystemRelocationGroup, [devRow3]);
            singleRelocGroup.RefreshGroupTargetDrives(preferredDriveRoot: null, preferSsd: true);
            Check(!singleRelocGroup.ShowGroupTargetDrive && !singleRelocGroup.ShowGroupSelectionActions
                && singleRelocGroup.SelectedGroupTargetDrive?.Root == @"E:\",
                "single-item relocation group hides group target drive and selection actions while preferring SSD");

            // User folder relocation group also prefers SSD by default.
            var userFolderGroup = new DiskSpaceGroup(DiskSpaceRelocationItem.UserFolderRelocationGroup, [devRow1, devRow2]);
            userFolderGroup.RefreshGroupTargetDrives(preferredDriveRoot: null, preferSsd: true);
            Check(userFolderGroup.ShowGroupTargetDrive && userFolderGroup.ShowGroupSelectionActions
                && userFolderGroup.SelectedGroupTargetDrive?.Root == @"E:\",
                "user folder relocation group shows header controls and prefers SSD");

            // Game Engines group with both UE DDC & UE Zen shows header controls and prefers SSD;
            // single-item Game Engines group hides redundant header controls.
            ueDdcItem.SetTargetDrives(mockDrives, preferredDriveRoot: null, preferSsd: true);
            ueZenItem.SetTargetDrives(mockDrives, preferredDriveRoot: null, preferSsd: true);
            var gameEngineGroup = new DiskSpaceGroup(DiskSpaceRelocationItem.GameEngineRelocationGroup, [ueDdcItem, ueZenItem]);
            gameEngineGroup.RefreshGroupTargetDrives(preferredDriveRoot: null, preferSsd: true);
            Check(gameEngineGroup.ShowGroupTargetDrive && gameEngineGroup.ShowGroupSelectionActions
                && gameEngineGroup.SelectedGroupTargetDrive?.Root == @"E:\",
                "Game Engines group with 2 items shows group target drive & selection actions and prefers SSD");
            var singleGameEngineGroup = new DiskSpaceGroup(DiskSpaceRelocationItem.GameEngineRelocationGroup, [ueDdcItem]);
            singleGameEngineGroup.RefreshGroupTargetDrives(preferredDriveRoot: null, preferSsd: true);
            Check(!singleGameEngineGroup.ShowGroupTargetDrive && !singleGameEngineGroup.ShowGroupSelectionActions,
                "single-item Game Engines group hides redundant header controls");

            // MachineSettings serialization roundtrip for DiskSpaceGroupTargetDrives.
            var machineSettings = new MachineSettings
            {
                DiskSpaceGroupTargetDrives = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [DiskSpaceRelocationItem.UserFolderRelocationGroup] = @"D:\",
                    [DiskSpaceRelocationItem.SystemRelocationGroup] = @"E:\",
                    [DiskSpaceRelocationItem.DeveloperRelocationGroup] = @"F:\",
                    [DiskSpaceRelocationItem.GameEngineRelocationGroup] = @"E:\",
                },
            };
            var roundtrippedMachine = System.Text.Json.JsonSerializer.Deserialize(
                System.Text.Json.JsonSerializer.Serialize(machineSettings, OptimizerJsonContext.Default.MachineSettings),
                OptimizerJsonContext.Default.MachineSettings
            )!;
            Check(roundtrippedMachine.DiskSpaceGroupTargetDrives?[DiskSpaceRelocationItem.UserFolderRelocationGroup] == @"D:\"
                && roundtrippedMachine.DiskSpaceGroupTargetDrives?[DiskSpaceRelocationItem.SystemRelocationGroup] == @"E:\"
                && roundtrippedMachine.DiskSpaceGroupTargetDrives?[DiskSpaceRelocationItem.DeveloperRelocationGroup] == @"F:\"
                && roundtrippedMachine.DiskSpaceGroupTargetDrives?[DiskSpaceRelocationItem.GameEngineRelocationGroup] == @"E:\",
                "MachineSettings.DiskSpaceGroupTargetDrives JSON roundtrip");

            // 9. Registration & localization verification for all relocation groups and 15 developer/game-engine kinds.
            foreach (var locKey in new[]
            {
                "DiskSpaceGroupTargetDrive",
                "DiskSpaceGroupTargetDriveTooltip",
                "GameEngineRelocationEnvNotice",
                "DeveloperCacheBusyProcesses",
                "DiskSpaceRelocationCompleteTitle",
                "DiskSpaceRelocationRestoreCompleteTitle",
                "DiskSpaceRelocationCompleteHeader",
                "DiskSpaceRelocationRestoreCompleteHeader",
                "DiskSpaceRelocationCompatJunctionNote",
                "DiskSpaceRelocationRestartGameEngineHint",
                "DiskSpaceRelocationRestartDeveloperHint",
                "DiskSpaceRelocationRestartCombinedHint",
                "DiskSpaceRelocationRestartMavenHint",
                "DiskSpaceRelocationPartialFailureNote",
            })
            {
                Check(!string.IsNullOrWhiteSpace(Localizer.Get(locKey)) && Localizer.Get(locKey) != locKey,
                    locKey + " localized");
            }
            foreach (var groupKey in new[]
            {
                DiskSpaceRelocationItem.UserFolderRelocationGroup,
                DiskSpaceRelocationItem.SystemRelocationGroup,
                DiskSpaceRelocationItem.DeveloperRelocationGroup,
                DiskSpaceRelocationItem.GameEngineRelocationGroup,
            })
            {
                Check(!string.IsNullOrWhiteSpace(Localizer.Get(groupKey)) && Localizer.Get(groupKey) != groupKey,
                    groupKey + " localized");
            }
            foreach (var kind in DeveloperCacheRelocationStorage.Kinds)
            {
                var item = new DeveloperCacheRelocationItem(kind, storage);
                Check(!string.IsNullOrWhiteSpace(Localizer.Get(item.NameKey)) && Localizer.Get(item.NameKey) != item.NameKey,
                    kind + " localized name");
                Check(!string.IsNullOrWhiteSpace(Localizer.Get(item.DescriptionKey)) && Localizer.Get(item.DescriptionKey) != item.DescriptionKey,
                    kind + " localized description");
                Check(!string.IsNullOrWhiteSpace(item.MoveNotice), kind + " localized move notice");
            }
            var created = DiskSpaceItemManager.CreateItems();
            Check(created.Select(i => i.NameKey).Distinct(StringComparer.Ordinal).Count() == created.Count,
                "no duplicate NameKey across all DiskSpace items");
            Check(created.All(i => !string.Equals(i.NameKey, "DeveloperUnrealEngineCleanupName", StringComparison.Ordinal)),
                "UE cleanup item removed from DiskSpaceItemManager");

            return $"PASS developer_migration: all {DeveloperCacheRelocationStorage.Kinds.Length} relocation specs verified (dynamic discovery, disabled-env skip, NuGet move/re-move/restore, GoMod read-only files, HuggingFace internal symlink preservation & external symlink rejection, Maven XML namespace/credentials preservation, busy-process & occupied-target guards, pre-switch rollback, independent UE DDC & UE Zen in Game Engines group with Zen\\Install guard, group target drive selector/SSD default/MachineSettings persistence, localization & registration)";
        }
        finally
        {
            // Clear read-only attributes before cleanup so GoMod fixture deletes cleanly.
            try
            {
                if (Directory.Exists(root))
                {
                    foreach (var file in Directory.EnumerateFiles(root, "*", new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                        IgnoreInaccessible = true,
                    }))
                    {
                        try { File.SetAttributes(file, FileAttributes.Normal); }
                        catch { }
                    }
                    Directory.Delete(root, recursive: true);
                }
            }
            catch { }
        }
    }
}
