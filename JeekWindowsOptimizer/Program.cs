using Avalonia;
using Avalonia.Controls;
using JeekTools;
using JeekTools.Update;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

sealed class Program
{
    private static readonly ILogger Log = LogManager.CreateLogger<MainViewModel>();

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        if (SelfUpdateApplier.TryHandleApplyUpdate(
                args,
                out var applyExitCode,
                isPayloadFile: AutoUpdate.IsUpdatePayloadFile,
                targetExeName: "JeekWindowsOptimizer.exe"))
        {
            Environment.ExitCode = applyExitCode;
            return;
        }

        try
        {
            Environment.CurrentDirectory = AppPaths.ProgramDir;
            AutoUpdate.CleanUp();

            if (Design.IsDesignMode)
                LogManager.DisableLogging();

            using var singleInstance = Design.IsDesignMode
                ? null
                : AppSingleInstance.Acquire(AppPaths.ProgramDir);
            if (singleInstance is { IsPrimary: false })
            {
                singleInstance.NotifyPrimaryInstance();
                return;
            }

            App.SingleInstance = singleInstance;
            singleInstance?.StartActivationListener(() =>
            {
                if (Application.Current is App app)
                    app.ActivateMainWindow();
            });

            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Log.ZLogCritical(ex, $"An error occurred in Main");
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
    {
        return AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
    }
}
