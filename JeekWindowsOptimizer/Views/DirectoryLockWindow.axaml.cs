using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Views;

internal partial class DirectoryLockWindow : Window
{
    public DirectoryLockWindow() : this(new DirectoryLockViewModel()) { }

    internal DirectoryLockWindow(DirectoryLockViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        FontFamily = new FontFamily(Localizer.Get("DefaultFontName"));
        ProcessesScrollViewer.PropertyChanged += OnScrollViewerPropertyChanged;
        Loaded += OnLoaded;
    }

    internal DirectoryLockViewModel ViewModel => (DirectoryLockViewModel)DataContext!;

    internal DirectoryLockDialogResult Result { get; private set; } = DirectoryLockDialogResult.Cancelled;

    private void OnScrollViewerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ScrollViewer.ExtentProperty || e.Property == ScrollViewer.ViewportProperty)
            UpdateScrollableClass();
    }

    private void UpdateScrollableClass()
    {
        var isScrollable = ProcessesScrollViewer.Extent.Height > ProcessesScrollViewer.Viewport.Height + 0.5;
        ProcessesScrollViewer.Classes.Set("scrollable", isScrollable);
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        WindowClassIcon.ApplyExeIcon(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
        if ((Screens.ScreenFromWindow(this) ?? Screens.Primary) is { } screen)
        {
            var workHeight = screen.WorkingArea.Height / screen.Scaling;
            MaxHeight = Math.Min(660, Math.Max(400, workHeight * 0.85));
        }

        UpdateScrollableClass();
        if (ViewModel.IsAllCleared)
            ContinueButton.Focus();
        else
            CancelButton.Focus();
    }

    private void ContinueButton_OnClick(object? sender, RoutedEventArgs e)
    {
        Result = ViewModel.IsAllCleared
            ? DirectoryLockDialogResult.Continue
            : DirectoryLockDialogResult.ContinueIgnoringLocks;
        Close(Result);
    }

    private void CancelButton_OnClick(object? sender, RoutedEventArgs e)
    {
        Result = DirectoryLockDialogResult.Cancelled;
        Close(Result);
    }
}
