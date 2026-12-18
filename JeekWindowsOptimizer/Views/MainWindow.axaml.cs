using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using MsBox.Avalonia;
using MsBox.Avalonia.Dto;
using ZLogger;

namespace JeekWindowsOptimizer.Views;

public partial class MainWindow : Window
{
    private static readonly ILogger Log = LogManager.CreateLogger<MainWindow>();

    private MainViewModel? _subscribedViewModel;
    private bool _allowCloseWithoutPrompt;
    private bool _isCloseConfirmationOpen;
    private MenuFlyout? _activeDiskTreeMenu;

    internal MenuFlyout? ActiveDiskTreeMenuFlyout => _activeDiskTreeMenu;

    internal Func<string, string, string, string, Task<bool>>? ExitConfirmationOverride { get; set; }
    internal Action? CloseWindowOverride { get; set; }

    public MainWindow() : this(false) { }

    internal MainWindow(bool probe)
    {
        InitializeComponent();
        SizeChanged += (_, e) => Classes.Set("compact", e.NewSize.Width < 1150);
        foreach (var navigation in new[]
                 {
                     OptimizationGroupNavigation, DiskSpaceGroupNavigation,
                     StartupGroupNavigation, ToolGroupNavigation,
                 })
        {
            // ListBox handles pointer presses itself; observe the tunnel, including already-selected rows.
            navigation.AddHandler(PointerPressedEvent, GroupNavigation_OnPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            navigation.AddHandler(KeyDownEvent, GroupNavigation_OnKeyDown, RoutingStrategies.Tunnel);
        }

        // The other direction: scrolling the content pane moves the left-nav selection with it.
        foreach (var scroll in new[]
                 {
                     OptimizationContentScrollViewer, DiskSpaceContentScrollViewer,
                     StartupContentScrollViewer, ToolsContentScrollViewer,
                 })
        {
            scroll.ScrollChanged += ContentScrollViewer_OnScrollChanged;
            var items = GroupsItemsControlFor(scroll)!;
            items.Items.CollectionChanged += (_, _) => ClearNavigationPadding(items);
        }

        // Scrolling by hand takes the list back from the operation pin.
        DiskSpaceContentScrollViewer.AddHandler(PointerWheelChangedEvent, (_, _) => ReleaseDiskOperationPin(),
            RoutingStrategies.Tunnel, handledEventsToo: true);
        DiskSpaceContentScrollViewer.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.Source is Visual source && source.FindAncestorOfType<ScrollBar>(includeSelf: true) is not null)
                ReleaseDiskOperationPin();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        DiskSpaceContentScrollViewer.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
                ReleaseDiskOperationPin();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        DiskSpaceGroupsItemsControl.AddHandler(GotFocusEvent, (_, e) => _lastDiskFocusMethod = e.NavigationMethod,
            RoutingStrategies.Bubble, handledEventsToo: true);
        DiskSpaceGroupsItemsControl.AddHandler(RequestBringIntoViewEvent, DiskSpaceGroupsItemsControl_OnRequestBringIntoView,
            RoutingStrategies.Bubble);

        UpdateFontFamily();
        DataContextChanged += OnDataContextChanged;
        if (probe) return;

        Localizer.LanguageChanged += OnLanguageChanged;
        Loaded += OnLoaded;
        Activated += OnActivated;
        Deactivated += OnDeactivated;
        Closing += OnClosing;

#if DEBUG
        Application.Current?.AttachDeveloperTools();
#endif
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.ScrollToGroupRequested -= OnScrollToGroupRequested;
            _subscribedViewModel.DiskRowsRefreshing -= CaptureDiskAnchor;
            _subscribedViewModel.DiskRowsRefreshed -= RestoreDiskAnchor;
            _subscribedViewModel.ScrollToDiskTreeRowRequested -= OnScrollToDiskTreeRowRequested;
            _subscribedViewModel.SavingDiskTreeScrollOffset -= OnSavingDiskTreeScrollOffset;
            _subscribedViewModel.RestoringDiskTreeScrollOffset -= OnRestoringDiskTreeScrollOffset;
            _subscribedViewModel.ScrollToDiskSpaceItemRequested -= OnScrollToDiskSpaceItemRequested;
            _subscribedViewModel.AskAiForDiskTreeRowRequested -= OnAskAiForDiskTreeRowRequested;
            _subscribedViewModel.OperationQueue.Changed -= OnDiskOperationQueueChanged;
            _subscribedViewModel.DiskOperationStarting -= OnDiskOperationStarting;
            _subscribedViewModel.DiskOperationAborted -= OnDiskOperationAborted;
            ReleaseDiskOperationPin();
            _subscribedViewModel = null;
        }

        if (DataContext is MainViewModel vm)
        {
            _subscribedViewModel = vm;
            vm.ScrollToGroupRequested += OnScrollToGroupRequested;
            vm.DiskRowsRefreshing += CaptureDiskAnchor;
            vm.DiskRowsRefreshed += RestoreDiskAnchor;
            vm.ScrollToDiskTreeRowRequested += OnScrollToDiskTreeRowRequested;
            vm.SavingDiskTreeScrollOffset += OnSavingDiskTreeScrollOffset;
            vm.RestoringDiskTreeScrollOffset += OnRestoringDiskTreeScrollOffset;
            vm.ScrollToDiskSpaceItemRequested += OnScrollToDiskSpaceItemRequested;
            vm.AskAiForDiskTreeRowRequested += OnAskAiForDiskTreeRowRequested;
            vm.OperationQueue.Changed += OnDiskOperationQueueChanged;
            vm.DiskOperationStarting += OnDiskOperationStarting;
            vm.DiskOperationAborted += OnDiskOperationAborted;
        }
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        // The shell's folder-move progress dialog parents itself to this window.
        UserFolderRelocationItem.OwnerWindowHandle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        WindowClassIcon.ApplyExeIcon(UserFolderRelocationItem.OwnerWindowHandle);

        if (DataContext is MainViewModel vm && vm.LoadedCommand.CanExecute(null))
            vm.LoadedCommand.Execute(null);
    }

    // ReSharper disable once AsyncVoidMethod
    private async void OnActivated(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel vm)
            await vm.RecheckPendingPrerequisiteItemAsync();
    }

    private void OnDeactivated(object? sender, EventArgs e)
    {
        SaveUncheckedOptimizationItemsIfChanged();
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_allowCloseWithoutPrompt
            && e.CloseReason is not (WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
            && DataContext is MainViewModel vm
            && vm.ShouldConfirmExit(out var title, out var message, out var confirmButton, out var stayButton))
        {
            e.Cancel = true;
            if (!_isCloseConfirmationOpen)
                _ = ConfirmAndCloseAsync(vm, title, message, confirmButton, stayButton);
            return;
        }

        CloseActiveDiskTreeMenu();
        _assistant?.Shutdown();
        SaveUncheckedOptimizationItemsIfChanged();
        Localizer.LanguageChanged -= OnLanguageChanged;
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.ScrollToGroupRequested -= OnScrollToGroupRequested;
            _subscribedViewModel.DiskRowsRefreshing -= CaptureDiskAnchor;
            _subscribedViewModel.DiskRowsRefreshed -= RestoreDiskAnchor;
            _subscribedViewModel.ScrollToDiskTreeRowRequested -= OnScrollToDiskTreeRowRequested;
            _subscribedViewModel.SavingDiskTreeScrollOffset -= OnSavingDiskTreeScrollOffset;
            _subscribedViewModel.RestoringDiskTreeScrollOffset -= OnRestoringDiskTreeScrollOffset;
            _subscribedViewModel.ScrollToDiskSpaceItemRequested -= OnScrollToDiskSpaceItemRequested;
            _subscribedViewModel.AskAiForDiskTreeRowRequested -= OnAskAiForDiskTreeRowRequested;
            _subscribedViewModel.OperationQueue.Changed -= OnDiskOperationQueueChanged;
            _subscribedViewModel.DiskOperationStarting -= OnDiskOperationStarting;
            _subscribedViewModel.DiskOperationAborted -= OnDiskOperationAborted;
            ReleaseDiskOperationPin();
            _subscribedViewModel = null;
        }
        if (DataContext is IDisposable disposable)
            disposable.Dispose();
    }

    private async Task ConfirmAndCloseAsync(
        MainViewModel vm,
        string title,
        string message,
        string confirmButton,
        string stayButton
    )
    {
        _isCloseConfirmationOpen = true;
        try
        {
            var confirmed = ExitConfirmationOverride is not null
                ? await ExitConfirmationOverride(title, message, confirmButton, stayButton)
                : await ShowExitConfirmationDialogAsync(title, message, confirmButton, stayButton);
            if (!confirmed)
                return;

            await vm.PrepareExitDuringDiskSpaceOperationAsync();
            if (CloseWindowOverride is not null)
            {
                CloseWindowOverride();
                return;
            }
            _allowCloseWithoutPrompt = true;
            Close();
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Failed to confirm exit during active disk space operation");
        }
        finally
        {
            _isCloseConfirmationOpen = false;
        }
    }

    internal async Task<bool> ShowExitConfirmationDialogAsync(
        string title,
        string message,
        string confirmButton,
        string stayButton
    )
    {
        var box = MessageBoxManager.GetMessageBoxCustom(new MessageBoxCustomParams
        {
            ContentTitle = title,
            ContentMessage = message,
            ButtonDefinitions =
            [
                new() { Name = confirmButton },
                new() { Name = stayButton, IsDefault = true, IsCancel = true },
            ],
            Icon = MsBox.Avalonia.Enums.Icon.Warning,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = Localizer.Get("DefaultFontName"),
        });
        var answer = await box.ShowWindowDialogAsync(this);
        return answer == confirmButton;
    }

    private void GroupNavigation_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not ListBox navigation || DataContext is not MainViewModel vm
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not Visual source) return;
        var row = source as ListBoxItem ?? source.GetVisualAncestors().OfType<ListBoxItem>().FirstOrDefault();
        if (row?.DataContext is GroupNavItem item && navigation.Items.Contains(item))
            vm.ActivateGroupNavigation(item);
    }

    private void GroupNavigation_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space) || sender is not ListBox { SelectedItem: GroupNavItem item }
            || DataContext is not MainViewModel vm) return;
        vm.ActivateGroupNavigation(item);
        e.Handled = true;
    }

    private int _scrollRequestVersion;

    private void OnScrollToGroupRequested(object? sender, object? group)
    {
        if (group is null) return;
        if (group is DiskSpaceGroup)
            ReleaseDiskOperationPin();
        var version = ++_scrollRequestVersion;
        Dispatcher.UIThread.Post(() => ScrollContentToGroup(group, version), DispatcherPriority.Loaded);
    }

    private void ScrollContentToGroup(object group, int version, bool retry = true)
    {
        if (version != _scrollRequestVersion) return;
        var (items, scroll) = group switch
        {
            OptimizationGroup => (OptimizationGroupsItemsControl, OptimizationContentScrollViewer),
            ToolGroup => (ToolGroupsItemsControl, ToolsContentScrollViewer),
            DiskSpaceGroup => (DiskSpaceGroupsItemsControl, DiskSpaceContentScrollViewer),
            Startup.StartupGroup => (StartupGroupsItemsControl, StartupContentScrollViewer),
            _ => ((ItemsControl?)null, (ScrollViewer?)null),
        };
        if (items is null || scroll is null || !items.IsEffectivelyVisible) return;
        UpdateLayout();
        var index = items.Items.IndexOf(group);
        if (index < 0)
        {
            if (retry) Dispatcher.UIThread.Post(() => ScrollContentToGroup(group, version, false), DispatcherPriority.Loaded);
            return;
        }

        // Everything below changes the layout and the offset, which raises ScrollChanged. Those
        // are this method's own doing, not the user scrolling, so the nav sync ignores them.
        _applyingProgrammaticScroll = true;
        try
        {
            // A short final group needs trailing space to put its heading at the viewport top, but
            // only as much as this target really needs: space left over from an earlier navigation
            // is dead scroll area, and it goes stale on resize or when a group is collapsed.
            if (items.Margin.Bottom != 0)
            {
                ClearNavigationPadding(items, force: true);
                UpdateLayout();
            }

            ScrollVirtualizedGroupToTop(items, scroll, index);
            // Expanding a collapsed group can raise ScrollChanged before this posted request runs.
            if (version == _scrollRequestVersion && DataContext is MainViewModel vm)
                vm.SyncGroupNavigationToScroll(group);
        }
        finally
        {
            // Avalonia can raise ScrollChanged on a later layout pass, so release the guard
            // after that pass rather than at the end of this method.
            Dispatcher.UIThread.Post(() => _applyingProgrammaticScroll = false, DispatcherPriority.Loaded);
        }
    }

    private void ScrollVirtualizedGroupToTop(ItemsControl items, ScrollViewer scroll, int index, double inset = 0, bool pad = true)
    {
        // A virtualized panel only materializes containers near the viewport and initially uses
        // estimated heights for off-screen rows, so converge over a few layout passes until the
        // target heading sits at the viewport top.
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var container = items.ContainerFromIndex(index);
            if (container is null)
            {
                items.ScrollIntoView(index);
                UpdateLayout();
                container = items.ContainerFromIndex(index);
                if (container is null)
                    continue;
            }

            if (container.TranslatePoint(default, items) is not { } position)
                return;

            var margin = items.Margin;
            var targetOffset = position.Y + margin.Top + inset;
            // The virtualized extent can round past the last row until the next refresh.
            // Keep enough padding for the measured tail so the saved offset won't be clamped.
            var extent = scroll.Extent.Height;
            if (pad && items.ContainerFromIndex(items.ItemCount - 1) is { IsArrangeValid: true } last
                && last.TranslatePoint(default, items) is { } origin)
                extent = Math.Min(extent, margin.Top + origin.Y + last.Bounds.Height + margin.Bottom);
            var missing = targetOffset + scroll.Viewport.Height - extent;
            if (pad && missing > 0.5)
            {
                _paddedLists.Add(items);
                items.Margin = new Thickness(margin.Left, margin.Top, margin.Right, margin.Bottom + missing);
                UpdateLayout();
            }

            var clamped = Math.Clamp(targetOffset, 0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
            if (Math.Abs(scroll.Offset.Y - targetOffset) < 0.5)
                return;
            if (targetOffset > clamped + 0.5 && items.ContainerFromIndex(items.ItemCount - 1) is null)
            {
                items.ScrollIntoView(items.ItemCount - 1);
                UpdateLayout();
                continue;
            }
            if (Math.Abs(scroll.Offset.Y - clamped) < 0.5)
                return;

            scroll.Offset = new Vector(scroll.Offset.X, clamped);
            UpdateLayout();
        }
    }

    private bool _restoringLists;
    private bool _applyingProgrammaticScroll;
    private readonly HashSet<ItemsControl> _paddedLists = [];

    private void ClearNavigationPadding(ItemsControl items, bool force = false)
    {
        if (!_paddedLists.Remove(items) && !force) return;
        var margin = items.Margin;
        items.Margin = new Thickness(margin.Left, margin.Top, margin.Right, 0);
    }

    /// <summary>
    /// Moves the left-nav selection to whatever group the user has scrolled to. Clicking the nav
    /// scrolls the content; this is the same link read backwards, so it must never scroll, or the
    /// content would fight the wheel.
    /// </summary>
    private void ContentScrollViewer_OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_restoringLists || _applyingProgrammaticScroll || _applyingDiskOperationPin || sender is not ScrollViewer scroll) return;
        if (DataContext is not MainViewModel vm) return;

        var items = GroupsItemsControlFor(scroll);
        if (items is null || !items.IsEffectivelyVisible) return;

        // While a Disk Space operation pin is active, transient viewport shrinks (progress banner)
        // and virtualized height re-estimations must neither drop navigation padding nor flicker nav selection.
        if (ReferenceEquals(scroll, DiskSpaceContentScrollViewer) && _diskOperationPin is not null)
            return;

        // Release navigation padding when the user scrolls back into the natural extent.
        if (scroll.Offset.Y + scroll.Viewport.Height <= scroll.Extent.Height - items.Margin.Bottom)
            ClearNavigationPadding(items);

        if (FindGroupAtViewportTop(items, scroll, vm) is { } group)
            vm.SyncGroupNavigationToScroll(group);
    }

    private ItemsControl? GroupsItemsControlFor(ScrollViewer scroll) =>
        ReferenceEquals(scroll, OptimizationContentScrollViewer) ? OptimizationGroupsItemsControl
        : ReferenceEquals(scroll, ToolsContentScrollViewer) ? ToolGroupsItemsControl
        : ReferenceEquals(scroll, DiskSpaceContentScrollViewer) ? DiskSpaceGroupsItemsControl
        : ReferenceEquals(scroll, StartupContentScrollViewer) ? StartupGroupsItemsControl
        : null;

    private DisplayGroup? FindGroupAtViewportTop(ItemsControl items, ScrollViewer scroll, MainViewModel vm)
    {
        if (items.Items.Count == 0 || items.ItemsPanelRoot is not VirtualizingStackPanel panel)
            return null;

        var index = scroll.Offset.Y > 0 && scroll.Offset.Y >= scroll.Extent.Height - scroll.Viewport.Height - 1
            ? items.Items.Count - 1
            : TopRowIndex(items, panel, scroll);
        return items == OptimizationGroupsItemsControl ? vm.OptimizationRows.OwnerAt(index)
            : items == DiskSpaceGroupsItemsControl ? vm.DiskRows.OwnerAt(index)
            : items == ToolGroupsItemsControl ? vm.ToolRows.OwnerAt(index)
            : vm.StartupRows.OwnerAt(index);
    }

    internal static int TopRowIndex(ItemsControl items, VirtualizingStackPanel panel, ScrollViewer scroll)
    {
        var first = panel.FirstRealizedIndex;
        var last = panel.LastRealizedIndex;
        if (first < 0 || last < first)
            return 0;

        var top = scroll.Offset.Y + 1;
        var topIndex = first;
        for (var i = first; i <= last && i < items.Items.Count; i++)
        {
            var container = items.ContainerFromIndex(i);
            if (container?.TranslatePoint(default, items) is not { } position)
                continue;
            if (position.Y + items.Margin.Top > top)
                break;
            topIndex = i;
        }

        return topIndex;
    }

    private void RestoreListAnchor(ItemsControl items, ScrollViewer viewer, int index, double inset,
        Vector offset, bool bottom)
    {
        var y = offset.Y - items.Margin.Top - inset;
        double? previousError = null;
        for (var pass = 0; pass < 5; pass++)
        {
            // An already realized row keeps its old panel origin. Recycle it before
            // seeding a different coordinate, unless it is already in the right place.
            if (pass > 0 || items.ContainerFromIndex(index)?.TranslatePoint(default, items) is { } pos
                && Math.Abs(pos.Y - y) > 1)
            {
                viewer.Offset = default;
                UpdateLayout();
            }
            if (items.ContainerFromIndex(index) is null)
                RealizeAnchor(items, viewer, index, y, offset);
            if (bottom && items.ContainerFromIndex(items.ItemCount - 1) is null)
            {
                items.ScrollIntoView(items.ItemCount - 1);
                UpdateLayout();
            }
            ScrollVirtualizedGroupToTop(items, viewer, index, inset, false);
            var error = offset.Y - viewer.Offset.Y;
            if (Math.Abs(error) <= 1)
            {
                viewer.Offset = offset;
                break;
            }
            if (items.ItemsPanelRoot is VirtualizingStackPanel { FirstRealizedIndex: 0 } ||
                previousError is { } previous && Math.Abs(previous - error) < 0.5)
                break;
            previousError = error;
            y += error;
        }
    }

    // ScrollIntoView arranges a temporary container at an estimated position before
    // requesting the scroll. Seed that first layout with the known row coordinate.
    private void RealizeAnchor(ItemsControl items, ScrollViewer viewer, int index, double y, Vector offset)
    {
        var minHeight = items.MinHeight;
        void PositionAnchor(object? sender, RequestBringIntoViewEventArgs e)
        {
            if (e.Source is not Control row || row.DataContext != items.Items[index]) return;
            items.RemoveHandler(RequestBringIntoViewEvent, PositionAnchor);
            row.Arrange(new Rect(0, y, row.Bounds.Width, row.Bounds.Height));
            e.Handled = true;
            viewer.Offset = offset;
        }

        try
        {
            // Keep the viewer from clamping the saved offset before the tail is measured.
            items.MinHeight = Math.Max(minHeight, offset.Y + viewer.Viewport.Height);
            UpdateLayout();
            items.AddHandler(RequestBringIntoViewEvent, PositionAnchor);
            items.ScrollIntoView(index);
            UpdateLayout();
        }
        finally
        {
            items.RemoveHandler(RequestBringIntoViewEvent, PositionAnchor);
            items.MinHeight = minHeight;
            UpdateLayout();
        }
    }

    private sealed record DiskAnchor(string Group, string? Item, int Index, int Count, double Inset,
        Vector Offset, bool Bottom, string? Navigation, Thickness? Padding);

    private DiskAnchor? _diskAnchor;

    private void CaptureDiskAnchor()
    {
        _diskAnchor = null;
        var items = DiskSpaceGroupsItemsControl;
        var scroll = DiskSpaceContentScrollViewer;
        if (!items.IsEffectivelyVisible || scroll.Offset.Y <= 0 || DataContext is not MainViewModel vm
            || items.ItemsPanelRoot is not VirtualizingStackPanel panel)
            return;

        var index = TopRowIndex(items, panel, scroll);
        if (vm.DiskRows.OwnerAt(index) is { } group &&
            items.ContainerFromIndex(index)?.TranslatePoint(default, items) is { } position)
            _diskAnchor = new DiskAnchor(group.NameKey, (items.Items[index] as DiskSpaceItem)?.NameKey, index, items.ItemCount,
                scroll.Offset.Y - position.Y - items.Margin.Top, scroll.Offset,
                scroll.Offset.Y + scroll.Viewport.Height >= scroll.Extent.Height - 1,
                vm.SelectedDiskSpaceGroupNavItem?.NameKey, _paddedLists.Contains(items) ? items.Margin : null);
    }

    private void RestoreDiskAnchor()
    {
        if (_diskAnchor is not { } anchor || DataContext is not MainViewModel vm)
            return;
        _diskAnchor = null;
        var group = vm.DiskSpaceGroups.FirstOrDefault(g => g.NameKey == anchor.Group);
        if (group is null) return;
        var item = group.IsExpanded ? group.Items.FirstOrDefault(i => i.NameKey == anchor.Item) : null;
        var index = vm.DiskSpaceDisplayRows.IndexOf((object?)item ?? group);
        var version = ++_scrollRequestVersion;
        if (_diskOperationPin is { } activePin && vm.DiskSpaceDisplayRows.Contains(activePin.Row))
            _diskOperationPin = activePin with { Version = version };
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _scrollRequestVersion || !DiskSpaceGroupsItemsControl.IsEffectivelyVisible
                || DataContext != vm || index < 0 || index >= vm.DiskSpaceDisplayRows.Count
                || vm.DiskSpaceDisplayRows[index] != ((object?)item ?? group)) return;
            _applyingProgrammaticScroll = true;
            Dispatcher.UIThread.Post(() => _applyingProgrammaticScroll = false, DispatcherPriority.Loaded);
            UpdateLayout();
            // Insertions above the anchor change its absolute position. Preserve only its
            // viewport position then, and fall back to the heading for a removed card.
            if (index == anchor.Index && anchor.Count == vm.DiskSpaceDisplayRows.Count &&
                (item is not null || anchor.Item is null))
            {
                if (anchor.Padding is { } margin)
                {
                    _paddedLists.Add(DiskSpaceGroupsItemsControl);
                    DiskSpaceGroupsItemsControl.Margin = margin;
                    UpdateLayout();
                }
                RestoreListAnchor(DiskSpaceGroupsItemsControl, DiskSpaceContentScrollViewer,
                    index, anchor.Inset, anchor.Offset, anchor.Bottom);
                if (vm.DiskSpaceGroups.FirstOrDefault(g => g.NameKey == anchor.Navigation) is { } selected)
                    vm.SyncGroupNavigationToScroll(selected);
            }
            else
                ScrollVirtualizedGroupToTop(DiskSpaceGroupsItemsControl, DiskSpaceContentScrollViewer,
                    index, item is null && anchor.Item is not null ? 0 : anchor.Inset, false);
        }, DispatcherPriority.Loaded);
    }

    // A row that starts working grows a status pill and a progress bar. The virtualized panel then
    // re-estimates every row position from the new average height, and the progress banner pushes
    // the list down, so the row the user just clicked jumps out of view. Hold a row where it was on
    // screen from the moment the action starts (before dialogs/lock checks) until the queue drains,
    // the user scrolls, or something else positions the list.
    private sealed record DiskOperationPin(object Row, bool Operated, double Y, double ViewerY, int Version);

    private DiskOperationPin? _diskOperationPin;
    private bool _applyingDiskOperationPin;
    private bool _reRealizingDiskPin;
    private NavigationMethod _lastDiskFocusMethod;

    // Each correction can make the panel re-estimate and move the row again. Corrections made
    // inside one layout cycle are capped so Avalonia never sees an endless layout loop, and each
    // unsettled run gets a bounded allowance before resetting once the row settles.
    private const int DiskOperationPinBurst = 4;
    private const int DiskOperationPinBudget = 24;
    private int _diskOperationPinBurst = DiskOperationPinBurst;
    private int _diskOperationPinBudget;
    private bool _diskOperationPinResumePosted;
    private int _diskOperationPinGeneration;
    internal static readonly TimeSpan DiskOperationPinSettleTime = TimeSpan.FromMilliseconds(300);

    private void DiskSpaceGroupsItemsControl_OnRequestBringIntoView(object? sender, RequestBringIntoViewEventArgs e)
    {
        // Allow our own programmatic navigation, anchor restoration, and pin re-realization.
        if (_applyingProgrammaticScroll || _restoringLists || _reRealizingDiskPin)
            return;

        // Never let focus changes (dialog close reactivation, disabled/hidden button fallback)
        // hijack the scroll offset while a Disk Space operation pin is active.
        if (_diskOperationPin is not null)
        {
            e.Handled = true;
            return;
        }

        // Pointer clicks and modal dialog reactivations (Unspecified) target controls already on
        // screen; auto-scrolling on those causes unwanted jumps, while container-level ScrollIntoView
        // and keyboard navigation (Tab/Directional) still work.
        var isRowContainer = e.TargetObject is Control target
            && ReferenceEquals(target.GetVisualParent(), DiskSpaceGroupsItemsControl.ItemsPanelRoot);
        if (!isRowContainer && _lastDiskFocusMethod is NavigationMethod.Pointer or NavigationMethod.Unspecified)
        {
            e.Handled = true;
        }
    }

    private void OnDiskOperationStarting(DiskSpaceItem? item)
    {
        PinDiskOperationRow(item, replaceExisting: item is not null);
    }

    private void OnDiskOperationAborted()
    {
        if (DataContext is MainViewModel vm && !vm.OperationQueue.IsRunning)
            ScheduleDiskOperationPinRelease(vm);
    }

    private void OnDiskOperationQueueChanged()
    {
        if (DataContext is not MainViewModel vm)
            return;
        _diskOperationPinBurst = DiskOperationPinBurst;
        _diskOperationPinBudget = DiskOperationPinBudget;
        if (!vm.OperationQueue.IsRunning)
        {
            // Hiding the banner and the progress bar moves the rows once more, and the panel
            // re-estimates a layout pass after each correction, so hold on until that settles.
            ScheduleDiskOperationPinRelease(vm);
            return;
        }

        PinDiskOperationRow(preferredItem: null, replaceExisting: false);
    }

    private void PinDiskOperationRow(DiskSpaceItem? preferredItem, bool replaceExisting)
    {
        var items = DiskSpaceGroupsItemsControl;
        var viewer = DiskSpaceContentScrollViewer;
        if (!items.IsEffectivelyVisible
            || items.ItemsPanelRoot is not VirtualizingStackPanel panel
            || viewer.TranslatePoint(default, this) is not { } origin)
            return;

        if (_diskOperationPin is not null && !replaceExisting)
            return;

        Control? pinned = null;
        if (preferredItem is not null
            && items.ContainerFromItem(preferredItem) is { } preferredRow
            && IsRowVisibleInViewer(preferredRow, viewer))
        {
            pinned = preferredRow;
        }
        else if (preferredItem is null)
        {
            // Prefer the row whose operation was requested last; this runs before its new state is laid out.
            var queuePosition = -1;
            for (var i = Math.Max(0, panel.FirstRealizedIndex); i <= panel.LastRealizedIndex && i < items.ItemCount; i++)
            {
                if (items.Items[i] is not DiskSpaceItem { IsBusy: true } item || item.QueuePosition <= queuePosition
                    || items.ContainerFromIndex(i) is not { } row || !IsRowVisibleInViewer(row, viewer))
                    continue;
                pinned = row;
                queuePosition = item.QueuePosition;
            }
        }

        var operated = pinned is not null;
        if (!operated)
        {
            if (_diskOperationPin is not null)
                return;
            pinned = items.ContainerFromIndex(TopRowIndex(items, panel, viewer));
        }

        if (pinned?.DataContext is not { } data || pinned.TranslatePoint(default, this) is not { } start)
            return;

        var wasNull = _diskOperationPin is null;
        _diskOperationPinGeneration++;
        _diskOperationPin = new DiskOperationPin(data, operated, start.Y, origin.Y, _scrollRequestVersion);
        _diskOperationPinBurst = DiskOperationPinBurst;
        _diskOperationPinBudget = DiskOperationPinBudget;
        if (wasNull)
            items.LayoutUpdated += ApplyDiskOperationPin;
    }

    private static bool IsRowVisibleInViewer(Control row, ScrollViewer viewer) =>
        row.TranslatePoint(default, viewer) is { } position
        && position.Y + row.Bounds.Height > 0
        && position.Y < viewer.Viewport.Height;

    private void ScheduleDiskOperationPinRelease(MainViewModel vm)
    {
        if (_diskOperationPin is null)
            return;
        var generation = _diskOperationPinGeneration;
        DispatcherTimer.RunOnce(() =>
        {
            if (_diskOperationPinGeneration == generation && !vm.OperationQueue.IsRunning)
                ReleaseDiskOperationPin();
        }, DiskOperationPinSettleTime);
    }

    private void ReleaseDiskOperationPin()
    {
        if (_diskOperationPin is null)
            return;
        _diskOperationPinGeneration++;
        _diskOperationPin = null;
        DiskSpaceGroupsItemsControl.LayoutUpdated -= ApplyDiskOperationPin;
    }

    private static double ComputeDiskOperationPinTarget(
        DiskOperationPin pin,
        Control row,
        ScrollViewer viewer,
        Point origin
    ) => pin.Operated
        ? Math.Max(origin.Y, Math.Min(pin.Y, origin.Y + viewer.Viewport.Height - row.Bounds.Height))
        : pin.Y - pin.ViewerY + origin.Y;

    private void ScheduleDiskOperationPinResume()
    {
        if (_diskOperationPinResumePosted)
            return;
        _diskOperationPinResumePosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _diskOperationPinResumePosted = false;
            _diskOperationPinBurst = DiskOperationPinBurst;
            ApplyDiskOperationPin(null, EventArgs.Empty);
        }, DispatcherPriority.Background);
    }

    private void ApplyDiskOperationPin(object? sender, EventArgs e)
    {
        if (_diskOperationPin is not { } pin || _applyingDiskOperationPin)
            return;
        var items = DiskSpaceGroupsItemsControl;
        var viewer = DiskSpaceContentScrollViewer;
        // Hidden while another tab or the tree view is showing: keep the pin for when the list returns.
        if (!items.IsEffectivelyVisible)
            return;
        if (pin.Version != _scrollRequestVersion || _restoringLists
            || viewer.TranslatePoint(default, this) is not { } origin)
        {
            ReleaseDiskOperationPin();
            return;
        }

        var row = items.ContainerFromItem(pin.Row);
        if (row is null)
        {
            var index = items.Items.IndexOf(pin.Row);
            if (index < 0)
            {
                ReleaseDiskOperationPin();
                return;
            }
            if (_diskOperationPinBudget <= 0)
                return;
            ScheduleDiskOperationPinResume();
            if (_diskOperationPinBurst <= 0)
                return;
            _diskOperationPinBurst--;
            _diskOperationPinBudget--;
            _applyingDiskOperationPin = true;
            _reRealizingDiskPin = true;
            try
            {
                // VirtualizingStackPanel can re-estimate average item height by >1000px in a single
                // layout pass when a deep row grows a status pill and progress bar, unrealizing the row.
                // Re-realize the pinned row instead of abandoning the pin.
                items.ScrollIntoView(index);
                UpdateLayout();
                row = items.ContainerFromIndex(index);
                if (row is not null
                    && row.TranslatePoint(default, this) is { } realizedPos
                    && viewer.TranslatePoint(default, this) is { } realizedOrigin)
                {
                    var realizedTarget = ComputeDiskOperationPinTarget(pin, row, viewer, realizedOrigin);
                    var realizedOffset = Math.Clamp(viewer.Offset.Y + realizedPos.Y - realizedTarget, 0,
                        Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height));
                    if (Math.Abs(realizedOffset - viewer.Offset.Y) >= 0.5)
                        viewer.Offset = new Vector(viewer.Offset.X, realizedOffset);
                }
            }
            finally
            {
                _reRealizingDiskPin = false;
                _applyingDiskOperationPin = false;
            }
            return;
        }

        if (row.TranslatePoint(default, this) is not { } position)
        {
            ReleaseDiskOperationPin();
            return;
        }

        // The operated row keeps its place on screen but never leaves the viewport;
        // any other anchor just keeps its place in the list.
        var target = ComputeDiskOperationPinTarget(pin, row, viewer, origin);
        var offset = Math.Clamp(viewer.Offset.Y + position.Y - target, 0,
            Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height));
        if (Math.Abs(offset - viewer.Offset.Y) < 0.5)
        {
            _diskOperationPinBudget = DiskOperationPinBudget;
            return;
        }
        if (_diskOperationPinBudget <= 0)
            return;
        ScheduleDiskOperationPinResume();
        if (_diskOperationPinBurst <= 0)
            return;
        _diskOperationPinBurst--;
        _diskOperationPinBudget--;
        _applyingDiskOperationPin = true;
        try
        {
            viewer.Offset = new Vector(viewer.Offset.X, offset);
        }
        finally
        {
            _applyingDiskOperationPin = false;
        }
    }

    private void SaveUncheckedOptimizationItemsIfChanged()
    {
        if (DataContext is MainViewModel vm)
            vm.SaveUncheckedOptimizationItemsIfChanged();
    }

    // ReSharper disable once AsyncVoidMethod
    private async void StorageModeCustom_OnClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
            return;

        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title = Localizer.Get("StorageModeCustomPickerTitle"),
                    AllowMultiple = false,
                }
            );

            if (folders.Count == 0)
                return;

            var path = folders[0].TryGetLocalPath();
            if (string.IsNullOrEmpty(path))
                return;

            await vm.SwitchStorageLocationAsync(StorageLocation.CustomDirectory, path);
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Failed to switch to custom storage directory");
        }
        finally
        {
            vm.RefreshStorageModeMenuCheckState();
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        UpdateFontFamily();
    }

    private void UpdateFontFamily()
    {
        FontFamily = new FontFamily(Localizer.Get("DefaultFontName"));
    }

    private void Window_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5 && e.KeyModifiers == KeyModifiers.None
            && DataContext is MainViewModel vm && vm.IsOptimizationTabSelected)
        {
            if (vm.RefreshOptimizationItemStatesCommand.CanExecute(null))
                vm.RefreshOptimizationItemStatesCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key != Key.F || !e.KeyModifiers.HasFlag(KeyModifiers.Control))
            return;

        ShowSearchAndFocus();
        e.Handled = true;
    }

    private void SearchTextBox_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        if (DataContext is MainViewModel vm)
            vm.SearchText = "";

        Focus();
        e.Handled = true;
    }

    private void ShowSearchAndFocus()
    {
        FocusSearchTextBox();
    }

    private void FocusSearchTextBox()
    {
        Dispatcher.UIThread.Post(
            () =>
            {
                SearchTextBox.Focus();
                SearchTextBox.SelectAll();
            },
            DispatcherPriority.Input
        );
    }

    // ReSharper disable once AsyncVoidMethod
    private async void OptimizationSwitch_OnIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { IsLoaded: true, DataContext: OptimizationItem optimizationItem, IsChecked: bool isOptimized } toggleButton)
            return;
        if (DataContext is not MainViewModel model)
            return;

        void RestoreSwitch()
        {
            if (ReferenceEquals(toggleButton.DataContext, optimizationItem))
                toggleButton.SetCurrentValue(ToggleButton.IsCheckedProperty, optimizationItem.IsOptimized);
        }

        if (optimizationItem.IsOptimized == isOptimized)
            return;

        if (model.IsBusy)
        {
            Dispatcher.UIThread.Post(RestoreSwitch);
            return;
        }

        model.IsBusy = true;
        model.SetStatus(() => string.Format(Localizer.Get("OperatingItem"), optimizationItem.Name));

        var oldIsOptimized = optimizationItem.IsOptimized;

        try
        {
            await optimizationItem.SetIsOptimized(isOptimized);
            if (optimizationItem.ShouldTurnOffTamperProtection)
                await model.RefreshTamperProtectedSiblingItemsAsync(exclude: optimizationItem);
        }
        catch (Exception ex)
        {
            Log.ZLogError(
                ex,
                $"Failed to change optimization item '{optimizationItem.Name}' status."
            );
        }
        finally
        {
            if (oldIsOptimized != optimizationItem.IsOptimized)
                model.OnOptimizationItemStatusChanged(optimizationItem.Category);

            if (ReferenceEquals(toggleButton.DataContext, optimizationItem) && toggleButton.IsChecked != optimizationItem.IsOptimized)
                // Changing the toggle immediately can leave a stale visual state, so delay it.
                Dispatcher.UIThread.Post(RestoreSwitch);

            model.IsBusy = false;
            model.SetStatus(() => string.Format(Localizer.Get("OperatingItemFinished"), optimizationItem.Name));
        }
    }

    private void DiskSpaceItemTitle_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        switch (sender)
        {
            case Control { DataContext: DiskSpaceCleanupItem { IsBusy: false } cleanup }:
                cleanup.ToggleChecked();
                break;
            case Control { DataContext: DiskSpaceRelocationItem relocation }:
                relocation.ToggleChecked();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void OptimizationItemTitle_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (DataContext is MainViewModel { AreOptimizationItemControlsEnabled: false })
            return;

        if (sender is not Control { DataContext: OptimizationItem item })
            return;

        item.ToggleChecked();
        e.Handled = true;
    }

    // ReSharper disable once AsyncVoidMethod
    private async void OpenPrerequisiteSettingsButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: OptimizationItem item } || DataContext is not MainViewModel vm)
            return;

        await vm.OpenOptimizationPrerequisiteSettingsAsync(item);
    }

    private void OnScrollToDiskTreeRowRequested(int index)
    {
        Dispatcher.UIThread.Post(() => ScrollDiskTreeRowIntoView(index), DispatcherPriority.Loaded);
    }

    internal void ScrollDiskTreeRowIntoView(int index)
    {
        if (index < 0 || index >= DiskTreeItemsControl.ItemCount || !DiskTreeItemsControl.IsEffectivelyVisible)
            return;
        UpdateLayout();
        DiskTreeItemsControl.ScrollIntoView(index);
        UpdateLayout();
    }

    private void OnScrollToDiskSpaceItemRequested(DiskSpaceItem item)
    {
        ReleaseDiskOperationPin();
        var version = ++_scrollRequestVersion;
        void ScrollTarget(bool retry)
        {
            if (version != _scrollRequestVersion || !DiskSpaceGroupsItemsControl.IsEffectivelyVisible)
                return;
            UpdateLayout();
            var idx = DiskSpaceGroupsItemsControl.Items.IndexOf(item);
            if (idx < 0)
            {
                if (retry)
                    Dispatcher.UIThread.Post(() => ScrollTarget(false), DispatcherPriority.Loaded);
                return;
            }

            ScrollVirtualizedGroupToTop(DiskSpaceGroupsItemsControl, DiskSpaceContentScrollViewer, idx, pad: false);
            if (DataContext is MainViewModel vm
                && vm.DiskSpaceGroups.FirstOrDefault(g => g.Items.Contains(item)) is { } group)
            {
                vm.SyncGroupNavigationToScroll(group);
            }
        }

        Dispatcher.UIThread.Post(() => ScrollTarget(true), DispatcherPriority.Loaded);
    }

    private void OnSavingDiskTreeScrollOffset(DiskSpaceAnalysisViewModel tab)
    {
        tab.SavedScrollOffsetY = DiskTreeScrollViewer.Offset.Y;
    }

    private void OnRestoringDiskTreeScrollOffset(DiskSpaceAnalysisViewModel tab)
    {
        var targetY = Math.Max(0, tab.SavedScrollOffsetY);
        Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is MainViewModel vm && ReferenceEquals(vm.ActiveDiskTreeDrive, tab))
                DiskTreeScrollViewer.Offset = new Vector(0, targetY);
        }, DispatcherPriority.Loaded);
    }

    private void DiskTreeDriveTab_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DiskSpaceAnalysisViewModel tab } && DataContext is MainViewModel vm)
            vm.SelectDiskTreeDriveTab(tab, autoScanIfFirstVisit: true);
    }

    private void OnAskAiForDiskTreeRowRequested(DiskTreeRow row)
    {
        AssistantClick = Assistant.OpenAsync(AiItemContext.FromDiskTreeRow(row));
    }

    // ReSharper disable once AsyncVoidMethod
    private async void DiskTreeRow_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: DiskTreeRow row } || DataContext is not MainViewModel vm)
            return;

        var point = e.GetCurrentPoint(this);
        if (point.Properties.IsRightButtonPressed)
        {
            // Select the right-clicked row immediately (including breadcrumbs) before ContextRequested fires.
            vm.SelectedDiskTreeRow = row;
            DiskTreePanel.Focus();
            return;
        }

        if (!point.Properties.IsLeftButtonPressed)
            return;

        // Don't hijack clicks on interactive buttons inside the row.
        if (e.Source is Visual src && src.GetVisualAncestors().OfType<Button>().Any())
            return;

        vm.SelectedDiskTreeRow = row;
        DiskTreePanel.Focus();
        if (e.ClickCount == 2 && row.CanExpand)
        {
            e.Handled = true;
            await vm.ToggleDiskTreeRowAsync(row);
        }
    }

    private void DiskTreeRow_OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: DiskTreeRow row } anchor || DataContext is not MainViewModel vm)
            return;

        var showAtPointer = e.TryGetPosition(anchor, out _);
        ShowDiskTreeRowMenu(anchor, row, vm, showAtPointer, showAtPointer ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedLeft);
        e.Handled = true;
    }

    private void DiskTreePanel_OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Handled || DataContext is not MainViewModel { IsDiskSpaceTabSelected: true, IsDiskSpaceTreeMode: true, SelectedDiskTreeRow: { } row } vm)
            return;

        Control anchor = DiskTreePanel;
        var idx = vm.IndexOfDiskTreeRow(row.RowKey);
        if (idx >= 0 && DiskTreeItemsControl.ContainerFromIndex(idx) is Control container)
            anchor = container;

        var showAtPointer = e.TryGetPosition(anchor, out _);
        ShowDiskTreeRowMenu(anchor, row, vm, showAtPointer, showAtPointer ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedLeft);
        e.Handled = true;
    }

    private void DiskTreeMoreButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DiskTreeRow row } button || DataContext is not MainViewModel vm)
            return;

        ShowDiskTreeRowMenu(button, row, vm, showAtPointer: false, PlacementMode.BottomEdgeAlignedRight);
        e.Handled = true;
    }

    private void DiskTreePrimaryActionButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DiskTreeRow row } || DataContext is not MainViewModel vm)
            return;

        if (row.IsRelocatedJunction)
            vm.RestoreDiskTreeRowCommand.Execute(row);
        else
            vm.RelocateDiskTreeRowCommand.Execute(row);
    }

    private void DiskTreeRetargetButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DiskTreeRow row } && DataContext is MainViewModel vm)
            vm.RetargetDiskTreeRowCommand.Execute(row);
    }

    private void DiskTreeDeleteButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DiskTreeRow row } && DataContext is MainViewModel vm)
            vm.DeleteDiskTreeRowCommand.Execute(row);
    }

    private void DiskTreeToggleButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DiskTreeRow row } && DataContext is MainViewModel vm)
            vm.ToggleDiskTreeRowCommand.Execute(row);
    }

    private void DiskTreeRelocatedEntry_OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: DiskTreeRelocatedEntry entry } anchor || DataContext is not MainViewModel vm)
            return;

        var showAtPointer = e.TryGetPosition(anchor, out _);
        ShowRelocatedEntryMenu(anchor, entry, vm, showAtPointer, showAtPointer ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedLeft);
        e.Handled = true;
    }

    private MenuFlyout ShowDiskTreeRowMenu(
        Control anchor,
        DiskTreeRow row,
        MainViewModel vm,
        bool showAtPointer,
        PlacementMode placement
    )
    {
        vm.SelectedDiskTreeRow = row;
        DiskTreePanel.Focus();

        var flyout = DiskTreeContextMenuBuilder.BuildRowMenu(row, vm.ActiveOrSystemDriveTab, this, placement);
        ShowTrackedDiskTreeMenu(flyout, anchor, showAtPointer);
        return flyout;
    }

    private MenuFlyout ShowRelocatedEntryMenu(
        Control anchor,
        DiskTreeRelocatedEntry entry,
        MainViewModel vm,
        bool showAtPointer,
        PlacementMode placement
    )
    {
        var flyout = DiskTreeContextMenuBuilder.BuildRelocatedEntryMenu(entry, vm.ActiveOrSystemDriveTab, placement);
        ShowTrackedDiskTreeMenu(flyout, anchor, showAtPointer);
        return flyout;
    }

    private void ShowTrackedDiskTreeMenu(MenuFlyout flyout, Control anchor, bool showAtPointer)
    {
        CloseActiveDiskTreeMenu();
        _activeDiskTreeMenu = flyout;
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeDiskTreeMenu, flyout))
                _activeDiskTreeMenu = null;
        };
        flyout.ShowAt(anchor, showAtPointer);
    }

    internal void CloseActiveDiskTreeMenu()
    {
        if (_activeDiskTreeMenu is not { } menu)
            return;
        _activeDiskTreeMenu = null;
        menu.Hide();
    }

    internal MenuFlyout? OpenDiskTreeRowContextMenuForProbe(Control anchor, DiskTreeRow row) =>
        DataContext is MainViewModel vm
            ? ShowDiskTreeRowMenu(anchor, row, vm, showAtPointer: false, PlacementMode.BottomEdgeAlignedLeft)
            : null;

    internal MenuFlyout? OpenDiskTreeMoreButtonMenuForProbe(Button moreButton, DiskTreeRow row) =>
        DataContext is MainViewModel vm
            ? ShowDiskTreeRowMenu(moreButton, row, vm, showAtPointer: false, PlacementMode.BottomEdgeAlignedRight)
            : null;

    internal MenuFlyout? OpenRelocatedEntryContextMenuForProbe(Control anchor, DiskTreeRelocatedEntry entry) =>
        DataContext is MainViewModel vm
            ? ShowRelocatedEntryMenu(anchor, entry, vm, showAtPointer: false, PlacementMode.BottomEdgeAlignedLeft)
            : null;

    // ReSharper disable once AsyncVoidMethod
    private async void DiskTreePanel_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel { IsDiskSpaceTabSelected: true, IsDiskSpaceTreeMode: true } vm)
            return;
        if (e.Source is TextBox)
            return;

        var keyName = e.Key switch
        {
            Key.Up => "Up",
            Key.Down => "Down",
            Key.Left => "Left",
            Key.Right => "Right",
            Key.Enter => "Enter",
            Key.Space => "Space",
            _ => null,
        };
        if (keyName is null)
            return;

        if (await vm.HandleDiskTreeKeyNavigationAsync(keyName))
            e.Handled = true;
    }

    private void DiskTreeRelocatedEntry_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (e.Source is Visual src && src.GetVisualAncestors().OfType<Button>().Any())
            return;
        if (sender is Control { DataContext: DiskTreeRelocatedEntry entry } && DataContext is MainViewModel vm)
        {
            vm.NavigateToDiskTreePathCore(entry.SourcePath, expandTarget: false);
            e.Handled = true;
        }
    }
}
