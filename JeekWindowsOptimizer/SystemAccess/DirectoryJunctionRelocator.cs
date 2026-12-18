using System.Collections.Concurrent;
using System.Security.AccessControl;
using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

public enum JunctionDeleteMode
{
    Unspecified = 0,
    LinkOnly = 1,
    LinkAndTarget = 2,
}

internal readonly record struct DirectoryRelocationProgress(
    string Phase,
    long CopiedBytes,
    long TotalBytes,
    double? Percent
);

internal sealed record DirectoryRelocationResult(
    bool Succeeded,
    string SourceAnchor,
    string? TargetPath,
    long TransferredBytes,
    int LeftoverCount,
    string? Error,
    bool Cancelled = false
);

internal sealed record DiskTreeOperationPlan(
    string SourcePath,
    DiskPathAction Action,
    bool CanProceed,
    DiskPathGuardResult Guard,
    RelocationRouteInfo Route,
    string? ResolvedTargetPath,
    long RequiredBytes,
    long AvailableBytes,
    bool IsSourceJunction,
    string? CurrentJunctionTarget,
    IReadOnlyList<string> ValidationErrors
);

internal sealed class DirectoryRelocationOptions
{
    public IRelocationRecordStore? RecordStore { get; init; }
    public DiskPathGuardContext? GuardContext { get; init; }
    public RelocationPathMapperContext? MapperContext { get; init; }
    public bool DetectCurrentProcessLocks { get; init; }
    public bool SkipPreLockCheck { get; init; }
    internal Action? BeforeSwitch { get; init; }
    internal Action? AfterAnchorMoved { get; init; }
}

/// <summary>
///     Crash-safe arbitrary directory relocation engine using NTFS directory junctions.
///     Implements:
///     - Phase 0: Guard / NTFS / containment / empty-target / space / nested-junction / lock pre-checks
///     - Phase 1: Atomic <c>.jeek-claim-*</c> destination claim, source DACL with <c>SetAccessRuleProtection(true, true)</c>,
///       fidelity parallel copy via <see cref="FastFileOperations" /> (timestamps, attributes, explicit non-inherited DACLs,
///       valid internal relative symlinks with escaping link rejection)
///     - Phase 2: Pre-built <c>.jeek-link-*</c> + atomic <c>.jeek-backup</c> swap
///     - Phase 3: Zero-damage full rollback before switch; post-switch parallel cleanup and persistence to <see cref="MachineSettings" />.
///     Supports initial relocate (C -&gt; D), restore back to C, and cross-drive retarget (D -&gt; E).
/// </summary>
internal static class DirectoryJunctionRelocator
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(DirectoryJunctionRelocator));

    private const FileAttributes PreserveDirAttributes =
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;
    private const uint FileAttributeRecallOnOpen = 0x00040000;
    private const uint FileAttributeRecallOnDataAccess = 0x00400000;

    private sealed record InternalSymlink(string TargetLinkExt, string RelativeTarget, bool IsDirectory);

    /// <summary>
    ///     Read-only dry-run planner for relocate, restore, and delete operations.
    ///     Never modifies the filesystem.
    /// </summary>
    public static DiskTreeOperationPlan Plan(
        string sourcePath,
        DiskPathAction action,
        string? targetDrive = null,
        JunctionDeleteMode deleteMode = JunctionDeleteMode.Unspecified,
        bool checkLocks = true,
        DiskTreeIndexService? treeIndex = null,
        DiskPathGuardContext? guardContext = null,
        RelocationPathMapperContext? mapperContext = null
    )
    {
        var effectiveAction = action;
        var isJunction = false;
        string? currentJunctionTarget = null;
        string normalizedSource = sourcePath;

        if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            try
            {
                var candidate = DirectoryJunction.NormalizeDisplayPath(sourcePath);
                if (DirectoryJunction.IsStandardLocalDrivePath(candidate))
                {
                    normalizedSource = candidate;
                    currentJunctionTarget = DirectoryJunction.TryGetTarget(normalizedSource);
                    isJunction = !string.IsNullOrWhiteSpace(currentJunctionTarget);
                    if (action == DiskPathAction.Delete && isJunction)
                    {
                        effectiveAction = deleteMode switch
                        {
                            JunctionDeleteMode.LinkOnly => DiskPathAction.DeleteLinkOnly,
                            JunctionDeleteMode.LinkAndTarget => DiskPathAction.DeleteLinkAndTarget,
                            _ => DiskPathAction.Delete,
                        };
                    }
                }
            }
            catch
            {
                // Guard will report InvalidPath.
            }
        }

        var guard = DiskPathGuard.Evaluate(sourcePath, effectiveAction, includeRuntimeChecks: checkLocks, guardContext);
        var planTargetDrive = action == DiskPathAction.Restore && string.IsNullOrWhiteSpace(targetDrive)
            ? (mapperContext?.SystemDriveRoot ?? DiskSpaceItemManager.SystemDriveRoot)
            : targetDrive;
        var route = guard.ReasonCode is "InvalidPath" or "UnsupportedPath"
            ? new RelocationRouteInfo(guard.NormalizedPath, null, RelocationRouteKind.DirectoryJunction, null, null, true, false, false, null)
            : RelocationPathMapper.Resolve(guard.NormalizedPath, planTargetDrive, mapperContext);

        var errors = new List<string>();
        if (guard.IsBlocked)
            errors.Add($"Blocked (Tier 0 - {guard.ReasonCode}): {string.Join(" ", guard.Reasons)}");

        string? resolvedTarget = null;
        long requiredBytes = 0;
        long availableBytes = 0;

        if (!guard.IsBlocked)
        {
            var existsDir = Directory.Exists(normalizedSource);
            var existsFile = File.Exists(normalizedSource);
            var isRedirectedUserFolderRestore = action == DiskPathAction.Restore
                && route.Route == RelocationRouteKind.UserFolderShellRedirect
                && route.IsAlreadyRelocated;
            if (!existsDir && !existsFile
                && !(isRedirectedUserFolderRestore
                    && !string.IsNullOrWhiteSpace(route.CurrentRelocatedTarget)
                    && Directory.Exists(route.CurrentRelocatedTarget)))
                errors.Add($"Source path does not exist: {normalizedSource}");

            if (action == DiskPathAction.Relocate)
            {
                if (!existsDir)
                    errors.Add("Only directories can be relocated.");
                else if (!isJunction && FileSystemCleaner.IsReparsePoint(normalizedSource))
                    errors.Add($"Source directory is a reparse point and cannot be relocated: {normalizedSource}");

                ValidateSourceAnchorDriveForJunction(normalizedSource, errors);

                if (route.Route == RelocationRouteKind.DedicatedWsl)
                    errors.Add($"WSL distribution '{route.DedicatedKind}' must use the dedicated WSL migrator (Junction fallback is disabled).");

                if (string.IsNullOrWhiteSpace(route.MappedTargetPath))
                {
                    errors.Add("A valid target drive is required for relocation.");
                }
                else
                {
                    resolvedTarget = route.MappedTargetPath;
                    var targetGuard = DiskPathGuard.Evaluate(resolvedTarget, DiskPathAction.Relocate, includeRuntimeChecks: false, guardContext);
                    if (targetGuard.IsBlocked)
                        errors.Add($"Target path is protected (Tier 0 - {targetGuard.ReasonCode}).");

                    var actualSource = isJunction ? currentJunctionTarget! : normalizedSource;
                    ValidateDriveAndContainment(actualSource, resolvedTarget, errors, out availableBytes);

                    if (File.Exists(resolvedTarget))
                        errors.Add($"Target path already exists as a file: {resolvedTarget}");
                    else if (Directory.Exists(resolvedTarget))
                    {
                        if (FileSystemCleaner.IsReparsePoint(resolvedTarget))
                            errors.Add($"Target path is an existing reparse point: {resolvedTarget}");
                        else if (HasAnyEntry(resolvedTarget))
                            errors.Add($"Target directory already exists and is not empty: {resolvedTarget}");
                    }

                    requiredBytes = EstimateDirectoryBytes(actualSource, treeIndex);
                    if (availableBytes > 0 && requiredBytes > availableBytes)
                        errors.Add($"Insufficient space on target drive: required {ByteSize.Format(requiredBytes)}, available {ByteSize.Format(availableBytes)}.");
                }
            }
            else if (action == DiskPathAction.Restore)
            {
                if (!isJunction)
                {
                    if (route.Route != RelocationRouteKind.UserFolderShellRedirect || !route.IsAlreadyRelocated)
                    {
                        errors.Add("Source path is not a relocated junction.");
                    }
                    else
                    {
                        resolvedTarget = route.MappedTargetPath;
                        var actualUserFolderSource = !string.IsNullOrWhiteSpace(route.CurrentRelocatedTarget)
                            && Directory.Exists(route.CurrentRelocatedTarget)
                            ? route.CurrentRelocatedTarget
                            : normalizedSource;
                        if (!Directory.Exists(actualUserFolderSource))
                        {
                            errors.Add($"Relocated user folder directory does not exist: {actualUserFolderSource}");
                        }
                        else if (!string.IsNullOrWhiteSpace(resolvedTarget))
                        {
                            ValidateDriveAndContainment(actualUserFolderSource, resolvedTarget, errors, out availableBytes);
                            requiredBytes = EstimateDirectoryBytes(actualUserFolderSource, treeIndex: null);
                            if (availableBytes > 0 && requiredBytes > availableBytes)
                                errors.Add($"Insufficient space on restore drive: required {ByteSize.Format(requiredBytes)}, available {ByteSize.Format(availableBytes)}.");
                        }
                    }
                }
                else
                {
                    resolvedTarget = normalizedSource;
                    if (!Directory.Exists(currentJunctionTarget!))
                        errors.Add($"Relocated target directory does not exist: {currentJunctionTarget}");
                    else
                    {
                        ValidateDriveAndContainment(currentJunctionTarget!, normalizedSource, errors, out availableBytes);
                        requiredBytes = EstimateDirectoryBytes(currentJunctionTarget!, treeIndex: null);
                        if (availableBytes > 0 && requiredBytes > availableBytes)
                            errors.Add($"Insufficient space on restore drive: required {ByteSize.Format(requiredBytes)}, available {ByteSize.Format(availableBytes)}.");
                    }
                }
            }
            else if (action is DiskPathAction.Delete or DiskPathAction.DeleteLinkOnly or DiskPathAction.DeleteLinkAndTarget)
            {
                if (existsDir && FileSystemCleaner.IsReparsePoint(normalizedSource)
                    && DirectoryJunction.TryGetReparsePointInfo(normalizedSource, out var delRepInfo)
                    && delRepInfo.IsVolumeMountPoint)
                {
                    errors.Add($"Volume mount point cannot be deleted: {normalizedSource} ({delRepInfo.SubstituteName})");
                }

                if (isJunction && deleteMode == JunctionDeleteMode.Unspecified && action == DiskPathAction.Delete)
                    errors.Add("Deleting a junction requires explicitly specifying LinkOnly or LinkAndTarget.");

                if (isJunction && (deleteMode == JunctionDeleteMode.LinkAndTarget || action == DiskPathAction.DeleteLinkAndTarget))
                {
                    resolvedTarget = currentJunctionTarget;
                    if (!string.IsNullOrWhiteSpace(currentJunctionTarget))
                    {
                        var tgtGuard = DiskPathGuard.Evaluate(currentJunctionTarget, DiskPathAction.Delete, includeRuntimeChecks: false, guardContext);
                        if (tgtGuard.IsBlocked)
                            errors.Add($"Junction target is protected (Tier 0 - {tgtGuard.ReasonCode}) and cannot be deleted.");
                        else if (Directory.Exists(currentJunctionTarget))
                            requiredBytes = EstimateDirectoryBytes(currentJunctionTarget, treeIndex: null);
                    }
                }
                else if (existsDir && !isJunction)
                {
                    requiredBytes = EstimateDirectoryBytes(normalizedSource, treeIndex);
                }
                else if (existsFile)
                {
                    try { requiredBytes = new FileInfo(normalizedSource).Length; }
                    catch { requiredBytes = 0; }
                }
            }

            var backupPath = normalizedSource + ".jeek-backup";
            if (action is DiskPathAction.Relocate or DiskPathAction.Restore
                && (Directory.Exists(backupPath) || File.Exists(backupPath)))
                errors.Add($"Pending backup directory exists from an earlier interrupted operation: {backupPath}");
        }

        return new DiskTreeOperationPlan(
            guard.NormalizedPath,
            effectiveAction,
            CanProceed: !guard.IsBlocked && errors.Count == 0,
            guard,
            route,
            resolvedTarget,
            requiredBytes,
            availableBytes,
            isJunction,
            currentJunctionTarget,
            errors
        );
    }

    public static Task<DirectoryRelocationResult> RelocateAsync(
        string sourceAnchor,
        string targetPath,
        IProgress<DirectoryRelocationProgress>? progress = null,
        CancellationToken cancellationToken = default,
        DirectoryRelocationOptions? options = null
    ) => Task.Run(
        () => ExecuteMove(
            MoveMode.Relocate,
            sourceAnchor,
            targetPath,
            progress,
            cancellationToken,
            options ?? new DirectoryRelocationOptions()
        ),
        CancellationToken.None
    );

    public static Task<DirectoryRelocationResult> RestoreAsync(
        string sourceAnchor,
        IProgress<DirectoryRelocationProgress>? progress = null,
        CancellationToken cancellationToken = default,
        DirectoryRelocationOptions? options = null
    ) => Task.Run(
        () => ExecuteMove(
            MoveMode.Restore,
            sourceAnchor,
            rawTargetPath: sourceAnchor,
            progress,
            cancellationToken,
            options ?? new DirectoryRelocationOptions()
        ),
        CancellationToken.None
    );

    public static Task<DirectoryRelocationResult> RetargetAsync(
        string sourceAnchor,
        string newTargetPath,
        IProgress<DirectoryRelocationProgress>? progress = null,
        CancellationToken cancellationToken = default,
        DirectoryRelocationOptions? options = null
    ) => Task.Run(
        () => ExecuteMove(
            MoveMode.Retarget,
            sourceAnchor,
            newTargetPath,
            progress,
            cancellationToken,
            options ?? new DirectoryRelocationOptions()
        ),
        CancellationToken.None
    );

    private enum MoveMode
    {
        Relocate,
        Restore,
        Retarget,
    }

    private static DirectoryRelocationResult ExecuteMove(
        MoveMode mode,
        string rawSourceAnchor,
        string rawTargetPath,
        IProgress<DirectoryRelocationProgress>? progress,
        CancellationToken ct,
        DirectoryRelocationOptions options
    )
    {
        var store = options.RecordStore ?? AppSettingsRelocationRecordStore.Instance;
        var guardAction = mode == MoveMode.Restore ? DiskPathAction.Restore : DiskPathAction.Relocate;

        // ---------------- Phase 0: Pre-checks ----------------
        var sourceGuard = DiskPathGuard.Evaluate(rawSourceAnchor, guardAction, includeRuntimeChecks: false, options.GuardContext);
        if (sourceGuard.IsBlocked)
            return Fail(rawSourceAnchor, rawTargetPath, $"Blocked by Tier 0 safety guard ({sourceGuard.ReasonCode}): {string.Join(" ", sourceGuard.Reasons)}");

        var sourceAnchor = sourceGuard.NormalizedPath;
        var backupPath = sourceAnchor + ".jeek-backup";
        if (Directory.Exists(backupPath) || File.Exists(backupPath))
            return Fail(sourceAnchor, rawTargetPath, $"Recovery required: backup path already exists at {backupPath}");

        var sourceParent = Path.GetDirectoryName(sourceAnchor);
        if (string.IsNullOrEmpty(sourceParent) || !FileSystemCleaner.IsPlainDirectoryPath(sourceParent))
            return Fail(sourceAnchor, rawTargetPath, $"Source parent directory contains a reparse point or is invalid: {sourceParent}");

        var anchorIsJunction = DirectoryJunction.Exists(sourceAnchor);
        string actualSource;
        string finalTarget;
        string copyDest;

        if (mode == MoveMode.Relocate)
        {
            if (anchorIsJunction)
                return Fail(sourceAnchor, rawTargetPath, $"Source is already a directory junction; use retarget or restore instead: {sourceAnchor}");
            if (!Directory.Exists(sourceAnchor) || !FileSystemCleaner.IsPlainDirectoryPath(sourceAnchor))
                return Fail(sourceAnchor, rawTargetPath, $"Source directory does not exist or is a reparse point: {sourceAnchor}");

            var targetGuard = DiskPathGuard.Evaluate(rawTargetPath, DiskPathAction.Relocate, includeRuntimeChecks: false, options.GuardContext);
            if (targetGuard.IsBlocked)
                return Fail(sourceAnchor, rawTargetPath, $"Target path is blocked by Tier 0 safety guard ({targetGuard.ReasonCode}).");

            actualSource = sourceAnchor;
            finalTarget = targetGuard.NormalizedPath;
            copyDest = finalTarget;
        }
        else if (mode == MoveMode.Restore)
        {
            if (!anchorIsJunction)
                return Fail(sourceAnchor, sourceAnchor, $"Source path is not a directory junction: {sourceAnchor}");

            var resolved = DirectoryJunction.TryGetTarget(sourceAnchor);
            if (string.IsNullOrWhiteSpace(resolved) || !Directory.Exists(resolved) || !FileSystemCleaner.IsPlainDirectoryPath(resolved))
                return Fail(sourceAnchor, sourceAnchor, $"Junction target directory is missing or invalid: {resolved}");

            actualSource = resolved;
            finalTarget = sourceAnchor;
            copyDest = sourceAnchor + ".jeek-restore-" + Guid.NewGuid().ToString("N");
        }
        else // Retarget (D -> E)
        {
            if (!anchorIsJunction)
                return Fail(sourceAnchor, rawTargetPath, $"Source anchor is not a directory junction: {sourceAnchor}");

            var resolved = DirectoryJunction.TryGetTarget(sourceAnchor);
            if (string.IsNullOrWhiteSpace(resolved) || !Directory.Exists(resolved) || !FileSystemCleaner.IsPlainDirectoryPath(resolved))
                return Fail(sourceAnchor, rawTargetPath, $"Current junction target is missing or invalid: {resolved}");

            var targetGuard = DiskPathGuard.Evaluate(rawTargetPath, DiskPathAction.Relocate, includeRuntimeChecks: false, options.GuardContext);
            if (targetGuard.IsBlocked)
                return Fail(sourceAnchor, rawTargetPath, $"Target path is blocked by Tier 0 safety guard ({targetGuard.ReasonCode}).");

            actualSource = resolved;
            finalTarget = targetGuard.NormalizedPath;
            copyDest = finalTarget;
        }

        // Defense-in-depth: never allow raw junction relocate/retarget/restore on any WSL distribution
        // path (or its ancestors/descendants), even when ExecuteMove is invoked directly without Plan().
        var wslMatch = FindMatchingWslDistribution(sourceAnchor, actualSource, finalTarget, options.MapperContext);
        if (wslMatch is not null)
            return Fail(
                sourceAnchor,
                finalTarget,
                $"WSL distribution '{wslMatch.Name}' cannot be relocated via NTFS junction (use the dedicated WSL migrator instead)."
            );

        // Validate drive readiness/NTFS and path non-containment.
        var preErrors = new List<string>();
        ValidateDriveAndContainment(actualSource, copyDest, preErrors, out var availableBytes);
        if (mode != MoveMode.Restore)
        {
            ValidateSourceAnchorDriveForJunction(sourceAnchor, preErrors);
            ValidateNotContained(sourceAnchor, finalTarget, preErrors);
        }
        if (preErrors.Count > 0)
            return Fail(sourceAnchor, finalTarget, string.Join(" ", preErrors));

        // Verify destination does not exist (or is an empty plain directory for Relocate/Retarget).
        var copyDestParent = Path.GetDirectoryName(copyDest);
        if (string.IsNullOrEmpty(copyDestParent))
            return Fail(sourceAnchor, finalTarget, $"Invalid target path: {copyDest}");
        if (File.Exists(copyDest))
            return Fail(sourceAnchor, finalTarget, $"Target path already exists as a file: {copyDest}");
        if (Directory.Exists(copyDest))
        {
            if (FileSystemCleaner.IsReparsePoint(copyDest))
                return Fail(sourceAnchor, finalTarget, $"Target path is an existing reparse point: {copyDest}");
            if (HasAnyEntry(copyDest))
                return Fail(sourceAnchor, finalTarget, $"Target directory already exists and is not empty: {copyDest}");
        }

        // Pre-check locking processes (Restart Manager + process image path).
        if (!options.SkipPreLockCheck)
        {
            var locks = FileLockDetector.DetectLockingProcesses(actualSource, options.DetectCurrentProcessLocks, ct);
            if (locks.Count > 0)
            {
                var summary = string.Join(", ", locks.Take(5).Select(l => $"{l.ProcessName} (PID {l.ProcessId})"));
                return Fail(sourceAnchor, finalTarget, $"Source directory is in use by running process(es): {summary}. Close them and try again.");
            }
        }

        // Collect source tree and validate internal reparse points before claiming destination.
        FastFileOperations.CollectedTree tree;
        var internalSymlinks = new List<InternalSymlink>();
        DirectorySecurity? sourceRootSecurity = null;
        FileAttributes sourceRootAttrs;
        DateTime sourceRootCreatedUtc;
        DateTime sourceRootWrittenUtc;

        try
        {
            ct.ThrowIfCancellationRequested();
            PauseGate.Current?.WaitIfPaused(ct);

            progress?.Report(new DirectoryRelocationProgress("Scanning", 0, 0, null));
            var srcDirInfo = new DirectoryInfo(FastFileOperations.ToExtendedPath(actualSource));
            sourceRootAttrs = srcDirInfo.Attributes;
            if (((uint)sourceRootAttrs & (FileAttributeRecallOnDataAccess | FileAttributeRecallOnOpen)) != 0)
                return Fail(sourceAnchor, finalTarget, $"Source directory is a cloud placeholder and cannot be safely relocated: {actualSource}");
            sourceRootCreatedUtc = srcDirInfo.CreationTimeUtc;
            sourceRootWrittenUtc = srcDirInfo.LastWriteTimeUtc;
            try
            {
                sourceRootSecurity = srcDirInfo.GetAccessControl(AccessControlSections.Access);
                // Protect the destination root against overly permissive data-drive inherited ACLs.
                sourceRootSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Could not read source root DACL for {actualSource}; continuing with default ACL.");
            }

            tree = FastFileOperations.CollectTreeParallel(actualSource, copyDest, ct);

            // Validate every reparse point / cloud placeholder inside source:
            // only valid internal non-rooted relative symlinks are allowed; EVERYTHING else is rejected.
            foreach (var link in tree.Links)
            {
                ct.ThrowIfCancellationRequested();
                var linkSrcPath = FastFileOperations.StripExtendedPrefix(link.SourceExt);

                var preCheckError = ValidateNonSymlinkAttributes(linkSrcPath, link.Attributes, link.ReparseTag);
                if (preCheckError is not null)
                    return Fail(sourceAnchor, finalTarget, preCheckError);

                if (!DirectoryJunction.TryGetReparsePointInfo(link.SourceExt, out var repInfo))
                    return Fail(sourceAnchor, finalTarget, $"Unsupported or unreadable reparse point (tag 0x{link.ReparseTag:X8}) inside source: {linkSrcPath}");

                var tagError = ValidateReparsePointForRelocation(linkSrcPath, repInfo, actualSource, out var validatedRelTarget);
                if (tagError is not null)
                    return Fail(sourceAnchor, finalTarget, tagError);

                internalSymlinks.Add(new InternalSymlink(link.TargetExt, validatedRelTarget!, link.IsDirectory));
            }

            // Re-check disk free space against exact collected total bytes.
            if (tree.TotalBytes > 0)
            {
                var targetDriveInfo = new DriveInfo(Path.GetPathRoot(copyDest)!);
                if (targetDriveInfo.AvailableFreeSpace < tree.TotalBytes)
                    return Fail(
                        sourceAnchor,
                        finalTarget,
                        $"Insufficient free space on {targetDriveInfo.Name}: need {ByteSize.Format(tree.TotalBytes)}, available {ByteSize.Format(targetDriveInfo.AvailableFreeSpace)}."
                    );
            }
        }
        catch (OperationCanceledException)
        {
            return new DirectoryRelocationResult(false, sourceAnchor, finalTarget, 0, 0, "Relocation cancelled.", Cancelled: true);
        }
        catch (Exception ex)
        {
            return Fail(sourceAnchor, finalTarget, $"Pre-check failed: {ex.Message}");
        }

        // ---------------- Phase 1: Atomic Claim + DACL + Fidelity Parallel Copy ----------------
        var createdFiles = new ConcurrentBag<string>();
        var createdDirs = new ConcurrentBag<(string ExtendedPath, int Depth)>();
        var createdLinks = new ConcurrentBag<(string ExtendedPath, bool IsDirectory)>();
        var preparedLink = sourceAnchor + ".jeek-link-" + Guid.NewGuid().ToString("N");

        var claimedDestination = false;
        var movedAnchor = false;
        var switched = false;
        long copiedBytes = 0;

        try
        {
            ct.ThrowIfCancellationRequested();
            PauseGate.Current?.WaitIfPaused(ct);

            var copyDestExt = FastFileOperations.ToExtendedPath(copyDest);
            var copyDestParentExt = FastFileOperations.ToExtendedPath(copyDestParent);
            Directory.CreateDirectory(copyDestParentExt);

            // If an empty plain directory already existed at copyDest, atomically remove it before claiming.
            if (Directory.Exists(copyDestExt))
            {
                if (!FastFileOperations.TryDeleteEmptyDirectoryFast(copyDestExt, 0, out var rmErr))
                    throw new IOException($"Target directory is not empty or cannot be claimed (Win32 {rmErr}): {copyDest}");
            }

            var claimPath = copyDest + ".jeek-claim-" + Guid.NewGuid().ToString("N");
            var claimPathExt = FastFileOperations.ToExtendedPath(claimPath);
            Directory.CreateDirectory(claimPathExt);
            try
            {
                try
                {
                    Directory.Move(claimPathExt, copyDestExt);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new IOException(
                        FileLockDetector.AppendFileLockAttribution(ex.Message, [copyDest, claimPath], ex, options.DetectCurrentProcessLocks),
                        ex
                    ) { HResult = ex.HResult };
                }
                claimedDestination = true;
            }
            finally
            {
                if (Directory.Exists(claimPathExt))
                    FastFileOperations.TryDeleteEmptyDirectoryFast(claimPathExt, 0, out _);
            }

            if (sourceRootSecurity is not null)
            {
                try
                {
                    new DirectoryInfo(copyDestExt).SetAccessControl(sourceRootSecurity);
                }
                catch (Exception ex)
                {
                    Log.ZLogWarning(ex, $"Could not apply protected DACL to {copyDest}.");
                }
            }

            FastFileOperations.CreateTargetDirectoriesByDepth(tree.Directories, copyDest, createdDirs, ct);

            // Preserve explicit non-inherited directory DACLs before copying files into them.
            foreach (var dir in tree.Directories)
            {
                ct.ThrowIfCancellationRequested();
                CopyExplicitDirectoryDaclIfPresent(dir.SourceExt, dir.TargetExt);
            }

            progress?.Report(new DirectoryRelocationProgress("Copying", 0, tree.TotalBytes, tree.TotalBytes > 0 ? 0 : 85));

            FastFileOperations.CopyFilesParallel(
                tree.Files,
                actualSource,
                copyDest,
                preserveAllAttributes: true,
                skipIfIdenticalTarget: false,
                verifyExactLength: true,
                verificationFailedMessage: "File size changed during relocation copy.",
                wrapCopyError: (src, ex) => new IOException(
                    FileLockDetector.AppendFileLockAttribution(
                        string.Format(Localizer.Get("UserFolderCopyFileFailed"), src, ex.Message),
                        src,
                        ex,
                        includeCurrentProcess: options.DetectCurrentProcessLocks
                    ),
                    ex
                ),
                createdFiles,
                bytes =>
                {
                    Volatile.Write(ref copiedBytes, bytes);
                    double? pct = tree.TotalBytes > 0 ? Math.Clamp(bytes * 85.0 / tree.TotalBytes, 0, 85) : 85;
                    progress?.Report(new DirectoryRelocationProgress("Copying", bytes, tree.TotalBytes, pct));
                },
                ct
            );

            // Preserve explicit non-inherited file DACLs (skipping purely inherited ACLs for speed).
            if (tree.Files.Count > 0)
            {
                var daclWorkers = Math.Min(FastFileOperations.GetDeleteConcurrency(copyDest), tree.Files.Count);
                Parallel.ForEach(
                    tree.Files,
                    new ParallelOptions { MaxDegreeOfParallelism = daclWorkers, CancellationToken = ct },
                    file =>
                    {
                        PauseGate.Current?.WaitIfPaused(ct);
                        CopyExplicitFileDaclIfPresent(file.SourceExt, file.TargetExt, file.Attributes);
                    }
                );
            }

            // Recreate validated internal relative symlinks after real targets exist (preserving \\?\ for >260-char paths).
            foreach (var sym in internalSymlinks)
            {
                ct.ThrowIfCancellationRequested();
                if (sym.IsDirectory)
                {
                    Directory.CreateSymbolicLink(sym.TargetLinkExt, sym.RelativeTarget);
                    createdLinks.Add((sym.TargetLinkExt, true));
                }
                else
                {
                    File.CreateSymbolicLink(sym.TargetLinkExt, sym.RelativeTarget);
                    createdLinks.Add((sym.TargetLinkExt, false));
                }
            }

            // Restore directory timestamps and ReadOnly/Hidden/System attributes bottom-up (preserving \\?\ for >260-char paths).
            foreach (var dir in tree.Directories.OrderByDescending(d => d.Depth))
            {
                ct.ThrowIfCancellationRequested();
                ApplyDirectoryMetadata(dir.SourceExt, dir.TargetExt, (FileAttributes)dir.Attributes);
            }
            ApplyDirectoryMetadataDirect(copyDestExt, sourceRootCreatedUtc, sourceRootWrittenUtc, sourceRootAttrs);

            // ---------------- Phase 2: Pre-build .jeek-link-* and Atomic Swap ----------------
            ct.ThrowIfCancellationRequested();
            PauseGate.Current?.WaitIfPaused(ct);

            progress?.Report(new DirectoryRelocationProgress("Switching", Volatile.Read(ref copiedBytes), tree.TotalBytes, 90));
            options.BeforeSwitch?.Invoke();

            if (mode != MoveMode.Restore)
                DirectoryJunction.Create(preparedLink, copyDest, overwrite: false);

            var sourceAnchorExt = FastFileOperations.ToExtendedPath(sourceAnchor);
            var backupPathExt = FastFileOperations.ToExtendedPath(backupPath);
            var preparedLinkExt = FastFileOperations.ToExtendedPath(preparedLink);

            var anchorAttrPaths = mode == MoveMode.Relocate
                ? new[] { sourceAnchor }
                : new[] { sourceAnchor, actualSource };
            MoveDirectoryWithLockAttribution(
                sourceAnchorExt,
                backupPathExt,
                anchorAttrPaths,
                options.DetectCurrentProcessLocks,
                ct
            );
            movedAnchor = true;
            try
            {
                options.AfterAnchorMoved?.Invoke();
                var incomingExt = mode == MoveMode.Restore ? copyDestExt : preparedLinkExt;
                var incomingPath = mode == MoveMode.Restore ? copyDest : preparedLink;
                MoveDirectoryWithLockAttribution(
                    incomingExt,
                    sourceAnchorExt,
                    [incomingPath, sourceAnchor],
                    options.DetectCurrentProcessLocks,
                    ct
                );
                switched = true;
            }
            catch
            {
                Directory.Move(backupPathExt, sourceAnchorExt);
                movedAnchor = false;
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            if (!switched && !movedAnchor)
                RollBackUncommitted(copyDest, preparedLink, claimedDestination, createdFiles, createdDirs, createdLinks);
            return new DirectoryRelocationResult(false, sourceAnchor, finalTarget, Volatile.Read(ref copiedBytes), 0, "Relocation cancelled.", Cancelled: true);
        }
        catch (Exception ex)
        {
            if (!switched && !movedAnchor)
                RollBackUncommitted(copyDest, preparedLink, claimedDestination, createdFiles, createdDirs, createdLinks);
            Log.ZLogWarning(ex, $"Directory relocation failed before switch: mode={mode} source={sourceAnchor} target={finalTarget}");
            return Fail(sourceAnchor, finalTarget, ex.Message);
        }

        // ---------------- Phase 3: Persist Record + Parallel Cleanup of Obsolete Data ----------------
        try
        {
            if (mode == MoveMode.Restore)
                store.Remove(sourceAnchor);
            else
                store.Upsert(sourceAnchor, finalTarget, tree.TotalBytes);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to persist relocation record for {sourceAnchor} -> {finalTarget}");
        }

        progress?.Report(new DirectoryRelocationProgress("Cleaning", Volatile.Read(ref copiedBytes), tree.TotalBytes, 95));

        var leftovers = 0;
        try
        {
            if (mode == MoveMode.Relocate)
            {
                // backupPath holds the original C: directory contents; remove it in parallel.
                FastFileOperations.DeleteDirectoryContentsParallel(backupPath, removeLinks: true, CancellationToken.None);
                if (!FastFileOperations.TryDeleteEmptyDirectoryFast(FastFileOperations.ToExtendedPath(backupPath), 0, out _))
                    leftovers++;
            }
            else
            {
                // Restore or Retarget: backupPath is the old junction, actualSource is the old target dir.
                if (DirectoryJunction.Exists(backupPath))
                    DirectoryJunction.Delete(backupPath);
                if (Directory.Exists(actualSource))
                {
                    FastFileOperations.DeleteDirectoryContentsParallel(actualSource, removeLinks: true, CancellationToken.None);
                    if (!FastFileOperations.TryDeleteEmptyDirectoryFast(FastFileOperations.ToExtendedPath(actualSource), 0, out _))
                        leftovers++;
                }
            }
        }
        catch (Exception ex)
        {
            leftovers++;
            Log.ZLogWarning(ex, $"Post-switch cleanup left remnants for {sourceAnchor} (mode={mode}); relocation itself succeeded.");
        }

        progress?.Report(new DirectoryRelocationProgress("Done", tree.TotalBytes, tree.TotalBytes, 100));
        Log.ZLogInformation($"Directory relocation succeeded: mode={mode} source={sourceAnchor} target={finalTarget} bytes={tree.TotalBytes} leftovers={leftovers}");

        return new DirectoryRelocationResult(
            Succeeded: true,
            SourceAnchor: sourceAnchor,
            TargetPath: finalTarget,
            TransferredBytes: tree.TotalBytes,
            LeftoverCount: leftovers,
            Error: null
        );
    }

    private static void MoveDirectoryWithLockAttribution(
        string sourceExt,
        string destExt,
        IReadOnlyList<string> attributionPaths,
        bool detectCurrentProcessLocks,
        CancellationToken ct
    )
    {
        ReadOnlySpan<int> retryDelaysMs = [150, 300];
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(sourceExt, destExt);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < retryDelaysMs.Length
                    && !ct.IsCancellationRequested
                    && FileLockDetector.IsLikelyLockException(ex))
                {
                    if (ct.WaitHandle.WaitOne(retryDelaysMs[attempt]))
                        ct.ThrowIfCancellationRequested();
                    continue;
                }

                throw new IOException(
                    FileLockDetector.AppendFileLockAttribution(ex.Message, attributionPaths, ex, detectCurrentProcessLocks),
                    ex
                ) { HResult = ex.HResult };
            }
        }
    }

    private static void RollBackUncommitted(
        string copyDest,
        string preparedLink,
        bool claimedDestination,
        ConcurrentBag<string> createdFiles,
        ConcurrentBag<(string ExtendedPath, int Depth)> createdDirs,
        ConcurrentBag<(string ExtendedPath, bool IsDirectory)> createdLinks
    )
    {
        try
        {
            if (DirectoryJunction.Exists(preparedLink))
                DirectoryJunction.Delete(preparedLink);
        }
        catch
        {
            // Best effort.
        }

        if (!claimedDestination)
            return;

        try
        {
            FastFileOperations.RollBackCreatedParallel(copyDest, createdFiles, createdDirs, createdLinks);
            if (Directory.Exists(copyDest))
            {
                FastFileOperations.DeleteDirectoryContentsParallel(copyDest, removeLinks: true, CancellationToken.None);
                FastFileOperations.TryDeleteEmptyDirectoryFast(FastFileOperations.ToExtendedPath(copyDest), 0, out _);
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Rollback cleanup had leftovers at {copyDest}");
        }
    }

    private static void CopyExplicitDirectoryDaclIfPresent(string sourcePath, string targetPath)
    {
        try
        {
            var srcSec = new DirectoryInfo(sourcePath).GetAccessControl(AccessControlSections.Access);
            if (!HasExplicitOrProtectedDacl(srcSec))
                return;
            var dstSec = new DirectorySecurity();
            dstSec.SetAccessRuleProtection(srcSec.AreAccessRulesProtected, preserveInheritance: false);
            foreach (FileSystemAccessRule rule in srcSec.GetAccessRules(
                includeExplicit: true,
                includeInherited: false,
                typeof(System.Security.Principal.SecurityIdentifier)))
            {
                dstSec.AddAccessRule(rule);
            }
            new DirectoryInfo(targetPath).SetAccessControl(dstSec);
        }
        catch
        {
            // Best effort; never abort relocation over an unreadable optional ACL.
        }
    }

    private static void CopyExplicitFileDaclIfPresent(string sourcePath, string targetPath, uint sourceAttrs)
    {
        try
        {
            var srcSec = new FileInfo(sourcePath).GetAccessControl(AccessControlSections.Access);
            if (!HasExplicitOrProtectedDacl(srcSec))
                return;
            var dstSec = new FileSecurity();
            dstSec.SetAccessRuleProtection(srcSec.AreAccessRulesProtected, preserveInheritance: false);
            foreach (FileSystemAccessRule rule in srcSec.GetAccessRules(
                includeExplicit: true,
                includeInherited: false,
                typeof(System.Security.Principal.SecurityIdentifier)))
            {
                dstSec.AddAccessRule(rule);
            }
            new FileInfo(targetPath).SetAccessControl(dstSec);
        }
        catch
        {
            // Best effort.
        }
    }

    private static bool HasExplicitOrProtectedDacl(FileSystemSecurity security)
    {
        if (security.AreAccessRulesProtected)
            return true;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(System.Security.Principal.SecurityIdentifier)))
        {
            if (!rule.IsInherited)
                return true;
        }
        return false;
    }

    private static void ApplyDirectoryMetadata(string sourcePath, string targetPath, FileAttributes sourceAttrs)
    {
        try
        {
            var src = new DirectoryInfo(sourcePath);
            ApplyDirectoryMetadataDirect(targetPath, src.CreationTimeUtc, src.LastWriteTimeUtc, sourceAttrs);
        }
        catch
        {
            // Cosmetic metadata.
        }
    }

    private static void ApplyDirectoryMetadataDirect(
        string targetPath,
        DateTime creationUtc,
        DateTime lastWriteUtc,
        FileAttributes sourceAttrs
    )
    {
        try
        {
            Directory.SetCreationTimeUtc(targetPath, creationUtc);
            Directory.SetLastWriteTimeUtc(targetPath, lastWriteUtc);
            var wanted = sourceAttrs & PreserveDirAttributes;
            if (wanted != 0)
            {
                var current = File.GetAttributes(targetPath);
                var next = (current & ~PreserveDirAttributes) | wanted;
                if (next != current)
                    File.SetAttributes(targetPath, next);
            }
        }
        catch
        {
            // Cosmetic metadata.
        }
    }

    private static void ValidateSourceAnchorDriveForJunction(string sourceAnchor, List<string> errors)
    {
        var sourceRoot = Path.GetPathRoot(sourceAnchor);
        if (string.IsNullOrEmpty(sourceRoot))
            return;

        try
        {
            var drive = new DriveInfo(sourceRoot);
            if (!drive.IsReady)
                errors.Add($"Source drive {drive.Name} is not ready.");
            else if (drive.DriveType != DriveType.Fixed)
                errors.Add($"Source drive {drive.Name} is not a fixed drive ({drive.DriveType}).");
            else if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                errors.Add($"Source drive {drive.Name} must be NTFS (found {drive.DriveFormat}).");
        }
        catch (Exception ex)
        {
            errors.Add($"Cannot inspect source drive {sourceRoot}: {ex.Message}");
        }
    }

    private static void ValidateDriveAndContainment(
        string source,
        string target,
        List<string> errors,
        out long availableBytes
    )
    {
        availableBytes = 0;
        ValidateNotContained(source, target, errors);

        var targetRoot = Path.GetPathRoot(target);
        if (string.IsNullOrEmpty(targetRoot))
        {
            errors.Add($"Target path has no drive root: {target}");
            return;
        }

        try
        {
            var drive = new DriveInfo(targetRoot);
            if (!drive.IsReady)
                errors.Add($"Target drive {drive.Name} is not ready.");
            else if (drive.DriveType != DriveType.Fixed)
                errors.Add($"Target drive {drive.Name} is not a fixed drive ({drive.DriveType}).");
            else if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                errors.Add($"Target drive {drive.Name} must be NTFS (found {drive.DriveFormat}).");
            else
                availableBytes = drive.AvailableFreeSpace;
        }
        catch (Exception ex)
        {
            errors.Add($"Cannot inspect target drive {targetRoot}: {ex.Message}");
        }
    }

    private static void ValidateNotContained(string source, string target, List<string> errors)
    {
        if (DiskPathGuard.PathsEqual(source, target))
            errors.Add("Source and target paths cannot be the same.");
        else if (DiskPathGuard.IsStrictlyUnder(target, source))
            errors.Add("Target directory cannot be inside the source directory.");
        else if (DiskPathGuard.IsStrictlyUnder(source, target))
            errors.Add("Source directory cannot be inside the target directory.");
    }

    private static long EstimateDirectoryBytes(string path, DiskTreeIndexService? treeIndex)
    {
        if (treeIndex is not null && treeIndex.FindNode(path) is { IsReparsePoint: false } node)
            return node.SizeBytes;
        try
        {
            return FileSystemCleaner.GetDirectorySize(path);
        }
        catch
        {
            return 0;
        }
    }

    private static bool HasAnyEntry(string directory)
    {
        try { return Directory.EnumerateFileSystemEntries(directory).Any(); }
        catch { return true; }
    }

    internal static string? ValidateNonSymlinkAttributes(string linkSrcPath, uint attributes, uint reparseTag)
    {
        if ((attributes & (FileAttributeRecallOnDataAccess | FileAttributeRecallOnOpen)) != 0
            || DirectoryJunction.IsCloudReparseTag(reparseTag))
        {
            return $"Cloud placeholder entry inside source cannot be safely relocated (tag 0x{reparseTag:X8}): {linkSrcPath}";
        }
        return null;
    }

    internal static string? ValidateReparsePointForRelocation(
        string linkSrcPath,
        ReparsePointInfo repInfo,
        string actualSource,
        out string? validatedRelativeTarget
    )
    {
        validatedRelativeTarget = null;

        if (repInfo.IsCloudPlaceholder)
            return $"Cloud placeholder reparse point (tag 0x{repInfo.Tag:X8}) inside source cannot be safely relocated: {linkSrcPath}";

        if (repInfo.IsAppExecLink)
            return $"AppExecLink reparse point (tag 0x{repInfo.Tag:X8}) inside source cannot be safely relocated: {linkSrcPath}";

        if (repInfo.IsMountPoint)
            return $"Nested directory junction detected inside source ({linkSrcPath} -> {repInfo.EffectiveTarget}). Relocate or restore nested junctions separately first.";

        if (repInfo.IsSymlink)
        {
            if (!repInfo.IsRelativeSymlink)
                return $"Absolute symbolic link inside source is not supported for relocation: {linkSrcPath}";

            var rawRelTarget = repInfo.EffectiveTarget;
            if (string.IsNullOrWhiteSpace(rawRelTarget) || Path.IsPathRooted(rawRelTarget))
                return $"Invalid or rooted symbolic link target inside source: {linkSrcPath}";

            var linkParent = Path.GetDirectoryName(linkSrcPath) ?? actualSource;
            var resolvedTarget = DirectoryJunction.NormalizeDisplayPath(Path.GetFullPath(rawRelTarget, linkParent));
            if (!DiskPathGuard.IsSameOrDescendant(resolvedTarget, actualSource))
                return $"Escaping symbolic link rejected ({linkSrcPath} -> {rawRelTarget} resolves outside source).";

            validatedRelativeTarget = rawRelTarget;
            return null;
        }

        // Reject all remaining reparse points (including non-NameSurrogate tags) rather than silently skipping them.
        return $"Unsupported reparse point (tag 0x{repInfo.Tag:X8}, nameSurrogate={repInfo.IsNameSurrogate}) inside source cannot be safely relocated: {linkSrcPath}";
    }

    private static WslDistribution? FindMatchingWslDistribution(
        string sourceAnchor,
        string actualSource,
        string finalTarget,
        RelocationPathMapperContext? mapperContext
    )
    {
        IReadOnlyList<WslDistribution> distros;
        if (mapperContext is not null)
        {
            distros = mapperContext.WslDistributions;
        }
        else
        {
            try { distros = WslStorage.Discover(); }
            catch { return null; }
        }

        if (distros.Count == 0)
            return null;

        string[] candidates = [sourceAnchor, actualSource, finalTarget];
        foreach (var distro in distros)
        {
            if (string.IsNullOrWhiteSpace(distro.Location))
                continue;
            string loc;
            try { loc = DirectoryJunction.NormalizeDisplayPath(distro.Location); }
            catch { continue; }

            foreach (var candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                    continue;
                if (RelocationPathMapper.PathsEqual(candidate, loc)
                    || RelocationPathMapper.IsStrictlyUnder(loc, candidate)
                    || RelocationPathMapper.IsStrictlyUnder(candidate, loc))
                {
                    return distro;
                }
            }
        }

        return null;
    }

    private static DirectoryRelocationResult Fail(string source, string? target, string error) =>
        new(false, source, target, 0, 0, error);
}
