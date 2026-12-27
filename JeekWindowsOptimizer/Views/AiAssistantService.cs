using System.Security.Principal;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Jeek.Avalonia.Localization;
using JeekTools.Agents;
using JeekWindowsOptimizer.Mcp;

namespace JeekWindowsOptimizer.Views;

internal sealed partial class AiAssistantService(MainWindow main, MainViewModel vm, AiAssistantViewModel? model = null, Func<string, Task>? copy = null)
{
    private AiAssistantWindow? _window;
    private readonly AiAssistantViewModel _model = model ?? new();
    private AiSettingsWindow? _settings;
    private bool _opening;
    private bool _shutdown;
    private (string Kind, string Id)? _key;
    private AiItemContext? _ephemeralContext;
    private AiItemContext? Current =>
        _ephemeralContext is not null && _key is { } ek && string.Equals(_ephemeralContext.Kind, ek.Kind, StringComparison.OrdinalIgnoreCase) && string.Equals(_ephemeralContext.Id, ek.Id, StringComparison.OrdinalIgnoreCase)
            ? _ephemeralContext
            : (_key is { } key ? Find(key.Kind, key.Id) : null);
    internal AiItemContext? Find(object item) => AiItemContext.Items(vm).FirstOrDefault(x => x.Item == item);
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

    internal static string EnsureWorkspace(AgentRuntime runtime, string? root = null)
    {
        var body = "# JeekWindowsOptimizer\n\n" + Localizer.Get("AiInstructions") + "\n\n" +
            string.Join(", ", Server.Approval.Tools!) + "\n";
        return new McpConfigManager("JeekWindowsOptimizer", targets: runtime.Targets).EnsureWorkspace(root ?? Root,
            new AgentWorkspaceContent(McpAdapterRegistration.InstanceId, body, Server));
    }

    internal static JsonObject WorkspaceProbe(AgentRuntime runtime)
    {
        var temp = Directory.CreateTempSubdirectory("jwo-agent-");
        try
        {
            var dir = EnsureWorkspace(runtime, temp.FullName);
            var ok = File.ReadAllText(Path.Combine(dir, "AGENTS.md")).Contains("assistant_get_context")
                && File.ReadAllText(Path.Combine(dir, "CLAUDE.md")).Contains("AGENTS.md")
                && File.Exists(McpAdapterRegistry.AdapterPath);
#if DEBUG
            ok &= Server.Command.Arguments.SequenceEqual(new[] { "--surface", "debug", "--app", Environment.ProcessPath! });
#else
            ok &= !Server.Command.HasArguments;
#endif
            foreach (var target in runtime.Targets.Projects)
            {
                var path = target.ResolvePath(dir);
                ok &= target.Format switch
                {
                    McpConfigCatalog.ConfigFormat.Json => JsonNode.DeepEquals(
                        JsonNode.Parse(File.ReadAllText(path))?[target.JsonRootKey!]?[Server.Name],
                        McpConfigCatalog.BuildJsonEntry(target, Server.Command)),
                    McpConfigCatalog.ConfigFormat.Toml => File.ReadAllText(path).Contains(McpConfigCatalog.BuildTomlEntry(target, Server)),
                    McpConfigCatalog.ConfigFormat.CordisPatch => CordisPatch.ContainsManagedServer(path, Server.Name),
                    _ => false
                };
            }
            return new() { ["pass"] = ok, ["count"] = runtime.Targets.Projects.Count,
                ["adapter"] = Server.Command.Command, ["arguments"] = string.Join(" ", Server.Command.Arguments) };
        }
        finally { temp.Delete(true); }
    }

    private static void Show(Window window)
    {
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private void ObserveLanguage()
    {
        if (_window == null && _settings == null) Localizer.LanguageChanged += RefreshLanguage;
    }

    internal void OpenSettings()
    {
        ObserveLanguage();
        if (_settings == null)
        {
            _settings = new(_model);
            _settings.Closed += (_, _) =>
            {
                _settings = null;
                if (_window == null) Localizer.LanguageChanged -= RefreshLanguage;
            };
        }
        Show(_settings);
        _ = _model.DiscoverAsync(true);
    }

    private AiAssistantWindow ShowAssistant()
    {
        ObserveLanguage();
        _window ??= new(_model, () => Current, LocateCurrent, Clear, OpenSettings, () => OpenAsync(restart: true));
        Show(_window);
        return _window;
    }

    internal async Task OpenAsync(AiItemContext? item = null, bool restart = false, bool preview = false)
    {
        if (item != null)
        {
            _key = (item.Kind, item.Id);
            _ephemeralContext = item.Kind == "disktree" ? item : null;
            _model.UpdateContext(item, true);
        }
        if (_opening || _shutdown) return;
        _opening = true;
        try
        {
            if (restart && _model.Running) await _model.StopAsync();
            await _model.DiscoverAsync(!preview);
            if (_shutdown) return;
            if (preview)
            {
                Refresh();
                ShowAssistant();
                return;
            }
            if (!_model.SelectAvailable())
            {
                OpenSettings();
                return;
            }
            if (AiAssistantViewModel.IsEmbeddedMode(_model.Mode!.Value))
            {
                if (_model.CanReuse && !restart) Refresh();
                else _model.UpdateContext(Current);
                await ShowAssistant().EnsureSessionAsync(restart);
                return;
            }

            var copied = false;
            if (item != null)
            {
                try
                {
                    if (copy != null) await copy(_model.Draft);
                    else if (main.Clipboard != null) await main.Clipboard.SetTextAsync(_model.Draft);
                    copied = copy != null || main.Clipboard != null;
                }
                catch (Exception) { /* A locked clipboard should not block launching the client. */ }
            }
            if (_shutdown) return;
            await _model.StartAsync(null);
            if (_model.State == "External")
            {
                _window?.Hide();
                var status = item == null ? "AiExternal" : copied ? "AiCopied" : "AiCopyFailed";
                var hint = _model.BrowserMode ? "AiBrowser" :
                    _model.Mode.Info.Surface.Capabilities.SupportsWorkspace ? null : "AiManualWorkspace";
                vm.SetStatus(() => Localizer.Get(status) + (hint == null ? "" : " " + string.Format(Localizer.Get(hint), Workspace)));
            }
            else OpenSettings();
        }
        catch (Exception ex)
        {
            _model.Error = ex.Message;
            if (!_shutdown) OpenSettings();
        }
        finally { _opening = false; }
    }

    private void RefreshLanguage(object? sender, EventArgs e)
    {
        Refresh();
        _model.Relocalize();
    }

    private void Refresh()
    {
        try { _model.PrepareWorkspace(); }
        catch (Exception ex) { _model.Error = ex.Message; }
        _model.UpdateContext(Current);
    }

    private void Clear()
    {
        _key = null;
        _ephemeralContext = null;
        _model.UpdateContext(null, true);
    }

    private async Task<bool> LocateCurrent() => Current is { } item && await main.LocateAsync(item);

    public void Shutdown()
    {
        Localizer.LanguageChanged -= RefreshLanguage;
        _shutdown = true;
        _settings?.Close();
        _window?.Shutdown();
        _ = _model.Controller.DisposeAsync();
    }

    private JsonObject Status()
    {
        var context = Current?.Snapshot();
        return new()
        {
            ["settingsOpen"] = _settings?.IsVisible == true,
            ["defaultProvider"] = _model.Settings.Provider,
            ["defaultMode"] = _model.Settings.Mode,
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
            case "ai_entry_probe": return await main.ProbeAssistantAsync(vm);
            case "ai_config_probe": return await AiConfigProbe.RunAsync();
            case "ai_workspace_probe":
                await _model.DiscoverAsync();
                return WorkspaceProbe(_model.Runtime);
            case "ai_session_probe": return await AiSessionProbe.RunAsync();
            case "assistant_get_context": return Current?.Snapshot() ?? new() { ["hasContext"] = false };
            case "ai_list_agents":
                await _model.DiscoverAsync(true);
                return new() { ["agents"] = _model.AgentList() };
            case "ai_status": await _model.DiscoverAsync(); break;
            case "ai_open": await OpenAsync(preview: true); break;
            case "ai_open_settings": OpenSettings(); await _model.DiscoverAsync(); break;
            case "ai_close_settings": _settings?.Close(); break;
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
                await OpenAsync(item, preview: true);
                var generatedDraft = _model.Draft;
                var status = Status();
                status["draft"] = generatedDraft;
                return status;
        }
        return Status();
    }
}
