using System.Text.Json.Nodes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Jeek.Avalonia.Localization;
using JeekTools;
using JeekTools.Agents;
using JeekTools.Agents.Acp;
using JeekTools.Agents.Avalonia;
using JeekTools.Agents.Windows;
using ZLogger;

namespace JeekWindowsOptimizer.Views;

internal sealed record AiMode(AgentLaunchMode Value, AgentProviderInfo Info)
{
    public bool Usable => Info.IsAvailable && Info.Availability != AgentAvailability.InstallerAvailable;
    public override string ToString() => Localizer.Get("Ai" + Value) + (Info.Availability switch
    {
        AgentAvailability.InstallerAvailable => " · " + Localizer.Get("AiInstaller"),
        AgentAvailability.WebLauncher => " · Web",
        _ => Info.IsAvailable ? "" : " · " + Localizer.Get("AiMissing")
    });
}

internal sealed record AiProvider(string Id, string Name, AiMode[] Modes)
{
    public override string ToString() => Name + " · " + Localizer.Get(Modes.Any(m => m.Usable) ? "AiAvailable" : "AiMissing");
}

internal sealed partial class AiAssistantViewModel : ObservableObject
{
    private static readonly string PiExtension = Path.Combine(AppPaths.ProgramDir, "Data", "AgentSupport", "Pi", "optimizer-mcp.ts");
    private readonly bool _fixedRuntime;
    private readonly IAgentConfigStore? _sharedStore;
    private readonly bool _discoverT3Acp;
    private (string Path, DateTime Modified, long Size, string SharedStamp, string T3Path, DateTime T3Modified, long T3Size)? _stamp;
    internal string ConfigPath => Path.Combine(_workspaceRoot ?? AppSettingsStore.CurrentRoamingConfigDir, "Agents.json");
    internal IAgentConfigStore SharedStore => _sharedStore ?? SharedAgentConfigStore.Open();
    public string SharedConfigDirectory =>
        (_sharedStore as DirectoryAgentConfigStore)?.DirectoryPath ?? SharedAgentConfigStore.DefaultDirectory;
    internal AgentRuntime Runtime { get; private set; }
    internal AgentSessionController Controller { get; private set; }
    internal event Action? SessionStopped;
    internal static bool IsEmbeddedMode(AgentLaunchMode mode) =>
        mode is AgentLaunchMode.EmbeddedTerminal or AgentLaunchMode.Acp or AgentLaunchMode.Api;
    internal bool CanReuse => Controller.Selection?.ProviderId == Provider?.Id
        && ((Mode?.Value == AgentLaunchMode.EmbeddedTerminal && Controller.Session != null)
            || (Mode?.Value is AgentLaunchMode.Acp or AgentLaunchMode.Api && Controller.AcpSession != null));
    internal bool BrowserMode => Provider?.Id == "deepseek-harness" &&
        Mode?.Value is AgentLaunchMode.EmbeddedTerminal or AgentLaunchMode.ExternalTerminal;
    public bool BrowserSession => Running && Controller.Selection?.ProviderId == "deepseek-harness";
    public bool IsEmbeddedTerminalRunning => Controller.Session != null;
    public bool IsEmbeddedAcpRunning => Controller.AcpSession != null;
    [ObservableProperty] public partial string ConfigNotice { get; set; } = "";
    private Task? _discovery;
    private string? _generated;
    private bool _refreshing;
    private readonly AiPreferences? _isolatedSettings;
    internal AiPreferences Settings => _isolatedSettings ?? AppSettingsStore.Roaming.Assistant;
    private readonly Action _save;
    private readonly string? _workspaceRoot;
    internal string PrepareWorkspace() => AiAssistantService.EnsureWorkspace(Runtime, _workspaceRoot);
    public string AgentName => Providers.FirstOrDefault(p => p.Id == Controller.Selection?.ProviderId && Running)?.Name
        ?? Provider?.Name ?? Localizer.Get("AiAssistant");
    [ObservableProperty] public partial AiProvider[] Providers { get; set; } = [];
    [ObservableProperty] public partial AiProvider? Provider { get; set; }
    [ObservableProperty] public partial AiMode[] Modes { get; set; } = [];
    [ObservableProperty] public partial AiMode? Mode { get; set; }
    [ObservableProperty] public partial bool KeepSession { get; set; }
    [ObservableProperty] public partial int FontSize { get; set; }
    [ObservableProperty] public partial string Draft { get; set; } = "";
    [ObservableProperty] public partial string Summary { get; set; } = "";
    [ObservableProperty] public partial string KindLabel { get; set; } = "";
    [ObservableProperty] public partial bool Linked { get; set; }
    [ObservableProperty] public partial string Error { get; set; } = "";
    [ObservableProperty] public partial bool Busy { get; set; }
    [ObservableProperty] public partial bool Running { get; set; }
    [ObservableProperty] public partial bool CanSend { get; set; }
    [ObservableProperty] public partial string Hint { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "";
    internal string State { get; private set; } = "Idle";
    public string Permission => Localizer.Get(AiAssistantService.Elevated ? "AiAdmin" : "AiStandard");
    public string Mcp => Localizer.Get(JeekWindowsOptimizer.Mcp.DebugMcpServer.IsListening && File.Exists(AiAssistantService.Server.Command.Command) ? "AiMcp" : "AiMcpMissing");

    public AiAssistantViewModel(AgentRuntime? runtime = null, AiPreferences? settings = null, Action? save = null,
        string? workspaceRoot = null, IAgentConfigStore? sharedStore = null, bool? discoverT3Acp = null)
    {
        _fixedRuntime = runtime != null;
        _workspaceRoot = workspaceRoot;
        _sharedStore = sharedStore ?? (workspaceRoot == null ? SharedAgentConfigStore.Open() : null);
        _discoverT3Acp = discoverT3Acp ?? (workspaceRoot == null);
        Runtime = runtime ?? WindowsAgents.Create(piExtension: PiExtension,
            sharedStore: HasSharedFiles(_sharedStore) ? _sharedStore : null,
            discoverT3Acp: _discoverT3Acp);
        _isolatedSettings = settings;
        _save = save ?? (() => AppSettingsStore.SaveRoaming());
        _refreshing = true;
        FontSize = Math.Clamp(Settings.FontSize, 10, 28);
        KeepSession = Settings.KeepSession;
        _refreshing = false;
        Controller = CreateController();
        SetState("Idle");
    }

    private static bool HasSharedFiles(IAgentConfigStore? store) => store switch
    {
        DirectoryAgentConfigStore ds => ds.HasAnyFiles(),
        JsonFileAgentConfigStore js => File.Exists(js.FilePath),
        not null => true,
        _ => false
    };

    private static string GetSharedStamp(IAgentConfigStore? store) => store switch
    {
        DirectoryAgentConfigStore ds => ds.GetStamp(),
        JsonFileAgentConfigStore js => js.GetFileStamp().ToString(),
        _ => ""
    };

    private AgentSessionController CreateController()
    {
        var controller = new AgentSessionController(Runtime);
        controller.Stopped += (reason, code, detail) =>
        {
            if (controller != Controller) return;
            SessionStopped?.Invoke();
            if (reason != AgentStopReason.Exited) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (controller != Controller || Controller.Session != null || Controller.AcpSession != null || Busy) return;
                SetState("Exited", $" ({code})");
                if (code != 0 && detail != null) Error = detail;
            });
        };
        return controller;
    }

    private void SetState(string state, string extra = "")
    {
        State = state;
        Running = Controller.Session != null || Controller.AcpSession != null;
        OnPropertyChanged(nameof(IsEmbeddedTerminalRunning));
        OnPropertyChanged(nameof(IsEmbeddedAcpRunning));
        Status = Localizer.Get("Ai" + state) + extra;
        OnPropertyChanged(nameof(AgentName));
        OnPropertyChanged(nameof(BrowserSession));
        UpdateHint();
    }

    public void UpdateContext(AiItemContext? item, bool replace = false)
    {
        Linked = item != null;
        var data = item?.Snapshot();
        KindLabel = item == null ? "" : Localizer.Get("AiKind" + item.Kind);
        Summary = data == null ? "" : $"{data["title"]} · {data["state"]}";
        if (!replace && Draft != (_generated ?? "")) return;
        Draft = _generated = item == null ? "" : string.Format(Localizer.Get("AiPrompt"), KindLabel,
            data!["title"], data["state"], Localizer.Get("AiQuestion" + item.Kind));
    }

    public Task DiscoverAsync(bool force = false)
    {
        if (_discovery is { IsCompleted: false }) return _discovery;
        return _discovery = DiscoverCoreAsync(force);
    }

    public Task InvalidateConfigAsync()
    {
        _stamp = null;
        return DiscoverAsync(true);
    }

    public string? ResolveDetectedExecutablePath(string providerId, string surfaceId) =>
        Providers.FirstOrDefault(p => p.Id.Equals(providerId, StringComparison.OrdinalIgnoreCase))?
            .Modes.FirstOrDefault(m => m.Info.Surface.Id.Equals(surfaceId, StringComparison.OrdinalIgnoreCase))?
            .Info.ExecutablePath;

    private async Task<AgentRuntime> LoadRuntimeAsync(string path)
    {
        try
        {
            var appStore = new JsonFileAgentConfigStore(path);
            var hasApp = File.Exists(appStore.FilePath);
            var hasShared = HasSharedFiles(_sharedStore);
            var runtime = WindowsAgents.Create(
                piExtension: PiExtension,
                store: hasApp ? appStore : null,
                discoverT3Acp: _discoverT3Acp,
                sharedStore: hasShared ? _sharedStore : null);
            foreach (var target in runtime.Targets.Globals) _ = target.ResolvePaths();
            await runtime.DiscoverAsync();
            ConfigNotice = "";
            return runtime;
        }
        catch (Exception ex)
        {
            LogManager.CreateLogger<AiAssistantViewModel>().ZLogWarning(
                $"Cannot load {path} or shared agents ({ex.GetType().Name}), using built-in agents.");
            ConfigNotice = Localizer.Get("AiConfigInvalid");
            return WindowsAgents.Create(piExtension: PiExtension, discoverT3Acp: _discoverT3Acp);
        }
    }

    private async Task DiscoverCoreAsync(bool force)
    {
        try
        {
            if (!_fixedRuntime)
            {
                var file = new FileInfo(ConfigPath);
                var sharedStamp = GetSharedStamp(_sharedStore);
                var t3 = _discoverT3Acp ? T3CodeAcpDiscovery.GetSettingsStamp() : (Path: "", ModifiedUtc: DateTime.MinValue, Size: -1L);
                var stamp = (file.FullName, file.LastWriteTimeUtc, file.Exists ? file.Length : -1L,
                    sharedStamp, t3.Path, t3.ModifiedUtc, t3.Size);
                if (_stamp != stamp)
                {
                    if (Busy || Controller.Session != null || Controller.AcpSession != null)
                        ConfigNotice = Localizer.Get("AiConfigPending");
                    else
                    {
                        var next = await LoadRuntimeAsync(file.FullName);
                        await Controller.DisposeAsync();
                        Runtime = next;
                        Controller = CreateController();
                        _stamp = stamp;
                        force = false;
                    }
                }
                else if (!force && Providers.Length > 0) return;
            }
            var infos = await Runtime.DiscoverAsync(force);
            _refreshing = true;
            var id = Settings.Provider;
            FontSize = Math.Clamp(Settings.FontSize, 10, 28);
            KeepSession = Settings.KeepSession;
            Providers = infos.GroupBy(i => i.Provider.Id)
                .Where(g => !g.First().Provider.HideWhenUnavailable || g.Any(i => i.IsAvailable))
                .Select(g => new AiProvider(g.Key,
                    g.First().Provider.DisplayName, g.SelectMany(i => i.Surface.LaunchModes.Select(m => new AiMode(m, i)))
                        .OrderByDescending(m => m.Value == AgentLaunchMode.EmbeddedTerminal)
                        .ThenByDescending(m => m.Value == AgentLaunchMode.Acp).ThenByDescending(m => m.Value == AgentLaunchMode.Api)
                        .ToArray()))
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            Provider = Providers.FirstOrDefault(p => p.Id == id) ??
                FirstAvailable() ?? Providers.FirstOrDefault();
            if (Provider == null)
            {
                Modes = [];
                Mode = null;
                Hint = Localizer.Get("AiInstall");
            }
        }
        catch (Exception ex) { Error = ex.Message; }
        finally { _refreshing = false; }
    }

    private static bool Local(AiMode mode) => mode.Usable && mode.Info.Availability != AgentAvailability.WebLauncher;
    private AiProvider? FirstAvailable() => Providers.FirstOrDefault(p => p.Modes.Any(Local));

    internal bool SelectAvailable()
    {
        if (Mode is { Usable: true } selected && (Local(selected) ||
            (Settings.Provider == Provider?.Id && Settings.Mode == selected.Value.ToString()))) return true;
        _refreshing = true;
        try
        {
            if (Provider?.Modes.Any(Local) != true && FirstAvailable() is { } fallback)
                Provider = fallback;
            if (Modes.FirstOrDefault(Local) is not { } mode) return false;
            Mode = mode;
            return true;
        }
        finally { _refreshing = false; }
    }

    public void Relocalize()
    {
        OnPropertyChanged(nameof(Permission));
        OnPropertyChanged(nameof(Mcp));
        SetState(State);
        if (ConfigNotice.Length > 0) _stamp = null;
        _ = DiscoverAsync(true);
    }

    partial void OnProviderChanged(AiProvider? value)
    {
        if (value == null) return;
        OnPropertyChanged(nameof(AgentName));
        Modes = value.Modes;
        Mode = Modes.FirstOrDefault(m => value.Id == Settings.Provider && m.Value.ToString() == Settings.Mode)
            ?? Modes.FirstOrDefault(m => m.Usable) ?? Modes.First();
        UpdateHint();
    }

    partial void OnModeChanged(AiMode? value)
    {
        UpdateHint();
        if (value != null) Save();
    }
    partial void OnKeepSessionChanged(bool value) => Save();
    partial void OnFontSizeChanged(int value) => Save();

    private void Save()
    {
        if (_refreshing) return;
        var settings = Settings;
        settings.Provider = Provider?.Id;
        settings.Mode = Mode?.Value.ToString();
        settings.FontSize = FontSize;
        settings.KeepSession = KeepSession;
        _save();
    }

    private void UpdateHint()
    {
        CanSend = CanReuse && !BrowserMode;

        Hint = Mode?.Info.Availability == AgentAvailability.InstallerAvailable ? Localizer.Get("AiInstallerHint") + "\n" + Mode.Info.InstallHint :
            Mode?.Usable != true ? Localizer.Get("AiInstall") + "\n" + Mode?.Info.InstallHint :
            Localizer.Get(BrowserMode ? "AiBrowser" : IsEmbeddedMode(Mode.Value) ? "AiReady" : "AiExternalHint")
            + (Mode?.Info.Surface.Capabilities.SupportsWorkspace == false ? "\n" + string.Format(Localizer.Get("AiManualWorkspace"), AiAssistantService.Workspace) : "");
    }

    internal JsonArray AgentList() => new(Providers.Select(p => (JsonNode)new JsonObject
    {
        ["id"] = p.Id, ["name"] = p.Name,
        ["modes"] = new JsonArray(p.Modes.Select(m => (JsonNode)new JsonObject
        {
            ["mode"] = m.Value.ToString(), ["available"] = m.Usable, ["availability"] = m.Info.Availability.ToString()
        }).ToArray())
    }).ToArray());

    internal async Task StartAsync(AgentTerminalControl? terminal, AcpChatView? acpChat = null)
    {
        if (Busy || Provider == null || Mode?.Usable != true) return;
        if (Mode.Value == AgentLaunchMode.EmbeddedTerminal && terminal == null)
            throw new InvalidOperationException(Localizer.Get("AiFailed"));
        if (Mode.Value is AgentLaunchMode.Acp or AgentLaunchMode.Api && acpChat == null)
            throw new InvalidOperationException(Localizer.Get("AiFailed"));
        if (!IsEmbeddedMode(Mode.Value) && (terminal != null || acpChat != null))
            throw new InvalidOperationException(Localizer.Get("AiFailed"));
        Busy = true;
        Error = "";
        try
        {
            var request = new AgentLaunchRequest(Provider.Id, Mode.Value, PrepareWorkspace(),
                AiAssistantService.Server, SurfaceId: Mode.Info.Surface.Id, Columns: terminal?.Columns ?? 100, Rows: terminal?.Rows ?? 30);
            SetState("Starting");
            var result = await Controller.StartAsync(request);
            if (result.Status == AgentLaunchStatus.Cancelled) return;
            if (result.Session is { } session && session == Controller.Session)
            {
                acpChat?.AttachSession(null);
                terminal!.Connect(session);
                SetState("Running");
            }
            else if (result.AcpSession is { } acpSession && acpSession == Controller.AcpSession)
            {
                terminal?.Disconnect();
                acpChat!.AttachSession(acpSession);
                SetState("Running");
            }
            else if (result.Status == AgentLaunchStatus.ExternalOpened)
                SetState("External");
            else
            {
                SetState("Failed");
                Error = result.Message ?? Localizer.Get("AiFailed");
            }
        }
        catch (Exception ex) { Error = ex.Message; SetState("Failed"); }
        finally { Busy = false; }
    }

    internal async Task SendDraftAsync(AgentTerminalControl terminal)
    {
        if (!CanSend || Busy || string.IsNullOrWhiteSpace(Draft)) return;
        if (Controller.AcpSession is { } acpSession)
        {
            try
            {
                await acpSession.SendPromptAsync([AcpPromptContent.FromText(Draft)]);
            }
            catch (Exception ex)
            {
                Error = ex.Message;
            }
            return;
        }
        terminal.Focus();
        terminal.Send(Draft.ReplaceLineEndings(" ") + "\r");
    }

    internal async Task StopAsync()
    {
        await Controller.StopAsync();
        SetState("Idle");
    }
}