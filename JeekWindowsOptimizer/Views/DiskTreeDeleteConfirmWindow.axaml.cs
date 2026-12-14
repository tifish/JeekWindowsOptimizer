using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Views;

internal partial class DiskTreeDeleteConfirmWindow : Window
{
    public DiskTreeDeleteConfirmWindow()
    {
        InitializeComponent();
        FontFamily = new FontFamily(Localizer.Get("DefaultFontName"));
        Loaded += OnLoaded;
    }

    internal DiskTreeDeleteConfirmWindow(DiskTreeDeleteConfirmViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        FontFamily = new FontFamily(Localizer.Get("DefaultFontName"));
        Loaded += OnLoaded;
    }

    internal DiskTreeDeleteConfirmViewModel? ViewModel => DataContext as DiskTreeDeleteConfirmViewModel;
    internal bool Confirmed { get; private set; }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        WindowClassIcon.ApplyExeIcon(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is { } screen)
        {
            var workHeight = screen.WorkingArea.Height / screen.Scaling;
            MaxHeight = Math.Min(680, Math.Max(420, workHeight * 0.85));
        }

        if (ViewModel is null || ViewModel.FocusCancelByDefault)
            CancelButton.Focus();
    }

    private void ConfirmButton_OnClick(object? sender, RoutedEventArgs e)
    {
        Confirmed = true;
        Close(true);
    }

    private void CancelButton_OnClick(object? sender, RoutedEventArgs e)
    {
        Confirmed = false;
        Close(false);
    }
}
