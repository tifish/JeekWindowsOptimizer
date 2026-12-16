using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Views;

internal partial class StartupCleanOrphanedConfirmWindow : Window
{
    public StartupCleanOrphanedConfirmWindow() : this(new StartupCleanOrphanedConfirmViewModel()) { }

    internal StartupCleanOrphanedConfirmWindow(StartupCleanOrphanedConfirmViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        FontFamily = new FontFamily(Localizer.Get("DefaultFontName"));
        ItemsScrollViewer.PropertyChanged += OnScrollViewerPropertyChanged;
        Loaded += OnLoaded;
    }

    internal StartupCleanOrphanedConfirmViewModel ViewModel => (StartupCleanOrphanedConfirmViewModel)DataContext!;

    internal bool Confirmed { get; private set; }

    private void OnScrollViewerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ScrollViewer.ExtentProperty || e.Property == ScrollViewer.ViewportProperty)
            UpdateScrollableClass();
    }

    private void UpdateScrollableClass()
    {
        var isScrollable = ItemsScrollViewer.Extent.Height > ItemsScrollViewer.Viewport.Height + 0.5;
        ItemsScrollViewer.Classes.Set("scrollable", isScrollable);
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        WindowClassIcon.ApplyExeIcon(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is { } screen)
        {
            var workHeight = screen.WorkingArea.Height / screen.Scaling;
            MaxHeight = Math.Min(600, Math.Max(360, workHeight * 0.85));
        }

        UpdateScrollableClass();

        if (ViewModel.HasCautionItems)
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
