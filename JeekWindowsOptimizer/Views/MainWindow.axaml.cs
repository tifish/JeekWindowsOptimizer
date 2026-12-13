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

    internal Func<string, string, string, string, Task<bool>>? ExitConfirmationOverride { get; set; }
    internal Action? CloseWindowOverride { get; set; }

    public MainWindow()
    {
        InitializeComponent();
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
            scroll.ScrollChanged += ContentScrollViewer_OnScrollChanged;

        Localizer.LanguageChanged += OnLanguageChanged;
        UpdateFontFamily();

        DataContextChanged += OnDataContextChanged;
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
            _subscribedViewModel = null;
        }

        if (DataContext is MainViewModel vm)
        {
            _subscribedViewModel = vm;
            vm.ScrollToGroupRequested += OnScrollToGroupRequested;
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

        SaveUncheckedOptimizationItemsIfChanged();
        Localizer.LanguageChanged -= OnLanguageChanged;
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.ScrollToGroupRequested -= OnScrollToGroupRequested;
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
            var margin = items.Margin;
            if (margin.Bottom != 0)
            {
                items.Margin = margin = new Thickness(margin.Left, margin.Top, margin.Right, 0);
                UpdateLayout();
            }

            if (items.ItemsPanelRoot is VirtualizingStackPanel)
            {
                ScrollVirtualizedGroupToTop(items, scroll, index);
                return;
            }

            var container = items.ContainerFromItem(group);
            if (container is null)
            {
                if (retry) Dispatcher.UIThread.Post(() => ScrollContentToGroup(group, version, false), DispatcherPriority.Loaded);
                return;
            }
            if (container.TranslatePoint(default, items) is not { } position)
                return;

            var offset = position.Y + margin.Top;
            var missing = offset + scroll.Viewport.Height - scroll.Extent.Height;
            if (missing > 0)
            {
                items.Margin = new Thickness(margin.Left, margin.Top, margin.Right, missing);
                UpdateLayout();
            }
            scroll.Offset = new Vector(scroll.Offset.X, Math.Clamp(offset,
                0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height)));
        }
        finally
        {
            // Avalonia can raise ScrollChanged on a later layout pass, so release the guard
            // after that pass rather than at the end of this method.
            Dispatcher.UIThread.Post(() => _applyingProgrammaticScroll = false, DispatcherPriority.Loaded);
        }
    }

    private void ScrollVirtualizedGroupToTop(ItemsControl items, ScrollViewer scroll, int index)
    {
        // A virtualized panel only materializes containers near the viewport and initially uses
        // estimated heights for off-screen rows, so converge over a few layout passes until the
        // target heading sits at the viewport top.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var container = items.ContainerFromIndex(index);
            if (container is null)
            {
                items.ScrollIntoView(index);
                UpdateLayout();
                container = items.ContainerFromIndex(index);
                if (container is null)
                    return;
            }

            if (container.TranslatePoint(default, items) is not { } position)
                return;

            var margin = items.Margin;
            var targetOffset = position.Y + margin.Top;
            var missing = targetOffset + scroll.Viewport.Height - scroll.Extent.Height;
            if (missing > 0.5)
            {
                items.Margin = new Thickness(margin.Left, margin.Top, margin.Right, margin.Bottom + missing);
                UpdateLayout();
            }

            var clamped = Math.Clamp(targetOffset, 0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
            if (Math.Abs(scroll.Offset.Y - clamped) < 0.5)
                return;

            scroll.Offset = new Vector(scroll.Offset.X, clamped);
            UpdateLayout();
        }
    }

    private bool _applyingProgrammaticScroll;

    /// <summary>
    /// Moves the left-nav selection to whatever group the user has scrolled to. Clicking the nav
    /// scrolls the content; this is the same link read backwards, so it must never scroll, or the
    /// content would fight the wheel.
    /// </summary>
    private void ContentScrollViewer_OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_applyingProgrammaticScroll || sender is not ScrollViewer scroll) return;
        if (DataContext is not MainViewModel vm) return;

        var items = GroupsItemsControlFor(scroll);
        if (items is null || !items.IsEffectivelyVisible) return;

        if (FindGroupAtViewportTop(items, scroll, vm) is { } group)
            vm.SyncGroupNavigationToScroll(group);
    }

    private ItemsControl? GroupsItemsControlFor(ScrollViewer scroll) =>
        ReferenceEquals(scroll, OptimizationContentScrollViewer) ? OptimizationGroupsItemsControl
        : ReferenceEquals(scroll, ToolsContentScrollViewer) ? ToolGroupsItemsControl
        : ReferenceEquals(scroll, DiskSpaceContentScrollViewer) ? DiskSpaceGroupsItemsControl
        : ReferenceEquals(scroll, StartupContentScrollViewer) ? StartupGroupsItemsControl
        : null;

    /// <summary>The last group whose heading has reached the top of the viewport.</summary>
    private static object? FindGroupAtViewportTop(ItemsControl items, ScrollViewer scroll, MainViewModel vm)
    {
        if (items.ItemsPanelRoot is VirtualizingStackPanel virtualizing)
            return FindVirtualizedStartupGroupAtViewportTop(items, virtualizing, scroll, vm);

        var groups = items.Items;
        if (groups.Count == 0) return null;

        // At the very bottom the last group wins outright. A short final group's heading can
        // never reach the top on its own, so without this it could never become current.
        if (scroll.Offset.Y >= scroll.Extent.Height - scroll.Viewport.Height - 1)
            return groups[^1];

        // One pixel of tolerance: after navigating to a group its heading sits at exactly the
        // offset, and rounding must not push it back to the previous group.
        var top = scroll.Offset.Y + 1;
        var current = groups[0];

        foreach (var group in groups)
        {
            if (group is null) continue;
            if (items.ContainerFromItem(group) is not { } container) continue;
            if (container.TranslatePoint(default, items) is not { } position) continue;

            if (position.Y + items.Margin.Top > top) break;
            current = group;
        }

        return current;
    }

    private static Startup.StartupGroup? FindVirtualizedStartupGroupAtViewportTop(
        ItemsControl items,
        VirtualizingStackPanel panel,
        ScrollViewer scroll,
        MainViewModel vm
    )
    {
        if (vm.StartupGroups.Count == 0 || items.Items.Count == 0)
            return null;

        if (scroll.Offset.Y >= scroll.Extent.Height - scroll.Viewport.Height - 1)
            return vm.StartupGroups[^1];

        var first = panel.FirstRealizedIndex;
        var last = panel.LastRealizedIndex;
        if (first < 0 || last < first)
            return vm.StartupGroups[0];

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

        return items.Items[topIndex] switch
        {
            Startup.StartupGroup group => group,
            Startup.StartupItem item => vm.StartupGroups.FirstOrDefault(g => g.Kind == item.Kind),
            _ => vm.StartupGroups[0],
        };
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
    private async void ToggleButton_OnIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { DataContext: OptimizationItem optimizationItem } toggleButton)
            return;
        if (DataContext is not MainViewModel model)
            return;

        var isOptimized = toggleButton.IsChecked ?? false;

        if (optimizationItem.IsOptimized == isOptimized)
            return;

        if (model.IsBusy)
        {
            Dispatcher.UIThread.Post(() => toggleButton.IsChecked = optimizationItem.IsOptimized);
            return;
        }

        model.IsBusy = true;
        model.StatusMessage = string.Format(Localizer.Get("OperatingItem"), optimizationItem.Name);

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

            if (toggleButton.IsChecked != optimizationItem.IsOptimized)
                // Changing the toggle immediately can leave a stale visual state, so delay it.
                Dispatcher.UIThread.Post(() => toggleButton.IsChecked = optimizationItem.IsOptimized);

            model.IsBusy = false;
            model.StatusMessage = string.Format(
                Localizer.Get("OperatingItemFinished"),
                optimizationItem.Name
            );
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
}
