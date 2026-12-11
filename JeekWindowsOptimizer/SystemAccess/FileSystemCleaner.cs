namespace JeekWindowsOptimizer;

/// <summary>
///     Size measurement and best-effort deletion for cache/temp style directories.
///     Reparse points (junctions, symlinks) are never followed, hidden and system
///     files are counted, and locked files are skipped silently.
/// </summary>
public static class FileSystemCleaner
{
    private static readonly EnumerationOptions RecursiveOptions =
        new()
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };

    private static readonly EnumerationOptions TopLevelAllOptions =
        new()
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.None,
            ReturnSpecialDirectories = false,
        };

    private static readonly EnumerationOptions TopLevelOptions =
        new()
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };

    internal static void ValidateCacheDirectory(string directory)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (string.Equals(full, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A drive root is not a cache directory.", nameof(directory));
        foreach (var folder in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.ApplicationData })
        {
            var tree = Environment.GetFolderPath(folder);
            if (tree.Equals(full, StringComparison.OrdinalIgnoreCase)
                || tree.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("A system or profile root is not a cache directory.", nameof(directory));
        }
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Checks the selected directory and every ancestor before accessing it.</summary>
    public static bool IsPlainDirectoryPath(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            if (IsReparsePoint(directory.FullName))
                return false;
        return true;
    }

    public static long GetDirectorySize(
        string directoryPath,
        CancellationToken cancellationToken = default
    )
    {
        if (!Directory.Exists(directoryPath) || !IsPlainDirectoryPath(directoryPath))
            return 0;

        if (NtfsMftScanner.TryGetDirectorySizeFromActiveScope(directoryPath, out var mftSize))
            return mftSize;

        long total = 0;
        try
        {
            foreach (
                var file in new DirectoryInfo(directoryPath).EnumerateFiles("*", RecursiveOptions)
            )
            {
                PauseGate.WaitCurrentIfPaused(cancellationToken);
                try
                {
                    var length = file.Length;
                    total += length;
                    CleanupProgress.ReportMeasuredFile(length);
                }
                catch
                {
                    // File vanished or is inaccessible; skip it.
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Root became inaccessible; report what was counted.
        }

        return total;
    }

    public static long GetFilesSize(
        string directoryPath,
        string searchPattern,
        CancellationToken cancellationToken = default
    )
    {
        if (!Directory.Exists(directoryPath) || !IsPlainDirectoryPath(directoryPath))
            return 0;

        long total = 0;
        try
        {
            foreach (
                var file in new DirectoryInfo(directoryPath).EnumerateFiles(
                    searchPattern,
                    TopLevelOptions
                )
            )
            {
                PauseGate.WaitCurrentIfPaused(cancellationToken);
                try
                {
                    var length = file.Length;
                    total += length;
                    CleanupProgress.ReportMeasuredFile(length);
                }
                catch
                {
                    // Skip files that vanished mid-enumeration.
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Inaccessible directory.
        }

        return total;
    }

    public static long GetFileSize(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            return info.Exists && info.Directory is { } parent && IsPlainDirectoryPath(parent.FullName)
                && !IsReparsePoint(info.FullName) ? info.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    ///     Deletes everything inside <paramref name="directoryPath" /> (including symlink/junction
    ///     entries themselves, never following them into targets) and keeps the directory itself.
    ///     Used for caches like Hugging Face Hub whose internal layout uses symlinks.
    /// </summary>
    public static long DeleteDirectoryContentsRemovingLinks(
        string directoryPath,
        CancellationToken cancellationToken = default
    )
    {
        if (!Directory.Exists(directoryPath) || !IsPlainDirectoryPath(directoryPath))
            return 0;

        return DeleteDirectoryContentsRemovingLinksValidated(new DirectoryInfo(directoryPath), cancellationToken);
    }

    private static long DeleteDirectoryContentsRemovingLinksValidated(
        DirectoryInfo directory,
        CancellationToken cancellationToken
    )
    {
        long freed = 0;
        try
        {
            foreach (var entry in directory.EnumerateFileSystemInfos("*", TopLevelAllOptions))
            {
                PauseGate.WaitCurrentIfPaused(cancellationToken);
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    try
                    {
                        if (entry is DirectoryInfo linkDir)
                            linkDir.Delete(false);
                        else
                            entry.Delete();
                    }
                    catch
                    {
                        // Leave locked or inaccessible link.
                    }
                    continue;
                }

                freed += entry switch
                {
                    DirectoryInfo dir => DeleteDirectoryRemovingLinksValidated(dir, cancellationToken),
                    FileInfo file => DeleteFile(file),
                    _ => 0,
                };
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Root became inaccessible.
        }

        return freed;
    }

    private static long DeleteDirectoryRemovingLinksValidated(
        DirectoryInfo directory,
        CancellationToken cancellationToken
    )
    {
        var freed = DeleteDirectoryContentsRemovingLinksValidated(directory, cancellationToken);
        try
        {
            directory.Delete(false);
        }
        catch
        {
            // Not empty (locked files) or in use; leave it.
        }

        return freed;
    }

    /// <summary>
    ///     Deletes everything inside <paramref name="directoryPath" /> but keeps the
    ///     directory itself. Returns the number of bytes actually freed.
    /// </summary>
    public static long DeleteDirectoryContents(
        string directoryPath,
        CancellationToken cancellationToken = default
    )
    {
        if (!Directory.Exists(directoryPath) || !IsPlainDirectoryPath(directoryPath))
            return 0;

        return DeleteDirectoryContentsValidated(new DirectoryInfo(directoryPath), cancellationToken);
    }

    private static long DeleteDirectoryContentsValidated(
        DirectoryInfo directory,
        CancellationToken cancellationToken
    )
    {
        long freed = 0;
        try
        {
            foreach (
                var entry in directory.EnumerateFileSystemInfos(
                    "*",
                    TopLevelOptions
                )
            )
            {
                PauseGate.WaitCurrentIfPaused(cancellationToken);
                freed += entry switch
                {
                    DirectoryInfo dir => DeleteDirectoryValidated(dir, cancellationToken),
                    FileInfo file => DeleteFile(file),
                    _ => 0,
                };
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Root became inaccessible.
        }

        return freed;
    }

    private static long DeleteDirectoryValidated(
        DirectoryInfo directory,
        CancellationToken cancellationToken
    )
    {
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            // Remove the link itself, never its target.
            try
            {
                directory.Delete(false);
            }
            catch
            {
                // Leave it.
            }
            return 0;
        }

        var freed = DeleteDirectoryContentsValidated(directory, cancellationToken);
        try
        {
            directory.Delete(false);
        }
        catch
        {
            // Not empty (locked files) or in use; leave it.
        }

        return freed;
    }

    /// <summary>
    ///     Deletes a directory tree and returns the bytes freed. Locked files are left
    ///     behind, and the directory is only removed when it ends up empty.
    /// </summary>
    public static long DeleteDirectory(
        string directoryPath,
        CancellationToken cancellationToken = default
    )
    {
        if (!Directory.Exists(directoryPath))
            return 0;

        var parent = Directory.GetParent(directoryPath);
        if (parent is null || !IsPlainDirectoryPath(parent.FullName))
            return 0;
        if (IsReparsePoint(directoryPath))
        {
            // Remove the link itself, never its target.
            try
            {
                Directory.Delete(directoryPath, false);
            }
            catch
            {
                // Leave it.
            }
            return 0;
        }

        var freed = DeleteDirectoryContents(directoryPath, cancellationToken);
        try
        {
            Directory.Delete(directoryPath, false);
        }
        catch
        {
            // Not empty (locked files) or in use; leave it.
        }

        return freed;
    }

    public static long DeleteFiles(
        string directoryPath,
        string searchPattern,
        CancellationToken cancellationToken = default
    )
    {
        if (!Directory.Exists(directoryPath) || !IsPlainDirectoryPath(directoryPath))
            return 0;

        long freed = 0;
        try
        {
            foreach (
                var file in new DirectoryInfo(directoryPath).EnumerateFiles(
                    searchPattern,
                    TopLevelOptions
                )
            )
            {
                PauseGate.WaitCurrentIfPaused(cancellationToken);
                freed += DeleteFile(file);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Inaccessible directory.
        }

        return freed;
    }

    public static long DeleteFile(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            return info.Exists && info.Directory is { } parent && IsPlainDirectoryPath(parent.FullName)
                && !IsReparsePoint(info.FullName) ? DeleteFile(info) : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static long DeleteFile(FileInfo file)
    {
        long length = 0;
        try
        {
            length = file.Length;
            if ((file.Attributes & FileAttributes.ReadOnly) != 0)
                file.Attributes &= ~FileAttributes.ReadOnly;
            file.Delete();
            CleanupProgress.ReportBytesDelta(length, length, 1);
            return length;
        }
        catch
        {
            // Locked by a running process or access denied.
            CleanupProgress.ReportBytesDelta(length, 0, 1);
            return 0;
        }
    }
}
