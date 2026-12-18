using Avalonia;
using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Rendering.Composition;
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
            Math.Abs(content.Center.X - box.Center.X) <= 0.9 && Math.Abs(glyph.Center.Y - box.Center.Y) <= 0.9 &&
            box.Inflate(0.5).Contains(content) && Equals(ToolTip.GetTip(button), name) && AutomationProperties.GetName(button) == name,
            $"{key}: icon {glyph}, content {content}, button {box}, expected {name}");
    }

    private static void CheckAskButtonContent(Button ask, bool expectLabel, string scenario)
    {
        CheckIcon(ask, "AiAsk", 12);
        var stack = (StackPanel)ask.Content!;
        var label = stack.Children.OfType<TextBlock>().Single();
        DiskSpaceCleanupProbe.Require(label.IsEffectivelyVisible == expectLabel,
            $"{scenario}: Ask AI label visibility={label.IsEffectivelyVisible}, expected={expectLabel}");
        if (expectLabel)
        {
            CheckRow(ask, stack.Children);
            var labelBounds = Bounds(label, ask);
            DiskSpaceCleanupProbe.Require(
                label.TextLayout.Width <= labelBounds.Width + 1 &&
                label.TextLayout.Height <= labelBounds.Height + 1 &&
                !label.TextLayout.TextLines.Any(l => l.HasCollapsed || l.HasOverflowed),
                $"{scenario}: Ask AI label clipped/overflowed: {labelBounds}");
        }
    }

    private const double ExpectedAskTopInset = 14;
    private const double ExpectedAskRightInset = 17;

    private static string CardCategory(Control card) => card.DataContext switch
    {
        OptimizationItem => "Optimization",
        DiskSpaceCleanupItem => "DiskCleanup",
        HibernationDiskSpaceItem => "Hibernation",
        DiskSpaceRelocationItem => "DiskRelocation",
        Startup.StartupItem => "Startup",
        ToolItem => "Tool",
        var other => other?.GetType().Name ?? "Unknown",
    };

    private static void CheckCards(MainWindow window, string scenario, bool compact,
        ref double? fullWidthAskRightBaseline, HashSet<string> verifiedCategories)
    {
        var cards = window.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible &&
            (c.Classes.Contains("setting-card") || c.Classes.Contains("tool-tile"))).ToArray();
        DiskSpaceCleanupProbe.Require(cards.Length > 0, $"{scenario}: no cards");
        (Button Run, Button Ask)? tabPair = null;
        double? pageListAskRight = null;
        var toolColumnAskRights = new Dictionary<int, double>();
        var checkedViewportIdleHit = false;

        foreach (var card in cards)
        {
            var ask = card.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("ask-ai"));
            var hadPreviewHover = card.Classes.Contains("preview-hover");
            var idle = !hadPreviewHover && !card.IsPointerOver && !card.IsKeyboardFocusWithin;
            if (idle)
                DiskSpaceCleanupProbe.Require(ask.Opacity <= 0.01 && !ask.IsHitTestVisible,
                    $"{scenario}: idle Ask AI opacity={ask.Opacity}, hitTest={ask.IsHitTestVisible}");

            var idleCardSize = card.Bounds.Size;
            var idleAskInCard = Bounds(ask, card);
            var point = Bounds(ask, window).Center;
            var viewport = ask.GetVisualAncestors().OfType<ScrollViewer>().First();
            var inViewport = Bounds(viewport, window).Contains(point);
            var idleHit = idle && inViewport ? window.InputHitTest(point) : null;

            if (!hadPreviewHover)
                card.Classes.Add("preview-hover");
            try
            {
                card.UpdateLayout();
                DiskSpaceCleanupProbe.Require(ask.Opacity >= 0.99 && ask.IsHitTestVisible,
                    $"{scenario}: Ask AI did not reveal on hover (opacity={ask.Opacity}, hitTest={ask.IsHitTestVisible})");
                var expectLabel = !(compact && card.Classes.Contains("tool-tile"));
                CheckAskButtonContent(ask, expectLabel, scenario);
                var rect = Bounds(ask, card);
                var askWindowRect = Bounds(ask, window);
                var rightInset = card.Bounds.Width - rect.Right;
                DiskSpaceCleanupProbe.Require(
                    Math.Abs(card.Bounds.Width - idleCardSize.Width) <= 0.5 &&
                    Math.Abs(card.Bounds.Height - idleCardSize.Height) <= 0.5 &&
                    Math.Abs(rect.Left - idleAskInCard.Left) <= 0.5 &&
                    Math.Abs(rect.Top - idleAskInCard.Top) <= 0.5,
                    $"{scenario}: hover shifted card/Ask AI layout: card {idleCardSize}->{card.Bounds.Size}, ask {idleAskInCard}->{rect}");
                DiskSpaceCleanupProbe.Require(ask.IsEffectivelyVisible &&
                    Math.Abs(rect.Height - 24) <= 0.7 &&
                    (expectLabel ? rect.Width >= 48 : Math.Abs(rect.Width - 24) <= 0.7) &&
                    Math.Abs(rect.Top - ExpectedAskTopInset) <= 1.0 &&
                    Math.Abs(rightInset - ExpectedAskRightInset) <= 1.0 &&
                    new Rect(card.Bounds.Size).Contains(rect) && !ask.GetVisualAncestors().OfType<Button>().Any() &&
                    askWindowRect.Left >= 0 && askWindowRect.Right <= window.ClientSize.Width + 1,
                    $"{scenario}: Ask AI not anchored to unified top-right ({ExpectedAskTopInset},{ExpectedAskRightInset}): rect={rect}, rightInset={rightInset:0.##}, card={card.Bounds}");

                verifiedCategories.Add(CardCategory(card));

                if (card.Classes.Contains("tool-tile"))
                {
                    var tile = (Grid)ask.Parent!;
                    var run = tile.Children.OfType<Button>().Single(b => b.Classes.Contains("tool-card"));
                    var body = (Grid)run.Content!;
                    var runBadge = body.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("tool-run-badge"));
                    var copy = body.Children.OfType<StackPanel>().Single(s => s.Classes.Contains("tool-copy"));
                    var iconTile = body.Children.OfType<Border>().First();
                    DiskSpaceCleanupProbe.Require(tile.Children.Last() == ask && ask.Command == null &&
                        !Bounds(iconTile, card).Intersects(rect) &&
                        !Bounds(copy, card).Intersects(rect) &&
                        (!runBadge.IsEffectivelyVisible || !Bounds(runBadge, card).Intersects(rect)),
                        $"{scenario}: tool content overlaps Ask AI {rect} (copy={Bounds(copy, card)}, badge={Bounds(runBadge, card)})");
                    if (runBadge.IsEffectivelyVisible)
                    {
                        var badgeRect = Bounds(runBadge, card);
                        DiskSpaceCleanupProbe.Require(Math.Abs(badgeRect.Right - rect.Right) <= 0.7 &&
                            rect.Bottom + 4 <= badgeRect.Top,
                            $"{scenario}: tool Ask AI {rect} not aligned above run badge {badgeRect}");
                    }

                    var colBucket = (int)Math.Round(Bounds(card, window).Left / 40.0);
                    if (toolColumnAskRights.TryGetValue(colBucket, out var expectedColRight))
                        DiskSpaceCleanupProbe.Require(Math.Abs(askWindowRect.Right - expectedColRight) <= 0.7,
                            $"{scenario}: tool column {colBucket} Ask AI right misaligned ({askWindowRect.Right:0.##} vs {expectedColRight:0.##})");
                    else
                        toolColumnAskRights[colBucket] = askWindowRect.Right;

                    if (inViewport)
                    {
                        if (idle)
                        {
                            checkedViewportIdleHit = true;
                            DiskSpaceCleanupProbe.Require(idleHit is Visual target &&
                                (target == run || target.GetVisualAncestors().Contains(run)) &&
                                target != ask && !target.GetVisualAncestors().Contains(ask),
                                $"{scenario}: idle tool hit missed tool card or hit invisible Ask AI at {point}, hit={idleHit}");
                            tabPair ??= (run, ask);
                        }
                        DiskSpaceCleanupProbe.Require(window.InputHitTest(point) is Visual hit &&
                            (hit == ask || hit.GetVisualAncestors().Contains(ask)),
                            $"{scenario}: tool hit missed Ask AI {point} hit={window.InputHitTest(point)} card={card.DataContext} viewer={Bounds(viewport, window)}");
                    }
                }
                else
                {
                    if (pageListAskRight is { } expectedPageRight)
                        DiskSpaceCleanupProbe.Require(Math.Abs(askWindowRect.Right - expectedPageRight) <= 0.7,
                            $"{scenario}: card Ask AI right misaligned in list ({askWindowRect.Right:0.##} vs {expectedPageRight:0.##})");
                    else
                        pageListAskRight = askWindowRect.Right;

                    if (fullWidthAskRightBaseline is { } expectedGlobalRight)
                        DiskSpaceCleanupProbe.Require(Math.Abs(askWindowRect.Right - expectedGlobalRight) <= 0.7,
                            $"{scenario}: card Ask AI right misaligned across tabs ({askWindowRect.Right:0.##} vs {expectedGlobalRight:0.##})");
                    else
                        fullWidthAskRightBaseline = askWindowRect.Right;

                    var rightColumn = (Grid)ask.Parent!;
                    var outerGrid = (Grid)rightColumn.Parent!;
                    foreach (var sibling in rightColumn.Children.OfType<Control>().Where(c => c != ask && c.IsEffectivelyVisible))
                    {
                        var siblingRect = Bounds(sibling, card);
                        DiskSpaceCleanupProbe.Require(!siblingRect.Intersects(rect) && rect.Bottom + 4 <= siblingRect.Top,
                            $"{scenario}: Ask AI {rect} overlaps or crowds right controls {siblingRect}");
                    }
                    foreach (var outerSibling in outerGrid.Children.OfType<Control>().Where(c => c != rightColumn && c.IsEffectivelyVisible))
                    {
                        var outerRect = Bounds(outerSibling, card);
                        DiskSpaceCleanupProbe.Require(!outerRect.Intersects(rect),
                            $"{scenario}: Ask AI {rect} overlaps card content {outerRect}");
                    }

                    if (inViewport)
                    {
                        if (idle)
                        {
                            checkedViewportIdleHit = true;
                            DiskSpaceCleanupProbe.Require(idleHit is Visual target &&
                                target != ask && !target.GetVisualAncestors().Contains(ask) &&
                                (target == card || target.GetVisualAncestors().Contains(card)),
                                $"{scenario}: idle setting-card hit landed on invisible Ask AI or outside card at {point}, hit={idleHit}, card={card.DataContext}, cardWin={Bounds(card, window)}, askWin={askWindowRect}, vpWin={Bounds(viewport, window)}, vpOff={viewport.Offset}, cardCenterHit={window.InputHitTest(Bounds(card, window).Center)}, visualsAt={string.Join(",", window.GetVisualsAt(point).Select(v => v.GetType().Name))}");
                        }
                        DiskSpaceCleanupProbe.Require(window.InputHitTest(point) is Visual hit &&
                            (hit == ask || hit.GetVisualAncestors().Contains(ask)),
                            $"{scenario}: hovered setting-card hit missed Ask AI at {point}, hit={window.InputHitTest(point)}");
                    }
                }

                var bar = viewport.GetVisualDescendants().OfType<ScrollBar>()
                    .FirstOrDefault(b => b.IsEffectivelyVisible && b.Orientation == Avalonia.Layout.Orientation.Vertical);
                if (bar != null) DiskSpaceCleanupProbe.Require(Bounds(ask, viewport).Right <= Bounds(bar, viewport).Left + 0.5,
                    $"{scenario}: Ask AI overlaps scrollbar");
            }
            finally
            {
                if (!hadPreviewHover)
                    card.Classes.Remove("preview-hover");
            }
        }
        DiskSpaceCleanupProbe.Require(checkedViewportIdleHit, $"{scenario}: no idle card tested for hit-testing in viewport");
        if (cards.Any(c => c.Classes.Contains("tool-tile")))
        {
            var (run, ask) = tabPair ?? throw new InvalidOperationException($"{scenario}: no idle tool card in viewport");
            var focus = window.FocusManager!;
            var previous = focus.GetFocusedElement();
            try
            {
                DiskSpaceCleanupProbe.Require(run.Focus(NavigationMethod.Tab) && ask.IsHitTestVisible && ask.Opacity >= 0.99,
                    $"{scenario}: tool focus did not reveal Ask AI");
                DiskSpaceCleanupProbe.Require(focus.TryMoveFocus(NavigationDirection.Next) && ask.IsFocused &&
                    ask.IsHitTestVisible && ask.Opacity >= 0.99, $"{scenario}: Tab did not reach Ask AI");
            }
            finally
            {
                focus.Focus(previous);
            }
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
        var savedSubView = vm.DiskSpaceSubView;
        var savedSearch = vm.SearchText;
        var savedTheme = Application.Current?.RequestedThemeVariant ?? ThemeVariant.Default;
        var results = new List<string>();

        async Task Layout()
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        }

        async Task WaitRenderFrameAsync()
        {
            // Hit testing uses the last frame submitted to the compositor.
            if (ElementComposition.GetElementVisual(window)?.Compositor is { } compositor)
            {
                await compositor.RequestCompositionBatchCommitAsync().Rendered.WaitAsync(TimeSpan.FromSeconds(3));
            }
            var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.RequestAnimationFrame(_ => window.RequestAnimationFrame(_ => rendered.SetResult()));
            await rendered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (ElementComposition.GetElementVisual(window)?.Compositor is { } compositor2)
            {
                await compositor2.RequestCompositionBatchCommitAsync().Rendered.WaitAsync(TimeSpan.FromSeconds(3));
            }
        }

        var echo = new AiSessionProbe();
        var model = new AiAssistantViewModel(new(new([echo]), echo), new(), () => { });
        var settings = new AiSettingsWindow(model) { Width = 460, ShowActivated = false };
        var assistantWindow = new AiAssistantWindow(model, () => AiItemContext.Items(vm).FirstOrDefault(),
            () => Task.FromResult(false), () => { }, () => { }, () => Task.CompletedTask)
            { Width = 620, Height = 490, ShowActivated = false };
        try
        {
            window.Classes.Add("probe-instant");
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

                double? fullWidthAskRightBaseline = null;
                var verifiedCategories = new HashSet<string>(StringComparer.Ordinal);
                for (var tab = 0; tab <= 5; tab++)
                {
                    vm.SelectedTabIndex = tab;
                    await Layout();

                    var aiGroup = window.FindControl<Border>("AiActionGroup")!;
                    var assistant = window.FindControl<Button>("AssistantButton")!;
                    var aiSettings = window.FindControl<Button>("AiSettingsButton")!;
                    var toolbar = (StackPanel)aiGroup.Parent!;
                    CheckRow(window, new Control[] { navTabs }.Concat(toolbar.Children));
                    CheckRow(window, ((StackPanel)aiGroup.Child!).Children);
                    CheckIcon(assistant, "AiAssistant", 15);
                    CheckIcon(aiSettings, "AiSettings", 14);
                    CheckRow(window, ((StackPanel)assistant.Content!).Children);
                    DiskSpaceCleanupProbe.Require(
                        Math.Abs(aiGroup.Bounds.Height - searchBox.Bounds.Height) <= 0.5 &&
                        aiGroup.CornerRadius == searchBox.CornerRadius &&
                        Math.Abs(assistant.Bounds.Height - aiSettings.Bounds.Height) <= 0.5,
                        $"Inconsistent AI toolbar dimensions: group={aiGroup.Bounds} search={searchBox.Bounds} main={assistant.Bounds} settings={aiSettings.Bounds}");
                    DiskSpaceCleanupProbe.Require(aiSettings.IsEffectivelyVisible && Math.Abs(window.ClientSize.Width - width) <= 1,
                        $"Missing AI settings or unexpected width {window.ClientSize.Width} vs {width}");
                    DiskSpaceCleanupProbe.Require(assistant.IsEffectivelyVisible && assistant.Bounds.Width >= 28,
                        $"Theme={theme} Tab={tab}: missing AI assistant entry");
                    DiskSpaceCleanupProbe.Require(navScroll == null || navScroll.Extent.Width <= navScroll.Viewport.Width + 1,
                        $"{language} {theme} tab {tab}: header overflow {navScroll?.Extent.Width}/{navScroll?.Viewport.Width}");
                    var scenario = $"{width} {language} {theme} tab {tab}";
                    var isCompact = width < 1150;
                    if (tab == 3)
                    {
                        if (vm.DiskSpaceSubView != DiskSpaceSubViewMode.Cleanup)
                        {
                            vm.DiskSpaceSubView = DiskSpaceSubViewMode.Cleanup;
                            await Layout();
                        }
                        // Realize each disk template, including cards beyond the first viewport.
                        var list = window.FindControl<ItemsControl>("DiskSpaceGroupsItemsControl")!;
                        foreach (var item in new DiskSpaceItem[] {
                            list.Items.OfType<DiskSpaceCleanupItem>().First(),
                            list.Items.OfType<HibernationDiskSpaceItem>().First(),
                            list.Items.OfType<DiskSpaceRelocationItem>().First() })
                        {
                            list.ScrollIntoView(list.Items.IndexOf(item));
                            await Layout();
                            await WaitRenderFrameAsync();
                            DiskSpaceCleanupProbe.Require(list.ContainerFromItem(item) != null, $"{scenario}: missing {item.NameKey}");
                            CheckCards(window, scenario, isCompact, ref fullWidthAskRightBaseline, verifiedCategories);
                        }
                    }
                    else
                    {
                        await WaitRenderFrameAsync();
                        CheckCards(window, scenario, isCompact, ref fullWidthAskRightBaseline, verifiedCategories);
                    }

                    LocalizationProbe.CheckVisibleText(window, scenario);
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

                DiskSpaceCleanupProbe.Require(verifiedCategories.Count == 6,
                    $"{width} {language} {theme}: expected 6 verified card categories, got {verifiedCategories.Count} ({string.Join(", ", verifiedCategories)})");
                CheckDialogs(settings, assistantWindow);
                LocalizationProbe.CheckVisibleText(settings, "AI settings");
                LocalizationProbe.CheckVisibleText(assistantWindow, "AI assistant");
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
            window.Classes.Remove("probe-instant");
            settings.Close();
            assistantWindow.Shutdown();
            await model.Controller.DisposeAsync();
            vm.ShowOnlyNotOptimized = savedFilter;
            if (Application.Current is { } app)
                app.RequestedThemeVariant = savedTheme;
            Localizer.Language = savedLanguage;
            window.Width = savedWidth;
            vm.SearchText = savedSearch;
            vm.DiskSpaceSubView = savedSubView;
            vm.SelectedTabIndex = savedTab;
            await restoreLists();
        }
    }
}
