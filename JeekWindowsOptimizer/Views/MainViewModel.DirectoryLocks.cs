using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using JeekWindowsOptimizer.Views;

namespace JeekWindowsOptimizer;

internal enum DirectoryLockCheckOutcome
{
    Proceed = 0,
    ProceedIgnoringLocks = 1,
    Cancelled = 2,
}

public partial class MainViewModel
{
    /// <summary>
    ///     Collects existing source directories that will be moved or replaced during a
    ///     <see cref="DiskSpaceRelocationItem" /> migration. Skips non-directory items such as the paging file.
    /// </summary>
    internal static List<string> CollectMigrationLockDirectories(DiskSpaceRelocationItem item, bool isRestore = false)
    {
        if (item is PagingFileRelocationItem)
            return [];

        var dirs = new List<string>(2);
        AddIfExistingDirectory(dirs, item.CurrentLocation);
        if ((isRestore || item is DeveloperCacheRelocationItem)
            && !string.IsNullOrWhiteSpace(item.DefaultLocationText)
            && !string.Equals(item.DefaultLocationText, item.CurrentLocation, StringComparison.OrdinalIgnoreCase))
        {
            AddIfExistingDirectory(dirs, item.DefaultLocationText);
        }
        return dirs;
    }

    private static void AddIfExistingDirectory(List<string> dirs, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            var norm = DirectoryJunction.NormalizeDisplayPath(path);
            if (Directory.Exists(norm) && !dirs.Contains(norm, StringComparer.OrdinalIgnoreCase))
                dirs.Add(norm);
        }
        catch
        {
            // Ignore malformed path.
        }
    }

    /// <summary>
    ///     Runs pre-migration handle-table lock detection across <paramref name="rawDirectories" />.
    ///     Returns <see cref="DirectoryLockCheckOutcome.Proceed" /> silently when no blocking processes exist;
    ///     otherwise presents <see cref="DirectoryLockWindow" /> so the user can end/stop processes,
    ///     rescan, continue migration, ignore &amp; continue, or cancel.
    /// </summary>
    internal async Task<DirectoryLockCheckOutcome> EnsureDirectoriesUnlockedBeforeMigrationAsync(
        IReadOnlyList<string> rawDirectories,
        Window? preferredOwner = null
    )
    {
        var dirs = new List<string>(rawDirectories.Count);
        foreach (var raw in rawDirectories)
            AddIfExistingDirectory(dirs, raw);

        if (dirs.Count == 0)
            return DirectoryLockCheckOutcome.Proceed;

        List<DirectoryLockProcess> initialLocks;
        using (BeginTemporaryStatus("DirectoryLockScanningStatus"))
        {
            initialLocks = await Task.Run(() =>
                FileLockDetector.DetectDirectoryLocks(dirs, includeCurrentProcess: false)
            );
        }

        if (initialLocks.Count == 0)
            return DirectoryLockCheckOutcome.Proceed;

        var dialogVm = new DirectoryLockViewModel(
            dirs,
            initialLocks,
            ct => Task.Run<IReadOnlyList<DirectoryLockProcess>>(
                () => FileLockDetector.DetectDirectoryLocks(dirs, includeCurrentProcess: false, ct),
                CancellationToken.None
            ),
            (proc, ct) => FileLockDetector.TerminateLockingProcessAsync(proc, ct)
        );

        var dialog = new DirectoryLockWindow(dialogVm);
        var result = await ShowDirectoryLockDialogAsync(dialog, preferredOwner);

        return result switch
        {
            DirectoryLockDialogResult.Continue => DirectoryLockCheckOutcome.Proceed,
            DirectoryLockDialogResult.ContinueIgnoringLocks => DirectoryLockCheckOutcome.ProceedIgnoringLocks,
            _ => DirectoryLockCheckOutcome.Cancelled,
        };
    }

    private static async Task<DirectoryLockDialogResult> ShowDirectoryLockDialogAsync(
        DirectoryLockWindow dialog,
        Window? preferredOwner = null
    )
    {
        var owner = preferredOwner
            ?? (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
                ?.MainWindow;
        if (owner is { IsVisible: true })
            return await dialog.ShowDialog<DirectoryLockDialogResult>(owner);

        dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.Topmost = true;
        var closed = new TaskCompletionSource<DirectoryLockDialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.Closed += (_, _) => closed.TrySetResult(dialog.Result);
        dialog.Show();
        return await closed.Task;
    }
}
