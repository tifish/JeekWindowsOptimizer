namespace JeekWindowsOptimizer;

/// <summary>One fixed allowlisted directory. Never follows links, including ancestor junctions.</summary>
public abstract class FixedDirectoryCleanupItem : DiskSpaceCleanupItem
{
    public string DirectoryPath { get; }
    protected bool LastDirectoryExisted { get; private set; }
    protected override bool TracksFreedBytesDuringClean => true;
    protected FixedDirectoryCleanupItem(string directory, bool? initialChecked = null)
        : base(initialChecked)
    {
        DirectoryPath = Path.GetFullPath(directory);
        FileSystemCleaner.ValidateCacheDirectory(DirectoryPath);
    }

    protected virtual void ValidateCleanup() { }

    internal static long Measure(string path, CancellationToken token)
    {
        if (!FileSystemCleaner.IsPlainDirectoryPath(path)) return 0;
        if (!Directory.Exists(path))
        {
            // Missing is empty; access denied must not be presented as a successful empty scan.
            try { File.GetAttributes(path); }
            catch (FileNotFoundException) { return 0; }
            catch (DirectoryNotFoundException) { return 0; }
        }
        if (NtfsMftScanner.TryGetDirectorySizeFromActiveScope(path, out var mftSize))
            return mftSize;

        return FastFileOperations.MeasureTreeParallel(
            path,
            token,
            ignoreInaccessible: false
        );
    }

    protected override Task<long> ScanCore(CancellationToken cancellationToken)
    {
        LastDirectoryExisted = Directory.Exists(DirectoryPath);
        return Task.FromResult(Measure(DirectoryPath, cancellationToken));
    }

    protected override Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        ValidateCleanup();
        if (!FileSystemCleaner.IsPlainDirectoryPath(DirectoryPath))
            throw new IOException("Cleanup path contains a reparse point: " + DirectoryPath);
        FileSystemCleaner.DeleteDirectoryContents(DirectoryPath, cancellationToken);
        // Include zero-length locked files and inaccessible subdirectories in completion checks.
        return Task.FromResult(!Directory.Exists(DirectoryPath) || !Directory.EnumerateFileSystemEntries(DirectoryPath).Any());
    }
}
