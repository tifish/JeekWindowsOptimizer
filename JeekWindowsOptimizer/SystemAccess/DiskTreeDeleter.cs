using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

internal sealed record DiskTreeDeleteResult(
    bool Succeeded,
    string Path,
    long FreedBytes,
    long TargetFreedBytes,
    int LeftoverCount,
    string? Error,
    bool Cancelled = false
);

/// <summary>
///     Permanent (non-Recycle-Bin) file and directory deletion engine for the C: disk space tree.
///     Enforces <see cref="DiskPathGuard" /> Tier 0 blocks, reuses <see cref="FastFileOperations" />
///     (handling read-only attributes and never following reparse points), and explicitly distinguishes
///     <see cref="JunctionDeleteMode.LinkOnly" /> vs <see cref="JunctionDeleteMode.LinkAndTarget" />
///     for relocated junctions.
/// </summary>
internal static class DiskTreeDeleter
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(DiskTreeDeleter));

    public static Task<DiskTreeDeleteResult> DeleteAsync(
        string path,
        JunctionDeleteMode junctionMode = JunctionDeleteMode.Unspecified,
        CancellationToken cancellationToken = default,
        IRelocationRecordStore? recordStore = null,
        DiskPathGuardContext? guardContext = null
    ) => Task.Run(
        () => Delete(path, junctionMode, cancellationToken, recordStore, guardContext),
        CancellationToken.None
    );

    public static DiskTreeDeleteResult Delete(
        string rawPath,
        JunctionDeleteMode junctionMode = JunctionDeleteMode.Unspecified,
        CancellationToken cancellationToken = default,
        IRelocationRecordStore? recordStore = null,
        DiskPathGuardContext? guardContext = null
    )
    {
        var store = recordStore ?? AppSettingsRelocationRecordStore.Instance;

        var preGuard = DiskPathGuard.Evaluate(rawPath, DiskPathAction.Delete, includeRuntimeChecks: false, guardContext);
        if (preGuard.IsBlocked)
            return Fail(rawPath, $"Blocked by Tier 0 safety guard ({preGuard.ReasonCode}): {string.Join(" ", preGuard.Reasons)}");

        var path = preGuard.NormalizedPath;
        var parent = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(parent) || !FileSystemCleaner.IsPlainDirectoryPath(parent))
            return Fail(path, $"Parent directory is invalid or contains a reparse point: {parent}");

        var isDir = Directory.Exists(path);
        var isFile = !isDir && File.Exists(path);
        if (!isDir && !isFile)
            return Fail(path, $"Path does not exist: {path}");

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            PauseGate.Current?.WaitIfPaused(cancellationToken);

            // 1. Single file or file symlink deletion.
            if (isFile)
            {
                var extPath = FastFileOperations.ToExtendedPath(path);
                long fileLen = 0;
                uint attrs = 0;
                try
                {
                    var fi = new FileInfo(path);
                    attrs = (uint)fi.Attributes;
                    if ((fi.Attributes & FileAttributes.ReparsePoint) == 0)
                        fileLen = fi.Length;
                }
                catch
                {
                    // Proceed with deletion attempt.
                }

                if (!FastFileOperations.TryDeleteFileFast(extPath, attrs, out var win32Err))
                    return Fail(path, $"Unable to permanently delete file (Win32 error {win32Err}): {path}");

                CleanupProgress.ReportBytesDelta(fileLen, fileLen, 1);
                return new DiskTreeDeleteResult(true, path, fileLen, 0, 0, null);
            }

            // 2. Directory junction or directory symlink deletion.
            if (FileSystemCleaner.IsReparsePoint(path))
            {
                if (DirectoryJunction.TryGetReparsePointInfo(path, out var repInfo) && repInfo.IsVolumeMountPoint)
                    return Fail(path, $"Volume mount point cannot be deleted: {path} ({repInfo.SubstituteName})");

                if (DirectoryJunction.Exists(path))
                {
                    if (junctionMode == JunctionDeleteMode.Unspecified)
                        return Fail(path, "Deleting a directory junction requires specifying LinkOnly or LinkAndTarget.");

                    var target = DirectoryJunction.TryGetTarget(path);
                    if (junctionMode == JunctionDeleteMode.LinkAndTarget && !string.IsNullOrWhiteSpace(target))
                    {
                        var targetGuard = DiskPathGuard.Evaluate(target, DiskPathAction.Delete, includeRuntimeChecks: false, guardContext);
                        if (targetGuard.IsBlocked)
                            return Fail(path, $"Junction target is blocked by Tier 0 safety guard ({targetGuard.ReasonCode}): {target}");
                    }

                    // Always remove ONLY the junction reparse point first (never follows into target).
                    DirectoryJunction.Delete(path);
                    store.Remove(path);

                    long targetFreed = 0;
                    var leftovers = 0;
                    if (junctionMode == JunctionDeleteMode.LinkAndTarget && !string.IsNullOrWhiteSpace(target) && Directory.Exists(target))
                    {
                        if (!FileSystemCleaner.IsPlainDirectoryPath(target))
                            return new DiskTreeDeleteResult(false, path, 0, 0, 1, $"Junction link removed, but target is a reparse point and was not recursively deleted: {target}");

                        targetFreed = FastFileOperations.DeleteDirectoryContentsParallel(target, removeLinks: true, cancellationToken);
                        if (!FastFileOperations.TryDeleteEmptyDirectoryFast(FastFileOperations.ToExtendedPath(target), 0, out var targetDirErr)
                            && Directory.Exists(target))
                        {
                            leftovers++;
                            Log.ZLogWarning($"LinkAndTarget delete of {path} freed {targetFreed} bytes from target {target} but directory remained (Win32 {targetDirErr}).");
                        }
                    }

                    var succeeded = leftovers == 0;
                    var error = succeeded
                        ? null
                        : $"Junction link removed, but {leftovers} leftover item(s) inside target '{target}' were locked or inaccessible and could not be deleted.";
                    Log.ZLogInformation($"Deleted junction {path} (mode={junctionMode}, target={target}, targetFreed={targetFreed}, leftovers={leftovers}, succeeded={succeeded})");
                    return new DiskTreeDeleteResult(succeeded, path, 0, targetFreed, leftovers, error);
                }

                // Non-junction directory reparse point (e.g., directory symlink): unlink only, never follow.
                if (!FastFileOperations.TryDeleteEmptyDirectoryFast(FastFileOperations.ToExtendedPath(path), 0, out var linkErr))
                    return Fail(path, $"Unable to remove directory link (Win32 error {linkErr}): {path}");
                return new DiskTreeDeleteResult(true, path, 0, 0, 0, null);
            }

            // 3. Normal plain directory permanent deletion.
            //    removeLinks: true unlinks internal symlinks/junctions themselves without ever following into their targets.
            var freed = FastFileOperations.DeleteDirectoryContentsParallel(path, removeLinks: true, cancellationToken);
            var remaining = 0;
            if (!FastFileOperations.TryDeleteEmptyDirectoryFast(FastFileOperations.ToExtendedPath(path), 0, out var dirErr)
                && Directory.Exists(path))
            {
                remaining++;
                Log.ZLogWarning($"Permanent delete of {path} freed {freed} bytes but root directory remained (Win32 {dirErr}).");
            }

            return new DiskTreeDeleteResult(
                Succeeded: remaining == 0,
                Path: path,
                FreedBytes: freed,
                TargetFreedBytes: 0,
                LeftoverCount: remaining,
                Error: remaining == 0 ? null : $"Some files inside {path} were locked or inaccessible and could not be deleted."
            );
        }
        catch (OperationCanceledException)
        {
            return new DiskTreeDeleteResult(false, path, 0, 0, 0, "Deletion cancelled.", Cancelled: true);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Permanent delete failed for {path}");
            return Fail(path, ex.Message);
        }
    }

    private static DiskTreeDeleteResult Fail(string path, string error) =>
        new(false, path, 0, 0, 0, error);
}
