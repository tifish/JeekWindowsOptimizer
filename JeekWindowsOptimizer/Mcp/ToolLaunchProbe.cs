using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekWindowsOptimizer.Views;
using static JeekWindowsOptimizer.Mcp.DiskSpaceCleanupProbe;

namespace JeekWindowsOptimizer.Mcp;

internal static class ToolLaunchProbe
{
    private static ToolItem Item(Func<ProcessStartInfo, Process?> start, bool wait = false) =>
        new("System", "ServiceManagerName", "ServiceManagerDescription",
            ToolExecutionKind.SystemCommand, "", "", false, wait, false, false)
        {
            StartProcess = start,
        };

    private static Process Shell(string args) =>
        Process.Start(new ProcessStartInfo(Path.Join(Environment.SystemDirectory, "cmd.exe"), args)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Cannot start isolated command interpreter.");

    internal static async Task<string> RunAsync()
    {
        // No window and no commands. Closing the input pipe ends this fixture.
        using var holder = Shell("/d /q");
        var calls = 0;
        var background = false;
        var slow = Item(_ =>
        {
            Interlocked.Increment(ref calls);
            background = !Dispatcher.UIThread.CheckAccess();
            return Process.GetProcessById(holder.Id);
        });
        var ready = Item(_ => Process.GetCurrentProcess());
        var error = 1223;
        var failed = Item(_ => throw new Win32Exception(error));
        var quick = Item(_ => Shell("/d /c exit 0"));
        using var vm = new MainViewModel(probe: true) { IsBusy = false };
        vm.AllToolGroups.Add(new ToolGroup("System", [slow, ready, failed, quick]));
        vm.SelectedTabIndex = 5;
        var window = new MainWindow(probe: true)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Position = new PixelPoint(-30000, -30000),
            ShowInTaskbar = false,
            ShowActivated = false,
            DataContext = vm,
        };
        var savedLanguage = Localizer.Language;
        Button Card(ToolItem item) => window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Command == item.RunCommand);
        async Task Layout() =>
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);

        async Task CheckFastLaunch(ToolItem item)
        {
            var elapsed = Stopwatch.StartNew();
            await item.RunCommand.ExecuteAsync(null);
            Require(elapsed.ElapsedMilliseconds is >= 900 and < 4000 && !item.HasDisplayStatus
                && Card(item).IsEffectivelyEnabled, $"fast launch feedback ({elapsed.ElapsedMilliseconds}ms)");
        }

        try
        {
            window.Show();
            await Layout();
            var card = Card(slow);
            var timer = Stopwatch.StartNew();
            var pending = slow.RunCommand.ExecuteAsync(null);
            Require(slow.IsRunning && !slow.RunCommand.CanExecute(null) && !card.IsEffectivelyEnabled
                && Card(ready).IsEffectivelyEnabled, "only the clicked card must lock immediately");
            await slow.RunCommand.ExecuteAsync(null);
            Require(slow.IsRunning && !pending.IsCompleted, "second invocation released the lock");

            var fast = Task.WhenAll(CheckFastLaunch(ready), CheckFastLaunch(quick));
            Require(ready.IsRunning && quick.IsRunning, "other cards must launch independently");
            await failed.RunCommand.ExecuteAsync(null);
            Require(!failed.IsRunning && failed.RunCommand.CanExecute(null)
                && failed.DisplayStatus == Localizer.Get("ToolLaunchCancelled"), "cancelled elevation");

            foreach (var language in new[] { "en", "zh" })
            {
                Localizer.Language = language;
                foreach (var item in vm.AllToolGroups[0].Items)
                    item.NotifyLanguageChanged();
                foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
                foreach (var width in new[] { 1220, 980 })
                {
                    window.RequestedThemeVariant = theme;
                    window.Width = width;
                    await Layout();
                    var label = card.GetVisualDescendants().OfType<TextBlock>().Single(t =>
                        t.IsEffectivelyVisible && (t.Classes.Contains("tool-compact-status")
                            || t.Classes.Contains("tool-run-text")));
                    Require(label.Text == (language == "zh" ? "启动中…" : "Launching…")
                        && label.Classes.Contains("tool-compact-status") == (width < 1150)
                        && label.ActualThemeVariant == theme && label.Foreground != null
                        && label.TextLayout.Width <= label.Bounds.Width + 1
                        && Card(failed).GetVisualDescendants().OfType<TextBlock>().Any(t =>
                            t.IsEffectivelyVisible && t.Text == (language == "zh" ? "已取消启动。" : "Launch cancelled.")),
                        $"launch and failure labels {language}/{theme}/{width}");
                }
            }

            Localizer.Language = savedLanguage;
            await fast.WaitAsync(TimeSpan.FromSeconds(4));
            Require(slow.IsRunning, "ready window and immediate exit must recover before timeout");
            error = 2;
            await failed.RunCommand.ExecuteAsync(null);
            Require(failed.DisplayStatus == string.Format(Localizer.Get("ToolNotFound"), failed.Target)
                && Card(failed).IsEffectivelyEnabled, "missing executable");
            var command = Item(_ => Shell("/d /c exit 1"), wait: true);
            await command.RunCommand.ExecuteAsync(null);
            Require(command.DisplayStatus == Localizer.Get("ToolFailed") && !command.IsRunning,
                "nonzero exit of a wait-for-exit command");

            await pending.WaitAsync(TimeSpan.FromSeconds(6));
            Require(timer.ElapsedMilliseconds is >= 4900 and < 8000 && !holder.HasExited && background
                && calls == 1 && !slow.IsRunning && !slow.HasDisplayStatus && card.IsEffectivelyEnabled
                && slow.RunLabel == Localizer.Get("RunTool"), $"timeout recovery ({timer.ElapsedMilliseconds}ms, {calls} starts)");
            return $"PASS: immediate per-card lock, one background start, concurrent window/exit, timeout {timer.ElapsedMilliseconds}ms, cancellation, missing file, exit code, EN/ZH x light/dark x normal/compact";
        }
        finally
        {
            holder.StandardInput.Close();
            Localizer.Language = savedLanguage;
            window.DataContext = null;
            window.Close();
        }
    }
}
