using System.Text.Json.Nodes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Jeek.Avalonia.Localization;
using JeekTools.Agents;
using JeekTools.Agents.Windows;

namespace JeekWindowsOptimizer.Views;

internal sealed record AiMode(AgentLaunchMode Value, AgentProviderInfo Info)
{
    public override string ToString() => Localizer.Get("Ai" + Value) + (Info.Availability switch
    {
        AgentAvailability.InstallerAvailable => " · " + Localizer.Get("AiInstaller"),
        AgentAvailability.WebLauncher => " · Web",
        _ => Info.IsAvailable ? "" : " · " + Localizer.Get("AiMissing")
    });
}

internal sealed record AiProvider(string Id, string Name, AiMode[] Modes)
{
    public override string ToString() => Name + " · " + Localizer.Get(Modes.Any(m => m.Info.IsAvailable) ? "AiAvailable" : "AiMissing");
}

internal sealed partial class AiAssistantViewModel : ObservableObject
{
    private readonly AgentRuntime _runtime = WindowsAgents.Create(piExtension:
        Path.Combine(JeekTools.AppPaths.ProgramDir, "Data", "AgentSupport", "Pi", "optimizer-mcp.ts"));
    internal AgentSessionController Controller { get; }
    private Task? _discovery;
    private string? _generated;
    private bool _refreshing;
    private static AiPreferences Settings => AppSettingsStore.Roaming.Assistant;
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
    [ObservableProperty] public partial bool Available { get; set; }
    [ObservableProperty] public partial string Hint { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "";
    internal string State { get; private set; } = "Idle";
    public string Permission => Localizer.Get(AiAssistantService.Elevated ? "AiAdmin" : "AiStandard");
    public string Mcp => Localizer.Get(JeekWindowsOptimizer.Mcp.DebugMcpServer.IsListening && File.Exists(AiAssistantService.Server.Command.Command) ? "AiMcp" : "AiMcpMissing");

    public AiAssistantViewModel()
    {
        _refreshing = true;
        FontSize = Math.Clamp(Settings.FontSize, 10, 28);
        KeepSession = Settings.KeepSession;
        _refreshing = false;
        Controller = new(_runtime);
        Controller.Stopped += (reason, code, detail) =>
        {
            if (reason != AgentStopReason.Exited) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (Controller.Session != null || Busy) return;
                SetState("Exited", $" ({code})");
                if (code != 0 && detail != null) Error = detail;
            });
        };
        SetState("Idle");
    }

    private void SetState(string state, string extra = "")
    {
        State = state;
        Running = Controller.Session != null;
        Status = Localizer.Get("Ai" + state) + extra;
        if (Running) Status += " · " + Controller.Selection?.ProviderId;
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
        if (!force && Providers.Length > 0) return Task.CompletedTask;
        return _discovery = DiscoverCoreAsync(force);
    }

    private async Task DiscoverCoreAsync(bool force)
    {
        try
        {
            var infos = await _runtime.DiscoverAsync(force);
            _refreshing = true;
            var id = Provider?.Id ?? Settings.Provider;
            Providers = infos.GroupBy(i => i.Provider.Id).Select(g => new AiProvider(g.Key,
                g.First().Provider.DisplayName, g.SelectMany(i => i.Surface.LaunchModes.Select(m => new AiMode(m, i))).ToArray())).ToArray();
            Provider = Providers.FirstOrDefault(p => p.Id == id) ??
                Providers.FirstOrDefault(p => p.Modes.Any(m => m.Value == AgentLaunchMode.EmbeddedTerminal && m.Info.IsAvailable))
                ?? Providers.FirstOrDefault(p => p.Modes.Any(m => m.Info.IsAvailable)) ?? Providers.FirstOrDefault();
            if (Provider == null) Hint = Localizer.Get("AiInstall");
        }
        catch (Exception ex) { Error = ex.Message; }
        finally { _refreshing = false; }
    }

    public void Relocalize()
    {
        OnPropertyChanged(nameof(Permission));
        OnPropertyChanged(nameof(Mcp));
        SetState(State);
        _ = DiscoverAsync(true);
    }

    partial void OnProviderChanged(AiProvider? value)
    {
        if (value == null) return;
        Modes = value.Modes;
        Mode = Modes.FirstOrDefault(m => m.Value.ToString() == Settings.Mode)
            ?? Modes.FirstOrDefault(m => m.Info.IsAvailable) ?? Modes.First();
        UpdateHint();
        Save();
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
        Settings.Provider = Provider?.Id;
        Settings.Mode = Mode?.Value.ToString();
        Settings.FontSize = FontSize;
        Settings.KeepSession = KeepSession;
        AppSettingsStore.SaveRoaming();
    }

    private void UpdateHint()
    {
        CanSend = Running && Controller.Selection?.ProviderId == Provider?.Id && Mode?.Value == AgentLaunchMode.EmbeddedTerminal;
        Available = Mode?.Info.IsAvailable == true;
        Hint = Mode?.Info.Availability == AgentAvailability.InstallerAvailable ? Localizer.Get("AiInstallerHint") :
            !Available ? Localizer.Get("AiInstall") + "\n" + Mode?.Info.InstallHint :
            Localizer.Get(Mode?.Value == AgentLaunchMode.EmbeddedTerminal ? "AiReady" : "AiExternalHint")
            + (Mode?.Info.Surface.Capabilities.SupportsWorkspace == false ? "\n" + AiAssistantService.Workspace : "");
    }

    internal JsonArray AgentList() => new(Providers.Select(p => (JsonNode)new JsonObject
    {
        ["id"] = p.Id, ["name"] = p.Name,
        ["modes"] = new JsonArray(p.Modes.Select(m => (JsonNode)new JsonObject
        {
            ["mode"] = m.Value.ToString(), ["available"] = m.Info.IsAvailable, ["availability"] = m.Info.Availability.ToString()
        }).ToArray())
    }).ToArray());

    internal async Task StartAsync(AgentTerminalControl terminal)
    {
        if (Busy || Provider == null || Mode == null || !Available) return;
        Busy = true;
        Error = "";
        try
        {
            Save();
            var request = new AgentLaunchRequest(Provider.Id, Mode.Value, AiAssistantService.EnsureWorkspace(),
                AiAssistantService.Server, Columns: terminal.Columns, Rows: terminal.Rows);
            SetState("Starting");
            var result = await Controller.StartAsync(request);
            if (result.Status == AgentLaunchStatus.Cancelled) return;
            if (result.Session is { } session && session == Controller.Session)
            {
                terminal.Connect(session);
                SetState("Running");
            }
            else if (result.Status is AgentLaunchStatus.ExternalOpened or AgentLaunchStatus.InstallerOpened)
                SetState(result.Status == AgentLaunchStatus.InstallerOpened ? "Installer" : "External");
            else
            {
                SetState("Failed");
                Error = result.Message ?? "";
            }
        }
        catch (Exception ex) { Error = ex.Message; SetState("Failed"); }
        finally { Busy = false; }
    }

    internal async Task StopAsync()
    {
        await Controller.StopAsync();
        SetState("Idle");
    }
}
