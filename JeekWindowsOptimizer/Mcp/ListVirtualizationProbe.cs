using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using JeekWindowsOptimizer.Views;
using static JeekWindowsOptimizer.Mcp.DiskSpaceCleanupProbe;

namespace JeekWindowsOptimizer.Mcp;

internal static class ListVirtualizationProbe
{
    private sealed class Setting : TestItem
    {
        public TaskCompletionSource<bool>? Pending { get; set; }
        public int Calls { get; private set; }

        protected override Task<bool> IsOptimizedChanging(bool value)
        {
            Calls++;
            return Pending?.Task ?? Task.FromResult(false);
        }

        public Setting(int index, int tab)
        {
            Category = (OptimizationItemCategory)tab;
            IsOptimized = index % 2 == 1;
            IsChecked = index % 3 == 0;
        }
    }

    private sealed class Cleanup(string group, int index) : DiskSpaceCleanupItem
    {
        public override string GroupNameKey => group;
        public override string NameKey => $"{group}-{index}";
        public override string DescriptionKey => "DiskSpaceCleanup";
        protected override Task<long> ScanCore(CancellationToken token) => throw new NotSupportedException();
        protected override Task<bool> CleanCore(CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class Relocation : DiskSpaceRelocationItem
    {
        public override string GroupNameKey => "ProbeGroup00";
        public override string NameKey { get; }
        public override string DescriptionKey => "DownloadsRelocationDescription";
        public override string DefaultLocationText => CurrentLocation;
        public override bool IsAtDefaultLocation => true;

        public Relocation(int index, DriveOption[] options)
        {
            NameKey = $"ProbeMove{index}";
            CurrentLocation = @"C:\Probe";
            State = DiskSpaceItemState.Scanned;
            SetTargetDrives(options);
        }

        public override string GetTargetPath(DriveOption drive) => drive.Root;
        protected override Task RefreshCoreAsync(CancellationToken token) => throw new NotSupportedException();
        protected override Task<(bool, string?)> MoveCoreAsync(DriveOption drive, CancellationToken token) =>
            throw new NotSupportedException();
        protected override Task<(bool, string?)> RestoreDefaultCoreAsync(CancellationToken token) =>
            throw new NotSupportedException();
    }

    internal static async Task<string> RunAsync()
    {
        // No app startup, settings writes, real items or input focus in this separate visual tree.
        using var vm = new MainViewModel(probe: true) { IsBusy = false };
        var window = new MainWindow(probe: true)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Position = new PixelPoint(-30000, -30000),
            ShowInTaskbar = false,
            ShowActivated = false,
            DataContext = vm,
        };
        var results = new List<string>();
        async Task Layout()
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        }

        async Task<long> Measure(Action action)
        {
            var timer = Stopwatch.StartNew();
            action();
            await Layout();
            return timer.ElapsedMilliseconds;
        }

        try
        {
            var sources = new[] { vm.OptimizingGroups, vm.AntivirusGroups, vm.PersonalGroups };
            for (var g = 0; g < 12; g++)
            {
                var key = $"ProbeGroup{g:D2}";
                var count = g is 1 or 11 ? 1 : 31;
                for (var t = 0; t < sources.Length; t++)
                    sources[t].Add(new OptimizationGroup(key, Enumerable.Range(0, count)
                        .Select(i => new Setting(i, t)).ToArray()));
                if (g == 0)
                {
                    DriveOption[] drives = [new(@"X:\", 3, true), new(@"Y:\", 2, true), new(@"Z:\", 1, true)];
                    vm.AddDiskSpaceItem(new Cleanup(key, 0));
                    for (var i = 0; i < 2; i++)
                        vm.AddDiskSpaceItem(new Relocation(i, drives));
                    vm.AllDiskSpaceGroups[0].RefreshGroupTargetDrives(null, false);
                }
                for (var i = g == 0 ? 3 : 0; i < count; i++)
                    vm.AddDiskSpaceItem(new Cleanup(key, i) { IsChecked = i % 2 == 0 });
                vm.AllToolGroups.Add(new ToolGroup(key, Enumerable.Range(0, count)
                    .Select(i => new ToolItem(key, $"{key}-{i}", "Tools", ToolExecutionKind.PackagedExecutable,
                        "MissingProbeTool.exe", "", false, false, true, false)).ToArray()));
            }

            vm.SelectedTabIndex = 5;
            window.Show();
            await Layout();
            foreach (var tab in new[] { 0, 1, 2, 3, 5 })
            {
                var prefix = tab switch { 3 => "DiskSpace", 5 => "Tool", _ => "Optimization" };
                var items = window.FindControl<ItemsControl>(prefix + "GroupsItemsControl")!;
                var nav = window.FindControl<ListBox>(prefix + "GroupNavigation")!;
                var viewer = window.FindControl<ScrollViewer>((tab == 5 ? "Tools" : prefix) + "ContentScrollViewer")!;
                var switchMs = await Measure(() => vm.SelectedTabIndex = tab);
                Require(items.ItemsPanelRoot is VirtualizingStackPanel, $"tab {tab}: wrong panel");
                var total = items.Items.Count;
                var realized = items.GetRealizedContainers().ToArray();
                var cards = realized.SelectMany(c => c.GetVisualDescendants()).OfType<Control>()
                    .Count(c => c.Classes.Contains(tab == 5 ? "tool-card" : "setting-card"));
                Require(total >= 170 && realized.Length > 0 && realized.Length < total / 3 &&
                    cards > 0 && cards < total / 3, $"tab {tab}: {total} rows, {realized.Length} containers, {cards} cards");

                var search = await Measure(() => vm.SearchText = "ProbeGroup01");
                Require(items.Items.Count == 2, $"tab {tab}: search returned {items.Items.Count} rows");
                var clear = await Measure(() => vm.SearchText = "");
                Require(items.Items.Count == total, "clear search");
                var filter = "";
                if (tab < 3)
                {
                    var only = await Measure(() => vm.ShowOnlyNotOptimized = true);
                    Require(items.Items.Count < total && items.Items.OfType<OptimizationItem>().All(i => !i.IsOptimized),
                        "unoptimized filter");
                    filter = $", filter={only}/{await Measure(() => vm.ShowOnlyNotOptimized = false)}";
                }
                var collapse = await Measure(() => vm.CollapseAllGroupsCommand.Execute(null));
                Require(items.Items.Count == 12, "collapse all");
                var expand = await Measure(() => vm.ExpandAllGroupsCommand.Execute(null));
                Require(items.Items.Count == total, "expand all");

                var groups = items.Items.OfType<DisplayGroup>().ToArray();
                async Task Click(int index)
                {
                    var entry = nav.Items[index]!;
                    await GroupNavigationProbe.ClickAsync(window, nav, entry);
                    await Layout();
                    var row = items.ContainerFromItem(groups[index]);
                    var y = row?.TranslatePoint(default, items)?.Y - viewer.Offset.Y;
                    Require(groups[index].IsExpanded && nav.SelectedItem == entry && y is > -1.5 and < 1.5,
                        $"tab {tab}, group {index}: y={y}, selected={nav.SelectedIndex}, offset={viewer.Offset.Y}");
                }

                await Click(0);
                var first = items.Items[1]!;
                if (first is Setting current)
                {
                    var toggle = items.ContainerFromIndex(1)!.GetVisualDescendants().OfType<ToggleSwitch>().Single();
                    current.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    toggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                    Require(vm.IsBusy && current.Calls == 1, "synthetic switch did not start");
                    var next = (Setting)items.Items[2]!;
                    toggle.DataContext = next;
                    current.Pending.SetResult(false);
                    await Layout();
                    Require(!vm.IsBusy && toggle.IsChecked == true && next.Calls == 0, "late switch write crossed rows");
                    toggle.ClearValue(StyledElement.DataContextProperty);
                    await Layout();
                }
                if (first is Cleanup cleanup)
                {
                    var updates = 0;
                    vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.CanCleanDiskSpace)) updates++; };
                    vm.SelectNoneDiskSpaceGroupCommand.Execute(groups[0]);
                    Require(updates == 1 && !cleanup.IsChecked, $"batch updates={updates}");
                    var group = (DiskSpaceGroup)groups[0];
                    var selector = items.ContainerFromIndex(0)!.GetVisualDescendants().OfType<ComboBox>().Single();
                    Require(!selector.GetVisualAncestors().OfType<ToggleButton>().Any(), "nested drive selector");
                    selector.SelectedIndex = group.GroupTargetDrives.Count - 1;
                    await Layout();
                    Require(group.IsExpanded && updates == 2 && group.Items.OfType<Relocation>()
                        .All(i => i.SelectedTargetDrive == group.GroupTargetDrives.Last()), $"target drive batch updates={updates}");
                    cleanup.QueuePosition = 2;
                    Require(ReferenceEquals(items.ContainerFromIndex(1)?.DataContext, cleanup), "queue update replaced row");
                }

                await Click(1);
                if (tab == 5)
                {
                    var pair = (ToolPairRow)items.Items[items.Items.IndexOf(groups[1]) + 1]!;
                    Require(pair.Right is null && pair.Left == vm.ToolGroups[1].Items[0], "odd tool group");
                    var single = items.ContainerFromItem(pair)!.GetVisualDescendants().OfType<Button>()
                        .Single(b => b.Classes.Contains("tool-card"));
                    Require(single.Command == pair.Left.RunCommand && single.Bounds.Width < items.Bounds.Width * .55,
                        "odd tool row must leave right column empty");
                }
                var secondHeading = items.ContainerFromItem(groups[2])!;
                viewer.Offset = new Vector(0, secondHeading.TranslatePoint(default, items)!.Value.Y + 70);
                await Layout();
                Require(nav.SelectedIndex == 2, $"tab {tab}: reverse sync inside group");
                await Click(2);
                var header = items.ContainerFromItem(groups[2])!.GetVisualDescendants().OfType<ToggleButton>()
                    .Single(b => b.Classes.Contains("group-header"));
                Require(header.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == groups[2].Name),
                    $"tab {tab}: header text");
                header.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
                await Layout();
                Require(!groups[2].IsExpanded && items.Items.Count < total, "header collapse");
                await Click(2);
                groups[5].IsExpanded = false;
                await Layout();
                await Click(5);
                if (tab == 3)
                {
                    viewer.Offset += new Vector(0, 80);
                    await Layout();
                    var anchor = vm.DiskSpaceGroups[5].Items[0];
                    double AnchorY() => items.ContainerFromItem(anchor)?.TranslatePoint(default, items)?.Y
                        - viewer.Offset.Y ?? double.NaN;
                    var before = AnchorY();
                    vm.AddDiskSpaceItem(new Cleanup("ProbeGroup00", 100));
                    vm.SearchText = " "; // Refresh after an insertion above the viewport.
                    await Layout();
                    Require(Math.Abs(AnchorY() - before) < 1.5, $"disk anchor {before} -> {AnchorY()}");
                }
                await Click(11);
                Require(items.ContainerFromIndex(1) is null, "first card still realized");
                viewer.Offset = default;
                await Layout();
                Require(nav.SelectedIndex == 0, $"tab {tab}: reverse sync");
                Require(items.Margin.Bottom == 0, "trailing space");
                await Click(0);
                var controls = items.ContainerFromIndex(1)!.GetVisualDescendants().OfType<Control>().ToList();
                switch (first)
                {
                    case Setting setting:
                        Require(controls.OfType<ToggleSwitch>().Single().IsChecked == setting.IsOptimized &&
                            controls.OfType<CheckBox>().Single().IsChecked == setting.IsChecked && setting.IsChecked &&
                            !setting.IsOptimized && sources[tab].SelectMany(g => g.Items).Cast<Setting>().Sum(i => i.Calls) == 1,
                            "recycled setting");
                        break;
                    case Cleanup disk:
                        Require(controls.OfType<CheckBox>().Single().IsChecked == false && !disk.IsChecked &&
                            disk.QueuePosition == 2, "recycled cleanup");
                        var drive = vm.DiskSpaceGroups[0].GroupTargetDrives.Last();
                        Require(vm.DiskSpaceGroups[0].SelectedGroupTargetDrive == drive &&
                            vm.DiskSpaceGroups[0].Items.OfType<Relocation>().All(i => i.SelectedTargetDrive == drive),
                            "recycled target drive");
                        disk.QueuePosition = 0;
                        vm.SearchText = "ProbeMove";
                        await Layout();
                        var filtered = vm.DiskSpaceGroups.Single();
                        var preferred = filtered.GroupTargetDrives.First();
                        filtered.SelectedGroupTargetDrive = preferred;
                        vm.SearchText = "";
                        await Layout();
                        Require(vm.DiskSpaceGroups[0].SelectedGroupTargetDrive == preferred,
                            "filtered target drive did not survive clearing search");
                        break;
                    case ToolPairRow pair:
                        var buttons = controls.OfType<Button>().Where(b => b.Classes.Contains("tool-card")).ToArray();
                        Require(buttons.Length == 2 && buttons[0].Command == pair.Left.RunCommand &&
                            buttons[1].Command == pair.Right!.RunCommand && buttons.All(b => b.Focusable) &&
                            buttons[0].Bounds.Height == buttons[1].Bounds.Height, "tool pair layout and commands");
                        break;
                }

                results.Add($"PASS tab {tab}: rows={total}, realized={realized.Length}, cards={cards}, ms switch={switchMs}, search/clear={search}/{clear}{filter}, collapse/expand={collapse}/{expand}, navigation and recycling");
            }
            return string.Join(Environment.NewLine, results);
        }
        finally
        {
            window.DataContext = null;
            window.Close();
        }
    }
}
