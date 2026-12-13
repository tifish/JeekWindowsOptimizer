using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using JeekWindowsOptimizer.Views;

namespace JeekWindowsOptimizer.Mcp;

internal static class GroupNavigationProbe
{
    internal static async Task<Control> RealizeAsync(MainWindow window, ItemsControl items, object item)
    {
        var index = items.Items.IndexOf(item);
        if (index < 0) throw new InvalidOperationException("Missing display row");
        items.ScrollIntoView(index);
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        return items.ContainerFromIndex(index) ?? throw new InvalidOperationException($"Missing container at {index}");
    }

    internal static async Task ClickAsync(MainWindow window, ListBox nav, object item)
    {
        var row = await RealizeAsync(window, nav, item);
        using var pointer = new Avalonia.Input.Pointer(937, PointerType.Mouse, true);
        row.RaiseEvent(new PointerPressedEventArgs(row, pointer, window,
            row.TranslatePoint(new Point(2, 2), window) ?? default, 0,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None, 1));
    }

    internal static string DiskScrollState(MainWindow window, MainViewModel vm)
    {
        var viewer = window.FindControl<ScrollViewer>("DiskSpaceContentScrollViewer")!;
        var items = window.FindControl<ItemsControl>("DiskSpaceGroupsItemsControl")!;
        if (!items.IsEffectivelyVisible || items.ItemsPanelRoot is not VirtualizingStackPanel panel)
            throw new InvalidOperationException("Select the Disk Space tab first.");
        var index = MainWindow.TopRowIndex(items, panel, viewer);
        var y = items.ContainerFromIndex(index)?.TranslatePoint(default, viewer)?.Y;
        return $"offset={viewer.Offset}, top={index}@{y}, bottom={items.Margin.Bottom}, nav={vm.SelectedDiskSpaceGroupNavItem?.NameKey}, status={vm.StatusMessage}";
    }

    internal static async Task<string> VerifyDiskRestoreAsync(MainWindow window, MainViewModel vm)
    {
        if (vm.IsDiskSpaceActive) throw new InvalidOperationException("Wait until disk scanning/operations finish.");
        vm.EnsureDiskSpaceItems();
        using var status = new ProbeStatusScope(vm);
        var restoreLists = window.CaptureProbeListState(vm);
        var shortGroup = new DiskSpaceGroup("RestoreProbeShort", [new TempFilesCleanupItem()]);
        var tab = vm.SelectedTabIndex;
        var search = vm.SearchText;
        var scanned = vm.DiskSpaceScannedOnce;
        var viewer = window.FindControl<ScrollViewer>("DiskSpaceContentScrollViewer")!;
        var items = window.FindControl<ItemsControl>("DiskSpaceGroupsItemsControl")!;
        var results = new List<string>();

        async Task Layout()
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        }

        async Task VerifyOperations(string position)
        {
            await Verify($"{position}-progress", DiskSpaceOperationQueueProbe.RunProgressAsync);
            await Verify($"{position}-pause", DiskSpaceOperationQueueProbe.RunPauseAsync);
            await Verify($"{position}-large_size", DiskSpaceCleanupProbe.LargeSizeHighlightAsync);
        }

        async Task Verify(string scenario, Func<MainWindow, MainViewModel, Task> run)
        {
            double? ListY() => items.TranslatePoint(default, viewer)?.Y;
            (int Index, double? Y) Top()
            {
                var i = MainWindow.TopRowIndex(items, (VirtualizingStackPanel)items.ItemsPanelRoot!, viewer);
                return (i, items.ContainerFromIndex(i)?.TranslatePoint(default, viewer)?.Y);
            }
            var top = Top();
            var row = items.Items[top.Index];
            var listY = ListY();
            var offset = viewer.Offset;
            var margin = items.Margin;
            var key = vm.SelectedDiskSpaceGroupNavItem?.NameKey;
            var message = vm.StatusMessage;
            await run(window, vm);
            await Layout();
            var after = Top();
            var result = $"{scenario} top={top}->{after}, Y={listY}->{ListY()}, offset={offset.Y}->{viewer.Offset.Y}, bottom={margin.Bottom}->{items.Margin.Bottom}, nav={key}->{vm.SelectedDiskSpaceGroupNavItem?.NameKey}, statusRestored={message == vm.StatusMessage}";
            DiskSpaceCleanupProbe.Require(top.Index == after.Index && (items.Items[after.Index] == row ||
                row is DisplayGroup g && items.Items[after.Index] is DisplayGroup current && g.NameKey == current.NameKey) &&
                top.Y.HasValue && top.Y == after.Y && listY.HasValue && listY == ListY() &&
                viewer.Offset == offset && items.Margin == margin &&
                vm.SelectedDiskSpaceGroupNavItem?.NameKey == key && message == vm.StatusMessage, result);
            results.Add(result);
        }

        try
        {
            vm.DiskSpaceScannedOnce = true;
            vm.SelectedTabIndex = MainViewModel.DiskSpaceTabIndex;
            vm.SearchText = "";
            await Layout();
            foreach (var y in new[] { 0, 39 })
            {
                viewer.Offset = new Vector(0, y);
                await Layout();
                DiskSpaceCleanupProbe.Require(viewer.Offset.Y == y, $"Cannot position disk list at {y}");
                await VerifyOperations(y == 0 ? "top" : "non-top");
            }
            viewer.Offset = new Vector(0, (viewer.Extent.Height - viewer.Viewport.Height) / 2);
            await Layout();
            DiskSpaceCleanupProbe.Require(viewer.Offset.Y > 39 && viewer.Offset.Y + viewer.Viewport.Height < viewer.Extent.Height,
                "Expected interior disk list position");
            await VerifyOperations("middle");
            viewer.Offset = default;
            await Layout();
            await RealizeAsync(window, items, items.Items[^1]!);
            viewer.ScrollToEnd();
            await Layout();
            DiskSpaceCleanupProbe.Require(items.ContainerFromIndex(items.ItemCount - 1) != null &&
                Math.Abs(viewer.Extent.Height - viewer.Viewport.Height - viewer.Offset.Y) <= 1, "Expected disk list bottom");
            await VerifyOperations("bottom");
            await Verify("bottom-refresh", (_, model) =>
            {
                model.SearchText = " ";
                return Task.CompletedTask;
            });
            var nav = window.FindControl<ListBox>("DiskSpaceGroupNavigation")!;
            var last = vm.DiskSpaceGroupNavItems[^1];
            await ClickAsync(window, nav, last);
            await Layout();
            DiskSpaceCleanupProbe.Require(items.ContainerFromItem(last.DiskSpaceGroup!)?.TranslatePoint(default, viewer)
                is { Y: >= -1 and <= 1 }, "Expected last disk group at viewport top");
            await VerifyOperations("last-group");
            vm.AllDiskSpaceGroups.Add(shortGroup);
            vm.SearchText = "";
            await Layout();
            await ClickAsync(window, nav, vm.DiskSpaceGroupNavItems.Single(n => n.DiskSpaceGroup == shortGroup));
            await Layout();
            DiskSpaceCleanupProbe.Require(items.Margin.Bottom > 0, "Expected temporary navigation padding");
            await VerifyOperations("padded");
            await Verify("padded-refresh", (_, model) =>
            {
                model.SearchText = " ";
                return Task.CompletedTask;
            });
            return "PASS " + string.Join(" | ", results);
        }
        finally
        {
            vm.AllDiskSpaceGroups.Remove(shortGroup);
            vm.SearchText = search + " ";
            vm.SearchText = search;
            vm.SelectedTabIndex = tab;
            vm.DiskSpaceScannedOnce = scanned;
            await restoreLists();
        }
    }

    internal static async Task<string> RunAsync(MainWindow window, MainViewModel vm)
    {
        if (vm.IsDiskSpaceActive) throw new InvalidOperationException("Wait until disk scanning/operations finish.");
        vm.EnsureDiskSpaceItems();
        using var status = new ProbeStatusScope(vm);
        var restoreLists = window.CaptureProbeListState(vm);
        var savedTab = vm.SelectedTabIndex;
        var savedSearch = vm.SearchText;
        var scanned = vm.DiskSpaceScannedOnce;
        var groups = vm.AllDiskSpaceGroups.ToDictionary(g => g, g => g.IsExpanded);
        var scroll = window.FindControl<ScrollViewer>("DiskSpaceContentScrollViewer")!;
        var items = window.FindControl<ItemsControl>("DiskSpaceGroupsItemsControl")!;
        var navigation = window.FindControl<ListBox>("DiskSpaceGroupNavigation")!;
        var shortGroup = new DiskSpaceGroup("NavigationProbeShort", [new TempFilesCleanupItem()]);
        var results = new List<string>();
        async Task Layout()
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        }
        void AtTop(ItemsControl content, ScrollViewer viewer, object group, string scenario)
        {
            var container = content.ContainerFromItem(group) ?? throw new InvalidOperationException("Missing group container");
            var y = container.TranslatePoint(default, content)!.Value.Y + content.Margin.Top - viewer.Offset.Y;
            DiskSpaceCleanupProbe.Require(Math.Abs(y) < 1.5, $"{scenario}: heading relative Y={y}, offset={viewer.Offset.Y}");
            results.Add(scenario);
        }
        async Task<double> HeadingOffset(ItemsControl content, object group)
        {
            var container = await RealizeAsync(window, content, group);
            return container.TranslatePoint(default, content)!.Value.Y + content.Margin.Top;
        }
        void NavIs(DiskSpaceGroup expected, string scenario)
        {
            var actual = vm.SelectedDiskSpaceGroupNavItem?.DiskSpaceGroup;
            DiskSpaceCleanupProbe.Require(ReferenceEquals(actual, expected),
                $"{scenario}: nav shows '{actual?.NameKey ?? "(none)"}', expected '{expected.NameKey}'");
            results.Add(scenario);
        }
        try
        {
            vm.DiskSpaceScannedOnce = true;
            vm.SearchText = "";
            vm.SelectedTabIndex = 3;
            await Layout();
            var first = vm.DiskSpaceGroupNavItems[0];
            var developer = vm.DiskSpaceGroupNavItems[1];
            await ClickAsync(window, navigation, developer);
            await Layout();
            AtTop(items, scroll, developer.DiskSpaceGroup!, "pointer activation");
            scroll.Offset += new Vector(0, 250);
            await ClickAsync(window, navigation, developer);
            await Layout();
            AtTop(items, scroll, developer.DiskSpaceGroup!, "repeat selected row");
            await ClickAsync(window, navigation, first);
            await Layout();
            AtTop(items, scroll, first.DiskSpaceGroup!, "backward navigation");
            developer.DiskSpaceGroup!.IsExpanded = false;
            await ClickAsync(window, navigation, developer);
            await Layout();
            DiskSpaceCleanupProbe.Require(developer.DiskSpaceGroup.IsExpanded, "collapsed group reopened");
            AtTop(items, scroll, developer.DiskSpaceGroup, "expand before positioning");
            // Scrolling now moves the nav highlight with the content, so Enter acts on whatever
            // row the scroll left highlighted. That is the contract worth asserting: the keyboard
            // path positions the selected group, whichever one that is.
            scroll.Offset += new Vector(0, 200);
            await Layout();
            var highlighted = (GroupNavItem)navigation.SelectedItem!;
            navigation.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await Layout();
            AtTop(items, scroll, highlighted.DiskSpaceGroup!, "keyboard reactivation");
            vm.ActivateGroupNavigation(developer);
            vm.ActivateGroupNavigation(first);
            await Layout();
            AtTop(items, scroll, first.DiskSpaceGroup!, "latest rapid click wins");
            vm.AllDiskSpaceGroups.Add(shortGroup);
            vm.SearchText = " "; // Rebuild visible groups without filtering.
            await Layout();
            var shortNav = vm.DiskSpaceGroupNavItems.Single(n => n.DiskSpaceGroup == shortGroup);
            await ClickAsync(window, navigation, shortNav);
            await Layout();
            AtTop(items, scroll, shortGroup, "short final group");
            var firstAgain = vm.DiskSpaceGroupNavItems[0];
            await ClickAsync(window, navigation, firstAgain);
            await Layout();
            AtTop(items, scroll, firstAgain.DiskSpaceGroup!, "return from short final group");
            // The trailing space a short last group needs must not stay behind as dead scroll area.
            DiskSpaceCleanupProbe.Require(items.Margin.Bottom == 0, $"trailing space released (bottom={items.Margin.Bottom})");
            results.Add("trailing space released");
            // Filter by the always-available first built-in item name so the probe does not depend on optional tools.
            vm.SearchText = vm.DiskSpaceGroups[0].Items[0].Name;
            await Layout();
            await ClickAsync(window, navigation, vm.DiskSpaceGroupNavItems.Single());
            await Layout();
            AtTop(items, scroll, vm.DiskSpaceGroups.Single(), "filtered replacement group");
            // The reverse link: scrolling the content moves the nav selection, and must never
            // scroll back, or the view would fight the user's wheel.
            vm.SearchText = "";
            await Layout();
            if (vm.DiskSpaceGroups.Count >= 2)
            {
                var firstGroup = vm.DiskSpaceGroups[0];
                var secondGroup = vm.DiskSpaceGroups[1];

                scroll.Offset = new Vector(0, 0);
                await Layout();
                NavIs(firstGroup, "top of the content selects the first group");

                scroll.Offset = new Vector(0, await HeadingOffset(items, secondGroup));
                await Layout();
                NavIs(secondGroup, "scrolling to a heading selects that group");

                // Part way inside a group: still that group, and crucially the offset must stay
                // exactly where it was put. A sync that scrolled back would snap it to the heading.
                var inside = await HeadingOffset(items, secondGroup) + 120;
                scroll.Offset = new Vector(0, inside);
                await Layout();
                NavIs(secondGroup, "scrolling inside a group keeps it selected");
                DiskSpaceCleanupProbe.Require(Math.Abs(scroll.Offset.Y - inside) < 1.5,
                    $"scroll sync does not scroll back: offset={scroll.Offset.Y}, expected {inside}");
                results.Add("scroll sync does not scroll back");

                // A few pixels above a heading still belongs to the group before it.
                scroll.Offset = new Vector(0, Math.Max(0, await HeadingOffset(items, secondGroup) - 5));
                await Layout();
                NavIs(firstGroup, "just above a heading keeps the previous group");

                // The very bottom belongs to the last group even when that group is too short for
                // its heading to ever reach the top of the viewport.
                scroll.Offset = new Vector(0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
                await Layout();
                NavIs(vm.DiskSpaceGroups[^1], "bottom of the content selects the last group");

                // A deliberate nav click still wins: the sync must not undo its positioning.
                await ClickAsync(window, navigation, vm.DiskSpaceGroupNavItems[0]);
                await Layout();
                AtTop(items, scroll, firstGroup, "click still positions after a scroll sync");
                NavIs(firstGroup, "click leaves its own group selected");
            }

            foreach (var tab in new[] { (0, "OptimizationGroupNavigation", "OptimizationGroupsItemsControl", "OptimizationContentScrollViewer"),
                (5, "ToolGroupNavigation", "ToolGroupsItemsControl", "ToolsContentScrollViewer") })
            {
                vm.SearchText = "";
                vm.SelectedTabIndex = tab.Item1;
                await Layout();
                var nav = window.FindControl<ListBox>(tab.Item2)!;
                var content = window.FindControl<ItemsControl>(tab.Item3)!;
                var viewer = window.FindControl<ScrollViewer>(tab.Item4)!;
                if (nav.Items.Count == 0) continue;
                var entry = (GroupNavItem)nav.Items[0]!;
                var group = (object?)entry.OptimizationGroup ?? entry.ToolGroup!;
                await ClickAsync(window, nav, entry);
                await Layout();
                viewer.Offset += new Vector(0, 150);
                await ClickAsync(window, nav, entry);
                await Layout();
                AtTop(content, viewer, group, tab.Item2 + " repeated pointer");
            }
            return "PASS navigation: " + string.Join(", ", results);
        }
        finally
        {
            vm.AllDiskSpaceGroups.Remove(shortGroup);
            foreach (var (group, expanded) in groups) group.IsExpanded = expanded;
            vm.SelectedTabIndex = 3;
            vm.SearchText = savedSearch + " ";
            vm.SearchText = savedSearch;
            vm.SelectedTabIndex = savedTab;
            await restoreLists();
            vm.DiskSpaceScannedOnce = scanned;
        }
    }
}
