using System.Security.Principal;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Jeek.Avalonia.Localization;
using JeekTools.Agents;
using JeekWindowsOptimizer.Mcp;

namespace JeekWindowsOptimizer.Views;

internal sealed class AiAssistantService(MainWindow main, MainViewModel vm)
{
    private AiAssistantWindow? _window;
    private readonly AiAssistantViewModel _model = new();
    private (string Kind, string Id)? _key;
    private AiItemContext? Current => _key is { } key ? Find(key.Kind, key.Id) : null;
    private AiItemContext? Find(string kind, string id) => AiItemContext.Items(vm).FirstOrDefault(
        x => x.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase) && x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    internal static readonly bool Elevated = IsAdministrator();
    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "JeekWindowsOptimizer", "Agent");
    internal static string Workspace => Path.Combine(Root, McpAdapterRegistration.InstanceId);
    internal static readonly McpServerDefinition Server = new("jeek-windows-optimizer",
        new(McpAdapterRegistry.AdapterPath,
#if DEBUG
            ["--surface", "debug", "--app", Environment.ProcessPath!]
#else
            []
#endif
        ), new(McpApprovalMode.AllowServer, DebugMcpContract.BuildToolList().Select(t => t!["name"]!.ToString()).ToArray()));

    internal static string EnsureWorkspace(string? root = null)
    {
        var body = "# JeekWindowsOptimizer\n\n" + Localizer.Get("AiInstructions") + "\n\n" +
            string.Join(", ", Server.Approval.Tools!) + "\n";
        return new McpConfigManager("JeekWindowsOptimizer").EnsureWorkspace(root ?? Root,
            new AgentWorkspaceContent(McpAdapterRegistration.InstanceId, body, Server));
    }

    private static JsonObject WorkspaceProbe()
    {
        var temp = Directory.CreateTempSubdirectory("jwo-agent-");
        try
        {
            var dir = EnsureWorkspace(temp.FullName);
            var ok = File.ReadAllText(Path.Combine(dir, "AGENTS.md")).Contains("assistant_get_context")
                && File.ReadAllText(Path.Combine(dir, "CLAUDE.md")).Contains("AGENTS.md")
                && File.Exists(McpAdapterRegistry.AdapterPath);
#if DEBUG
            ok &= Server.Command.Arguments.SequenceEqual(new[] { "--surface", "debug", "--app", Environment.ProcessPath! });
#else
            ok &= !Server.Command.HasArguments;
#endif
            foreach (var target in McpConfigCatalog.All)
            {
                var content = File.ReadAllText(target.ResolvePath(dir));
                if (target.Format == McpConfigCatalog.ConfigFormat.Toml)
                    ok &= content.Contains(McpConfigCatalog.BuildTomlEntry(target, Server));
                else
                {
                    var entry = JsonNode.Parse(content)![target.JsonRootKey!]![Server.Name]!;
                    ok &= JsonNode.DeepEquals(entry, McpConfigCatalog.BuildJsonEntry(target, Server.Command));
                }
            }
            return new() { ["pass"] = ok, ["count"] = McpConfigCatalog.All.Count,
                ["adapter"] = Server.Command.Command, ["arguments"] = string.Join(" ", Server.Command.Arguments) };
        }
        finally { temp.Delete(true); }
    }

    public void Open()
    {
        if (_window == null)
        {
            _window = new(_model, () => Current, LocateCurrent, Clear);
            Localizer.LanguageChanged += RefreshLanguage;
        }
        Refresh();
        if (!_window.IsVisible) _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        _ = _model.DiscoverAsync();
    }

    private void RefreshLanguage(object? sender, EventArgs e)
    {
        Refresh();
        _model.Relocalize();
    }

    private void Refresh()
    {
        try { EnsureWorkspace(); }
        catch (Exception ex) { _model.Error = ex.Message; }
        _model.UpdateContext(Current);
    }

    public void Prepare(AiItemContext item)
    {
        _key = (item.Kind, item.Id);
        Open();
        _model.UpdateContext(item, true);
    }

    private void Clear()
    {
        _key = null;
        _model.UpdateContext(null, true);
    }

    private async Task<bool> LocateCurrent() => Current is { } item && await main.LocateAsync(item);

    public void Shutdown()
    {
        Localizer.LanguageChanged -= RefreshLanguage;
        _window?.Shutdown();
        _ = _model.Controller.DisposeAsync();
    }

    private JsonObject Status()
    {
        var context = Current?.Snapshot();
        return new()
        {
            ["open"] = _window?.IsVisible == true, ["provider"] = _model.Provider?.Id,
            ["mode"] = _model.Mode?.Value.ToString(), ["session"] = _model.State,
            ["running"] = _model.Controller.Session != null, ["administrator"] = Elevated,
            ["workspace"] = Workspace, ["hasContext"] = context != null, ["title"] = context?["title"]?.ToString(),
            ["kind"] = context?["kind"]?.ToString(), ["id"] = context?["id"]?.ToString(),
            ["state"] = context?["state"]?.ToString(), ["group"] = context?["group"]?.ToString(),
            ["mcpListening"] = DebugMcpServer.IsListening, ["canSend"] = _model.CanSend,
            ["hasDraft"] = !string.IsNullOrWhiteSpace(_model.Draft),
            ["fontSize"] = _model.FontSize, ["keepSession"] = _model.KeepSession
        };
    }

    public async Task<JsonObject> InvokeAsync(string name, JsonObject args)
    {
        switch (name)
        {
            case "ai_workspace_probe": return WorkspaceProbe();
            case "ai_session_probe": return await AiSessionProbe.RunAsync();
            case "assistant_get_context": return Current?.Snapshot() ?? new() { ["hasContext"] = false };
            case "ai_list_agents":
                await _model.DiscoverAsync(true);
                return new() { ["agents"] = _model.AgentList() };
            case "ai_status": await _model.DiscoverAsync(); break;
            case "ai_open": Open(); await _model.DiscoverAsync(); break;
            case "ai_close":
                if (_window?.IsVisible == true) await _window.HideAssistantAsync();
                break;
            case "ai_stop": await _model.StopAsync(); break;
            case "assistant_locate_item":
            case "ai_prepare_question":
                var kind = args["kind"]?.ToString().ToLowerInvariant() ?? "";
                if (kind == "startup") await vm.EnsureStartupItemsAsync();
                if (kind is "cleanup" or "hibernation" or "relocation") vm.EnsureDiskSpaceItems();
                if (Find(kind, args["id"]?.ToString() ?? "") is not { } item)
                    return new() { ["error"] = "Item not found" };
                if (name == "assistant_locate_item")
                    return new() { ["located"] = await main.LocateAsync(item), ["tab"] = vm.SelectedTabIndex };
                Prepare(item);
                var generatedDraft = _model.Draft;
                await _model.DiscoverAsync();
                var status = Status();
                status["draft"] = generatedDraft;
                return status;
        }
        return Status();
    }
}
