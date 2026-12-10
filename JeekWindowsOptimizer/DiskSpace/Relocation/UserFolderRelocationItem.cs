using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer;

/// <summary>
///     A shell known folder (Desktop, Documents, ...) moved to the root of another
///     drive (<c>D:\Documents</c>) through the shell's own redirect call, so
///     libraries, pins, and desktop.ini stay consistent. The root is chosen over a
///     per-user subtree because it is where users look for it, survives a Windows
///     reinstall, and does not depend on the account name; multi-user machines are
///     not a design target. Restoring puts it back under the user profile.
/// </summary>
public class UserFolderRelocationItem(
    Guid folderId,
    string defaultFolderName,
    string nameKey,
    string descriptionKey
) : DiskSpaceRelocationItem
{
    public Guid FolderId { get; } = folderId;

    public override string NameKey => nameKey;
    public override string DescriptionKey => descriptionKey;

    /// <summary>Owner window for any UI the shell raises during the move.</summary>
    public static IntPtr OwnerWindowHandle { get; set; }

    /// <summary>Windows' own default: <c>%USERPROFILE%\&lt;Folder&gt;</c>.</summary>
    public string DefaultLocation =>
        Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), defaultFolderName);

    public override string DefaultLocationText => DefaultLocation;

    public override bool IsAtDefaultLocation =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(CurrentLocation),
            Path.TrimEndingDirectorySeparator(DefaultLocation),
            StringComparison.OrdinalIgnoreCase
        );

    protected override async Task RefreshCoreAsync(CancellationToken cancellationToken)
    {
        var path = KnownFolders.GetPath(FolderId) ?? "";
        CurrentLocation = path;
        IsOnSystemDrive = DiskSpaceItemManager.IsOnSystemDrive(path);
        SizeBytes = path.Length == 0
            ? 0
            : await Task.Run(
                () => FileSystemCleaner.GetDirectorySize(path, cancellationToken),
                cancellationToken
            );
    }

    /// <summary>
    ///     Always the canonical English name (Documents, Downloads, ...): Explorer shows
    ///     the localized display name through desktop.ini, and a reinstalled Windows
    ///     recognizes the English name as the same kind of folder.
    /// </summary>
    public override string GetTargetPath(DriveOption drive)
    {
        return Path.Join(drive.Root, defaultFolderName);
    }

    /// <summary>True when the target already exists with content, which the shell merges into.</summary>
    public override bool TargetHasContent(DriveOption drive)
    {
        try
        {
            var target = GetTargetPath(drive);
            return Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any();
        }
        catch
        {
            return false;
        }
    }

    public override Task<(bool Succeeded, string? Error)> CheckAsync(
        DriveOption drive,
        CancellationToken cancellationToken = default
    )
    {
        var error = KnownFolders.ValidateRedirectTarget(FolderId, CurrentLocation, GetTargetPath(drive));
        return Task.FromResult((error is null, error));
    }

    protected override Task<(bool Succeeded, string? Error)> MoveCoreAsync(
        DriveOption drive,
        CancellationToken cancellationToken
    )
    {
        return RedirectToAsync(GetTargetPath(drive), cancellationToken);
    }

    protected override async Task<(bool Succeeded, string? Error)> RestoreDefaultCoreAsync(
        CancellationToken cancellationToken
    )
    {
        var result = await RedirectToAsync(DefaultLocation, cancellationToken);
        if (result.Succeeded)
            KnownFolders.ClearLocalTwinOverride(FolderId);
        return result;
    }

    /// <summary>Debug probe only: behave as if the shell's redirect had failed.</summary>
    internal bool SimulateShellRedirectFailure { get; set; }

    /// <summary>
    ///     Redirects to an explicit path. Used by move, restore, and the debug surface.
    ///     The shell's own redirect goes first; if it fails while the folder is still at the
    ///     source, the move is redone step by step (<see cref="KnownFolderManualMove" />).
    /// </summary>
    public async Task<(bool Succeeded, string? Error)> RedirectToAsync(
        string target,
        CancellationToken cancellationToken = default
    )
    {
        if (KnownFolders.ValidateRedirectTarget(FolderId, CurrentLocation, target) is { } error)
            return (false, error);

        var source = KnownFolders.GetPath(FolderId) ?? CurrentLocation;

        var createdTarget = false;
        try
        {
            if (!Directory.Exists(target))
            {
                Directory.CreateDirectory(target);
                createdTarget = true;
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }

        var redirect = SimulateShellRedirectFailure
            ? Task.FromResult<(bool Succeeded, string? Error)>((false, "Simulated shell redirect failure"))
            : KnownFolders.Redirect(FolderId, target, OwnerWindowHandle);
        await ReportProgressUntilDone(redirect, target, SizeBytes ?? 0);
        var result = await redirect;

        if (!result.Succeeded && CanRetryManually(source, target))
            result = await MoveManuallyAsync(source, target, result.Error, cancellationToken);

        if (!result.Succeeded && KnownFolders.PathsEqual(KnownFolders.GetPath(FolderId) ?? "", source))
            CleanUpFailedTarget(source, target, createdTarget);

        return result;
    }

    /// <summary>
    ///     Only when the shell left the folder where it was: once it points elsewhere, the
    ///     shell got past the switch and redoing the move would act on the wrong source.
    /// </summary>
    private bool CanRetryManually(string source, string target)
    {
        var now = KnownFolders.GetPath(FolderId);
        return !string.IsNullOrEmpty(now)
            && KnownFolders.PathsEqual(now, source)
            && !KnownFolders.PathsEqual(source, target)
            && Directory.Exists(source);
    }

    private async Task<(bool Succeeded, string? Error)> MoveManuallyAsync(
        string source,
        string target,
        string? shellError,
        CancellationToken cancellationToken
    )
    {
        var progress = new Progress<KnownFolderManualMove.Progress>(update =>
        {
            if (update.Deleting)
            {
                ReportProgress(Localizer.Get("DiskSpaceMoveProgressDeleting"));
                return;
            }

            var percent = update.TotalBytes <= 0
                ? 95
                : Math.Clamp(update.CopiedBytes * 95.0 / update.TotalBytes, 0, 95);
            ReportProgress(
                string.Format(
                    Localizer.Get("DiskSpaceMoveProgressCopying"),
                    ByteSize.Format(update.CopiedBytes),
                    ByteSize.Format(update.TotalBytes),
                    (int)Math.Round(percent)
                ),
                percent,
                update.CopiedBytes
            );
        });

        var manual = await KnownFolderManualMove.RunAsync(FolderId, source, target, progress, cancellationToken);
        ReportProgress("");

        return manual.Succeeded
            ? manual
            : (false, string.Format(Localizer.Get("UserFolderManualMoveFailed"), shellError, manual.Error));
    }

    /// <summary>
    ///     The redirect call reports no progress, so the row would just say "moving" for
    ///     minutes. Progress is derived from the target drive's free space — one cheap
    ///     call per tick, no directory walk: the drive fills up as the copy proceeds, and
    ///     once it holds everything the remaining time is spent deleting the originals.
    /// </summary>
    private async Task ReportProgressUntilDone(Task redirect, string target, long expectedBytes)
    {
        if (expectedBytes <= 0)
            return;

        var targetDrive = TryGetDrive(target);
        if (targetDrive is null)
            return;

        var targetFreeAtStart = TryGetFreeBytes(targetDrive);
        if (targetFreeAtStart < 0)
            return;

        var poll = TimeSpan.FromSeconds(1);
        while (!redirect.IsCompleted)
        {
            await Task.WhenAny(redirect, Task.Delay(poll));
            if (redirect.IsCompleted)
                break;

            var copied = targetFreeAtStart - TryGetFreeBytes(targetDrive);
            if (copied < 0)
                continue;

            // No byte count for the delete phase: the source drive only reports the
            // reclaimed space once the deletes are committed, so it reads 0 throughout.
            if (copied < (long)(expectedBytes * 0.995))
            {
                var clamped = Math.Min(copied, expectedBytes);
                var percent = Math.Clamp(clamped * 95.0 / expectedBytes, 0, 95);
                ReportProgress(
                    string.Format(
                        Localizer.Get("DiskSpaceMoveProgressCopying"),
                        ByteSize.Format(clamped),
                        ByteSize.Format(expectedBytes),
                        (int)Math.Round(percent)
                    ),
                    percent,
                    clamped
                );
            }
            else
            {
                ReportProgress(Localizer.Get("DiskSpaceMoveProgressDeleting"));
            }
        }

        ReportProgress("");
    }

    private static DriveInfo? TryGetDrive(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root);
        }
        catch
        {
            return null;
        }
    }

    private static long TryGetFreeBytes(DriveInfo drive)
    {
        try
        {
            return drive.AvailableFreeSpace;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    ///     Leaves nothing behind when a move into a folder this run created did not go
    ///     through: the shell copies part of the tree before it gives up. Only files that are
    ///     still at the source with the same size and time are removed, so nothing that
    ///     exists only at the target is lost.
    /// </summary>
    private static void CleanUpFailedTarget(string source, string target, bool createdTarget)
    {
        if (!createdTarget || !Directory.Exists(target))
            return;

        try
        {
            var options = new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
            };

            foreach (var file in new DirectoryInfo(target).EnumerateFiles("*", options))
            {
                try
                {
                    var original = new FileInfo(Path.Join(source, Path.GetRelativePath(target, file.FullName)));
                    if (!original.Exists
                        || original.Length != file.Length
                        || original.LastWriteTimeUtc != file.LastWriteTimeUtc)
                        continue;

                    file.Attributes = FileAttributes.Normal;
                    file.Delete();
                }
                catch
                {
                    // Keep it.
                }
            }

            var directories = new DirectoryInfo(target)
                .EnumerateDirectories("*", options)
                .Select(d => d.FullName)
                .OrderByDescending(path => path.Length)
                .Append(target);
            foreach (var directory in directories)
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(directory).Any())
                    {
                        File.SetAttributes(directory, FileAttributes.Directory);
                        Directory.Delete(directory);
                    }
                }
                catch
                {
                    // Keep it.
                }
            }
        }
        catch
        {
            // Best effort only.
        }
    }
}
