using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer;

public sealed class NuGetCacheCleanupItem : DiskSpaceCleanupItem
{
    private readonly bool _packages;
    private readonly NuGetCache _cache;
    private string? _path;
    private bool _discovered;

    public NuGetCacheCleanupItem(bool packages) : this(packages, new NuGetCache()) { }

    internal NuGetCacheCleanupItem(bool packages, NuGetCache cache)
        : base(initialChecked: !packages)
    {
        _packages = packages;
        _cache = cache;
        SetAvailable(false);
    }

    public override string GroupNameKey => DeveloperCacheCleanupItem.DeveloperGroup;
    protected override bool DefaultChecked => !_packages;
    public override bool RequiresCaution => _packages;
    public override string? CleanupConfirmNote => _packages ? Localizer.Get("NuGetPackagesConfirmNote") : null;
    protected override bool IsDiscoveredAfterScan => _discovered;
    public override string NameKey => _packages ? "NuGetPackagesCleanupName" : "NuGetHttpCacheCleanupName";
    public override string DescriptionKey => _packages ? "NuGetPackagesCleanupDescription" : "NuGetHttpCacheCleanupDescription";
    private string Kind => _packages ? "global-packages" : "http-cache";

    protected override async Task<long> ScanCore(CancellationToken cancellationToken)
    {
        _path = await _cache.GetPathAsync(Kind, cancellationToken);
        _discovered = _path is not null && DiskSpaceItemManager.IsOnSystemDrive(_path) && Directory.Exists(_path);
        if (_path is null || !DiskSpaceItemManager.IsOnSystemDrive(_path))
            return 0;
        return NuGetCache.ValidateAndMeasurePath(_path, cancellationToken);
    }

    protected override Task<long> MeasureRemainingCore(CancellationToken cancellationToken)
    {
        if (_path is null || !DiskSpaceItemManager.IsOnSystemDrive(_path))
            return Task.FromResult(0L);
        return Task.FromResult(FileSystemCleaner.GetDirectorySize(_path, cancellationToken));
    }

    protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        if (_path is null || !DiskSpaceItemManager.IsOnSystemDrive(_path))
            return true;
        var initialEntries = CountTopLevelEntries(_path);
        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pollTask = initialEntries > 0 ? PollProgressAsync(_path, initialEntries, pollCts.Token) : Task.CompletedTask;
        try
        {
            await _cache.ClearAsync(Kind, _path, cancellationToken);
        }
        finally
        {
            await pollCts.CancelAsync();
            try { await pollTask; }
            catch (OperationCanceledException) { }
        }
        return !Directory.Exists(_path) || !Directory.EnumerateFileSystemEntries(_path).Any();
    }

    private static int CountTopLevelEntries(string path)
    {
        try
        {
            return Directory.Exists(path) ? Directory.EnumerateFileSystemEntries(path).Count() : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static async Task PollProgressAsync(string path, int initialEntries, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(500, token);
            var remaining = CountTopLevelEntries(path);
            var removed = Math.Max(0, initialEntries - remaining);
            if (removed > 0)
                CleanupProgress.SetStepProgress(removed, initialEntries);
        }
    }
}
