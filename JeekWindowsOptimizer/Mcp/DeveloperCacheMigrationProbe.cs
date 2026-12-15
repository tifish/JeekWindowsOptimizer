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

            // Real move to driveD.
            await storage.MoveAsync("NuGet", nugetDefault, nugetTargetD, isRestore: false, progress, CancellationToken.None);
            Check(env.GetUser("NUGET_PACKAGES") == nugetTargetD, "NUGET_PACKAGES set to driveD target");
            Check(File.Exists(Path.Join(nugetTargetD, "demo.pkg", "1.0.0", "demo.nupkg")) && !Directory.Exists(nugetDefault),
                "NuGet files moved and old default directory removed");
            await nugetItem.RefreshAsync();
            Check(!nugetItem.IsAtDefaultLocation && nugetItem.CurrentLocation == nugetTargetD && nugetItem.SizeBytes == 4096,
                "NuGet refresh reflects moved location");

            // Re-move from driveD to driveE.
            await storage.MoveAsync("NuGet", nugetTargetD, nugetTargetE, isRestore: false, progress, CancellationToken.None);
            Check(env.GetUser("NUGET_PACKAGES") == nugetTargetE && !Directory.Exists(nugetTargetD)
                && File.Exists(Path.Join(nugetTargetE, "demo.pkg", "1.0.0", "demo.nupkg")),
                "NuGet re-move between data locations succeeds");

            // Non-empty target protection: refuse to overwrite existing target.
            var occupiedTarget = Path.Join(driveD, "UserProfile", "NuGetOccupied");
            var occupiedFile = Write(Path.Join(occupiedTarget, "existing.txt"), 50);
            var targetExistsThrew = false;
            try { await storage.MoveAsync("NuGet", nugetTargetE, occupiedTarget, isRestore: false, null, CancellationToken.None); }
            catch (IOException) { targetExistsThrew = true; }
            Check(targetExistsThrew && File.Exists(occupiedFile) && env.GetUser("NUGET_PACKAGES") == nugetTargetE,
                "non-empty target is rejected without overwriting");

            // Restore NuGet back to default (allow pre-existing empty default dir).
            Directory.CreateDirectory(nugetDefault);
            await storage.MoveAsync("NuGet", nugetTargetE, nugetDefault, isRestore: true, null, CancellationToken.None);
            Check(env.GetUser("NUGET_PACKAGES") is null && File.Exists(nugetPkg) && !Directory.Exists(nugetTargetE),
                "NuGet restore moves files back and clears NUGET_PACKAGES");
            await nugetItem.RefreshAsync();
            Check(nugetItem.IsAtDefaultLocation && nugetItem.SizeBytes == 4096, "NuGet back at default location");

            // 3. GoMod read-only files copy & delete cleanly.
            var goModDefault = storage.GetDefaultLocation("GoMod");
            var roFile = Write(Path.Join(goModDefault, "github.com", "demo@v1.0.0", "go.mod"), 300, readOnly: true);
            var goModTarget = Path.Join(driveD, "UserProfile", "go", "pkg", "mod");
            await storage.MoveAsync("GoMod", goModDefault, goModTarget, isRestore: false, null, CancellationToken.None);
            var movedRo = Path.Join(goModTarget, "github.com", "demo@v1.0.0", "go.mod");
            Check(env.GetUser("GOMODCACHE") == goModTarget && File.Exists(movedRo) && !Directory.Exists(goModDefault),
                "GoMod read-only files move and source cleans up");
            await storage.MoveAsync("GoMod", goModTarget, goModDefault, isRestore: true, null, CancellationToken.None);
            Check(env.GetUser("GOMODCACHE") is null && File.Exists(roFile) && !Directory.Exists(goModTarget),
                "GoMod read-only restore succeeds");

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
                && !Directory.Exists(hfDefault),
                "HuggingFace preserves token and internal relative symlink without dereferencing");
            var resolvedMovedLink = movedLinkInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
            Check(resolvedMovedLink is not null && DeveloperCacheRelocationStorage.PathsEqual(resolvedMovedLink, movedBlob),
                "HuggingFace moved symlink resolves to relocated blob");

            // External symlink pointing outside cache root must be rejected.
            var outsideKeep = Write(Path.Join(outside, "secret.txt"), 100);
            var badLink = Path.Join(hfTarget, "escape.txt");
            File.CreateSymbolicLink(badLink, outsideKeep);
            var badLinkThrew = false;
            try { await storage.MoveAsync("HuggingFace", hfTarget, hfDefault, isRestore: true, null, CancellationToken.None); }
            catch (IOException) { badLinkThrew = true; }
            Check(badLinkThrew && File.Exists(outsideKeep) && env.GetUser("HF_HOME") == hfTarget && !Directory.Exists(hfDefault),
                "external symlink rejected without touching outside target or committing switch");
            File.Delete(badLink);

            // Clean restore of HuggingFace.
            await storage.MoveAsync("HuggingFace", hfTarget, hfDefault, isRestore: true, null, CancellationToken.None);
            Check(env.GetUser("HF_HOME") is null && File.Exists(hfToken) && File.Exists(hfBlob) && File.Exists(hfLink)
                && !Directory.Exists(hfTarget),
                "HuggingFace restore preserves internal symlinks and clears HF_HOME");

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
                && !Directory.Exists(mavenDefault),
                "Maven moves repository and writes localRepository");
            var movedXml = XDocument.Load(mavenSettings);
            Check(movedXml.Root!.Name.NamespaceName == "http://maven.apache.org/SETTINGS/1.0.0"
                && movedXml.Descendants().Any(e => e.Name.LocalName == "server")
                && movedXml.Descendants().Any(e => e.Name.LocalName == "mirror"),
                "Maven preserves namespace, servers, and mirrors on move");

            await storage.MoveAsync("Maven", mavenTarget, mavenDefault, isRestore: true, null, CancellationToken.None);
            Check(storage.ReadMavenLocalRepository() is null && File.Exists(mavenJar) && !Directory.Exists(mavenTarget),
                "Maven restore removes localRepository and moves jar back");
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
            Check(rollbackThrew && env.GetUser("UV_CACHE_DIR") is null && File.Exists(uvFile) && !Directory.Exists(uvTarget),
                "failure before config switch rolls back newly created target and preserves source");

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

            // Move UE DDC to D -> E -> restore default; verify UE Zen and Zen\Install stay untouched.
            var ueDdcTargetD = Path.Join(driveD, "UserProfile", "AppData", "Local", "UnrealEngine", "Common", "DerivedDataCache");
            var ueDdcTargetE = Path.Join(driveE, "UserProfile", "AppData", "Local", "UnrealEngine", "Common", "DerivedDataCache");
            await storage.MoveAsync("UnrealEngineDdc", ueDdcDefault, ueDdcTargetD, isRestore: false, null, CancellationToken.None);
            Check(env.GetUser("UE-LocalDataCachePath") == ueDdcTargetD
                && env.GetUser("UE-ZenDataPath") is null
                && File.Exists(Path.Join(ueDdcTargetD, "0", "0", "shader.bin"))
                && !Directory.Exists(ueDdcDefault)
                && File.Exists(ueZenFile)
                && File.Exists(zenInstallExe),
                "moving UE DDC updates only UE-LocalDataCachePath and leaves UE Zen and Zen\\Install untouched");
            await storage.MoveAsync("UnrealEngineDdc", ueDdcTargetD, ueDdcTargetE, isRestore: false, null, CancellationToken.None);
            Check(env.GetUser("UE-LocalDataCachePath") == ueDdcTargetE
                && File.Exists(Path.Join(ueDdcTargetE, "0", "0", "shader.bin"))
                && !Directory.Exists(ueDdcTargetD),
                "re-moving UE DDC across drives succeeds");
            await storage.MoveAsync("UnrealEngineDdc", ueDdcTargetE, ueDdcDefault, isRestore: true, null, CancellationToken.None);
            Check(env.GetUser("UE-LocalDataCachePath") is null
                && File.Exists(ueDdcFile)
                && !Directory.Exists(ueDdcTargetE),
                "restoring UE DDC clears UE-LocalDataCachePath and restores default files");

            // Move UE Zen to D -> E -> restore default; verify UE DDC and Zen\Install stay untouched.
            var ueZenTargetD = Path.Join(driveD, "UserProfile", "AppData", "Local", "UnrealEngine", "Common", "Zen", "Data");
            var ueZenTargetE = Path.Join(driveE, "UserProfile", "AppData", "Local", "UnrealEngine", "Common", "Zen", "Data");
            await storage.MoveAsync("UnrealEngineZen", ueZenDefault, ueZenTargetD, isRestore: false, null, CancellationToken.None);
            Check(env.GetUser("UE-ZenDataPath") == ueZenTargetD
                && env.GetUser("UE-LocalDataCachePath") is null
                && File.Exists(Path.Join(ueZenTargetD, "cas", "chunk.dat"))
                && !Directory.Exists(ueZenDefault)
                && File.Exists(ueDdcFile)
                && File.Exists(zenInstallExe),
                "moving UE Zen updates only UE-ZenDataPath and preserves UE DDC and Zen\\Install");
            await storage.MoveAsync("UnrealEngineZen", ueZenTargetD, ueZenTargetE, isRestore: false, null, CancellationToken.None);
            Check(env.GetUser("UE-ZenDataPath") == ueZenTargetE
                && File.Exists(Path.Join(ueZenTargetE, "cas", "chunk.dat"))
                && !Directory.Exists(ueZenTargetD),
                "re-moving UE Zen across drives succeeds");
            await storage.MoveAsync("UnrealEngineZen", ueZenTargetE, ueZenDefault, isRestore: true, null, CancellationToken.None);
            Check(env.GetUser("UE-ZenDataPath") is null
                && File.Exists(ueZenFile)
                && !Directory.Exists(ueZenTargetE)
                && File.Exists(zenInstallExe),
                "restoring UE Zen clears UE-ZenDataPath and keeps Zen\\Install intact");

            // Safety guard: rejecting overrides pointing to UnrealEngine or UnrealEngine\Common\Zen (protects Zen\Install).
            var rejectedZenRoot = false;
            try { storage.ValidateLocation(Path.Join(local, "UnrealEngine", "Common", "Zen")); }
            catch (IOException) { rejectedZenRoot = true; }
            var rejectedUeRoot = false;
            try { storage.ValidateLocation(Path.Join(local, "UnrealEngine")); }
            catch (IOException) { rejectedUeRoot = true; }
            Check(rejectedZenRoot && rejectedUeRoot,
                "ValidateLocation rejects UnrealEngine and UnrealEngine\\Common\\Zen roots to protect Zen\\Install");

            // Busy-process guard for UE Zen does not falsely block UE DDC, and vice versa.
            Check(DeveloperCacheRelocationStorage.GetSpec("UnrealEngineZen").BusyProcesses.Contains("zenserver", StringComparer.OrdinalIgnoreCase),
                "UnrealEngineZen guards zenserver process");
            busyKind = "UnrealEngineZen";
            var zenBusyRejected = false;
            try { storage.ValidateMove("UnrealEngineZen", ueZenDefault, ueZenTargetD, isRestore: false, 3072); }
            catch (IOException) { zenBusyRejected = true; }
            storage.ValidateMove("UnrealEngineDdc", ueDdcDefault, ueDdcTargetD, isRestore: false, 2048);
            busyKind = null;
            Check(zenBusyRejected, "busy guard on UE Zen blocks UE Zen without blocking UE DDC");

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
            Check(!string.IsNullOrWhiteSpace(Localizer.Get("DiskSpaceGroupTargetDrive"))
                && Localizer.Get("DiskSpaceGroupTargetDrive") != "DiskSpaceGroupTargetDrive",
                "group target drive label localized");
            Check(!string.IsNullOrWhiteSpace(Localizer.Get("DiskSpaceGroupTargetDriveTooltip"))
                && Localizer.Get("DiskSpaceGroupTargetDriveTooltip") != "DiskSpaceGroupTargetDriveTooltip",
                "group target drive tooltip localized");
            Check(!string.IsNullOrWhiteSpace(Localizer.Get("GameEngineRelocationEnvNotice"))
                && Localizer.Get("GameEngineRelocationEnvNotice") != "GameEngineRelocationEnvNotice",
                "game engine relocation notice localized");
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
