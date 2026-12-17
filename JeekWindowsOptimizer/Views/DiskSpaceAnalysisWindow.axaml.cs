using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace JeekWindowsOptimizer.Views;

internal partial class DiskSpaceAnalysisWindow : Window
{
    private readonly DiskSpaceAnalysisViewModel _viewModel;
    private MenuFlyout? _activeDiskTreeMenu;

    internal DiskSpaceAnalysisViewModel ViewModel => _viewModel;
    internal MenuFlyout? ActiveDiskTreeMenuFlyout => _activeDiskTreeMenu;

    public DiskSpaceAnalysisWindow()
    {
        InitializeComponent();
        _viewModel = null!;
    }

    internal DiskSpaceAnalysisWindow(DiskSpaceAnalysisViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        SizeChanged += (_, e) => Classes.Set("compact", e.NewSize.Width < 1150);
        Classes.Set("compact", Width < 1150);
        Loaded += (_, _) => WindowClassIcon.ApplyExeIcon(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);

        viewModel.ScrollToDiskTreeRowRequested += OnScrollToDiskTreeRowRequested;
    }

    protected override void OnClosed(EventArgs e)
    {
        CloseActiveDiskTreeMenu();
        if (_viewModel is not null)
        {
            _viewModel.ScrollToDiskTreeRowRequested -= OnScrollToDiskTreeRowRequested;
            _viewModel.Dispose();
        }
        base.OnClosed(e);
    }

    private void OnScrollToDiskTreeRowRequested(int index) =>
        Dispatcher.UIThread.Post(() => ScrollDiskTreeRowIntoView(index), DispatcherPriority.Loaded);

    internal void ScrollDiskTreeRowIntoView(int index)
    {
        if (index < 0 || index >= DiskTreeItemsControl.ItemCount || !DiskTreeItemsControl.IsEffectivelyVisible)
            return;

        DiskTreeItemsControl.ScrollIntoView(index);
    }

    private async void DiskTreeRow_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: DiskTreeRow row } || _viewModel is null)
            return;

        var point = e.GetCurrentPoint(this);
        if (point.Properties.IsRightButtonPressed)
        {
            _viewModel.SelectedDiskTreeRow = row;
            DiskTreePanel.Focus();
            return;
        }

        if (!point.Properties.IsLeftButtonPressed)
            return;

        // Ignore clicks originating inside action/chevron buttons so their own commands run cleanly.
        if (e.Source is Visual src && (src is Button || src.GetVisualAncestors().OfType<Button>().Any()))
            return;

        _viewModel.SelectedDiskTreeRow = row;
        DiskTreePanel.Focus();

        if (e.ClickCount >= 2 && row.CanExpand)
        {
            e.Handled = true;
            await _viewModel.ToggleDiskTreeRowAsync(row);
        }
    }

    private void DiskTreeRow_OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: DiskTreeRow row } anchor || _viewModel is null)
            return;

        e.Handled = true;
        var showAtPointer = e.TryGetPosition(anchor, out _);
        ShowDiskTreeRowMenu(anchor, row, showAtPointer, showAtPointer ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedLeft);
    }

    private void DiskTreePanel_OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Handled || _viewModel is not { SelectedDiskTreeRow: { } row })
            return;

        e.Handled = true;
        Control anchor = DiskTreePanel;
        var idx = _viewModel.IndexOfDiskTreeRow(row.RowKey);
        if (idx >= 0 && DiskTreeItemsControl.ContainerFromIndex(idx) is Control container)
            anchor = container;

        var showAtPointer = e.TryGetPosition(anchor, out _);
        ShowDiskTreeRowMenu(anchor, row, showAtPointer, showAtPointer ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedLeft);
    }

    private void DiskTreeMoreButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DiskTreeRow row } button || _viewModel is null)
            return;

        e.Handled = true;
        ShowDiskTreeRowMenu(button, row, showAtPointer: false, PlacementMode.BottomEdgeAlignedRight);
    }

    private void DiskTreePrimaryActionButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DiskTreeRow row } || _viewModel is null)
            return;

        if (row.IsRelocatedJunction)
            _viewModel.RestoreDiskTreeRowCommand.Execute(row);
        else
            _viewModel.RelocateDiskTreeRowCommand.Execute(row);
    }

    private void DiskTreeRetargetButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DiskTreeRow row } && _viewModel is not null)
            _viewModel.RetargetDiskTreeRowCommand.Execute(row);
    }

    private void DiskTreeDeleteButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DiskTreeRow row } && _viewModel is not null)
            _viewModel.DeleteDiskTreeRowCommand.Execute(row);
    }

    private void DiskTreeToggleButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DiskTreeRow row } && _viewModel is not null)
            _viewModel.ToggleDiskTreeRowCommand.Execute(row);
    }

    private void DiskTreeRelocatedEntry_OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: DiskTreeRelocatedEntry entry } anchor || _viewModel is null)
            return;

        e.Handled = true;
        var showAtPointer = e.TryGetPosition(anchor, out _);
        ShowRelocatedEntryMenu(anchor, entry, showAtPointer, showAtPointer ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedLeft);
    }

    private void DiskTreeRelocatedEntry_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (e.Source is Visual src && (src is Button || src.GetVisualAncestors().OfType<Button>().Any()))
            return;
        if (sender is Control { DataContext: DiskTreeRelocatedEntry entry } && _viewModel is not null)
            _viewModel.NavigateToDiskTreePathCore(entry.SourcePath, expandTarget: false);
    }

    private async void DiskTreePanel_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is null)
            return;

        var keyName = e.Key switch
        {
            Key.Down => "Down",
            Key.Up => "Up",
            Key.Right => "Right",
            Key.Left => "Left",
            Key.Enter => "Enter",
            Key.Space => "Space",
            _ => null,
        };
        if (keyName is null)
            return;

        if (await _viewModel.HandleDiskTreeKeyNavigationAsync(keyName))
            e.Handled = true;
    }

    private MenuFlyout ShowDiskTreeRowMenu(
        Control anchor,
        DiskTreeRow row,
        bool showAtPointer,
        PlacementMode placement
    )
    {
        _viewModel.SelectedDiskTreeRow = row;
        DiskTreePanel.Focus();

        var flyout = DiskTreeContextMenuBuilder.BuildRowMenu(row, _viewModel, this, placement);
        ShowTrackedDiskTreeMenu(flyout, anchor, showAtPointer);
        return flyout;
    }

    private MenuFlyout ShowRelocatedEntryMenu(
        Control anchor,
        DiskTreeRelocatedEntry entry,
        bool showAtPointer,
        PlacementMode placement
    )
    {
        var flyout = DiskTreeContextMenuBuilder.BuildRelocatedEntryMenu(entry, _viewModel, placement);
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
}
