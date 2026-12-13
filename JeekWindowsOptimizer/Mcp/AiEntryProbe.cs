using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using JeekTools;
using JeekTools.Agents;
using static JeekWindowsOptimizer.Mcp.DiskSpaceCleanupProbe;

namespace JeekWindowsOptimizer.Views;

public partial class MainWindow
{
    internal async Task<JsonObject> ProbeAssistantAsync(MainViewModel vm)
    {
        using var status = vm.BeginProbe();
        vm.EnsureDiskSpaceItems();
        await vm.EnsureStartupItemsAsync();
        var host = new MainWindow(probe: true);
        var first = new AiSessionProbe();
        var second = new AiSessionProbe("second");
        var runtime = new AgentRuntime(new([first, second]), first);
        var temp = Directory.CreateTempSubdirectory("jwo-ai-settings-");
        var path = Path.Combine(temp.FullName, "settings.json");
        var roaming = new RoamingSettings();
        var json = OptimizerJsonContext.Default.RoamingSettings;
        string clipboard = "";
        var model = new AiAssistantViewModel(runtime, roaming.Assistant, () =>
            Require(JsonSettingsFile.TryMergeAndWrite<RoamingSettings>(path, new(), roaming, _ => { }, true, json, out _),
                "Could not save isolated preferences"), temp.FullName);
        var service = host._assistant = new(host, vm, model, text =>
        {
            clipboard = text;
            return Task.CompletedTask;
        });
        async Task Click()
        {
            host.AssistantButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await host.AssistantClick;
        }

        try
        {
            await Click();
            var session = model.Controller.Session;
            Require(session != null && model.CanSend && first.Launches.Count == 1, "Main button did not auto-start");
            await Click();
            Require(session == model.Controller.Session, "Main button replaced a running session");
            host.AiSettingsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var settings = service.SettingsForProbe!;
            settings.UpdateLayout();
            var boxes = settings.GetVisualDescendants().OfType<ComboBox>().ToArray();
            boxes[0].SelectedIndex = 1;
            model.KeepSession = true;
            model.FontSize = 18;
            boxes[1].SelectedIndex = 1;
            Require(JsonSettingsFile.TryLoad(path, json, out var saved), "Could not read isolated preferences");
            var restored = new AiAssistantViewModel(runtime, saved.Assistant, () => { });
            await restored.DiscoverAsync();
            Require(restored is { Provider.Id: "second", Mode.Value: AgentLaunchMode.ExternalTerminal,
                KeepSession: true, FontSize: 18 }, "Settings round trip failed");
            await restored.Controller.DisposeAsync();
            boxes[1].SelectedIndex = 0;
            settings.Close();
            await Click();
            Require(model.Controller.Selection?.ProviderId == "second" && model.CanSend && session != model.Controller.Session,
                "New default agent not applied");
            await service.InvokeAsync("ai_close", new());
            session = model.Controller.Session;
            await Click();
            Require(session != null && session == model.Controller.Session, "Keep session failed");

            var items = AiItemContext.Items(vm).DistinctBy(i => i.Kind).ToArray();
            Require(items.Length == 8, $"Expected eight card kinds, found {items.Length}");
            foreach (var item in items)
            {
                host.AskAssistant(new Button { DataContext = item.Item }, new RoutedEventArgs(Button.ClickEvent));
                await host.AssistantClick;
                var context = await service.InvokeAsync("assistant_get_context", new());
                Require(context["id"]?.ToString() == item.Id && model.CanSend && model.Draft.Length > 0
                    && model.Draft.Contains(context["title"]!.ToString()) && model.Controller.Session == session,
                    $"Card failed: {item.Kind}");
            }
            model.KeepSession = false;
            await service.InvokeAsync("ai_close", new());
            Require(model.Controller.Session == null, "Close did not stop session");
            foreach (var mode in new[] { AgentLaunchMode.ExternalTerminal, AgentLaunchMode.Desktop, AgentLaunchMode.Ide })
            {
                model.Mode = model.Modes.Single(m => m.Value == mode);
                await Click();
                Require(first.Launches.Last() == mode && !model.Running && service.AssistantForProbe?.IsVisible != true,
                    $"External route failed: {mode}");
            }
            await service.OpenAsync(items[0]);
            Require(clipboard == model.Draft && clipboard.Length > 0, "External draft missing");
            second.Installed = false;
            await Click();
            Require(model.Controller.Selection?.ProviderId == "echo" && model.CanSend, "Fallback failed");
            await service.InvokeAsync("ai_close", new());
            first.Installed = false;
            await Click();
            Require(service.SettingsForProbe?.IsVisible == true && service.AssistantForProbe?.IsVisible != true
                && !model.Running, "Missing agents must open preferences");
            return new() { ["pass"] = true, ["autoStart"] = true, ["reuse"] = true, ["persistence"] = true,
                ["externalModes"] = 3, ["fallback"] = true, ["noAgent"] = true,
                ["cards"] = string.Join(",", items.Select(i => i.Kind)) };
        }
        finally
        {
            service.Shutdown();
            host.Close();
            temp.Delete(true);
        }
    }
}

internal sealed partial class AiAssistantService
{
    internal AiSettingsWindow? SettingsForProbe => _settings;
    internal AiAssistantWindow? AssistantForProbe => _window;
}
