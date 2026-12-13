using System.Text.Json.Nodes;
using JeekTools.Agents;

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
            return new()
            {
                ["pass"] = missing && custom && disabled && targets && modes && managed && safe && fallback && recovered && browserOnly,
                ["defaults"] = missing, ["custom"] = custom, ["disabled"] = disabled, ["targets"] = targets,
                ["deepSeekModes"] = modes, ["managedPatch"] = managed, ["unmanagedSkipped"] = safe,
                ["browserOnly"] = browserOnly, ["fallback"] = fallback, ["recovered"] = recovered
            };
        }
        finally
        {
            await model.Controller.DisposeAsync();
            root.Delete(true);
        }
    }
}
