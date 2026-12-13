using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekWindowsOptimizer.Startup;
using JeekWindowsOptimizer.Views;

namespace JeekWindowsOptimizer.Mcp;

internal static class StartupVirtualizationProbe
{
    internal static async Task<string> RunAsync(MainWindow window, MainViewModel vm)
    {
        var savedTab = vm.SelectedTabIndex;
        var savedSearch = vm.SearchText;
        var savedShowWindows = vm.ShowWindowsStartupEntries;
        var savedHideMicrosoft = vm.HideMicrosoftStartupEntries;
        var savedOnlyPending = vm.ShowOnlyPendingStartupItems;

        var scroll = window.FindControl<ScrollViewer>("StartupContentScrollViewer")
            ?? throw new InvalidOperationException("Missing StartupContentScrollViewer");
        var items = window.FindControl<ItemsControl>("StartupGroupsItemsControl")
            ?? throw new InvalidOperationException("Missing StartupGroupsItemsControl");
        var navigation = window.FindControl<ListBox>("StartupGroupNavigation")
            ?? throw new InvalidOperationException("Missing StartupGroupNavigation");

        var savedOffset = scroll.Offset;
        var savedMargin = items.Margin;

        async Task LayoutAsync()
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        }

        void ClickNav(GroupNavItem navItem)
        {
            window.UpdateLayout();
            var row = navigation.ContainerFromItem(navItem)
                ?? throw new InvalidOperationException($"Missing startup nav container for {navItem.NameKey}");
            using var pointer = new Pointer(938, PointerType.Mouse, true);
            row.RaiseEvent(new PointerPressedEventArgs(
                row,
                pointer,
                window,
                row.TranslatePoint(new Point(2, 2), window) ?? default,
                0,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None,
                1));
        }

        void Require(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("CHECK FAILED: " + message);
        }

        var log = new StringBuilder();
        var savedExpanded = new Dictionary<string, bool>(StringComparer.Ordinal);

        try
        {
            vm.SearchText = "";
            vm.SelectedTabIndex = 4;
            await vm.EnsureStartupItemsAsync();
            await LayoutAsync();

            foreach (var group in vm.AllStartupGroups)
                savedExpanded[group.NameKey] = group.IsExpanded;

            Require(items.ItemsPanelRoot is VirtualizingStackPanel,
                $"StartupGroupsItemsControl panel is {items.ItemsPanelRoot?.GetType().Name ?? "null"}, expected VirtualizingStackPanel");
            var panel = (VirtualizingStackPanel)items.ItemsPanelRoot!;

            vm.HideMicrosoftStartupEntries = false;
            vm.ShowOnlyPendingStartupItems = false;
            vm.ShowWindowsStartupEntries = false;
            vm.ExpandAllGroupsCommand.Execute(null);
            await LayoutAsync();

            var rowsOff = vm.StartupDisplayRows.Count;
            var totalOff = vm.StartupTotalCount;
            var summaryOff = vm.StartupSummaryText;
            var windowsCount = vm.StartupItems.Count(i => i.SignerKind == StartupSignerKind.Windows);
            Require(windowsCount > 0, "Expected at least one Windows system component startup item on this machine");

            // 1. Toggle ON: show Windows components and measure synchronous + layout pass time.
            var swOn = Stopwatch.StartNew();
            vm.ShowWindowsStartupEntries = true;
            window.UpdateLayout();
            await LayoutAsync();
            swOn.Stop();

            var rowsOn = vm.StartupDisplayRows.Count;
            var totalOn = vm.StartupTotalCount;
            var summaryOn = vm.StartupSummaryText;
            var realizedOn = panel.LastRealizedIndex >= panel.FirstRealizedIndex && panel.FirstRealizedIndex >= 0
                ? panel.LastRealizedIndex - panel.FirstRealizedIndex + 1
                : 0;
            var visualCardsOn = items.GetVisualDescendants()
                .OfType<Border>()
                .Count(b => b.Classes.Contains("setting-card"));

            Require(totalOn == totalOff + windowsCount,
                $"Expected StartupTotalCount={totalOff + windowsCount}, got {totalOn}");
            Require(summaryOn != summaryOff, "StartupSummaryText did not update when toggling Windows components ON");
            Require(rowsOn > rowsOff, $"Expected StartupDisplayRows to grow ({rowsOff} -> {rowsOn})");
            Require(realizedOn > 0 && realizedOn < rowsOn,
                $"Expected virtualized realization (realized={realizedOn}, totalRows={rowsOn})");
            Require(visualCardsOn < rowsOn / 2,
                $"Expected far fewer visual cards than rows (visualCards={visualCardsOn}, totalRows={rowsOn})");
            Require(swOn.ElapsedMilliseconds < 1500,
                $"Toggling ShowWindows ON took {swOn.ElapsedMilliseconds}ms (expected < 1500ms)");

            log.AppendLine($"PASS toggle ON: {rowsOff} -> {rowsOn} rows (+{windowsCount} Windows items), "
                + $"realized={realizedOn}, visualCards={visualCardsOn}, elapsed={swOn.ElapsedMilliseconds}ms");

            // 2. Toggle OFF: hide Windows components and measure teardown + re-layout time.
            var swOff = Stopwatch.StartNew();
            vm.ShowWindowsStartupEntries = false;
            window.UpdateLayout();
            await LayoutAsync();
            swOff.Stop();

            Require(vm.StartupDisplayRows.Count == rowsOff,
                $"Expected rows to return to {rowsOff}, got {vm.StartupDisplayRows.Count}");
            Require(vm.StartupTotalCount == totalOff,
                $"Expected StartupTotalCount to return to {totalOff}, got {vm.StartupTotalCount}");
            Require(swOff.ElapsedMilliseconds < 1500,
                $"Toggling ShowWindows OFF took {swOff.ElapsedMilliseconds}ms (expected < 1500ms)");

            log.AppendLine($"PASS toggle OFF: {rowsOn} -> {vm.StartupDisplayRows.Count} rows, elapsed={swOff.ElapsedMilliseconds}ms");

            // 3. Re-enable Windows components and check collapse/expand + virtualized group navigation.
            vm.ShowWindowsStartupEntries = true;
            await LayoutAsync();

            var biggest = vm.StartupGroups.OrderByDescending(g => g.ItemCount).First();
            biggest.IsExpanded = false;
            await LayoutAsync();
            Require(vm.StartupDisplayRows.Count == rowsOn - biggest.ItemCount,
                $"Collapsing {biggest.NameKey} should remove {biggest.ItemCount} rows (got {vm.StartupDisplayRows.Count}, expected {rowsOn - biggest.ItemCount})");

            biggest.IsExpanded = true;
            await LayoutAsync();
            Require(vm.StartupDisplayRows.Count == rowsOn,
                $"Expanding {biggest.NameKey} should restore {rowsOn} rows (got {vm.StartupDisplayRows.Count})");
            log.AppendLine($"PASS single group collapse/expand: {biggest.NameKey} ({biggest.ItemCount} items)");

            vm.CollapseAllGroupsCommand.Execute(null);
            await LayoutAsync();
            Require(vm.StartupDisplayRows.Count == vm.StartupGroups.Count,
                $"CollapseAll expected {vm.StartupGroups.Count} rows, got {vm.StartupDisplayRows.Count}");

            vm.ExpandAllGroupsCommand.Execute(null);
            await LayoutAsync();
            Require(vm.StartupDisplayRows.Count == rowsOn,
                $"ExpandAll expected {rowsOn} rows, got {vm.StartupDisplayRows.Count}");
            log.AppendLine($"PASS collapse/expand all: {vm.StartupGroups.Count} <-> {rowsOn} rows");

            if (vm.StartupGroupNavItems.Count >= 2)
            {
                var firstNav = vm.StartupGroupNavItems[0];
                var lastNav = vm.StartupGroupNavItems[^1];

                // Collapsed target should expand and scroll its heading to the top.
                lastNav.StartupGroup!.IsExpanded = false;
                await LayoutAsync();
                ClickNav(lastNav);
                await LayoutAsync();
                Require(lastNav.StartupGroup.IsExpanded, "Clicking collapsed startup nav group should expand it");
                var lastIndex = vm.StartupDisplayRows.IndexOf(lastNav.StartupGroup);
                var lastContainer = items.ContainerFromIndex(lastIndex);
                Require(lastContainer is not null, "Target startup group container was not realized after nav click");
                var lastRelativeY = lastContainer!.TranslatePoint(default, items)!.Value.Y + items.Margin.Top - scroll.Offset.Y;
                Require(Math.Abs(lastRelativeY) < 2.0,
                    $"Last startup group heading relative Y={lastRelativeY:F1}, offset={scroll.Offset.Y:F1}");

                // Navigate back to first group and verify trailing margin released.
                ClickNav(firstNav);
                await LayoutAsync();
                var firstContainer = items.ContainerFromIndex(0);
                Require(firstContainer is not null, "First startup group container missing after return nav click");
                var firstRelativeY = firstContainer!.TranslatePoint(default, items)!.Value.Y + items.Margin.Top - scroll.Offset.Y;
                Require(Math.Abs(firstRelativeY) < 2.0,
                    $"First startup group heading relative Y={firstRelativeY:F1}, offset={scroll.Offset.Y:F1}");
                Require(items.Margin.Bottom == 0, $"Expected trailing margin released, got {items.Margin.Bottom}");

                // Scroll deep into the list (past the first group) and check reverse nav sync.
                scroll.Offset = new Vector(0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
                await LayoutAsync();
                Require(ReferenceEquals(vm.SelectedStartupGroupNavItem?.StartupGroup, lastNav.StartupGroup),
                    $"Scrolling to bottom should select {lastNav.NameKey}, got {vm.SelectedStartupGroupNavItem?.NameKey ?? "(none)"}");

                scroll.Offset = new Vector(0, 0);
                await LayoutAsync();
                Require(ReferenceEquals(vm.SelectedStartupGroupNavItem?.StartupGroup, firstNav.StartupGroup),
                    $"Scrolling to top should select {firstNav.NameKey}, got {vm.SelectedStartupGroupNavItem?.NameKey ?? "(none)"}");

                log.AppendLine($"PASS virtualized nav & scroll sync: {firstNav.NameKey} <-> {lastNav.NameKey}");
            }

            log.AppendLine("All checks passed.");
            return log.ToString();
        }
        finally
        {
            vm.SearchText = savedSearch;
            vm.HideMicrosoftStartupEntries = savedHideMicrosoft;
            vm.ShowOnlyPendingStartupItems = savedOnlyPending;
            vm.ShowWindowsStartupEntries = savedShowWindows;
            foreach (var group in vm.AllStartupGroups)
            {
                if (savedExpanded.TryGetValue(group.NameKey, out var expanded))
                    group.IsExpanded = expanded;
            }
            vm.SelectedTabIndex = 4;
            await LayoutAsync();
            items.Margin = savedMargin;
            window.UpdateLayout();
            scroll.Offset = savedOffset;
            vm.SelectedTabIndex = savedTab;
        }
    }
}
