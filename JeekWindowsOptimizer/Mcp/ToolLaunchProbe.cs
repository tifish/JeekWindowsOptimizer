using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Rendering.Composition;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekWindowsOptimizer.Views;
using static JeekWindowsOptimizer.Mcp.DiskSpaceCleanupProbe;

namespace JeekWindowsOptimizer.Mcp;

internal static class ToolLaunchProbe
{
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, uint message, nuint wParam, nint lParam);

    private static Rect Bounds(Control control, Visual root) =>
        new(control.TranslatePoint(default, root)!.Value, control.Bounds.Size);

    private static async Task CheckHover(MainWindow window, Button card)
    {
        var tile = (Grid)card.Parent!;
        var ask = tile.Children.OfType<Button>().Single(b => b.Classes.Contains("ask-ai"));
        var bounds = Bounds(card, window);
        var askBounds = Bounds(ask, window);
        var presenter = card.Presenter!;
        var background = presenter.Background;
        var border = presenter.BorderBrush;
        var exits = 0;
        void Exited(object? sender, PointerEventArgs e) => exits++;
        tile.PointerExited += Exited;
        try
        {
            // Drive only the off-screen window's input pipeline. Never move the desktop cursor.
            var hwnd = window.TryGetPlatformHandle()!.Handle;
            var compositor = ElementComposition.GetElementVisual(window)!.Compositor;
            await compositor.RequestCompositionBatchCommitAsync().Rendered.WaitAsync(TimeSpan.FromSeconds(2));
            Point[] path = [bounds.Center, bounds.TopLeft + new Point(32, 32),
                askBounds.Center, bounds.BottomRight - new Point(30, 24), bounds.Center];
            foreach (var p in path)
            {
                var pixel = PixelPoint.FromPoint(p, window.RenderScaling);
                SendMessage(hwnd, 0x0200 /* WM_MOUSEMOVE */, 0, pixel.X | (pixel.Y << 16));
                await compositor.RequestCompositionBatchCommitAsync().Rendered.WaitAsync(TimeSpan.FromSeconds(2));
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                var hit = window.InputHitTest(p) as Visual;
                Require(tile.IsPointerOver && exits == 0 && ask.IsHitTestVisible &&
                    ask.IsPointerOver == (p == askBounds.Center) &&
                    (ask.IsPointerOver ? hit == ask || hit?.GetVisualAncestors().Contains(ask) == true : hit == tile),
                    $"unstable launch hover at {p}: over={tile.IsPointerOver}, exits={exits}, hit={hit}, raw={window.InputHitTest(p, false)}");
                Require(!card.IsEffectivelyEnabled && card.Opacity == 1 &&
                    presenter.Background == background && presenter.BorderBrush == border &&
                    Bounds(card, window) == bounds && Bounds(ask, window) == askBounds,
                    "moving over a launching card changed its state or layout");
            }
        }
        finally
        {
            tile.PointerExited -= Exited;
        }
    }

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
            // Windows posts WM_MOUSELEAVE for synthetic moves outside the physical desktop.
            Win32Properties.AddWndProcHookCallback(window, static (nint _, uint msg, nint _, nint _, ref bool handled) =>
            {
                if (msg == 0x02A3)
                    handled = true;
                return 0;
            });
            await Layout();
            var card = Card(slow);
            var badge = card.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("tool-run-badge"));
            var copy = card.GetVisualDescendants().OfType<StackPanel>().Single(s => s.Classes.Contains("tool-copy"));
            (Rect Card, Rect Copy, Rect Badge) Measure() =>
                (Bounds(card, window), copy.Bounds, badge.IsEffectivelyVisible ? badge.Bounds : default);
            var idle = new Dictionary<int, (Rect Card, Rect Copy, Rect Badge)>();
            foreach (var width in new[] { 980, 1220 })
            {
                window.Width = width;
                await Layout();
                idle[width] = Measure();
            }
            var timer = Stopwatch.StartNew();
            var pending = slow.RunCommand.ExecuteAsync(null);
            Require(slow.IsRunning && !slow.RunCommand.CanExecute(null) && !card.IsEffectivelyEnabled
                && Card(ready).IsEffectivelyEnabled, "only the clicked card must lock immediately");
            await slow.RunCommand.ExecuteAsync(null);
            Require(slow.IsRunning && !pending.IsCompleted, "second invocation released the lock");

            foreach (var width in new[] { 1220, 980 })
            {
                window.Width = width;
                await Layout();
                await CheckHover(window, card);
                Require(Measure() == idle[width],
                    $"launch moved card at {width}: {idle[width]} -> {Measure()}");
            }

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
                    LocalizationProbe.CheckVisibleText(window, $"tool launch/{language}/{theme}/{width}");
                    var label = card.GetVisualDescendants().OfType<TextBlock>().Single(t =>
                        t.IsEffectivelyVisible && t.Classes.Contains("tool-run-text"));
                    if (badge.IsEffectivelyVisible)
                        Require(new Rect(badge.Bounds.Size).Deflate(badge.BorderThickness).Contains(Bounds(label, badge)),
                            $"launch label overflow {language}/{theme}: {Bounds(label, badge)} in {badge.Bounds.Size}");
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
            foreach (var item in vm.AllToolGroups[0].Items)
                item.NotifyLanguageChanged();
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
            await Layout();
            Require(Measure() == idle[980] && card.IsHitTestVisible,
                $"card did not recover after launch: {idle[980]} -> {Measure()}");
            Require(timer.ElapsedMilliseconds is >= 4900 and < 8000 && !holder.HasExited && background
                && calls == 1 && !slow.IsRunning && !slow.HasDisplayStatus && card.IsEffectivelyEnabled
                && slow.RunLabel == Localizer.Get("RunTool"), $"timeout recovery ({timer.ElapsedMilliseconds}ms, {calls} starts)");
            return $"PASS: stable pointer hover and layout, immediate per-card lock, one background start, concurrent window/exit, timeout {timer.ElapsedMilliseconds}ms, cancellation, missing file, exit code, EN/ZH x light/dark x normal/compact";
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
