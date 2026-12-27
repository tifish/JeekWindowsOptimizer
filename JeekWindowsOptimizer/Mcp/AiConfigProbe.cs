using System.Text.Json.Nodes;
using JeekTools.Agents;
using JeekTools.Agents.Windows;

namespace JeekWindowsOptimizer.Views;

internal static class AiConfigProbe
{
    internal static async Task<JsonObject> RunAsync()
    {
        const string harness = "deepseek-harness";
        const AgentLaunchMode embedded = AgentLaunchMode.EmbeddedTerminal;
        var root = Directory.CreateTempSubdirectory("jwo-config-");
        var model = new AiAssistantViewModel(settings: new() { Provider = harness, Mode = embedded.ToString() },
            save: () => { }, workspaceRoot: root.FullName);
        try
        {
            await model.DiscoverAsync();
            var defaults = model.Providers.Select(p => p.Id).ToArray();
            var original = model.Controller;
            var store = new JsonFileAgentConfigStore(model.ConfigPath);
            var missing = !File.Exists(store.FilePath) && defaults.Contains("pi") && defaults.Contains(harness);
            var probe = new AgentProbeConfig(Paths: [Environment.ProcessPath!]);
            store.Save(new()
            {
                Providers = [
                    new(harness, Surfaces: [new("terminal", Probe: probe)]),
                    new("pi", Enabled: false),
                    new("probe", "Probe", [new("terminal", Probe: probe, Launch: new(Arguments: ["{workspace}"]))])
                ],
                ProjectTargets = [new("probe", Path: ".probe/mcp.json", JsonRootKey: "servers")]
            });
            await model.DiscoverAsync(true);
            var runtime = model.Runtime;
            var dir = model.PrepareWorkspace();
            var plan = await runtime.PlanAsync(new("probe", embedded, dir));
            var custom = original != model.Controller && model.Providers.Any(p => p.Id == "probe" && p.Modes.Any(m => m.Usable))
                && plan?.Command?.Arguments.SequenceEqual([dir]) == true;
            var disabled = model.Providers.All(p => p.Id != "pi");
            var workspace = AiAssistantService.WorkspaceProbe(runtime);
            var targets = workspace["pass"]?.GetValue<bool>() == true &&
                workspace["count"]?.GetValue<int>() == McpConfigCatalog.All.Count + 1 &&
                File.Exists(Path.Combine(dir, ".probe", "mcp.json"));
            var modes = model.Provider?.Id == harness && model.BrowserMode && model.Mode?.Usable == true &&
                model.Modes.Any(m => m.Value == AgentLaunchMode.ExternalTerminal && m.Usable) &&
                model.Modes.Any(m => m.Value == AgentLaunchMode.Desktop && !m.Info.Surface.Capabilities.SupportsWorkspace);
            var request = new AgentLaunchRequest(harness, embedded, dir, AiAssistantService.Server);
            var patch = Path.Combine(dir, ".dsh", "mcp.patch.yml");
            var managed = Path.IsPathFullyQualified(patch) && CordisPatch.ContainsManagedServer(patch, AiAssistantService.Server.Name)
                && (await runtime.PlanAsync(request))?.Command?.Arguments.SequenceEqual(["web", "--port", "0", "--patch", patch]) == true;
            File.AppendAllText(patch, "- insert: !!js 'unmanaged'\n");
            var safe = (await runtime.PlanAsync(request))?.Command?.Arguments.SequenceEqual(["web", "--port", "0"]) == true;
            File.WriteAllText(store.FilePath, "{");
            await model.DiscoverAsync(true);
            var fallback = model.ConfigNotice.Length > 0 && model.Providers.Select(p => p.Id).SequenceEqual(defaults);
            File.Delete(store.FilePath);
            await model.DiscoverAsync();
            var recovered = model.ConfigNotice.Length == 0 && model.Providers.Select(p => p.Id).SequenceEqual(defaults);
            var echo = new AiSessionProbe(harness);
            var browser = new AiAssistantViewModel(new(new([echo]), echo), new(), () => { }, root.FullName);
            await using var controller = browser.Controller;
            await browser.DiscoverAsync();
            var window = new AiAssistantWindow(browser, () => null, () => Task.FromResult(false),
                () => { }, () => { }, () => Task.CompletedTask);
            bool browserOnly;
            try
            {
                await window.EnsureSessionAsync(false);
                await window.EnsureSessionAsync(false);
                browserOnly = browser.BrowserSession && browser.CanReuse && !browser.CanSend && echo.Launches.Count == 1;
            }
            finally { window.Shutdown(); }
            var localAppData = Path.Combine(root.FullName, "Local");
            var hiddenModel = new AiAssistantViewModel(
                WindowsAgents.Create(environment: new IsolatedProbeEnvironment(root.FullName, localAppData)),
                new() { Provider = "gamebuddy" }, () => { }, root.FullName);
            await using var hiddenController = hiddenModel.Controller;
            await hiddenModel.DiscoverAsync();
            var gameBuddyHidden = hiddenModel.Providers.All(p => p.Id != "gamebuddy")
                && hiddenModel.Providers.Any(p => p.Id == "t3-code")
                && hiddenModel.Provider?.Id != "gamebuddy";

            var gameBuddyCmd = Path.Combine(localAppData, "GameBuddy", "data", "t3", "bin", "gamebuddy.cmd");
            var visibleModel = new AiAssistantViewModel(
                WindowsAgents.Create(environment: new IsolatedProbeEnvironment(root.FullName, localAppData, gameBuddyCmd)),
                new() { Provider = "gamebuddy" }, () => { }, root.FullName);
            await using var visibleController = visibleModel.Controller;
            await visibleModel.DiscoverAsync();
            var gameBuddyPlan = await visibleModel.Runtime.PlanAsync(new("gamebuddy", AgentLaunchMode.Desktop, dir));
            var gameBuddyAvailable = visibleModel.Provider is { Id: "gamebuddy", Name: "GameBuddy" }
                && visibleModel.Mode is { Value: AgentLaunchMode.Desktop, Usable: true }
                && visibleModel.Mode.Info.Surface.Capabilities.SupportsWorkspace
                && gameBuddyPlan?.Instructions == "t3 app"
                && visibleModel.Runtime.Catalog["gamebuddy"] is WindowsAgentProvider
                {
                    DesktopAppProfile: { DisplayName: "GameBuddy", CommandName: "gamebuddy app" }
                }
                && visibleModel.Runtime.Targets.Globals.Count(t =>
                    t.Id is "claude-gamebuddy" or "codex-gamebuddy" && t.RequiresProvider == "gamebuddy") == 2;

            var sharedDir = Path.Combine(root.FullName, "shared-agents");
            var sharedStore = SharedAgentConfigStore.Open(sharedDir);
            var codexHome = Path.Combine(root.FullName, "codex-home");
            var editor = AgentConfigEditorState.Load(AgentRegistryConfig.Defaults, sharedStore.Load());
            editor.Providers.Single(p => p.Id == "codex").Environment
                .Add(new EditableEnvironmentEntry { Key = "CODEX_HOME", Value = codexHome });
            var customAcp = editor.AddCustomAcp("Shared ACP");
            customAcp.Surfaces[0].Command = Environment.ProcessPath!;
            customAcp.Surfaces[0].Arguments.Add("--acp-probe");
            sharedStore.Save(editor.BuildOverlay());

            var sharedModel = new AiAssistantViewModel(
                settings: new() { Provider = customAcp.Id, Mode = AgentLaunchMode.Acp.ToString() },
                save: () => { },
                workspaceRoot: Path.Combine(root.FullName, "shared-app"),
                sharedStore: sharedStore,
                discoverT3Acp: false);
            await using var sharedController = sharedModel.Controller;
            await sharedModel.DiscoverAsync();
            var acpPlan = await sharedModel.Runtime.PlanAsync(new(customAcp.Id, AgentLaunchMode.Acp, dir));
            var sharedOk = File.Exists(sharedStore.GetProviderFilePath("codex"))
                && File.Exists(sharedStore.GetProviderFilePath(customAcp.Id))
                && sharedModel.Provider?.Id == customAcp.Id
                && sharedModel.Mode is { Value: AgentLaunchMode.Acp, Usable: true }
                && acpPlan?.Command is { } acpCmd && acpCmd.FileName == Environment.ProcessPath && acpCmd.Arguments.SequenceEqual(["--acp-probe"]);
            return new()
            {
                ["pass"] = missing && custom && disabled && targets && modes && managed && safe && fallback && recovered
                    && browserOnly && gameBuddyHidden && gameBuddyAvailable && sharedOk,
                ["defaults"] = missing, ["custom"] = custom, ["disabled"] = disabled, ["targets"] = targets,
                ["deepSeekModes"] = modes, ["managedPatch"] = managed, ["unmanagedSkipped"] = safe,
                ["browserOnly"] = browserOnly, ["fallback"] = fallback, ["recovered"] = recovered,
                ["gameBuddyHidden"] = gameBuddyHidden, ["gameBuddyAvailable"] = gameBuddyAvailable, ["sharedDir"] = sharedOk
            };
        }
        finally
        {
            await model.Controller.DisposeAsync();
            root.Delete(true);
        }
    }

    private sealed class IsolatedProbeEnvironment(string root, string localAppData, params string[] existingPaths) : AgentProbeEnvironment
    {
        private readonly HashSet<string> _files = new(existingPaths.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);

        public override string? FindProtocolHandler(string scheme) => null;
        public override bool IsUriSchemeRegistered(string scheme) => false;
        public override string Folder(Environment.SpecialFolder folder) =>
            folder == Environment.SpecialFolder.LocalApplicationData ? localAppData : root;
        public override string? Variable(string name) => null;
        public override bool Exists(string path) => _files.Contains(Path.GetFullPath(path));
        public override IEnumerable<string> Files(string directory, string pattern) => [];
        public override string? LinkTarget(string path, bool directory) => null;
    }
}
