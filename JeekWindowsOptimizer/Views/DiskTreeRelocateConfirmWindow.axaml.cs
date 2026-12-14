using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Views;

internal partial class DiskTreeRelocateConfirmWindow : Window
{
    public DiskTreeRelocateConfirmWindow()
    {
        InitializeComponent();
        FontFamily = new FontFamily(Localizer.Get("DefaultFontName"));
        Loaded += OnLoaded;
    }

    internal DiskTreeRelocateConfirmWindow(DiskTreeRelocateConfirmViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        FontFamily = new FontFamily(Localizer.Get("DefaultFontName"));
        Loaded += OnLoaded;
    }

    internal DiskTreeRelocateConfirmViewModel? ViewModel => DataContext as DiskTreeRelocateConfirmViewModel;
    internal DiskTreeRelocateDialogResult Result { get; private set; } = DiskTreeRelocateDialogResult.Cancelled;

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        WindowClassIcon.ApplyExeIcon(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is { } screen)
        {
            var workHeight = screen.WorkingArea.Height / screen.Scaling;
            MaxHeight = Math.Min(680, Math.Max(420, workHeight * 0.85));
        }

        if (ViewModel is { } vm && (vm.IsHighRisk || vm.HasLockEntries || vm.IsWslBlocked || vm.IsDedicatedWithFallback))
            CancelButton.Focus();
    }

    private void ConfirmButton_OnClick(object? sender, RoutedEventArgs e)
    {
        Result = DiskTreeRelocateDialogResult.Confirmed;
        Close(Result);
    }

    private void JumpToDedicatedButton_OnClick(object? sender, RoutedEventArgs e)
    {
        Result = DiskTreeRelocateDialogResult.JumpToDedicated;
        Close(Result);
    }

    private void CancelButton_OnClick(object? sender, RoutedEventArgs e)
    {
        Result = DiskTreeRelocateDialogResult.Cancelled;
        Close(Result);
    }
}
