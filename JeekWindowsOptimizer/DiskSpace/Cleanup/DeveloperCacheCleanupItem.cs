using System.Diagnostics;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer;

public sealed class DeveloperCacheCleanupItem : DiskSpaceCleanupItem
{
    public const string DeveloperGroup = "DiskSpaceDeveloperCleanup";
    public override string GroupNameKey => DeveloperGroup;
    public override string NameKey => "Developer" + Kind + "CleanupName";
    public override string DescriptionKey => "Developer" + Kind + "CleanupDescription";
    protected override bool DefaultChecked => IsDefaultChecked(Kind);
    public override bool IsReclaimableUpperBound => Kind == "Conda";
    public override bool RequiresCaution => Kind is "Maven" or "PackageCache";
    public override string? CleanupConfirmNote => Kind switch
    {
        "Maven" => Localizer.Get("DeveloperMavenConfirmNote"),
        "PackageCache" => Localizer.Get("DeveloperPackageCacheConfirmNote"),
        _ => null,
    };
    protected override bool TracksFreedBytesDuringClean => true;
    protected override bool IsDiscoveredAfterScan => _discovered;
    public string Kind { get; }
    public IReadOnlyList<string> CachePaths { get; private set; } = [];
    private readonly DeveloperCachePaths _paths;
    private readonly Func<bool> _busy;
    private bool _discovered;

    internal static bool IsDefaultChecked(string kind) =>
        kind is "Cargo" or "VsCode" or "PackageManagers";

    public DeveloperCacheCleanupItem(string kind) : this(kind, new DeveloperCachePaths(), () => IsToolRunning(kind)) { }
    internal DeveloperCacheCleanupItem(string kind, DeveloperCachePaths paths, Func<bool> busy)
        : base(IsDefaultChecked(kind))
    {
        if (!DeveloperCachePaths.Kinds.Contains(kind)) throw new ArgumentException("Unknown developer cache", nameof(kind));
        Kind = kind; _paths = paths; _busy = busy;
        SetAvailable(false);
    }

    private static bool IsToolRunning(string kind)
    {
        string[] names = kind switch
        {
            "Pip" => ["pip", "python", "pythonw"],
            "Uv" => ["uv", "uvx"],
            "Conda" => ["conda", "mamba", "micromamba", "python", "pythonw"],
            "Npm" or "Npx" or "Yarn" => ["node"],
            "Bun" => ["bun"],
            "Gradle" or "GradleDistributions" or "Maven" => ["java", "javaw"],
            "Cargo" => ["cargo", "rustc"],
            "GoBuild" or "GoMod" => ["go"],
            "Pub" => ["dart", "flutter"],
            "Playwright" => ["chrome-headless-shell"],
            "HuggingFace" => ["python", "pythonw", "huggingface-cli"],
            "AzureFunctionsTools" => ["devenv", "func"],
            "JetBrains" => ["rider64", "idea64", "pycharm64", "webstorm64", "clion64", "goland64", "datagrip64", "phpstorm64", "rubymine64", "rustrover64"],
            "VsComponentModel" => ["devenv"],
            "PackageCache" => ["msiexec", "vs_installer", "vs_installershell", "setup"],
            "PackageManagers" => ["choco"],
            _ => [],
        };
        if (names.Length == 0)
            return false;
        if (names.Length <= 2)
        {
            foreach (var name in names)
            {
                var processes = Process.GetProcessesByName(name);
                try { if (processes.Length > 0) return true; }
                finally { foreach (var process in processes) process.Dispose(); }
            }
            return false;
        }
        var targets = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var allProcesses = Process.GetProcesses();
        try
        {
            foreach (var process in allProcesses)
            {
                if (targets.Contains(process.ProcessName))
                    return true;
            }
            return false;
        }
        finally
        {
            foreach (var process in allProcesses) process.Dispose();
        }
    }

    private string[] Resolve() => _paths.Resolve(Kind).Select(Path.GetFullPath)
        .Where(DiskSpaceItemManager.IsOnSystemDrive).Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase).ToArray();

    private bool AllowsInternalSymlinks => Kind == "HuggingFace";
    private bool SkipsInUseFiles => Kind == "VsCode";

    private void Validate(string path, CancellationToken token)
    {
        try
        {
            if (AllowsInternalSymlinks) _paths.ValidateRoot(path);
            else _paths.Validate(path, token);
        }
        catch (IOException) { throw new IOException(Localizer.Get("DeveloperCacheUnsafePath")); }
    }

    private long ValidateAndMeasure(string path, CancellationToken token)
    {
        try
        {
            if (AllowsInternalSymlinks)
            {
                _paths.ValidateRoot(path);
                return FileSystemCleaner.GetDirectorySize(path, token);
            }
            return _paths.ValidateAndMeasure(path, token);
        }
        catch (IOException) { throw new IOException(Localizer.Get("DeveloperCacheUnsafePath")); }
    }

    protected override Task<long> ScanCore(CancellationToken cancellationToken)
    {
        CachePaths = Resolve();
        _discovered = CachePaths.Any(Directory.Exists);
        long size = 0;
        foreach (var path in CachePaths)
        {
            size = checked(size + ValidateAndMeasure(path, cancellationToken));
        }
        return Task.FromResult(size);
    }

    protected override Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        if (!CachePaths.SequenceEqual(Resolve(), StringComparer.OrdinalIgnoreCase))
            throw new IOException(Localizer.Get("DeveloperCachePathChanged"));
        // Validate every target once before deleting anything.
        foreach (var path in CachePaths) Validate(path, cancellationToken);
        CleanupProgress.BeginActiveCleaning();
        var complete = true;
        foreach (var path in CachePaths)
        {
            PauseGate.WaitCurrentIfPaused(cancellationToken);
            if (!SkipsInUseFiles && _busy()) throw new IOException(Localizer.Get("DeveloperCacheBusy"));
            if (AllowsInternalSymlinks)
                FileSystemCleaner.DeleteDirectoryContentsRemovingLinks(path, cancellationToken);
            else
                FileSystemCleaner.DeleteDirectoryContents(path, cancellationToken);
            if (!SkipsInUseFiles)
                complete &= !Directory.Exists(path) || !Directory.EnumerateFileSystemEntries(path).Any();
        }
        return Task.FromResult(complete);
    }

    protected override string BuildStatusText()
    {
        var status = base.BuildStatusText();
        if (status.Length > 0) return status;
        return State == DiskSpaceItemState.Scanned && CachePaths.Count > 0
            ? string.Join(Environment.NewLine, CachePaths) : "";
    }
}
