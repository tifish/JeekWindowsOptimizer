using Avalonia.Controls;
using Avalonia.Interactivity;
using Jeek.Avalonia.Localization;
using JeekTools.Agents.Avalonia;
using JeekTools.Agents.Windows;

namespace JeekWindowsOptimizer.Views;

internal partial class AiSettingsWindow : Window
{
    internal AiSettingsWindow(AiAssistantViewModel model)
    {
        InitializeComponent();
        DataContext = model;
    }

    private async void EditConfig(object? sender, RoutedEventArgs e)
    {
        var model = (AiAssistantViewModel)DataContext!;
        try
        {
            var isZh = Localizer.Language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;
            var (baseline, t3Ids) = WindowsAgents.LoadBaseline(discoverT3Acp: true);
            var saved = await AgentConfigDialog.ShowAsync(
                this,
                store: model.SharedStore,
                baseline: baseline,
                t3ProviderIds: t3Ids,
                defaultDiscoverT3Acp: true,
                resolveDetectedPath: model.ResolveDetectedExecutablePath,
                strings: isZh ? AgentConfigStrings.ZhCn : AgentConfigStrings.English,
                initialProviderId: model.Provider?.Id);
            if (saved)
                await model.InvalidateConfigAsync();
        }
        catch (Exception ex) { model.Error = ex.Message; }
    }

    private async void Refresh(object? sender, RoutedEventArgs e) =>
        await ((AiAssistantViewModel)DataContext!).DiscoverAsync(true);
}