using Avalonia;
using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekWindowsOptimizer.Views;

namespace JeekWindowsOptimizer.Mcp;

internal static class UiLayoutProbe
{
    private static Rect Bounds(Control control, Visual root) =>
        new(control.TranslatePoint(default, root)!.Value, control.Bounds.Size);

    private static void CheckLabel(Button button)
    {
        var text = button.GetVisualDescendants().OfType<TextBlock>().Single(t => t.IsEffectivelyVisible);
        var label = Bounds(text, button);
        var box = new Rect(button.Bounds.Size);
        DiskSpaceCleanupProbe.Require(Math.Abs(label.Center.X - box.Center.X) <= 1 &&
            Math.Abs(label.Center.Y - box.Center.Y) <= 1 && box.Inflate(0.5).Contains(label) &&
            text.TextLayout.Width <= label.Width + 1 && text.TextLayout.Height <= label.Height + 1 &&
            !text.TextLayout.TextLines.Any(l => l.HasCollapsed || l.HasOverflowed),
            $"{button.Name ?? text.Text} misaligned/clipped: label {label} button {box}");
    }

    private static void CheckRow(Visual root, IEnumerable<Control> controls)
    {
        Rect? previous = null;
        foreach (var control in controls.Where(c => c.IsEffectivelyVisible))
        {
            var rect = Bounds(control, root);
            DiskSpaceCleanupProbe.Require(rect.Left >= -1 && rect.Right <= root.Bounds.Width + 1 &&
                (previous is not { } last || (last.Right <= rect.Left + 0.1 && Math.Abs(last.Center.Y - rect.Center.Y) <= 1)),
                $"{control.Name ?? control.GetType().Name} row misaligned/overlapping: {previous} vs {rect}");
            previous = rect;
        }
    }

    private static void CheckIcon(Button button, string key, double size)
    {
        var icon = button.GetVisualDescendants().OfType<PathIcon>().Single();
        var glyph = Bounds(icon, button);
        var box = new Rect(button.Bounds.Size);
        var content = Bounds((Control)button.Content!, button);
        var name = Localizer.Get(key);
        DiskSpaceCleanupProbe.Require(icon.IsEffectivelyVisible && icon.Data != null &&
            Math.Abs(glyph.Width - size) <= 0.7 && Math.Abs(glyph.Height - size) <= 0.7 &&
            Math.Abs(content.Center.X - box.Center.X) <= 0.7 && Math.Abs(glyph.Center.Y - box.Center.Y) <= 0.7 &&
            box.Contains(content) && Equals(ToolTip.GetTip(button), name) && AutomationProperties.GetName(button) == name,
            $"{key}: icon {glyph}, content {content}, button {box}, expected {name}");
    }

    private static void CheckCards(MainWindow window, string scenario)
    {
        var cards = window.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible &&
            (c.Classes.Contains("setting-card") || c.Classes.Contains("tool-tile"))).ToArray();
        DiskSpaceCleanupProbe.Require(cards.Length > 0, $"{scenario}: no cards");
        foreach (var card in cards)
        {
            var ask = card.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("ask-ai"));
            CheckIcon(ask, "AiAsk", 14);
            var rect = Bounds(ask, card);
            var row = (Grid)ask.Parent!;
            DiskSpaceCleanupProbe.Require(ask.IsEffectivelyVisible && ask.Content is PathIcon &&
                Math.Abs(rect.Width - 28) < 0.7 && Math.Abs(rect.Height - 28) < 0.7 &&
                new Rect(card.Bounds.Size).Contains(rect) && !ask.GetVisualAncestors().OfType<Button>().Any() &&
                Bounds(ask, window).Left >= 0 && Bounds(ask, window).Right <= window.ClientSize.Width + 1,
                $"{scenario}: invalid Ask AI {rect} in {card.Bounds}");
            if (card.Classes.Contains("tool-tile"))
            {
                var run = row.Children.OfType<Button>().Single(b => b.Classes.Contains("tool-card"));
                var body = (Grid)run.Content!;
                DiskSpaceCleanupProbe.Require(row.Children.Last() == ask && ask.Command == null &&
                    rect.Top is >= 5 and <= 7 && card.Bounds.Width - rect.Right is >= 6 and <= 8 &&
                    body.Children.Where(c => c.IsEffectivelyVisible).All(c => !Bounds(c, card).Intersects(rect)),
                    $"{scenario}: tool content overlaps Ask AI {rect}");
                var point = Bounds(ask, window).Center;
                var viewport = ask.GetVisualAncestors().OfType<ScrollViewer>().First();
                if (Bounds(viewport, window).Contains(point))
                    DiskSpaceCleanupProbe.Require(window.InputHitTest(point) is Visual hit &&
                        (hit == ask || hit.GetVisualAncestors().Contains(ask)), $"{scenario}: tool hit missed Ask AI {point} hit={window.InputHitTest(point)} card={card.DataContext} viewer={Bounds(viewport, window)}");
            }
            else
            {
                var peers = row.Children.Where(c => c != ask && c.IsEffectivelyVisible && Grid.GetRow(c) == 0).ToArray();
                CheckRow(window, [peers.Single(c => Grid.GetColumn(c) == 1), ask]);
                DiskSpaceCleanupProbe.Require(peers.All(c => Bounds(c, card).Right + 8 <= rect.Left),
                    $"{scenario}: insufficient Ask AI spacing {rect}");
            }
            var viewer = ask.GetVisualAncestors().OfType<ScrollViewer>().First();
            var bar = viewer.GetVisualDescendants().OfType<ScrollBar>()
                .FirstOrDefault(b => b.IsEffectivelyVisible && b.Orientation == Avalonia.Layout.Orientation.Vertical);
            if (bar != null) DiskSpaceCleanupProbe.Require(Bounds(ask, viewer).Right <= Bounds(bar, viewer).Left + 0.5,
                $"{scenario}: Ask AI overlaps scrollbar");
        }
    }

    private static void CheckDialogs(AiSettingsWindow settings, AiAssistantWindow assistant)
    {
        settings.UpdateLayout();
        assistant.UpdateLayout();
        var boxes = settings.GetVisualDescendants().OfType<ComboBox>().ToArray();
        DiskSpaceCleanupProbe.Require(boxes.Length == 2 && boxes.All(b => b.Bounds.Width > 300 && b.SelectedIndex >= 0)
            && Bounds(boxes[0], settings).Bottom < Bounds(boxes[1], settings).Top
            && !assistant.GetVisualDescendants().OfType<ComboBox>().Any(), "Invalid agent selectors");
        foreach (var dialog in new Window[] { settings, assistant })
        {
            var buttons = dialog.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && b is not CheckBox &&
                    b.Parent is Grid or StackPanel && b.Content is string or TextBlock).ToArray();
            DiskSpaceCleanupProbe.Require(buttons.Length > 0, "Missing dialog actions");
            foreach (var button in buttons) CheckLabel(button);
            foreach (var group in buttons.Where(b => b.Parent is Grid).GroupBy(b => b.Parent)) CheckRow(dialog, group);
        }
    }

    private static async Task VerifyStatusRestoreAsync()
    {
        using var vm = new MainViewModel(probe: true);
        foreach (var writeTemporary in new[] { false, true })
        {
            vm.SetStatus(static () => "scanning");
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task FinishScanAsync()
            {
                await finish.Task;
                vm.SetStatus(static () => "finished");
            }

            var scan = FinishScanAsync();
            using (vm.BeginProbe())
            {
                if (writeTemporary) vm.SetStatus(static () => "temporary");
                finish.SetResult();
                await scan;
                DiskSpaceCleanupProbe.Require(vm.StatusMessage == (writeTemporary ? "temporary" : "finished"),
                    "Unexpected status during probe");
                if (writeTemporary) vm.SetStatus(static () => "temporary again");
            }
            DiskSpaceCleanupProbe.Require(vm.StatusMessage == "finished", "Probe lost the completed scan status");
        }

        using (vm.BeginProbe())
            vm.SetStatus(static () => "temporary");
        DiskSpaceCleanupProbe.Require(vm.StatusMessage == "finished", "Probe did not restore original status");
    }

    internal static async Task<string> RunAsync(MainWindow window, MainViewModel vm)
    {
        await VerifyStatusRestoreAsync();
        using var status = vm.BeginProbe();
        var restoreLists = window.CaptureProbeListState(vm);
        var savedLanguage = Localizer.Language;
        var savedFilter = vm.ShowOnlyNotOptimized;
        var savedWidth = window.Width;
        var savedTab = vm.SelectedTabIndex;
        var savedSearch = vm.SearchText;
        var savedTheme = Application.Current?.RequestedThemeVariant ?? ThemeVariant.Default;
        var results = new List<string>();

        async Task Layout()
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        }

        var echo = new AiSessionProbe();
        var model = new AiAssistantViewModel(new(new([echo]), echo), new(), () => { });
        var settings = new AiSettingsWindow(model) { Width = 460, ShowActivated = false };
        var assistantWindow = new AiAssistantWindow(model, () => AiItemContext.Items(vm).FirstOrDefault(),
            () => Task.FromResult(false), () => { }, () => { }, () => Task.CompletedTask)
            { Width = 620, Height = 490, ShowActivated = false };
        try
        {
            vm.ShowOnlyNotOptimized = false;
            await vm.EnsureStartupItemsAsync();
            await model.DiscoverAsync();
            settings.Show();
            assistantWindow.Show();
            window.Width = window.MinWidth;
            await Layout();
            var headerBar = window.FindControl<Border>("AppHeaderBar")
                ?? throw new InvalidOperationException("Missing #AppHeaderBar");
            var statusBar = window.FindControl<Border>("AppStatusBar")
                ?? throw new InvalidOperationException("Missing #AppStatusBar");
            var searchBox = window.FindControl<TextBox>("SearchTextBox")
                ?? throw new InvalidOperationException("Missing #SearchTextBox");
            var navTabs = window.FindControl<TabStrip>("MainNavigationTabs")
                ?? throw new InvalidOperationException("Missing #MainNavigationTabs");
            var navScroll = navTabs.Parent as ScrollViewer;
            var filterToggle = window.FindControl<ToggleButton>("ShowOnlyNotOptimizedToggle")
                ?? throw new InvalidOperationException("Missing #ShowOnlyNotOptimizedToggle");
            var refreshBtn = window.FindControl<Button>("RefreshOptimizationItemStatesButton")
                ?? throw new InvalidOperationException("Missing #RefreshOptimizationItemStatesButton");

            vm.SearchText = "";
            double? expectedHeaderHeight = null;
            double? expectedStatusHeight = null;

            using var startup = new MainViewModel(probe: true);
            Localizer.Language = "en";
            DiskSpaceCleanupProbe.Require(startup.StatusMessage == Localizer.Get("Initializing"),
                "Initialization did not follow the language");
            startup.SetStatus("InitializationFinished");
            using var overlay = startup.BeginProbe();
            startup.SetStatus("DiskSpaceScanningAll");

            foreach (var width in new[] { 920, 1220 })
            foreach (var language in new[] { "en", "zh" })
            foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                window.Width = width;
                Localizer.Language = language;
                model.UpdateContext(AiItemContext.Items(vm).First(), true);
                await model.DiscoverAsync(true);
                if (width == 920 && language == "zh" && theme == ThemeVariant.Dark)
                {
                    DiskSpaceCleanupProbe.Require(startup.StatusMessage == Localizer.Get("DiskSpaceScanningAll"),
                        "Probe progress did not follow the language");
                    overlay.Dispose();
                    DiskSpaceCleanupProbe.Require(startup.StatusMessage == Localizer.Get("InitializationFinished"),
                        "Initialization status retained the probe language");
                }
                if (Application.Current is { } app)
                    app.RequestedThemeVariant = theme;

                for (var tab = 0; tab <= 5; tab++)
                {
                    vm.SelectedTabIndex = tab;
                    await Layout();

                    var assistant = window.FindControl<Button>("AssistantButton")!;
                    var aiSettings = window.FindControl<Button>("AiSettingsButton")!;
                    var toolbar = (StackPanel)assistant.Parent!;
                    CheckRow(window, new Control[] { navTabs }.Concat(toolbar.Children));
                    CheckIcon(assistant, "AiAssistant", 16);
                    CheckIcon(aiSettings, "AiSettings", 16);
                    CheckRow(window, ((StackPanel)assistant.Content!).Children);
                    DiskSpaceCleanupProbe.Require(assistant.Bounds.Height == aiSettings.Bounds.Height &&
                        assistant.Bounds.Height == searchBox.Bounds.Height && assistant.CornerRadius == aiSettings.CornerRadius,
                        "Inconsistent AI toolbar dimensions");
                    DiskSpaceCleanupProbe.Require(aiSettings.IsEffectivelyVisible && Math.Abs(window.ClientSize.Width - width) <= 1,
                        $"Missing AI settings or unexpected width {window.ClientSize.Width} vs {width}");
                    DiskSpaceCleanupProbe.Require(assistant.IsEffectivelyVisible && assistant.Bounds.Width >= 30,
                        $"Theme={theme} Tab={tab}: missing AI assistant entry");
                    DiskSpaceCleanupProbe.Require(navScroll == null || navScroll.Extent.Width <= navScroll.Viewport.Width + 1,
                        $"{language} {theme} tab {tab}: header overflow {navScroll?.Extent.Width}/{navScroll?.Viewport.Width}");
                    var scenario = $"{width} {language} {theme} tab {tab}";
                    if (tab == 3)
                    {
                        // Realize each disk template, including cards beyond the first viewport.
                        var list = window.FindControl<ItemsControl>("DiskSpaceGroupsItemsControl")!;
                        foreach (var item in new DiskSpaceItem[] {
                            list.Items.OfType<DiskSpaceCleanupItem>().First(),
                            list.Items.OfType<HibernationDiskSpaceItem>().First(),
                            list.Items.OfType<DiskSpaceRelocationItem>().First() })
                        {
                            list.ScrollIntoView(list.Items.IndexOf(item));
                            await Layout();
                            DiskSpaceCleanupProbe.Require(list.ContainerFromItem(item) != null, $"{scenario}: missing {item.NameKey}");
                            CheckCards(window, scenario);
                        }
                    }
                    else
                    {
                        if (tab == 5)
                        {
                            // Hit testing uses the last frame submitted to the compositor.
                            var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            window.RequestAnimationFrame(_ => window.RequestAnimationFrame(_ => rendered.SetResult()));
                            await rendered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                        }
                        CheckCards(window, scenario);
                    }

                    var headerBounds = headerBar.Bounds;
                    var statusBounds = statusBar.Bounds;
                    var searchBounds = searchBox.Bounds;

                    DiskSpaceCleanupProbe.Require(
                        headerBounds.Height is >= 40 and <= 70,
                        $"Theme={theme} Tab={tab}: unexpected AppHeaderBar height={headerBounds.Height}"
                    );
                    DiskSpaceCleanupProbe.Require(
                        statusBounds.Height is >= 24 and <= 44,
                        $"Theme={theme} Tab={tab}: unexpected AppStatusBar height={statusBounds.Height}"
                    );
                    DiskSpaceCleanupProbe.Require(
                        searchBox.IsEffectivelyVisible && searchBounds.Width >= 150 && searchBounds.Height >= 28,
                        $"Theme={theme} Tab={tab}: SearchTextBox invalid bounds={searchBounds}"
                    );

                    expectedHeaderHeight ??= headerBounds.Height;
                    expectedStatusHeight ??= statusBounds.Height;

                    DiskSpaceCleanupProbe.Require(
                        Math.Abs(headerBounds.Height - expectedHeaderHeight.Value) < 0.5,
                        $"Theme={theme} Tab={tab}: AppHeaderBar height jumped ({headerBounds.Height} vs {expectedHeaderHeight.Value})"
                    );
                    DiskSpaceCleanupProbe.Require(
                        Math.Abs(statusBounds.Height - expectedStatusHeight.Value) < 0.5,
                        $"Theme={theme} Tab={tab}: AppStatusBar height jumped ({statusBounds.Height} vs {expectedStatusHeight.Value})"
                    );

                    var expectOpt = tab < 3;
                    DiskSpaceCleanupProbe.Require(
                        filterToggle.IsEffectivelyVisible == expectOpt,
                        $"Theme={theme} Tab={tab}: filterToggle visibility={filterToggle.IsEffectivelyVisible}, expected={expectOpt}"
                    );
                    DiskSpaceCleanupProbe.Require(
                        refreshBtn.IsEffectivelyVisible == expectOpt,
                        $"Theme={theme} Tab={tab}: refreshBtn visibility={refreshBtn.IsEffectivelyVisible}, expected={expectOpt}"
                    );
                }

                CheckDialogs(settings, assistantWindow);
                results.Add($"{width} {language} {theme} 6 tabs + AI dialogs aligned");
            }

            // Search interaction check on Tools tab
            vm.SelectedTabIndex = 5;
            await Layout();
            var allTools = vm.ToolGroups.Sum(g => g.Items.Count);
            vm.SearchText = "CrystalDisk";
            await Layout();
            var filteredTools = vm.ToolGroups.Sum(g => g.Items.Count);
            DiskSpaceCleanupProbe.Require(
                filteredTools > 0 && filteredTools < allTools,
                $"Search filter failed on Tools: all={allTools}, filtered={filteredTools}"
            );
            vm.ClearSearchCommand.Execute(null);
            await Layout();
            DiskSpaceCleanupProbe.Require(
                vm.ToolGroups.Sum(g => g.Items.Count) == allTools,
                "ClearSearch did not restore full Tools list"
            );
            results.Add($"inline search filter ({allTools}->{filteredTools}->{allTools})");

            if (navScroll is not null)
            {
                DiskSpaceCleanupProbe.Require(
                    navScroll.Extent.Width <= navScroll.Viewport.Width + 1,
                    $"MainNavigationTabs clips horizontally: extent={navScroll.Extent.Width:0.#} > viewport={navScroll.Viewport.Width:0.#}"
                );
                results.Add($"nav tabs fit ({navScroll.Extent.Width:0.#}/{navScroll.Viewport.Width:0.#}px)");
            }

            return $"PASS ui_layout: {string.Join(", ", results)} | headerH={expectedHeaderHeight:0.#} statusH={expectedStatusHeight:0.#} window={window.ClientSize.Width:0}x{window.ClientSize.Height:0}";
        }
        finally
        {
            settings.Close();
            assistantWindow.Shutdown();
            await model.Controller.DisposeAsync();
            vm.ShowOnlyNotOptimized = savedFilter;
            if (Application.Current is { } app)
                app.RequestedThemeVariant = savedTheme;
            Localizer.Language = savedLanguage;
            window.Width = savedWidth;
            vm.SearchText = savedSearch;
            vm.SelectedTabIndex = savedTab;
            await restoreLists();
        }
    }
}
