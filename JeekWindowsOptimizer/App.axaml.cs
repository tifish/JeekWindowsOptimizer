using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;
using JeekTools;
using JeekWindowsOptimizer.Mcp;
using JeekWindowsOptimizer.Views;
using Microsoft.Extensions.Logging;

namespace JeekWindowsOptimizer;

public class App : Application
{
    private static readonly ILogger Log = LogManager.CreateLogger<App>();

    private static int _activationRequestCount;

    internal static AppSingleInstance? SingleInstance { get; set; }

    internal static int ActivationRequestCount => Volatile.Read(ref _activationRequestCount);

    /// <summary>Win11Fluent dark-mode Checkbox / ToggleSwitch-on fill (~AccentFill).</summary>
    private static readonly Color Win11FluentControlAccentDark = Color.Parse("#4CC2FF");

    /// <summary>Win11Fluent light-mode Checkbox / ToggleSwitch-on fill (<see cref="Win11FluentControlAccentDark" /> on white reads harsh).</summary>
    private static readonly Color Win11FluentControlAccentLight = Color.Parse("#0067C0");

    private ColorPaletteResources? _fluentLightPalette;
    private ColorPaletteResources? _fluentDarkPalette;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Localizer.SetLocalizer(
            new TabLocalizer(Path.Join(AppPaths.ProgramDir, @"Data\Languages.tab"))
        );
        AppSettingsStore.Load();
        // Must come after AppSettingsStore.Load(): both resolve their paths from the active
        // storage location, and the decision store registers a watcher on that Config folder.
        Startup.StartupLocalState.Load();
        Startup.StartupDecisionStore.Load();
        ApplyStoredSettings();
        AppSettingsStore.RoamingSettingsReloaded += () =>
            Dispatcher.UIThread.Post(ApplyStoredSettings);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // The Store package snapshot is the slowest startup check (it starts a Windows
            // PowerShell session); begin it before the window is built so it overlaps layout.
            if (!Design.IsDesignMode)
                _ = MicrosoftStore.Initialize();

            try
            {
                // Install/refresh the fixed per-user MCP adapter and register this
                // worktree/install so agents can route without locking bin\.
                McpAdapterRegistration.RegisterCurrentInstance();
            }
            catch (Exception ex)
            {
                Log.LogWarning(ex, "Could not register the fixed MCP adapter");
            }

            desktop.MainWindow = new MainWindow { DataContext = new MainViewModel() };
            PositionMainWindow(desktop.MainWindow);
            desktop.Exit += (_, _) =>
            {
                SingleInstance?.StopListener();
                AppSettingsStore.StopWatcher();
                DebugMcpServer.Stop();
            };
        }

        ApplyWin11FluentControlAccentPalettes();
        DebugMcpServer.Start();

        base.OnFrameworkInitializationCompleted();
    }

    private void ApplyStoredSettings()
    {
        Localizer.Language = AppSettingsStore.ResolveEffectiveLanguage(Localizer.Languages);

        RequestedThemeVariant = AppSettingsStore.TryGetThemeVariant(out var themeVariant)
            ? themeVariant
            : ThemeVariant.Default;
    }

    private void ApplyWin11FluentControlAccentPalettes()
    {
        FluentTheme? fluent = null;
        foreach (var entry in Styles)
            if (entry is FluentTheme ft)
            {
                fluent = ft;
                break;
            }

        if (fluent is null)
            return;

        var palettes = fluent.Palettes;
        _fluentLightPalette ??= new ColorPaletteResources();
        _fluentDarkPalette ??= new ColorPaletteResources();
        palettes[ThemeVariant.Light] = _fluentLightPalette;
        palettes[ThemeVariant.Dark] = _fluentDarkPalette;
        _fluentLightPalette.Accent = Win11FluentControlAccentLight;
        _fluentDarkPalette.Accent = Win11FluentControlAccentDark;
    }

    private void PositionMainWindow(Window mainWindow)
    {
        var screen = mainWindow.Screens.Primary;
        if (screen == null)
            return;

        // Limit window size to screen.WorkingArea
        var workAreaWidth = screen.WorkingArea.Width / screen.Scaling;
        var workAreaHeight = (int)(screen.WorkingArea.Height * 0.9) / screen.Scaling; // Under Windows 11 height exceeds screen.WorkingArea
        if (mainWindow.Width > workAreaWidth)
            mainWindow.Width = workAreaWidth;
        if (mainWindow.Height > workAreaHeight)
            mainWindow.Height = workAreaHeight;

        // Center window in screen.WorkingArea
        mainWindow.Position = new PixelPoint(
            screen.WorkingArea.X + (int)((workAreaWidth - mainWindow.Width) / 2 * screen.Scaling),
            screen.WorkingArea.Y + (int)((workAreaHeight - mainWindow.Height) / 2 * screen.Scaling)
        );
    }

    internal void ActivateMainWindow()
    {
        Interlocked.Increment(ref _activationRequestCount);
        Dispatcher.UIThread.Post(() =>
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } window })
                return;

            if (!window.IsVisible)
                window.Show();
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;

            if (window.TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero)
            {
                if (IsIconic(hwnd))
                    ShowWindow(hwnd, SwRestore);
                SetForegroundWindow(hwnd);
            }

            window.Activate();
        });
    }

    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
