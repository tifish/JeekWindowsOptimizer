using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
///     Cleans standard electron-builder / electron-updater cache folders under
///     %LOCALAPPDATA%\*-updater (installer.exe and pending\), while preserving
///     current.blockmap and excluding folders owned by dedicated AI tool items
///     to prevent double counting.
/// </summary>
public sealed class ElectronUpdaterCleanupItem : DiskSpaceCleanupItem
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(ElectronUpdaterCleanupItem));

    // Already covered by dedicated AiToolVersionCleanupItem rows.
    private static readonly HashSet<string> ExcludedFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "antigravity-updater",
        "t3code-updater",
    };

    private static readonly EnumerationOptions TopLevelNonReparseOptions =
        new()
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };

    private readonly string _localAppData;

    public override string NameKey => "ElectronUpdaterCleanupName";
    public override string DescriptionKey => "ElectronUpdaterCleanupDescription";
    protected override bool DefaultChecked => true;
    protected override bool TracksFreedBytesDuringClean => true;
    protected override bool IsDiscoveredAfterScan => UpdaterFolders.Count > 0;

    public IReadOnlyList<string> UpdaterFolders { get; private set; } = [];

    public ElectronUpdaterCleanupItem()
        : this(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
    { }

    internal ElectronUpdaterCleanupItem(string localAppData)
    {
        _localAppData = localAppData;
        SetAvailable(false);
    }

    private readonly record struct Plan(
        IReadOnlyList<string> Folders,
        IReadOnlyList<string> Files,
        IReadOnlyList<string> PendingDirs
    );

    private Plan BuildPlan()
    {
        if (string.IsNullOrWhiteSpace(_localAppData)
            || !DiskSpaceItemManager.IsOnSystemDrive(_localAppData)
            || !Directory.Exists(_localAppData)
            || !FileSystemCleaner.IsPlainDirectoryPath(_localAppData))
        {
            return new Plan([], [], []);
        }

        var folders = new List<string>();
        var files = new List<string>();
        var pendingDirs = new List<string>();

        IEnumerable<DirectoryInfo> candidates;
        try
        {
            candidates = new DirectoryInfo(_localAppData).EnumerateDirectories("*-updater", TopLevelNonReparseOptions);
        }
        catch
        {
            return new Plan([], [], []);
        }

        foreach (var dir in candidates)
        {
            if (ExcludedFolderNames.Contains(dir.Name))
                continue;

            var dirPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir.FullName));
            if (!FileSystemCleaner.IsPlainDirectoryPath(dirPath))
                continue;

            var hasPayload = false;
            var installer = Path.Join(dirPath, "installer.exe");
            if (File.Exists(installer) && !FileSystemCleaner.IsReparsePoint(installer))
            {
                files.Add(installer);
                hasPayload = true;
            }

            var pending = Path.Join(dirPath, "pending");
            if (Directory.Exists(pending) && FileSystemCleaner.IsPlainDirectoryPath(pending))
            {
                pendingDirs.Add(pending);
                hasPayload = true;
            }

            if (hasPayload)
                folders.Add(dirPath);
        }

        folders.Sort(StringComparer.OrdinalIgnoreCase);
        files.Sort(StringComparer.OrdinalIgnoreCase);
        pendingDirs.Sort(StringComparer.OrdinalIgnoreCase);
        return new Plan(folders, files, pendingDirs);
    }

    protected override Task<long> ScanCore(CancellationToken cancellationToken)
    {
        var plan = BuildPlan();
        UpdaterFolders = plan.Folders;
        long total = 0;

        foreach (var file in plan.Files)
        {
            PauseGate.WaitCurrentIfPaused(cancellationToken);
            var size = FileSystemCleaner.GetFileSize(file);
            total = checked(total + size);
            if (size > 0)
                CleanupProgress.ReportMeasuredFile(size);
        }

        foreach (var pending in plan.PendingDirs)
        {
            PauseGate.WaitCurrentIfPaused(cancellationToken);
            total = checked(total + FileSystemCleaner.GetDirectorySize(pending, cancellationToken));
        }

        return Task.FromResult(total);
    }

    protected override Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        CleanupProgress.BeginActiveCleaning();
        var plan = BuildPlan();
        var skipped = 0;

        foreach (var file in plan.Files)
        {
            PauseGate.WaitCurrentIfPaused(cancellationToken);
            FileSystemCleaner.DeleteFile(file);
            if (File.Exists(file))
                skipped++;
        }

        foreach (var pending in plan.PendingDirs)
        {
            PauseGate.WaitCurrentIfPaused(cancellationToken);
            FileSystemCleaner.DeleteDirectory(pending, cancellationToken);
            if (Directory.Exists(pending))
                skipped++;
        }

        if (skipped > 0)
            Log.ZLogInformation($"Electron updater cleanup skipped {skipped} in-use path(s).");

        return Task.FromResult(true);
    }

    protected override string BuildStatusText()
    {
        var status = base.BuildStatusText();
        if (status.Length > 0)
            return status;
        return State == DiskSpaceItemState.Scanned && UpdaterFolders.Count > 0
            ? string.Join(Environment.NewLine, UpdaterFolders)
            : "";
    }
}
