using System.Diagnostics;
using JeekTools.Agents;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace JeekWindowsOptimizer.Views;

internal partial class AiSettingsWindow : Window
{
    internal AiSettingsWindow(AiAssistantViewModel model)
    {
        InitializeComponent();
        DataContext = model;
    }

    private void EditConfig(object? sender, RoutedEventArgs e)
    {
        var model = (AiAssistantViewModel)DataContext!;
        try
        {
            var path = model.ConfigPath;
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var writer = new StreamWriter(File.Open(path, FileMode.CreateNew, FileAccess.Write));
                writer.Write(new AgentRegistryConfig().ToJson());
            }
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception)
            {
                Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { path } });
            }
        }
        catch (Exception ex) { model.Error = ex.Message; }
    }

    private async void Refresh(object? sender, RoutedEventArgs e) =>
        await ((AiAssistantViewModel)DataContext!).DiscoverAsync(true);
}
