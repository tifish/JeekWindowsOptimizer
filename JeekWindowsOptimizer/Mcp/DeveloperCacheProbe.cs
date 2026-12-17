namespace JeekWindowsOptimizer.Mcp;

internal static class DeveloperCacheProbe
{
    internal static async Task<string> RunAsync()
    {
        var root = Path.Join(Path.GetTempPath(), "JeekDeveloperProbe-" + Guid.NewGuid().ToString("N"));
        var user = Path.Join(root, "user");
        var local = Path.Join(root, "local");
        var roaming = Path.Join(root, "roaming");
        var shared = Path.Join(root, "shared");
        foreach (var directory in new[] { user, local, roaming, shared }) Directory.CreateDirectory(directory);
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var paths = new DeveloperCachePaths(user, local, roaming, shared, name => environment.GetValueOrDefault(name));
        static void Check(bool value, string name) => DiskSpaceCleanupProbe.Require(value, name);
        string Write(string file, int bytes = 100)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, new byte[bytes]);
            return file;
        }
        try
        {
            Write(Path.Join(local, "Microsoft", "VisualStudio", "17.0_test", "ComponentModelCache", "entry"));
            Write(Path.Join(local, "Microsoft", "VisualStudio", "18.0_other", "ComponentModelCache", "entry"));
            Write(Path.Join(local, "JetBrains", "Rider2025.1", "caches", "entry"));
            var keep = new[]
            {
                Write(Path.Join(user, ".cargo", "bin", "cargo.exe")),
                Write(Path.Join(user, ".cargo", "registry", "src", "keep.rs")),
                Write(Path.Join(user, ".gradle", "gradle.properties")),
                Write(Path.Join(user, ".gradle", "jdks", "keep")),
                Write(Path.Join(user, ".m2", "settings-security.xml")),
                Write(Path.Join(user, ".cache", "huggingface", "token")),
                Write(Path.Join(roaming, "Code", "User", "settings.json")),
                Write(Path.Join(roaming, "Code", "User", "History", "keep")),
                Write(Path.Join(roaming, "Code", "Backups", "unsaved")),
                Write(Path.Join(local, "Microsoft", "VisualStudio", "17.0_test", "privateregistry.bin")),
                Write(Path.Join(local, "Microsoft", "VisualStudio", "unrecognized", "ComponentModelCache", "keep")),
                Write(Path.Join(local, "JetBrains", "Rider2025.1", "log", "keep.log")),
                Write(Path.Join(local, "AzureFunctionsTools", "feed-v4.json")),
                Write(Path.Join(shared, "Microsoft", "VisualStudio", "Packages", "_Instances", "keep")),
                Write(Path.Join(shared, "Installer", "keep.msi")),
            };
            foreach (var kind in DeveloperCachePaths.Kinds)
            {
                var targets = paths.Resolve(kind);
                Check(targets.Count > 0, kind + " has targets");
                foreach (var path in targets) Write(Path.Join(path, "entry"));
                var item = new DeveloperCacheCleanupItem(kind, paths, () => false);
                Check(item.IsChecked == DeveloperCacheCleanupItem.IsDefaultChecked(kind)
                    && !item.HasExplicitCheckedChoice
                    && item.GroupNameKey == DeveloperCacheCleanupItem.DeveloperGroup, kind + " default checked state and group");
                await item.RefreshAsync();
                Check(item.SizeBytes == targets.Count * 100, kind + " exact scan");
                await item.CleanAsync();
                Check(item.State == DiskSpaceItemState.Done && item.FreedBytes == targets.Count * 100, kind + " real cleanup");
                Check(keep.All(File.Exists), kind + " preserves non-cache data");
            }
            var pipPath = paths.Resolve("Pip").Single();
            var locked = Write(Path.Join(pipPath, "locked"));
            var pip = new DeveloperCacheCleanupItem("Pip", paths, () => false);
            using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await pip.CleanAsync();
                Check(pip.State == DiskSpaceItemState.Failed && File.Exists(locked), "locked cache is incomplete");
            }
            await pip.CleanAsync();
            Check(pip.State == DiskSpaceItemState.Done, "locked cache retry");
            Write(locked);
            var busy = new DeveloperCacheCleanupItem("Pip", paths, () => true);
            await busy.CleanAsync();
            Check(busy.State == DiskSpaceItemState.Failed && File.Exists(locked), "running tool guard");

            // VsCode runtime cache skips in-use files without failing, even while VS Code is running.
            var vsCodeDirs = paths.Resolve("VsCode");
            var vsLocked = Write(Path.Join(vsCodeDirs[0], "locked.dat"), 120);
            var vsUnlocked = Write(Path.Join(vsCodeDirs[1], "unlocked.dat"), 80);
            var vsCodeItem = new DeveloperCacheCleanupItem("VsCode", paths, () => true);
            await vsCodeItem.RefreshAsync();
            Check(vsCodeItem.IsChecked && vsCodeItem.SizeBytes == 200, "VsCode default checked and measured");
            using (File.Open(vsLocked, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await vsCodeItem.CleanAsync();
                Check(vsCodeItem.State == DiskSpaceItemState.Done && vsCodeItem.FreedBytes == 80
                    && vsCodeItem.SizeBytes == 120 && File.Exists(vsLocked) && !File.Exists(vsUnlocked),
                    "VsCode skips locked files without failing");
            }
            await vsCodeItem.CleanAsync();
            Check(vsCodeItem.State == DiskSpaceItemState.Done && vsCodeItem.SizeBytes == 0 && !File.Exists(vsLocked),
                "VsCode retry removes unlocked file");
            var outside = Path.Join(root, "outside");
            var outsideFile = Write(Path.Join(outside, "keep"));
            Directory.CreateSymbolicLink(Path.Join(pipPath, "link"), outside);
            await pip.CleanAsync();
            Check(pip.State == DiskSpaceItemState.Failed && File.Exists(outsideFile), "nested link rejected");
            Directory.Delete(Path.Join(pipPath, "link"));

            // HuggingFace Hub uses internal snapshots -> blobs symlinks; verify safe unlink without touching outside targets.
            var hfHub = paths.Resolve("HuggingFace").Single();
            var hfBlob = Write(Path.Join(hfHub, "models--demo", "blobs", "abc123"), 250);
            Directory.CreateDirectory(Path.Join(hfHub, "models--demo", "snapshots", "rev1"));
            File.CreateSymbolicLink(Path.Join(hfHub, "models--demo", "snapshots", "rev1", "model.bin"), hfBlob);
            Directory.CreateSymbolicLink(Path.Join(hfHub, "outside-link"), outside);
            var hfItem = new DeveloperCacheCleanupItem("HuggingFace", paths, () => false);
            await hfItem.RefreshAsync();
            Check(hfItem.SizeBytes == 250, "HuggingFace counts blob once and skips symlinks");
            await hfItem.CleanAsync();
            Check(hfItem.State == DiskSpaceItemState.Done && hfItem.SizeBytes == 0 && File.Exists(outsideFile),
                "HuggingFace unlinks internal/external symlinks cleanly without touching outside target");
            environment["PIP_CACHE_DIR"] = user;
            await pip.CleanAsync();
            Check(pip.State == DiskSpaceItemState.Failed && keep.All(File.Exists), "protected override rejected");
            environment["PIP_CACHE_DIR"] = Environment.GetFolderPath(Environment.SpecialFolder.System);
            await pip.CleanAsync();
            Check(pip.State == DiskSpaceItemState.Failed, "system subtree override rejected");
            var project = Path.Join(root, "project");
            Write(Path.Join(project, "pyproject.toml"));
            environment["PIP_CACHE_DIR"] = project;
            await pip.CleanAsync();
            Check(pip.State == DiskSpaceItemState.Failed, "project override rejected");
            environment["PIP_CACHE_DIR"] = Path.Join(root, "custom pip");
            Check(paths.Resolve("Pip").Single() == environment["PIP_CACHE_DIR"], "pip environment override");
            environment["GRADLE_USER_HOME"] = Path.Join(root, "custom gradle");
            Check(paths.Resolve("Gradle").Single() == Path.Join(environment["GRADLE_USER_HOME"], "caches"), "Gradle home override");
            environment["CARGO_HOME"] = Path.Join(root, "custom cargo");
            Check(paths.Resolve("Cargo").Single().EndsWith(@"custom cargo\registry\cache"), "Cargo home override");
            environment["GOCACHE"] = "off";
            Check(paths.Resolve("GoBuild").Count == 0, "disabled Go cache");
            environment["PLAYWRIGHT_BROWSERS_PATH"] = "0";
            Check(paths.Resolve("Playwright").Count == 0, "project-local Playwright browsers skipped");
            environment["UV_CACHE_DIR"] = Path.Join(root, "custom uv");
            Check(paths.Resolve("Uv").Single() == environment["UV_CACHE_DIR"], "uv environment override");
            environment["CONDA_PKGS_DIRS"] = Path.Join(root, "conda1") + ";" + Path.Join(root, "conda2");
            var condaResolved = paths.Resolve("Conda");
            Check(condaResolved.Count == 2
                && condaResolved[0] == Path.Join(root, "conda1")
                && condaResolved[1] == Path.Join(root, "conda2"),
                "CONDA_PKGS_DIRS multi-path override");
            var condaItem = new DeveloperCacheCleanupItem("Conda", paths, () => false);
            Check(condaItem.IsReclaimableUpperBound && !condaItem.IsChecked,
                "Conda cleanup item reports upper bound and defaults unchecked");
            environment["GOPATH"] = Path.Join(root, "gopath1") + Path.PathSeparator + Path.Join(root, "gopath2");
            Check(paths.Resolve("GoMod").Single() == Path.Join(root, "gopath1", "pkg", "mod"), "GOPATH first entry for GoMod");
            environment["GOMODCACHE"] = Path.Join(root, "custom gomod");
            Check(paths.Resolve("GoMod").Single() == environment["GOMODCACHE"], "GOMODCACHE precedence");
            environment["HF_HOME"] = Path.Join(root, "custom hf");
            Check(paths.Resolve("HuggingFace").Single() == Path.Join(root, "custom hf", "hub"), "HF_HOME override");
            environment["HUGGINGFACE_HUB_CACHE"] = Path.Join(root, "custom hf hub");
            Check(paths.Resolve("HuggingFace").Single() == environment["HUGGINGFACE_HUB_CACHE"], "HUGGINGFACE_HUB_CACHE precedence");
            environment["SCOOP_CACHE"] = Path.Join(root, "custom scoop");
            Check(paths.Resolve("PackageManagers").Contains(environment["SCOOP_CACHE"]), "SCOOP_CACHE override");
            File.WriteAllText(Path.Join(user, ".npmrc"), "//registry.example/:_authToken=not-a-real-secret\ncache=" + Path.Join(root, "npm custom") + "\n");
            Check(paths.Resolve("Npm").All(p => p.StartsWith(Path.Join(root, "npm custom"))), "npm user config");
            environment["npm_config_cache"] = Path.Join(root, "npm env");
            Check(paths.Resolve("Npx").Single() == Path.Join(root, "npm env", "_npx"), "npm environment precedence and npx isolation");
            File.WriteAllText(Path.Join(user, ".m2", "settings.xml"), "<settings xmlns=\"http://maven.apache.org/SETTINGS/1.0.0\"><localRepository>${user.home}/custom-maven</localRepository></settings>");
            Check(paths.Resolve("Maven").Single() == Path.Join(user, "custom-maven"), "Maven namespace and home expansion");
            var items = DiskSpaceItemManager.CreateItems();
            Check(items.Select(i => i.NameKey).Distinct().Count() == items.Count, "no duplicate rows");
            var developer = items.Where(i => i.GroupNameKey == DeveloperCacheCleanupItem.DeveloperGroup).Cast<DiskSpaceCleanupItem>().ToList();
            var expectedDefaultChecked = new HashSet<string>(StringComparer.Ordinal)
            {
                "NuGetHttpCacheCleanupName",
                "DeveloperCargoCleanupName",
                "DeveloperVsCodeCleanupName",
                "DeveloperPackageManagersCleanupName",
                "PnpmStoreCleanupName",
                "AppElectronAiEditorsCleanupName",
            };
            foreach (var kind in AiToolVersionCleanup.Kinds)
                expectedDefaultChecked.Add("AiTool" + kind + "CleanupName");
            Check(!DeveloperCachePaths.Kinds.Contains("UnrealEngine", StringComparer.Ordinal),
                "UnrealEngine cleanup kind removed");
            Check(items.All(i => !string.Equals(i.NameKey, "DeveloperUnrealEngineCleanupName", StringComparison.Ordinal)),
                "UnrealEngine cleanup item not registered");
            Check(developer.Count == DeveloperCachePaths.Kinds.Length + 5 + AiToolVersionCleanup.Kinds.Length + 1
                && developer.All(i => !i.HasExplicitCheckedChoice && i.IsChecked == expectedDefaultChecked.Contains(i.NameKey)),
                "NuGet, Docker build cache, virtual disk compact, AI tools, and Electron AI editor caches included with expected default checked states");
            return $"PASS developer: all {DeveloperCachePaths.Kinds.Length} caches measured/cleaned in isolation (UnrealEngine cleanup removed); settings, HF token, sources, IDE backups and installer metadata preserved; locked files/retry, process guard, links, protected/project overrides, npm/Maven/env paths, unique rows and expected default selections";
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
