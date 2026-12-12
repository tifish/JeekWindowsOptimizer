namespace JeekWindowsOptimizer;

/// <summary>
///     Allowlisted application, shader, and Electron/AI-editor cache cleanup.
///     Skips in-use files without marking the cleanup item as failed.
/// </summary>
public sealed class AppCacheCleanupItem : DiskSpaceCleanupItem
{
    public override string GroupNameKey =>
        Kind == "ElectronAiEditors" ? DeveloperCacheCleanupItem.DeveloperGroup : base.GroupNameKey;

    public override string NameKey => "App" + Kind + "CleanupName";
    public override string DescriptionKey => "App" + Kind + "CleanupDescription";

    protected override bool DefaultChecked => IsDefaultChecked(Kind);
    protected override bool TracksFreedBytesDuringClean => true;
    protected override bool IsDiscoveredAfterScan => Kind == "ShaderCache" || CachePaths.Count > 0;

    public string Kind { get; }
    public IReadOnlyList<string> CachePaths { get; private set; } = [];
    private readonly AppCachePaths _paths;

    public AppCacheCleanupItem(string kind)
        : this(kind, new AppCachePaths())
    { }

    internal AppCacheCleanupItem(string kind, AppCachePaths paths)
        : base(IsDefaultChecked(kind))
    {
        if (!AppCachePaths.Kinds.Contains(kind))
            throw new ArgumentException("Unknown app cache kind: " + kind, nameof(kind));
        Kind = kind;
        _paths = paths;
        if (kind != "ShaderCache")
            SetAvailable(false);
    }

    private static bool IsDefaultChecked(string kind) =>
        kind is "RdpCache" or "SteamCache" or "EpicGamesCache" or "DiscordCache" or "WeChatCache" or "ElectronAiEditors";

    protected override Task<long> ScanCore(CancellationToken cancellationToken)
    {
        var bytes = _paths.Measure(Kind, cancellationToken, out var existing);
        CachePaths = existing;
        return Task.FromResult(bytes);
    }

    protected override Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        CleanupProgress.BeginActiveCleaning();
        _paths.Clean(Kind, cancellationToken);
        return Task.FromResult(true);
    }

    protected override string BuildStatusText()
    {
        var status = base.BuildStatusText();
        if (status.Length > 0)
            return status;
        return State == DiskSpaceItemState.Scanned && CachePaths.Count > 0
            ? string.Join(Environment.NewLine, CachePaths)
            : "";
    }
}
