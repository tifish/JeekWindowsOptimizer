using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
///     A shell known folder (Desktop, Documents, ...) moved onto another drive under
///     <c>&lt;Drive&gt;:\UserProfile\&lt;Folder&gt;</c> through the shell's own redirect call,
///     so libraries, pins, and desktop.ini stay consistent while remaining username-independent
///     across Windows reinstalls. Restoring puts it back under the user profile.
/// </summary>
public class UserFolderRelocationItem(
    Guid folderId,
    string defaultFolderName,
    string nameKey,
    string descriptionKey
) : DiskSpaceRelocationItem
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(UserFolderRelocationItem));

    public Guid FolderId { get; } = folderId;

    public override string GroupNameKey => UserFolderRelocationGroup;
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
        var (path, size) = await Task.Run(() =>
        {
            var resolved = KnownFolders.GetPath(FolderId) ?? "";
            var bytes = resolved.Length == 0
                ? 0
                : FileSystemCleaner.GetDirectorySize(resolved, cancellationToken);
            return (resolved, bytes);
        }, cancellationToken);

        CurrentLocation = path;
        IsOnSystemDrive = DiskSpaceItemManager.IsOnSystemDrive(path);
        SizeBytes = size;
    }

    /// <summary>
    ///     Mirrors the user-profile layout under <c>&lt;Drive&gt;:\UserProfile\&lt;Folder&gt;</c>
    ///     using the canonical English folder name so Explorer displays the localized name via
    ///     desktop.ini and relocated paths stay username-independent across Windows reinstalls.
    /// </summary>
    public override string GetTargetPath(DriveOption drive) =>
        MapPathToDrive(DefaultLocation, drive.Root);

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
        var current = CurrentLocation;
        var target = GetTargetPath(drive);
        return Task.Run(
            () =>
            {
                var error = KnownFolders.ValidateRedirectTarget(FolderId, current, target);
                return (error is null, error);
            },
            cancellationToken
        );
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
    ///     Copies files in parallel via <see cref="KnownFolderManualMove" />, updates shell metadata
    ///     via <c>IKnownFolderManager::Redirect</c> (with <c>SHSetKnownFolderPath</c> fallback), and
    ///     cleans up the source files in parallel.
    /// </summary>
    public async Task<(bool Succeeded, string? Error)> RedirectToAsync(
        string target,
        CancellationToken cancellationToken = default
    )
    {
        var source = KnownFolders.GetPath(FolderId) ?? CurrentLocation;
        var sizeSnapshot = SizeBytes;
        await Task.Run(() => LogContext(source, target, sizeSnapshot), CancellationToken.None);

        (bool Succeeded, string? Error) result;
        try
        {
            result = await RedirectCoreAsync(source, target, cancellationToken);
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"User folder move threw: {NameKey} source={source} target={target}");
            result = (false, $"{ex.GetType().Name}: {ex.Message} (0x{ex.HResult:X8})");
        }

        var nowAt = KnownFolders.GetPath(FolderId) ?? "";
        if (result.Succeeded)
        {
            Log.ZLogInformation($"User folder move succeeded: {NameKey} now at {nowAt}");
            return result;
        }

        Log.ZLogWarning($"User folder move failed: {NameKey} source={source} target={target} nowAt={nowAt} registry={KnownFolders.GetRawUserShellFolderValue(FolderId)}\n{result.Error}");

        // Everything needed to start digging, in text the user can select and paste.
        return (false, string.Format(
            Localizer.Get("UserFolderMoveFailedDetails"),
            result.Error,
            source,
            target,
            nowAt,
            LogManager.CurrentRollingLogFile
        ));
    }

    private async Task<(bool Succeeded, string? Error)> RedirectCoreAsync(
        string source,
        string target,
        CancellationToken cancellationToken
    )
    {
        if (KnownFolders.ValidateRedirectTarget(FolderId, source, target) is { } error)
            return (false, error);

        // Use high-speed parallel Win32 copy + metadata-only IKnownFolderManager::Redirect
        // (with SHSetKnownFolderPath fallback) + parallel Win32 delete instead of Shell's slow
        // single-threaded IFileOperation copy/delete.
        if (Directory.Exists(source))
            return await MoveFastAsync(source, target, cancellationToken);

        // Source folder doesn't exist on disk; just create target and update registration.
        try
        {
            Directory.CreateDirectory(target);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Cannot create the target folder {target}");
            return (false, $"{ex.Message} (0x{ex.HResult:X8})");
        }

        var redirect = SimulateShellRedirectFailure
            ? (Succeeded: false, Error: (string?)"Simulated shell redirect failure")
            : await KnownFolders.RedirectMetadataOnly(FolderId, target, OwnerWindowHandle);

        if (!redirect.Succeeded)
        {
            var hr = KnownFolders.SetPath(FolderId, target);
            if (hr < 0)
                return (false, string.Format(
                    Localizer.Get("UserFolderSetPathFailed"),
                    target,
                    string.Format(Localizer.Get("ErrorCodeLine"), $"0x{hr:X8}", KnownFolders.DescribeHResult(hr))
                ));
        }

        KnownFolders.FollowLocalTwin(FolderId, source, target);
        return (true, null);
    }

    /// <summary>
    ///     One log record with what a failure report usually lacks: the raw registry values,
    ///     the <c>Local*</c> twin, the target's state and drive, and the Windows build.
    /// </summary>
    private void LogContext(string source, string target, long? sizeBytes)
    {
        try
        {
            var twin = KnownFolders.GetLocalTwin(FolderId);
            var twinText = twin is { } twinId
                ? $"{twinId:B} -> {KnownFolders.GetPath(twinId) ?? "(none)"} [{KnownFolders.GetRawUserShellFolderValue(twinId)}]"
                : "none";

            Log.ZLogInformation($"User folder move starting: {NameKey} id={FolderId:B}\n  source={source} exists={Directory.Exists(source)} attributes={Attributes(source)} size={sizeBytes?.ToString() ?? "?"}\n  target={target} exists={Directory.Exists(target)} entries={CountEntries(target)} attributes={Attributes(target)}\n  registry={KnownFolders.GetRawUserShellFolderValue(FolderId)}\n  twin={twinText}\n  targetDrive={DescribeDrive(target)}\n  windows={DescribeWindows()} elevated={Environment.IsPrivilegedProcess} user={Environment.UserDomainName}\\{Environment.UserName}");
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Could not collect move diagnostics for {NameKey}");
        }

        static string Attributes(string path) =>
            Directory.Exists(path) ? File.GetAttributes(path).ToString() : "-";

        static string CountEntries(string path)
        {
            if (!Directory.Exists(path))
                return "-";
            var count = Directory.EnumerateFileSystemEntries(path).Take(1001).Count();
            return count > 1000 ? ">1000" : count.ToString();
        }

        static string DescribeDrive(string path)
        {
            var drive = TryGetDrive(path);
            if (drive is null)
                return "?";
            return drive.IsReady
                ? $"{drive.Name} {drive.DriveType} {drive.DriveFormat} free={drive.AvailableFreeSpace} total={drive.TotalSize}"
                : $"{drive.Name} not ready";
        }

        static string DescribeWindows()
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            return $"{key?.GetValue("ProductName")} {key?.GetValue("DisplayVersion")} build {key?.GetValue("CurrentBuild")}.{key?.GetValue("UBR")}";
        }
    }

    private async Task<(bool Succeeded, string? Error)> MoveFastAsync(
        string source,
        string target,
        CancellationToken cancellationToken
    )
    {
        var progress = new Progress<KnownFolderManualMove.Progress>(update =>
        {
            if (update.Deleting)
            {
                ReportProgress(() => Localizer.Get("DiskSpaceMoveProgressDeleting"));
                return;
            }

            var percent = update.TotalBytes <= 0
                ? 95
                : Math.Clamp(update.CopiedBytes * 95.0 / update.TotalBytes, 0, 95);
            ReportProgress(
                () => string.Format(
                    Localizer.Get("DiskSpaceMoveProgressCopying"),
                    ByteSize.Format(update.CopiedBytes),
                    ByteSize.Format(update.TotalBytes),
                    (int)Math.Round(percent)
                ),
                percent,
                update.CopiedBytes
            );
        });

        var result = await KnownFolderManualMove.RunAsync(
            FolderId,
            source,
            target,
            progress,
            cancellationToken,
            OwnerWindowHandle,
            SimulateShellRedirectFailure
        );
        ReportProgress(() => "");

        return result;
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
}
