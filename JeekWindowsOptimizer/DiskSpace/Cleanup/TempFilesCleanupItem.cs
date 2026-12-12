namespace JeekWindowsOptimizer;

/// <summary>Windows\Temp plus the current user's temp directory.</summary>
public class TempFilesCleanupItem : DiskSpaceCleanupItem
{
    public override string NameKey => "TempFilesCleanupName";
    public override string DescriptionKey => "TempFilesCleanupDescription";
    protected override bool TracksFreedBytesDuringClean => true;

    public static IReadOnlyList<string> TempPaths
    {
        get
        {
            var paths = new List<string>
            {
                Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"),
            };

            try
            {
                var userTemp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
                if (DiskSpaceItemManager.IsOnSystemDrive(userTemp))
                {
                    FileSystemCleaner.ValidateCacheDirectory(userTemp);
                    if (!paths.Contains(userTemp, StringComparer.OrdinalIgnoreCase))
                        paths.Add(userTemp);
                }
            }
            catch
            {
                // Ignore an invalid or unsafe %TEMP% so Windows\Temp still scans and cleans safely.
            }

            return paths;
        }
    }

    protected override Task<long> ScanCore(CancellationToken cancellationToken)
    {
        return Task.FromResult(
            TempPaths.Sum(path => FileSystemCleaner.GetDirectorySize(path, cancellationToken))
        );
    }

    protected override Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        foreach (var path in TempPaths)
            FileSystemCleaner.DeleteDirectoryContents(path, cancellationToken);
        return Task.FromResult(true);
    }
}
