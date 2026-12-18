using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using MsBox.Avalonia;
using MsBox.Avalonia.Dto;
using MsBox.Avalonia.Enums;
using ZLogger;

namespace JeekWindowsOptimizer;

public enum ToolExecutionKind
{
    PackagedExecutable,
    SystemCommand,
    ShellOpen,
    BuiltInAction,
}

public partial class ToolItem : ObservableObject
{
    private static readonly ILogger Log = LogManager.CreateLogger<ToolItem>();
    private static readonly string ToolsRoot = Path.GetFullPath(
        Path.Join(AppPaths.ProgramDir, "Tools")
    );

    public ToolItem(
        string groupNameKey,
        string nameKey,
        string descriptionKey,
        ToolExecutionKind executionKind,
        string target,
        string arguments,
        bool runAsAdministrator,
        bool waitForExit,
        bool confirmBeforeRun,
        bool openInTerminal,
        string iconPath = ""
    )
    {
        GroupNameKey = groupNameKey;
        NameKey = nameKey;
        DescriptionKey = descriptionKey;
        ExecutionKind = executionKind;
        Target = target;
        Arguments = arguments;
        RunAsAdministrator = runAsAdministrator;
        WaitForExit = waitForExit;
        ConfirmBeforeRun = confirmBeforeRun;
        OpenInTerminal = openInTerminal;

        if (ExecutionKind == ToolExecutionKind.PackagedExecutable)
        {
            FullExecutablePath = ResolveToolsPath(target);
            FullWorkingDirectory = Path.GetDirectoryName(FullExecutablePath) ?? ToolsRoot;
        }
        else
        {
            FullExecutablePath = Environment.ExpandEnvironmentVariables(target);
            FullWorkingDirectory = "";
        }

        IconPath = ResolveIconPath(iconPath);

        if (Design.IsDesignMode)
            LoadToolIconSyncForDesigner();
        else if (IsAvailable)
            _ = LoadToolIconAsync();
    }

    public string GroupNameKey { get; }
    public string NameKey { get; }
    public string DescriptionKey { get; }
    public ToolExecutionKind ExecutionKind { get; }
    public string Target { get; }
    public string FullExecutablePath { get; }
    public string FullWorkingDirectory { get; }
    public string Arguments { get; }
    public bool RunAsAdministrator { get; }
    public bool WaitForExit { get; }
    public bool ConfirmBeforeRun { get; }
    public bool OpenInTerminal { get; }
    public string IconPath { get; }

    public string Name => Localizer.Get(NameKey);
    public string Description => Localizer.Get(DescriptionKey);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToolIcon))]
    public partial Bitmap? ToolIcon { get; set; }

    public bool HasToolIcon => ToolIcon is not null;
    public bool IsAvailable =>
        ExecutionKind != ToolExecutionKind.PackagedExecutable || File.Exists(FullExecutablePath);
    public bool HasDisplayStatus => !string.IsNullOrEmpty(DisplayStatus);

    public string DisplayStatus => !IsAvailable || FailureKey == "ToolNotFound"
        ? string.Format(Localizer.Get("ToolNotFound"), Target)
        : FailureKey is null ? "" : Localizer.Get(FailureKey);

    public string RunLabel =>
        !IsRunning ? Localizer.Get("RunTool")
        : WaitForExit || ExecutionKind == ToolExecutionKind.BuiltInAction ? Localizer.Get("ToolRunning")
        : Localizer.Get("ToolLaunching");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RunLabel))]
    [NotifyCanExecuteChangedFor(nameof(RunCommand))]
    public partial bool IsRunning { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayStatus), nameof(HasDisplayStatus))]
    private partial string? FailureKey { get; set; }

    internal Func<ProcessStartInfo, Process?> StartProcess { get; init; } = Process.Start;

    private bool CanRun()
    {
        return !IsRunning && IsAvailable;
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task Run()
    {
        // ExecuteAsync can also be called directly, bypassing the button's CanExecute check.
        if (IsRunning)
            return;

        IsRunning = true;
        FailureKey = null;

        try
        {
            if (ConfirmBeforeRun && !await ConfirmRun())
                return;

            var succeeded = ExecutionKind switch
            {
                ToolExecutionKind.PackagedExecutable or ToolExecutionKind.SystemCommand
                    or ToolExecutionKind.ShellOpen => await RunProcess(),
                ToolExecutionKind.BuiltInAction => await BuiltInToolActions.Run(Target),
                _ => false,
            };

            if (!succeeded)
                FailureKey = "ToolFailed";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
        {
            FailureKey = "ToolLaunchCancelled";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3)
        {
            FailureKey = "ToolNotFound";
        }
        catch (TimeoutException)
        {
            FailureKey = "ToolLaunchTimeout";
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Failed to run tool: {Name}");
            FailureKey = "ToolFailed";
        }
        finally
        {
            IsRunning = false;
        }
    }

    private async Task<bool> ConfirmRun()
    {
        var msgResult = await MessageBoxManager
            .GetMessageBoxStandard(
                new MessageBoxStandardParams
                {
                    ContentTitle = Localizer.Get("ToolConfirmTitle"),
                    ContentMessage = string.Format(Localizer.Get("ToolConfirmMessage"), Name),
                    ButtonDefinitions = ButtonEnum.OkCancel,
                    Icon = Icon.Warning,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    Topmost = true,
                    FontFamily = Localizer.Get("DefaultFontName"),
                }
            )
            .ShowAsync();

        return msgResult == ButtonResult.Ok;
    }

    private Task<bool> RunProcess()
    {
        // ShellExecute itself can block before we get a process handle (e.g. UAC).
        // Commands explicitly configured to wait for completion keep their exit-code semantics.
        var task = Task.Run(RunProcessCore);
        return WaitForExit ? task : task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private async Task<bool> RunProcessCore()
    {
        using var process = StartProcess(BuildStartInfo());
        if (WaitForExit)
        {
            if (process is null)
                return false;

            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }

        // Shell activation can hand off to an existing window without returning a process.
        if (process is null && ExecutionKind != ToolExecutionKind.ShellOpen)
            return false;

        var minimumFeedback = Task.Delay(1000);
        if (process is not null)
        {
            var timer = Stopwatch.StartNew();
            try
            {
                while (timer.ElapsedMilliseconds < 5000)
                {
                    process.Refresh();
                    if (process.HasExited || process.MainWindowHandle != IntPtr.Zero)
                        break;

                    await Task.Delay(100);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // Short-lived or elevated processes may no longer be inspectable.
            }
        }

        // Keep the feedback visible even for launchers that immediately exit.
        await minimumFeedback;
        return true;
    }

    private ProcessStartInfo BuildStartInfo()
    {
        if (OpenInTerminal)
        {
            var command = BuildCommandLine(FullExecutablePath, Arguments);
            return new ProcessStartInfo("cmd.exe", $"/k \"{command}\"")
            {
                UseShellExecute = true,
                WorkingDirectory = FullWorkingDirectory,
                Verb = RunAsAdministrator ? "runas" : "",
            };
        }

        var startInfo = new ProcessStartInfo(
            FullExecutablePath,
            Environment.ExpandEnvironmentVariables(Arguments)
        )
        {
            UseShellExecute = true,
            WorkingDirectory = FullWorkingDirectory,
        };

        if (RunAsAdministrator)
            startInfo.Verb = "runas";

        return startInfo;
    }

    private static string BuildCommandLine(string fileName, string arguments)
    {
        var command = fileName.Contains(' ') ? $"\"{fileName}\"" : fileName;
        if (!string.IsNullOrWhiteSpace(arguments))
            command += " " + Environment.ExpandEnvironmentVariables(arguments);
        return command;
    }

    private string ResolveIconPath(string iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath))
            return FullExecutablePath;

        if (ExecutionKind != ToolExecutionKind.PackagedExecutable || Path.IsPathRooted(iconPath))
            return iconPath;

        return ResolveToolsPath(iconPath);
    }

    private void LoadToolIconSyncForDesigner()
    {
        try
        {
            ToolIcon = ToolIconExtractor.TryLoadToolIcon(IconPath);
        }
        catch
        {
            // 设计器占位路径或非 Windows 预览环境
        }
    }

    private async Task LoadToolIconAsync()
    {
        var path = IconPath;
        if (string.IsNullOrWhiteSpace(path))
            return;

        byte[]? pngBytes;
        try
        {
            pngBytes = await Task.Run(() => ToolIconExtractor.TryEncodeToolIconPng(path))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to encode tool icon: {Name} ({IconPath})");
            return;
        }

        if (pngBytes is null || pngBytes.Length == 0)
        {
            Log.ZLogWarning($"Tool icon not found: {Name}, target={Target}, iconPath={IconPath}");
            return;
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                try
                {
                    var next = new Bitmap(new MemoryStream(pngBytes));
                    var prev = ToolIcon;
                    ToolIcon = next;
                    prev?.Dispose();
                }
                catch (Exception ex)
                {
                    Log.ZLogWarning(ex, $"Failed to create tool icon bitmap: {Target}");
                }
            },
            DispatcherPriority.Background
        );
    }

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(RunLabel));
        OnPropertyChanged(nameof(DisplayStatus));
        OnPropertyChanged(nameof(HasDisplayStatus));
    }

    private static string ResolveToolsPath(string relativePath)
    {
        if (Path.IsPathRooted(relativePath))
            throw new InvalidOperationException(
                "Tool paths must be relative to the Tools directory."
            );

        var fullPath = Path.GetFullPath(Path.Join(ToolsRoot, relativePath));
        var rootWithSeparator =
            ToolsRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        if (
            !fullPath.Equals(ToolsRoot, StringComparison.OrdinalIgnoreCase)
            && !fullPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase)
        )
            throw new InvalidOperationException("Tool paths must stay inside the Tools directory.");

        return fullPath;
    }
}
