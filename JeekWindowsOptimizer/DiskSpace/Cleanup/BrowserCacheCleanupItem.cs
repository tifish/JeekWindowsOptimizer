using System.Diagnostics;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer;

/// <summary>Only Chromium disk/code caches; never whole profiles or site storage.</summary>
public sealed class BrowserCacheCleanupItem : DiskSpaceCleanupItem
{
    private readonly string _browser;
    private readonly string _root;
    private readonly Func<bool> _isRunning;
    private bool _discovered;

    public BrowserCacheCleanupItem(string browser)
        : this(
            browser is "Edge" or "Chrome" ? browser : throw new ArgumentException("Unsupported browser.", nameof(browser)),
            Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                browser == "Edge" ? @"Microsoft\Edge\User Data" : @"Google\Chrome\User Data"),
            () => IsBrowserRunning(browser == "Edge" ? "msedge" : "chrome")
        ) { }

    internal BrowserCacheCleanupItem(string browser, string root, Func<bool> isRunning)
    {
        _browser = browser;
        _root = root;
        _isRunning = isRunning;
        SetAvailable(false);
    }

    public override string NameKey => _browser + "CacheCleanupName";
    public override string DescriptionKey => "BrowserCacheCleanupDescription";
    protected override bool TracksFreedBytesDuringClean => true;
    protected override bool IsDiscoveredAfterScan => _discovered;

    public IReadOnlyList<string> CachePaths => DiskSpaceItemManager.IsOnSystemDrive(_root)
        ? FindCachePaths(_root) : [];

    private static IReadOnlyList<string> FindCachePaths(string root)
    {
        if (!Directory.Exists(root) || !FileSystemCleaner.IsPlainDirectoryPath(root))
            return [];
        var result = new List<string>();
        foreach (var profile in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(profile);
            if (name != "Default" && name != "Guest Profile"
                && !(name.StartsWith("Profile ", StringComparison.Ordinal)
                    && int.TryParse(name.AsSpan(8), out _)))
                continue;
            foreach (var cache in new[] { "Cache", "Code Cache" })
            {
                var path = Path.Join(profile, cache);
                if (Directory.Exists(path) && FileSystemCleaner.IsPlainDirectoryPath(path))
                    result.Add(path);
            }
        }
        return result;
    }

    private static bool IsBrowserRunning(string processName)
    {
        var processes = Process.GetProcessesByName(processName);
        try { return processes.Length > 0; }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    protected override Task<long> ScanCore(CancellationToken cancellationToken)
    {
        var paths = CachePaths;
        _discovered = paths.Count > 0;
        return Task.FromResult(paths.Sum(path => FileSystemCleaner.GetDirectorySize(path, cancellationToken)));
    }

    protected override Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        if (_isRunning())
            throw new InvalidOperationException(string.Format(Localizer.Get("BrowserCacheCloseFirst"), _browser));
        var paths = CachePaths;
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_isRunning())
                throw new InvalidOperationException(string.Format(Localizer.Get("BrowserCacheCloseFirst"), _browser));
            if (FileSystemCleaner.IsPlainDirectoryPath(path))
                FileSystemCleaner.DeleteDirectoryContents(path, cancellationToken);
        }
        return Task.FromResult(paths.All(path => !Directory.Exists(path) || !Directory.EnumerateFileSystemEntries(path).Any()));
    }
}
