using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
///     Fallback for when <c>IKnownFolderManager::Redirect</c> fails as a whole; some of its
///     failures surface only as "Unexpected error from PerformRedirection". Copies the tree
///     itself, points the known folder at the copy with <c>SHSetKnownFolderPath</c>, and only
///     then deletes the originals. A failure before the switch removes just what this run
///     added to the target, so the folder stays usable where it was.
/// </summary>
public static class KnownFolderManualMove
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(KnownFolderManualMove));

    public readonly record struct Progress(long CopiedBytes, long TotalBytes, bool Deleting);

    // Folder attributes that carry desktop.ini customization (localized name, icon).
    private const FileAttributes FolderAttributes =
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;

    private sealed record Entry(string Source, string Target, bool IsDirectory, FileAttributes Attributes, long Length);

    public static Task<(bool Succeeded, string? Error)> RunAsync(
        Guid folderId,
        string source,
        string target,
        IProgress<Progress>? progress,
        CancellationToken cancellationToken
    )
    {
        return Task.Run(
            () => Run(folderId, source, target, progress, cancellationToken),
            CancellationToken.None
        );
    }

    private static (bool Succeeded, string? Error) Run(
        Guid folderId,
        string source,
        string target,
        IProgress<Progress>? progress,
        CancellationToken cancellationToken
    )
    {
        Log.ZLogInformation($"Manual move started: folder={folderId:B} source={source} target={target}");

        var entries = new List<Entry>();
        var skippedLinks = new List<string>();
        long totalBytes;
        FileAttributes rootAttributes;
        try
        {
            rootAttributes = File.GetAttributes(source);
            totalBytes = Collect(source, target, entries, skippedLinks);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Manual move: listing the source failed: source={source}");
            return (false, string.Format(Localizer.Get("UserFolderScanFailed"), source, Describe(ex)));
        }

        Log.ZLogInformation($"Manual move: {entries.Count(e => !e.IsDirectory)} files, {entries.Count(e => e.IsDirectory)} folders, {totalBytes} bytes; skipped links: {(skippedLinks.Count == 0 ? "none" : string.Join("; ", skippedLinks))}");

        var created = new List<(string Path, bool IsDirectory)>();
        long copiedBytes = 0;
        var stage = "copy";
        try
        {
            if (!Directory.Exists(target))
            {
                Directory.CreateDirectory(target);
                created.Add((target, true));
            }

            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (entry.IsDirectory)
                {
                    if (!Directory.Exists(entry.Target))
                    {
                        Directory.CreateDirectory(entry.Target);
                        created.Add((entry.Target, true));
                    }
                    continue;
                }

                CopyFile(entry, created);
                copiedBytes += entry.Length;
                progress?.Report(new Progress(copiedBytes, totalBytes, false));
            }

            // Customization attributes last, so a read-only folder never blocks the copy.
            CopyFolderAttributes(target, rootAttributes);
            foreach (var entry in entries.Where(e => e.IsDirectory))
                CopyFolderAttributes(entry.Target, entry.Attributes);

            cancellationToken.ThrowIfCancellationRequested();

            stage = "SHSetKnownFolderPath";
            var hr = KnownFolders.SetPath(folderId, target);
            if (hr < 0)
                throw new IOException(
                    string.Format(
                        Localizer.Get("UserFolderSetPathFailed"),
                        target,
                        string.Format(Localizer.Get("ErrorCodeLine"), $"0x{hr:X8}", KnownFolders.DescribeHResult(hr))
                    )
                ) { HResult = hr };
        }
        catch (OperationCanceledException)
        {
            Log.ZLogInformation($"Manual move cancelled at stage={stage} after {copiedBytes}/{totalBytes} bytes; rolling back {created.Count} new entries");
            RollBack(created);
            return (false, Localizer.Get("UserFolderMoveCancelled"));
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Manual move failed at stage={stage} after {copiedBytes}/{totalBytes} bytes; rolling back {created.Count} new entries");
            RollBack(created);
            return (false, ex.Message);
        }

        KnownFolders.FollowLocalTwin(folderId, source, target);

        progress?.Report(new Progress(copiedBytes, totalBytes, true));
        var leftovers = DeleteSource(source, entries);
        Log.ZLogInformation($"Manual move done: now at {KnownFolders.GetPath(folderId)}; left at the source: {(leftovers.Count == 0 ? "nothing" : string.Join("; ", leftovers.Take(50)) + (leftovers.Count > 50 ? $" (+{leftovers.Count - 50} more)" : ""))}");
        return (true, null);
    }

    /// <summary>The exception's text plus its HRESULT, which often says more than the text.</summary>
    private static string Describe(Exception ex) => $"{ex.Message} (0x{ex.HResult:X8})";

    /// <summary>
    ///     Pre-order list of what to copy. Reparse points (the legacy "My Music" style
    ///     junctions inside Documents, symlinks) are neither followed nor copied.
    /// </summary>
    private static long Collect(string sourceDirectory, string targetDirectory, List<Entry> entries, List<string> skippedLinks)
    {
        long total = 0;
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
        };

        foreach (var info in new DirectoryInfo(sourceDirectory).EnumerateFileSystemInfos("*", options))
        {
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                skippedLinks.Add($"{info.FullName} -> {info.LinkTarget ?? "?"}");
                continue;
            }

            var target = Path.Join(targetDirectory, info.Name);
            if (info is DirectoryInfo)
            {
                entries.Add(new Entry(info.FullName, target, true, info.Attributes, 0));
                total += Collect(info.FullName, target, entries, skippedLinks);
            }
            else if (info is FileInfo file)
            {
                entries.Add(new Entry(file.FullName, target, false, file.Attributes, file.Length));
                total += file.Length;
            }
        }

        return total;
    }

    private static void CopyFile(Entry entry, List<(string Path, bool IsDirectory)> created)
    {
        try
        {
            var existing = new FileInfo(entry.Target);
            if (existing.Exists)
            {
                // Already there from an earlier, interrupted attempt.
                if (existing.Length == entry.Length
                    && existing.LastWriteTimeUtc == File.GetLastWriteTimeUtc(entry.Source))
                    return;

                File.SetAttributes(entry.Target, FileAttributes.Normal);
                File.Copy(entry.Source, entry.Target, overwrite: true);
                return;
            }

            File.Copy(entry.Source, entry.Target);
            created.Add((entry.Target, false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(
                string.Format(Localizer.Get("UserFolderCopyFileFailed"), entry.Source, Describe(ex)),
                ex
            );
        }
    }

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

    private static void RollBack(List<(string Path, bool IsDirectory)> created)
    {
        for (var i = created.Count - 1; i >= 0; i--)
        {
            var (path, isDirectory) = created[i];
            try
            {
                if (isDirectory)
                {
                    if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                    {
                        File.SetAttributes(path, FileAttributes.Directory);
                        Directory.Delete(path);
                    }
                }
                else if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
            }
            catch
            {
                // Best effort; the source is untouched either way.
            }
        }
    }

    /// <summary>
    ///     The folder already lives at the target; anything that cannot be deleted (a file
    ///     opened by another program, a junction) is simply left behind, as the shell does.
    /// </summary>
    private static List<string> DeleteSource(string source, List<Entry> entries)
    {
        var leftovers = new List<string>();
        foreach (var entry in entries.Where(e => !e.IsDirectory))
        {
            try
            {
                File.SetAttributes(entry.Source, FileAttributes.Normal);
                File.Delete(entry.Source);
            }
            catch (Exception ex)
            {
                leftovers.Add($"{entry.Source} ({Describe(ex)})");
            }
        }

        foreach (var directory in entries.Where(e => e.IsDirectory).Select(e => e.Source).Reverse().Append(source))
        {
            try
            {
                if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    File.SetAttributes(directory, FileAttributes.Directory);
                    Directory.Delete(directory);
                }
            }
            catch (Exception ex)
            {
                leftovers.Add($"{directory} ({Describe(ex)})");
            }
        }

        return leftovers;
    }
}
