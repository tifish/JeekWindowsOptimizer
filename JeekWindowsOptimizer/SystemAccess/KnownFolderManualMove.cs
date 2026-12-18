using System.Collections.Concurrent;
using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
///     High-speed parallel move for shell known folders: collects and copies files in parallel
///     with <see cref="FastFileOperations" /> (preserving attributes, timestamps, and desktop.ini
///     while skipping reparse points), switches the known folder through
///     <c>IKnownFolderManager::Redirect</c> (metadata-only, falling back to
///     <c>SHSetKnownFolderPath</c> + <c>FollowLocalTwin</c>), and deletes originals in parallel.
///     Any failure or cancellation before the switch rolls back only what this run created.
/// </summary>
public static class KnownFolderManualMove
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(KnownFolderManualMove));

    public readonly record struct Progress(long CopiedBytes, long TotalBytes, bool Deleting);

    // Folder attributes that carry desktop.ini customization (localized name, icon).
    private const FileAttributes FolderAttributes =
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;

    public static Task<(bool Succeeded, string? Error)> RunAsync(
        Guid folderId,
        string source,
        string target,
        IProgress<Progress>? progress,
        CancellationToken cancellationToken,
        IntPtr ownerWindow = default,
        bool simulateShellRedirectFailure = false
    )
    {
        return Task.Run(
            () => Run(folderId, source, target, progress, cancellationToken, ownerWindow, simulateShellRedirectFailure),
            CancellationToken.None
        );
    }

    private static (bool Succeeded, string? Error) Run(
        Guid folderId,
        string source,
        string target,
        IProgress<Progress>? progress,
        CancellationToken cancellationToken,
        IntPtr ownerWindow,
        bool simulateShellRedirectFailure
    )
    {
        Log.ZLogInformation($"Manual move started: folder={folderId:B} source={source} target={target}");

        FastFileOperations.CollectedTree tree;
        FileAttributes rootAttributes;
        try
        {
            rootAttributes = File.GetAttributes(source);
            tree = FastFileOperations.CollectTreeParallel(source, target, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return (false, Localizer.Get("UserFolderMoveCancelled"));
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Manual move: listing the source failed: source={source}");
            return (false, string.Format(Localizer.Get("UserFolderScanFailed"), source, Describe(ex)));
        }

        var totalBytes = tree.TotalBytes;
        var skippedLinks = tree.Links.Select(l => FastFileOperations.StripExtendedPrefix(l.SourceExt)).ToList();
        Log.ZLogInformation($"Manual move: {tree.Files.Count} files, {tree.Directories.Count} folders, {totalBytes} bytes; skipped links: {(skippedLinks.Count == 0 ? "none" : string.Join("; ", skippedLinks))}");

        var createdFiles = new ConcurrentBag<string>();
        var createdDirs = new ConcurrentBag<(string ExtendedPath, int Depth)>();
        long copiedBytes = 0;
        var stage = "copy";
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!Directory.Exists(target))
            {
                Directory.CreateDirectory(target);
                createdDirs.Add((FastFileOperations.ToExtendedPath(target), 0));
            }

            FastFileOperations.CreateTargetDirectoriesByDepth(tree.Directories, target, createdDirs, cancellationToken);

            FastFileOperations.CopyFilesParallel(
                tree.Files,
                source,
                target,
                preserveAllAttributes: true,
                skipIfIdenticalTarget: true,
                verifyExactLength: false,
                verificationFailedMessage: null,
                wrapCopyError: (src, ex) => new IOException(
                    FileLockDetector.AppendFileLockAttribution(
                        string.Format(Localizer.Get("UserFolderCopyFileFailed"), src, Describe(ex)),
                        src,
                        ex
                    ),
                    ex
                ),
                createdFiles,
                bytes =>
                {
                    Volatile.Write(ref copiedBytes, bytes);
                    progress?.Report(new Progress(bytes, totalBytes, false));
                },
                cancellationToken
            );

            cancellationToken.ThrowIfCancellationRequested();

            stage = "IKnownFolderManager::Redirect";
            var shellRedirect = simulateShellRedirectFailure
                ? (Succeeded: false, Error: (string?)"Simulated shell redirect failure")
                : KnownFolders.RedirectMetadataOnly(folderId, target, ownerWindow).GetAwaiter().GetResult();

            if (!shellRedirect.Succeeded)
            {
                Log.ZLogInformation($"Shell metadata redirect failed for {folderId:B} ({shellRedirect.Error}); falling back to SHSetKnownFolderPath");
                stage = "SHSetKnownFolderPath";
                var hr = KnownFolders.SetPath(folderId, target);
                if (hr < 0)
                {
                    var baseMsg = string.Format(
                        Localizer.Get("UserFolderSetPathFailed"),
                        target,
                        string.Format(Localizer.Get("ErrorCodeLine"), $"0x{hr:X8}", KnownFolders.DescribeHResult(hr))
                    );
                    var ioEx = new IOException(baseMsg) { HResult = hr };
                    var attributed = (hr & 0xFFFF) is 5 or 32 or 33 or 1224
                        ? FileLockDetector.AppendFileLockAttribution(baseMsg, [source, target], ioEx)
                        : baseMsg;
                    throw new IOException(attributed) { HResult = hr };
                }
            }
        }
        catch (OperationCanceledException)
        {
            Log.ZLogInformation($"Manual move cancelled at stage={stage} after {Volatile.Read(ref copiedBytes)}/{totalBytes} bytes; rolling back {createdFiles.Count} files and {createdDirs.Count} dirs");
            FastFileOperations.RollBackCreatedParallel(target, createdFiles, createdDirs);
            return (false, Localizer.Get("UserFolderMoveCancelled"));
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Manual move failed at stage={stage} after {Volatile.Read(ref copiedBytes)}/{totalBytes} bytes; rolling back {createdFiles.Count} files and {createdDirs.Count} dirs");
            FastFileOperations.RollBackCreatedParallel(target, createdFiles, createdDirs);
            return (false, ex.Message);
        }

        // Customization attributes after the shell redirect, because IKnownFolderManager::Redirect
        // without KF_REDIRECT_COPY_CONTENTS can clear the target folder's ReadOnly flag needed for desktop.ini.
        CopyFolderAttributes(target, rootAttributes);
        foreach (var dir in tree.Directories)
        {
            if (((FileAttributes)dir.Attributes & FolderAttributes) != 0)
                CopyFolderAttributes(FastFileOperations.StripExtendedPrefix(dir.TargetExt), (FileAttributes)dir.Attributes);
        }

        KnownFolders.FollowLocalTwin(folderId, source, target);

        progress?.Report(new Progress(Volatile.Read(ref copiedBytes), totalBytes, true));
        var leftovers = FastFileOperations.DeleteCollectedSourceParallel(
            source,
            tree,
            deleteLinks: false,
            deleteSourceRoot: true
        );
        Log.ZLogInformation($"Manual move done: now at {KnownFolders.GetPath(folderId)}; left at the source: {(leftovers.Count == 0 ? "nothing" : string.Join("; ", leftovers.Take(50)) + (leftovers.Count > 50 ? $" (+{leftovers.Count - 50} more)" : ""))}");
        return (true, null);
    }

    /// <summary>The exception's text plus its HRESULT, which often says more than the text.</summary>
    private static string Describe(Exception ex) => $"{ex.Message} (0x{ex.HResult:X8})";

    private static void CopyFolderAttributes(string directory, FileAttributes sourceAttributes)
    {
        try
        {
            var current = File.GetAttributes(directory);
            var wanted = (current & ~FolderAttributes) | (sourceAttributes & FolderAttributes);
            if (wanted != current)
                File.SetAttributes(directory, wanted);
        }
        catch
        {
            // Cosmetic: only affects the localized name and icon.
        }
    }
}
