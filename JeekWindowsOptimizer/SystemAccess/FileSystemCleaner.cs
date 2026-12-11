namespace JeekWindowsOptimizer;

/// <summary>
///     Size measurement and best-effort deletion for cache/temp style directories.
///     Reparse points (junctions, symlinks) are never followed, hidden and system
///     files are counted, and locked files are skipped silently.
/// </summary>
public static class FileSystemCleaner
{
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

        try
        {
            return FastFileOperations.MeasureTreeParallel(
                directoryPath,
                cancellationToken,
                ignoreInaccessible: true
            );
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return 0;
        }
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

        return FastFileOperations.DeleteDirectoryContentsParallel(
            directoryPath,
            removeLinks: true,
            cancellationToken
        );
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

        return FastFileOperations.DeleteDirectoryContentsParallel(
            directoryPath,
            removeLinks: false,
            cancellationToken
        );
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

        var freed = FastFileOperations.DeleteDirectoryContentsParallel(
            directoryPath,
            removeLinks: false,
            cancellationToken
        );
        FastFileOperations.TryDeleteEmptyDirectoryFast(
            FastFileOperations.ToExtendedPath(directoryPath),
            0,
            out _
        );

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

        return FastFileOperations.DeleteFilesParallel(directoryPath, searchPattern, cancellationToken);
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
            var ok = FastFileOperations.TryDeleteFileFast(
                FastFileOperations.ToExtendedPath(file.FullName),
                (uint)file.Attributes,
                out _
            );
            CleanupProgress.ReportBytesDelta(length, ok ? length : 0, 1);
            return ok ? length : 0;
        }
        catch
        {
            // Locked by a running process or access denied.
            CleanupProgress.ReportBytesDelta(length, 0, 1);
            return 0;
        }
    }
}
