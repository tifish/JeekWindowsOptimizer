using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace JeekWindowsOptimizer.Views;

internal readonly struct ProbeStatusScope(MainViewModel vm) : IDisposable
{
    private readonly string _message = vm.StatusMessage;
    public void Dispose() => vm.StatusMessage = _message;
}

public partial class MainWindow
{
    // Switching tabs or clearing search can rebuild the original list as well as the probe's list.
    internal Func<Task> CaptureProbeListState(MainViewModel vm)
    {
        var lists = new[]
        {
            (OptimizationContentScrollViewer, OptimizationGroupNavigation),
            (DiskSpaceContentScrollViewer, DiskSpaceGroupNavigation),
            (StartupContentScrollViewer, StartupGroupNavigation),
            (ToolsContentScrollViewer, ToolGroupNavigation),
        };
        var states = lists.Select(pair =>
        {
            var (viewer, nav) = pair;
            var items = GroupsItemsControlFor(viewer)!;
            var index = items.IsEffectivelyVisible && items.ItemsPanelRoot is VirtualizingStackPanel panel
                ? TopRowIndex(items, panel, viewer) : -1;
            var row = index >= 0 && index < items.ItemCount ? items.Items[index] : null;
            var inset = row is null ? null : viewer.Offset.Y - items.Margin.Top
                - items.ContainerFromIndex(index)?.TranslatePoint(default, items)?.Y;
            var bottom = viewer.Offset.Y > 0 && viewer.Offset.Y + viewer.Viewport.Height >= viewer.Extent.Height - 1;
            return (viewer, nav, items, row, index, inset, bottom, viewer.Offset, items.Margin, padded: _paddedLists.Contains(items),
                key: (nav.SelectedItem as GroupNavItem)?.NameKey);
        }).ToArray();

        return async () =>
        {
            ++_scrollRequestVersion;
            _restoringLists = true;
            try
            {
                foreach (var state in states)
                {
                    _paddedLists.Remove(state.items);
                    state.items.Margin = state.Margin;
                    if (state.key is null)
                        state.nav.SelectedIndex = -1;
                    else if (state.nav.Items.OfType<GroupNavItem>().FirstOrDefault(n => n.NameKey == state.key) is { } entry)
                        vm.SyncGroupNavigationToScroll((object?)entry.OptimizationGroup ?? (object?)entry.ToolGroup
                            ?? (object?)entry.DiskSpaceGroup ?? entry.StartupGroup!);
                }
                await Dispatcher.UIThread.InvokeAsync(UpdateLayout, DispatcherPriority.Background);
                foreach (var state in states)
                {
                    var items = state.items;
                    var viewer = state.viewer;

                    if (!items.IsEffectivelyVisible || state.inset is not { } inset || state.Offset.Y == 0)
                    {
                        viewer.Offset = state.Offset;
                        continue;
                    }
                    var index = items.Items.IndexOf(state.row);
                    if (index < 0) index = state.index;
                    if (index >= items.ItemCount) continue;
                    RestoreListAnchor(items, viewer, index, inset, state.Offset, state.bottom);
                }
                await Dispatcher.UIThread.InvokeAsync(UpdateLayout, DispatcherPriority.Background);
            }
            finally
            {
                foreach (var state in states)
                    if (state.padded) _paddedLists.Add(state.items);
                _restoringLists = false;
            }
        };
    }
}
